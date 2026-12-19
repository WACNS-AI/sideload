using System.Net;
using System.Text.Json;
using Dapper;
using IPAHub.Contracts;
using IPAHub.Domain;
using IPAHub.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Mvc.Testing;
using static IPAHub.IntegrationTests.Api.ApiSeed;

namespace IPAHub.IntegrationTests.Api;

/// <summary>
/// The overlap fields of the application endpoints against real MySQL through the real host: which sources list a
/// variant (and which of those listings are publisher verified), a variant's own bundle id and stated channel, the
/// download link the exports prefer, the status and variants of each source of an application, and the redirect of a
/// merged application's id. Tests share one database, so each uses its own token.
/// </summary>
[Collection(PublicApiCollection.Name)]
public sealed class DiscoveryOverlapApiTests(MySqlFixture db) : IClassFixture<MySqlFixture>
{
    private readonly ApiSeed _seed = new(db);

    private async Task ExecAsync(string sql, object? args = null)
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        await c.ExecuteAsync(sql, args);
    }

    private Task BumpRevisionAsync() => ExecAsync("UPDATE CatalogState SET Revision = Revision + 1 WHERE Id = 1");

    private async Task<long> VariantIdAsync(long appId, string key)
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        return await c.ExecuteScalarAsync<long>("SELECT Id FROM Variants WHERE ApplicationId = @appId AND VariantKey = @key", new { appId, key });
    }

    private Task SetLinkStateAsync(long sourceId, LinkState state) =>
        ExecAsync("UPDATE DownloadLinks SET State = @state WHERE SourceId = @sourceId", new { sourceId, state = state.ToString() });

    private async Task MergeAsync(long from, long into)
    {
        await ExecAsync("UPDATE Applications SET MergedIntoId = @into WHERE Id = @from", new { from, into });
        await BumpRevisionAsync();
    }

    private sealed record Overlap(string Token, long Plain, long Verified, long AppId, string Bundle, long Stable, long Beta, long NamedBeta);

    /// <summary>
    /// One application with a stable variant listed by <c>Plain</c> (Active, unreviewed) only and a beta-hinted variant
    /// listed by <c>Plain</c> and <c>Verified</c> (Degraded, publisher verified); the beta variant's provenance is
    /// verified. A second application is merely called Beta (key "modified:beta": a modification hint and a name).
    /// </summary>
    private async Task<Overlap> SeedOverlapAsync()
    {
        var t = Token();
        var plain = await _seed.SourceAsync($"Plain {t}", RightsState.Permitted);
        var verified = await _seed.SourceAsync($"Verified {t}", RightsState.Permitted, SourceStatus.Degraded, TrustState.PublisherVerified);
        Assert.True(plain < verified);
        var bundle = $"com.{t}.app";
        var named = $"com.{t}.named";
        var (stableKey, betaKey) = ($"{t}app", $"{t}app:beta");
        await _seed.ObserveAsync(plain,
            Listing(bundle, $"{t} App", variantKey: stableKey, versions: Version(bundle, "1.0", DateTimeOffset.UtcNow.AddDays(-9))),
            Listing(bundle, $"{t} App", variantKey: betaKey, versions: Version(bundle, "2.0b1", DateTimeOffset.UtcNow.AddDays(-2), host: "plain.example.com")),
            Listing(named, "Beta", variantKey: "modified:beta", modification: ModificationType.Modified));
        await _seed.ObserveAsync(verified,
            Listing(bundle, $"{t} App", variantKey: betaKey, versions: Version(bundle, "2.0b1", DateTimeOffset.UtcNow.AddDays(-2), host: "verified.example.com")));
        var appId = await _seed.AppIdAsync(bundle);
        var (stable, beta) = (await VariantIdAsync(appId, stableKey), await VariantIdAsync(appId, betaKey));
        var namedBeta = await VariantIdAsync(await _seed.AppIdAsync(named), "modified:beta");
        Assert.True(stable > 0 && beta > 0 && namedBeta > 0);
        await ExecAsync("UPDATE Variants SET ProvenanceState = 'Verified' WHERE Id = @beta", new { beta });
        await BumpRevisionAsync();
        return new Overlap(t, plain, verified, appId, bundle, stable, beta, namedBeta);
    }

    [MySqlFact]
    public async Task Variants_report_their_bundle_channel_and_the_sources_that_list_them()
    {
        using var factory = new HostFactory(db);
        using var client = factory.CreateClient();
        var o = await SeedOverlapAsync();

        var fromDetail = (await GetAsync<AppDetail>(client, $"/api/v1/apps/{o.AppId}")).Variants;
        var fromList = await GetAsync<List<VariantDto>>(client, $"/api/v1/apps/{o.AppId}/variants");
        foreach (var variants in new IReadOnlyList<VariantDto>[] { fromDetail, fromList })
        {
            Assert.Equal(new[] { o.Stable, o.Beta }.Order(), variants.Select(v => v.Id).Order());
            var stable = variants.Single(v => v.Id == o.Stable);
            Assert.Equal(o.Bundle, stable.BundleId);
            Assert.Null(stable.Channel); // not stated: never inferred
            Assert.Equal([o.Plain], stable.SourceIds);
            Assert.NotNull(stable.VerifiedSourceIds);
            Assert.Empty(stable.VerifiedSourceIds);
            Assert.False(stable.Verified);

            var beta = variants.Single(v => v.Id == o.Beta);
            Assert.Equal(o.Bundle, beta.BundleId);
            Assert.Equal("Beta", beta.Channel);
            Assert.Equal([o.Plain, o.Verified], beta.SourceIds); // ascending
            Assert.Equal([o.Verified], beta.VerifiedSourceIds); // the verified listing only, not every source of a verified variant
            Assert.True(beta.Verified);
            Assert.Equal("2.0b1", beta.LatestVersion);
            Assert.Equal(1, beta.VersionCount);
        }

        // The fields are written, also when not stated.
        using var raw = JsonDocument.Parse(await client.GetStringAsync($"/api/v1/apps/{o.AppId}/variants"));
        var stableJson = raw.RootElement.EnumerateArray().Single(v => v.GetProperty("id").GetInt64() == o.Stable);
        Assert.Equal(JsonValueKind.Null, stableJson.GetProperty("channel").ValueKind);
        Assert.Equal(o.Bundle, stableJson.GetProperty("bundleId").GetString());
        Assert.Equal(1, stableJson.GetProperty("sourceIds").GetArrayLength());
        Assert.Equal(0, stableJson.GetProperty("verifiedSourceIds").GetArrayLength());

        // An application that is merely called Beta states no channel.
        var named = Assert.Single(await GetAsync<List<VariantDto>>(client, $"/api/v1/apps/{await _seed.AppIdAsync($"com.{o.Token}.named")}/variants"));
        Assert.Equal(o.NamedBeta, named.Id);
        Assert.Equal("modified:beta", named.Key);
        Assert.Null(named.Channel);
        Assert.Equal($"com.{o.Token}.named", named.BundleId);

        // A verified variant listed only by a source that is not publisher verified has no verified source.
        await ExecAsync("UPDATE Variants SET ProvenanceState = 'Verified' WHERE Id = @stable", new { stable = o.Stable });
        var stableNow = (await GetAsync<List<VariantDto>>(client, $"/api/v1/apps/{o.AppId}/variants")).Single(v => v.Id == o.Stable);
        Assert.Empty(stableNow.VerifiedSourceIds!);
        Assert.False(stableNow.Verified);
    }

    [MySqlFact]
    public async Task A_merged_applications_variant_keeps_its_own_bundle_id()
    {
        using var factory = new HostFactory(db);
        using var client = factory.CreateClient();
        var t = Token();
        var source = await _seed.SourceAsync($"Merge bundles {t}", RightsState.Permitted);
        var (merged, target) = ($"com.{t}.merged", $"com.{t}.target");
        await _seed.ObserveAsync(source, Listing(merged, $"{t} Merged"), Listing(target, $"{t} Target"));
        var (mergedId, targetId) = (await _seed.AppIdAsync(merged), await _seed.AppIdAsync(target));
        var mergedVariant = await VariantIdAsync(mergedId, "default");
        var targetVariant = await VariantIdAsync(targetId, "default");
        await MergeAsync(mergedId, targetId);

        var detail = await GetAsync<AppDetail>(client, $"/api/v1/apps/{targetId}");
        Assert.Equal(target, detail.BundleId);
        var variants = await GetAsync<List<VariantDto>>(client, $"/api/v1/apps/{targetId}/variants");
        foreach (var list in new IReadOnlyList<VariantDto>[] { detail.Variants, variants })
        {
            Assert.Equal(2, list.Count);
            Assert.Equal(merged, list.Single(v => v.Id == mergedVariant).BundleId);
            Assert.Equal(target, list.Single(v => v.Id == targetVariant).BundleId);
            Assert.All(list, v => Assert.Equal([source], v.SourceIds));
        }

        // The provenance of the target lists both variants for the source.
        var provenance = Assert.Single(await GetAsync<List<AppSourceDto>>(client, $"/api/v1/apps/{targetId}/sources"));
        Assert.Equal(new[] { mergedVariant, targetVariant }.Order(), provenance.VariantIds);
    }

    [MySqlFact]
    public async Task App_sources_report_the_status_and_the_variants_each_source_lists()
    {
        using var factory = new HostFactory(db);
        using var client = factory.CreateClient();
        var o = await SeedOverlapAsync();

        var sources = await GetAsync<List<AppSourceDto>>(client, $"/api/v1/apps/{o.AppId}/sources");
        Assert.Equal([o.Plain, o.Verified], sources.Select(s => s.SourceId));
        var plain = sources[0];
        Assert.Equal("Active", plain.Status);
        Assert.Equal("Unreviewed", plain.Trust);
        Assert.Equal(new[] { o.Stable, o.Beta }.Order(), plain.VariantIds); // ascending
        Assert.Equal(2, plain.VersionCount);
        var verified = sources[1];
        Assert.Equal("Degraded", verified.Status);
        Assert.Equal("PublisherVerified", verified.Trust);
        Assert.Equal([o.Beta], verified.VariantIds);
        Assert.Equal(1, verified.VersionCount);

        // The two directions agree: a variant's sources are the sources that list the variant.
        var variants = await GetAsync<List<VariantDto>>(client, $"/api/v1/apps/{o.AppId}/variants");
        foreach (var variant in variants)
            Assert.Equal(sources.Where(s => s.VariantIds!.Contains(variant.Id)).Select(s => s.SourceId), variant.SourceIds);

        // A listing that is no longer published takes its variant out of the source's list.
        await ExecAsync("""
            UPDATE DownloadLinks l JOIN Versions ver ON ver.Id = l.VersionId
            SET l.State = 'Blocked' WHERE l.SourceId = @source AND ver.VariantId = @variant
            """, new { source = o.Plain, variant = o.Beta });
        var after = await GetAsync<List<AppSourceDto>>(client, $"/api/v1/apps/{o.AppId}/sources");
        Assert.Equal([o.Stable], after.Single(s => s.SourceId == o.Plain).VariantIds);
        Assert.Equal([o.Beta], after.Single(s => s.SourceId == o.Verified).VariantIds);
        Assert.Equal([o.Verified], (await GetAsync<List<VariantDto>>(client, $"/api/v1/apps/{o.AppId}/variants")).Single(v => v.Id == o.Beta).SourceIds);
    }

    [MySqlFact]
    public async Task Versions_mark_the_one_link_the_exports_prefer()
    {
        using var factory = new HostFactory(db);
        using var client = factory.CreateClient();
        var o = await SeedOverlapAsync();
        async Task<IReadOnlyList<DownloadDto>> BetaLinksAsync()
        {
            var page = await GetAsync<Page<VersionDto>>(client, $"/api/v1/apps/{o.AppId}/versions");
            // Exactly one preferred link in every version that has a link the exports would read.
            Assert.All(page.Items, v => Assert.Single(v.Downloads, l => l.Preferred == true));
            Assert.All(page.Items.SelectMany(v => v.Downloads), l => Assert.NotNull(l.Preferred));
            return page.Items.Single(v => v.VariantId == o.Beta).Downloads;
        }

        // Both links in the same state: the publisher-verified source beats the lower source id.
        var links = await BetaLinksAsync();
        Assert.Equal([o.Verified, o.Plain], links.Select(l => l.SourceId)); // the preferred link first
        Assert.Equal([true, false], links.Select(l => l.Preferred!.Value));
        Assert.Equal(["PublisherVerified", "Unreviewed"], links.Select(l => l.SourceTrust));

        // A known-available link beats a link that is not, even from the verified source.
        await SetLinkStateAsync(o.Plain, LinkState.Available);
        await SetLinkStateAsync(o.Verified, LinkState.Unavailable);
        links = await BetaLinksAsync();
        Assert.Equal([o.Plain, o.Verified], links.Select(l => l.SourceId));
        Assert.Equal([true, false], links.Select(l => l.Preferred!.Value));
        Assert.Equal(["Available", "Unavailable"], links.Select(l => l.State));

        // Both available: the verified source again.
        await SetLinkStateAsync(o.Verified, LinkState.Available);
        links = await BetaLinksAsync();
        Assert.Equal([o.Verified, o.Plain], links.Select(l => l.SourceId));
        Assert.Equal([true, false], links.Select(l => l.Preferred!.Value));

        // Without a verified source the lowest source id wins.
        await ExecAsync("UPDATE Sources SET TrustState = 'CommunityReviewed' WHERE Id = @id", new { id = o.Verified });
        links = await BetaLinksAsync();
        Assert.Equal([o.Plain, o.Verified], links.Select(l => l.SourceId));
        Assert.Equal(["Unreviewed", "CommunityReviewed"], links.Select(l => l.SourceTrust));

        // The stable version has one link, so that one is preferred.
        var stable = (await GetAsync<Page<VersionDto>>(client, $"/api/v1/apps/{o.AppId}/versions?variant={o.Stable}")).Items;
        var only = Assert.Single(Assert.Single(stable).Downloads);
        Assert.True(only.Preferred);
        Assert.Equal(o.Plain, only.SourceId);
        Assert.Equal("Unreviewed", only.SourceTrust);
    }

    [MySqlFact]
    public async Task No_link_is_preferred_when_its_source_is_offline_past_the_freshness_window()
    {
        using var factory = new HostFactory(db);
        using var client = factory.CreateClient();
        var t = Token();
        var live = await _seed.SourceAsync($"Live {t}", RightsState.Permitted);
        var stale = await _seed.SourceAsync($"Stale {t}", RightsState.Permitted, SourceStatus.Offline, TrustState.PublisherVerified);
        var (alone, shared) = ($"com.{t}.alone", $"com.{t}.shared");
        await _seed.ObserveAsync(live, Listing(shared, $"{t} Shared"));
        await _seed.ObserveAsync(stale,
            Listing(alone, $"{t} Alone", versions: Version(alone, "1.0", host: "stale.example.com")),
            Listing(shared, $"{t} Shared", versions: Version(shared, "1.0", host: "stale.example.com")));
        await SetLinkStateAsync(stale, LinkState.Available);
        async Task<IReadOnlyList<DownloadDto>> LinksAsync(string bundle) =>
            Assert.Single((await GetAsync<Page<VersionDto>>(client, $"/api/v1/apps/{await _seed.AppIdAsync(bundle)}/versions")).Items).Downloads;

        // Offline, but inside the window (it was created just now and never fetched): its listings still export.
        Assert.True(Assert.Single(await LinksAsync(alone)).Preferred);
        Assert.Equal([stale, live], (await LinksAsync(shared)).Select(l => l.SourceId)); // available and verified

        // Last success 60 days ago, past the 30-day window: the API still shows the link (the source is public and says
        // it is offline), but no feed would carry it, so it is not preferred.
        await ExecAsync("UPDATE Sources SET LastSuccessAt = @at WHERE Id = @stale", new { at = DateTime.UtcNow.AddDays(-60), stale });
        var only = Assert.Single(await LinksAsync(alone));
        Assert.False(only.Preferred);
        Assert.Equal("PublisherVerified", only.SourceTrust);
        Assert.Equal("Available", only.State);

        // Next to a link the exports do read, that one is preferred and listed first, whatever the stale link's rank.
        var both = await LinksAsync(shared);
        Assert.Equal([live, stale], both.Select(l => l.SourceId));
        Assert.Equal([true, false], both.Select(l => l.Preferred!.Value));

        // Never fetched and created long ago counts from its creation.
        await ExecAsync("UPDATE Sources SET LastSuccessAt = NULL, CreatedAt = @at WHERE Id = @stale", new { at = DateTime.UtcNow.AddDays(-45), stale });
        Assert.False(Assert.Single(await LinksAsync(alone)).Preferred);

        // Back online: preferred again.
        await ExecAsync("UPDATE Sources SET Status = 'Active' WHERE Id = @stale", new { stale });
        Assert.True(Assert.Single(await LinksAsync(alone)).Preferred);
    }

    [MySqlFact]
    public async Task A_merged_id_redirects_to_its_published_target()
    {
        using var factory = new HostFactory(db);
        using var client = factory.CreateClient();
        using var noRedirect = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        var t = Token();
        var good = await _seed.SourceAsync($"Redirect good {t}", RightsState.Permitted);
        var bad = await _seed.SourceAsync($"Redirect bad {t}", RightsState.Unknown);
        string Bundle(string name) => $"com.{t}.{name}";
        await _seed.ObserveAsync(good,
            Listing(Bundle("merged"), $"{t} Merged"), Listing(Bundle("target"), $"{t} Target"),
            Listing(Bundle("hop1"), $"{t} Hop one"), Listing(Bundle("hop2"), $"{t} Hop two"), Listing(Bundle("end"), $"{t} End"),
            Listing(Bundle("loop1"), $"{t} Loop one"), Listing(Bundle("loop2"), $"{t} Loop two"),
            Listing(Bundle("plain"), $"{t} Plain"));
        await _seed.ObserveAsync(bad,
            Listing(Bundle("hidden"), $"{t} Hidden", versions: Version(Bundle("hidden"), "1.0", host: "bad.example.com")),
            Listing(Bundle("hiddentarget"), $"{t} Hidden target", versions: Version(Bundle("hiddentarget"), "1.0", host: "bad.example.com")));
        async Task<long> IdAsync(string name) => await _seed.AppIdAsync(Bundle(name));
        var (merged, target) = (await IdAsync("merged"), await IdAsync("target"));
        var (hop1, hop2, end) = (await IdAsync("hop1"), await IdAsync("hop2"), await IdAsync("end"));
        var (loop1, loop2) = (await IdAsync("loop1"), await IdAsync("loop2"));
        var (hidden, hiddenTarget, plain) = (await IdAsync("hidden"), await IdAsync("hiddentarget"), await IdAsync("plain"));
        await MergeAsync(merged, target);
        await MergeAsync(hop1, hop2);
        await MergeAsync(hop2, end);
        await MergeAsync(loop1, loop2);
        await MergeAsync(loop2, loop1);
        await MergeAsync(hidden, hiddenTarget);

        // A temporary redirect that keeps the method, to the target's details.
        var redirect = await noRedirect.GetAsync($"/api/v1/apps/{merged}");
        Assert.Equal(HttpStatusCode.TemporaryRedirect, redirect.StatusCode);
        Assert.Equal($"/api/v1/apps/{target}", redirect.Headers.Location?.OriginalString);
        Assert.True(redirect.Headers.CacheControl?.NoStore);

        // Followed, the answer is the target's AppDetail (with the merged application's variant under it).
        var followed = await GetAsync<AppDetail>(client, $"/api/v1/apps/{merged}");
        Assert.Equal(target, followed.Id);
        Assert.Equal(Bundle("target"), followed.BundleId);
        Assert.Equal(2, followed.Variants.Count);
        Assert.Contains(followed.Variants, v => v.BundleId == Bundle("merged"));
        var direct = await GetAsync<AppDetail>(client, $"/api/v1/apps/{target}");
        Assert.Equal(direct.Variants.Select(v => v.Id), followed.Variants.Select(v => v.Id));
        Assert.Equal(HttpStatusCode.OK, (await noRedirect.GetAsync($"/api/v1/apps/{target}")).StatusCode);

        // A chain redirects once, to its end.
        var chained = await noRedirect.GetAsync($"/api/v1/apps/{hop1}");
        Assert.Equal(HttpStatusCode.TemporaryRedirect, chained.StatusCode);
        Assert.Equal($"/api/v1/apps/{end}", chained.Headers.Location?.OriginalString);
        Assert.Equal($"/api/v1/apps/{end}", (await noRedirect.GetAsync($"/api/v1/apps/{hop2}")).Headers.Location?.OriginalString);
        Assert.Equal(end, (await GetAsync<AppDetail>(client, $"/api/v1/apps/{hop1}")).Id);

        // Sub-resources do not redirect: clients call them with the id of the body they received.
        foreach (var path in new[] { "/variants", "/versions", "/sources" })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await noRedirect.GetAsync($"/api/v1/apps/{merged}{path}")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await noRedirect.GetAsync($"/api/v1/apps/{followed.Id}{path}")).StatusCode);
        }

        // Still 404: merged into an application that is not published, a cyclic chain, an unknown id, and an
        // unpublished application that is not merged at all.
        foreach (var id in new[] { hidden, hiddenTarget, loop1, loop2, long.MaxValue })
        {
            var response = await noRedirect.GetAsync($"/api/v1/apps/{id}");
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.Null(response.Headers.Location);
        }

        // An application that is not merged answers itself.
        Assert.Equal(plain, (await GetAsync<AppDetail>(client, $"/api/v1/apps/{plain}")).Id);

        // Undoing the merge ends the redirect (it is temporary for that reason).
        await ExecAsync("UPDATE Applications SET MergedIntoId = NULL WHERE Id = @merged", new { merged });
        await BumpRevisionAsync();
        var restored = await noRedirect.GetAsync($"/api/v1/apps/{merged}");
        Assert.Equal(HttpStatusCode.OK, restored.StatusCode);

        // The OpenAPI document describes the redirect.
        using var openApi = JsonDocument.Parse(await client.GetStringAsync("/api/openapi/v1.json"));
        var responses = openApi.RootElement.GetProperty("paths").GetProperty("/api/v1/apps/{id}").GetProperty("get").GetProperty("responses");
        Assert.True(responses.TryGetProperty("307", out _));
        Assert.True(responses.TryGetProperty("200", out _));
        Assert.True(responses.TryGetProperty("404", out _));
    }
}
