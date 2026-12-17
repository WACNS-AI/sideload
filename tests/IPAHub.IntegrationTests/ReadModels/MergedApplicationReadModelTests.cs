using Dapper;
using IPAHub.Contracts;
using IPAHub.Domain;
using IPAHub.Infrastructure.ReadModels;
using IPAHub.IntegrationTests.Api;
using IPAHub.IntegrationTests.Infrastructure;
using static IPAHub.IntegrationTests.Api.ApiSeed;

namespace IPAHub.IntegrationTests.ReadModels;

/// <summary>
/// Merged applications in every public read model (spec §8: reversible manual merge). A merged application is never
/// listed itself; its variants are listed under the application at the end of its merge chain, exactly as the exports
/// do (<see cref="IPAHub.Infrastructure.Persistence.ApplicationMerges"/>): details, variants, versions, provenance, lists
/// (own arm, merge arm, projection and live keys), filters, the updates feed, categories and statistics. A cyclic chain
/// hides both applications.
/// </summary>
public sealed class MergedApplicationReadModelTests(MySqlFixture db) : IClassFixture<MySqlFixture>
{
    private readonly ApiSeed _seed = new(db);

    private sealed record Catalog(string Token, long Source, long HighSource, long X, long Y, long Z, long W, long C, long D, long E, long P, long Q);

    /// <summary>
    /// X and Y are published by <c>Source</c>; Z only by an unpublished source; W only by <c>HighSource</c> (score 95,
    /// newest release); C and E by <c>Source</c>, D only by the unpublished source; P and Q by <c>Source</c>.
    /// </summary>
    private async Task<Catalog> SeedAsync()
    {
        var t = Token();
        var source = await _seed.SourceAsync($"Merge source {t}", RightsState.Permitted, score: 60m);
        var high = await _seed.SourceAsync($"Merge high {t}", RightsState.Permitted, score: 95m);
        var hidden = await _seed.SourceAsync($"Merge hidden {t}", RightsState.Unknown, score: 99m);
        var now = DateTimeOffset.UtcNow;
        string Bundle(string name) => $"com.{t}.{name}";
        var (x, y, z, w, cc, d, e, pp, q) = (Bundle("x"), Bundle("y"), Bundle("z"), Bundle("w"), Bundle("c"), Bundle("d"), Bundle("e"), Bundle("p"), Bundle("q"));
        await _seed.ObserveAsync(source,
            Listing(x, $"{t} Xray", AppCategory.Games, versions: Version(x, "1.0", now.AddDays(-10))),
            Listing(y, $"{t} Yankee", AppCategory.Utilities, versions: Version(y, "2.0", now.AddDays(-3))),
            Listing(cc, $"{t} Charlie", AppCategory.Apps, versions: Version(cc, "1.0", now.AddDays(-8))),
            Listing(e, $"{t} Echo", AppCategory.Apps, versions: Version(e, "1.0", now.AddDays(-9))),
            Listing(pp, $"{t} Papa", AppCategory.Games, versions: Version(pp, "1.0", now.AddDays(-7))),
            Listing(q, $"{t} Quebec", AppCategory.Games, versions: Version(q, "1.0", now.AddDays(-7))));
        await _seed.ObserveAsync(hidden,
            Listing(z, $"{t} Zulu", AppCategory.Emulators, versions: Version(z, "5.0", now.AddDays(-1), host: "hidden.example.com")),
            Listing(d, $"{t} Delta", AppCategory.Apps, versions: Version(d, "1.0", now.AddDays(-1), host: "hidden.example.com")));
        await _seed.ObserveAsync(high, Listing(w, $"{t} Whiskey", AppCategory.Utilities, versions: Version(w, "3.0", now.AddHours(-2), host: "high.example.com")));
        return new Catalog(t, source, high, await _seed.AppIdAsync(x), await _seed.AppIdAsync(y), await _seed.AppIdAsync(z), await _seed.AppIdAsync(w),
            await _seed.AppIdAsync(cc), await _seed.AppIdAsync(d), await _seed.AppIdAsync(e), await _seed.AppIdAsync(pp), await _seed.AppIdAsync(q));
    }

    /// <summary>Y into X; W into Z (Z is published only through W); C into D into E (two hops); P and Q into each other.</summary>
    private async Task MergeAsync(ReadModelHarness h, Catalog k)
    {
        foreach (var (from, into) in new[] { (k.Y, k.X), (k.W, k.Z), (k.C, k.D), (k.D, k.E), (k.P, k.Q), (k.Q, k.P) })
            await h.ExecuteAsync("UPDATE Applications SET MergedIntoId = @into WHERE Id = @from", new { from, into });
        await h.BumpRevisionAsync();
    }

    private async Task<long> VariantOfAsync(long appId)
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        return await c.ExecuteScalarAsync<long>("SELECT Id FROM Variants WHERE ApplicationId = @appId ORDER BY Id LIMIT 1", new { appId });
    }

    [MySqlFact]
    public async Task Every_public_read_lists_merged_variants_under_their_target()
    {
        using var h = new ReadModelHarness(db);
        var k = await SeedAsync();
        var statsBefore = await h.Status.StatisticsAsync(CancellationToken.None);
        var categoriesBefore = (await h.Catalog.CategoriesAsync(CancellationToken.None)).ToDictionary(c => c.Slug, c => c.AppCount);
        await MergeAsync(h, k);
        var yVariant = await VariantOfAsync(k.Y);
        var wVariant = await VariantOfAsync(k.W);
        var cVariant = await VariantOfAsync(k.C);

        // Details: the target shows its own and the merged variants; a merged-away app and a cycle are not found.
        var x = await h.Catalog.GetAppAsync(k.X, CancellationToken.None);
        Assert.NotNull(x);
        Assert.Contains(x.Variants, v => v.Id == yVariant);
        Assert.Equal(2, x.Variants.Count);
        var z = await h.Catalog.GetAppAsync(k.Z, CancellationToken.None);
        Assert.NotNull(z);
        Assert.Equal([wVariant], z.Variants.Select(v => v.Id));
        Assert.Equal("3.0", z.Variants[0].LatestVersion);
        var e = await h.Catalog.GetAppAsync(k.E, CancellationToken.None);
        Assert.NotNull(e);
        Assert.Contains(e.Variants, v => v.Id == cVariant);
        foreach (var gone in new[] { k.Y, k.W, k.C, k.D, k.P, k.Q })
        {
            Assert.Null(await h.Catalog.GetAppAsync(gone, CancellationToken.None));
            Assert.Null(await h.Catalog.GetVariantsAsync(gone, CancellationToken.None));
            Assert.Null(await h.Catalog.GetVersionsAsync(VersionsQuery.Parse(gone, null, null, null), CancellationToken.None));
            Assert.Null(await h.Catalog.GetAppSourcesAsync(gone, CancellationToken.None));
        }

        // Variants, versions (with their links, and the merged variant as a filter) and provenance of a merge target.
        Assert.Equal([wVariant], (await h.Catalog.GetVariantsAsync(k.Z, CancellationToken.None))!.Select(v => v.Id));
        var versions = await h.Catalog.GetVersionsAsync(VersionsQuery.Parse(k.Z, null, null, null), CancellationToken.None);
        Assert.NotNull(versions);
        var only = Assert.Single(versions.Items);
        Assert.Equal("3.0", only.Version);
        Assert.Equal(k.HighSource, Assert.Single(only.Downloads).SourceId);
        var filtered = await h.Catalog.GetVersionsAsync(VersionsQuery.Parse(k.X, yVariant.ToString(System.Globalization.CultureInfo.InvariantCulture), null, null),
            CancellationToken.None);
        Assert.Equal("2.0", Assert.Single(filtered!.Items).Version);
        Assert.Equal([k.HighSource], (await h.Catalog.GetAppSourcesAsync(k.Z, CancellationToken.None))!.Select(s => s.SourceId));

        // Lists: targets once, merged-away apps never, aggregates over the merged listings; before and after a refresh.
        foreach (var refresh in new[] { false, true })
        {
            if (refresh) await h.Projection.RefreshAsync(CancellationToken.None);
            foreach (var sort in new[] { "updated", "score", "name", "created" })
            {
                var page = await h.Catalog.ListAppsAsync(AppListQuery.Parse(q: k.Token, sort: sort), CancellationToken.None);
                Assert.Equal(new[] { k.X, k.Z, k.E }.Order(), page.Items.Select(a => a.Id).Order());
            }

            var byUpdate = await h.Catalog.ListAppsAsync(AppListQuery.Parse(q: k.Token), CancellationToken.None);
            Assert.Equal([k.Z, k.X, k.E], byUpdate.Items.Select(a => a.Id));
            var byScore = await h.Catalog.ListAppsAsync(AppListQuery.Parse(q: k.Token, sort: "score"), CancellationToken.None);
            Assert.Equal(k.Z, byScore.Items[0].Id);
            var zSummary = byUpdate.Items[0];
            Assert.Equal(("3.0", 1, 1, 95.0), (zSummary.LatestVersion, zSummary.VariantCount, zSummary.SourceCount, zSummary.QualityScore));
            var xSummary = byUpdate.Items[1];
            Assert.Equal(("2.0", 2, 1), (xSummary.LatestVersion, xSummary.VariantCount, xSummary.SourceCount));

            // Filters on one published listing reach merged listings too: a source, a minimum score, a recent update.
            var high = k.HighSource.ToString(System.Globalization.CultureInfo.InvariantCulture);
            foreach (var sort in new[] { "updated", "score", "name" })
                Assert.Equal([k.Z], (await h.Catalog.ListAppsAsync(AppListQuery.Parse(source: high, sort: sort), CancellationToken.None)).Items.Select(a => a.Id));
            Assert.Equal([k.Z], (await h.Catalog.ListAppsAsync(AppListQuery.Parse(q: k.Token, minScore: "90"), CancellationToken.None)).Items.Select(a => a.Id));
            Assert.Equal([k.Z], (await h.Catalog.ListAppsAsync(AppListQuery.Parse(q: k.Token, minScore: "90", sort: "name"), CancellationToken.None))
                .Items.Select(a => a.Id));
            Assert.Equal([k.Z, k.X], (await h.Catalog.ListAppsAsync(AppListQuery.Parse(q: k.Token, updatedWithin: "5"), CancellationToken.None))
                .Items.Select(a => a.Id));
        }

        // Cursor pages walk across both arms without gaps or repeats.
        var seen = new List<long>();
        string? cursor = null;
        do
        {
            var page = await h.Catalog.ListAppsAsync(AppListQuery.Parse(q: k.Token, sort: "name", limit: "1", cursor: cursor), CancellationToken.None);
            seen.AddRange(page.Items.Select(a => a.Id));
            cursor = page.NextCursor;
        } while (cursor is not null);
        Assert.Equal([k.E, k.X, k.Z], seen); // Echo, Xray, Zulu

        // The updates feed lists a merged app's versions under its target.
        var updates = await h.Catalog.UpdatesAsync(UpdatesQuery.Parse(null, "30", null, "100"), CancellationToken.None);
        var w = Assert.Single(updates.Items, u => u.VariantId == wVariant);
        Assert.Equal((k.Z, $"{k.Token} Zulu", "emulators"), (w.AppId, w.AppName, w.Category));
        Assert.Contains(updates.Items, u => u.VariantId == yVariant && u.AppId == k.X);
        Assert.DoesNotContain(updates.Items, u => u.AppId is var id && (id == k.Y || id == k.W || id == k.P || id == k.Q));
        Assert.DoesNotContain(updates.Items, u => u.AppName.EndsWith("Papa", StringComparison.Ordinal) || u.AppName.EndsWith("Quebec", StringComparison.Ordinal));

        // Categories and statistics: the target's category; merged listings still counted; the cycle hidden.
        var categories = (await h.Catalog.CategoriesAsync(CancellationToken.None)).ToDictionary(c => c.Slug, c => c.AppCount);
        Assert.Equal(categoriesBefore["emulators"] + 1, categories["emulators"]); // Z
        Assert.Equal(categoriesBefore["utilities"] - 2, categories["utilities"]); // Y and W merged away
        Assert.Equal(categoriesBefore["games"] - 2, categories["games"]); // P and Q hidden by their cycle
        var stats = await h.Status.StatisticsAsync(CancellationToken.None);
        Assert.Equal(statsBefore.Applications - 4, stats.Applications); // 7 published apps become X, Z, E
        Assert.Equal(statsBefore.Variants - 2, stats.Variants); // only P's and Q's variants disappear
        Assert.Equal(statsBefore.Versions - 2, stats.Versions);
        Assert.Equal(statsBefore.DownloadLinks - 2, stats.DownloadLinks);
    }

    [MySqlFact]
    public async Task Unmerging_lists_the_application_again()
    {
        using var h = new ReadModelHarness(db);
        var k = await SeedAsync();
        await MergeAsync(h, k);
        await h.Projection.RefreshAsync(CancellationToken.None);
        Assert.Null(await h.Catalog.GetAppAsync(k.W, CancellationToken.None));

        await h.ExecuteAsync("UPDATE Applications SET MergedIntoId = NULL WHERE Id = @w", new { w = k.W });
        await h.BumpRevisionAsync();
        Assert.NotNull(await h.Catalog.GetAppAsync(k.W, CancellationToken.None));
        Assert.Null(await h.Catalog.GetAppAsync(k.Z, CancellationToken.None)); // only unpublished listings of its own again
        var page = await h.Catalog.ListAppsAsync(AppListQuery.Parse(q: k.Token, sort: "score"), CancellationToken.None);
        Assert.Equal(new[] { k.X, k.W, k.E }.Order(), page.Items.Select(a => a.Id).Order());
    }

    [MySqlFact]
    public async Task Exact_bundle_search_finds_the_target_of_a_merged_application()
    {
        using var h = new ReadModelHarness(db);
        var k = await SeedAsync();
        await MergeAsync(h, k);
        string Bundle(string name) => $"com.{k.Token}.{name}";

        async Task<long[]> SearchAsync(string q, string? sort = null) =>
            (await h.Catalog.ListAppsAsync(sort is null ? AppListQuery.Parse(q: q, searchRequired: true) : AppListQuery.Parse(q: q, sort: sort),
                CancellationToken.None)).Items.Select(a => a.Id).ToArray();

        // Bundle ID and words (the token): the application a merged bundle is listed under ranks first, through its own
        // listings (X, own arm; E, two hops) or only through the merged ones (Z, merge arm). Merged-away applications and
        // the cycle are never found.
        foreach (var (bundle, target) in new[] { (Bundle("y"), k.X), (Bundle("w"), k.Z), (Bundle("c"), k.E), (Bundle("d"), k.E) })
        {
            var found = await SearchAsync(bundle);
            Assert.Equal(target, found[0]);
            Assert.DoesNotContain(found, id => id == k.Y || id == k.W || id == k.C || id == k.D || id == k.P || id == k.Q);
            foreach (var sort in new[] { "updated", "score", "name" })
                Assert.Contains(target, await SearchAsync(bundle, sort));
        }

        Assert.DoesNotContain(await SearchAsync(Bundle("p")), id => id == k.P || id == k.Q);
    }

    [MySqlFact]
    public async Task Bundle_only_search_finds_the_target_of_a_merged_application()
    {
        using var h = new ReadModelHarness(db);
        var t = Token();
        var src = await _seed.SourceAsync($"Bundle only {t}", RightsState.Permitted);
        // Segments shorter than a FULLTEXT word: the search is the bundle ID alone.
        const string merged = "mq.zx.a1";
        const string target = "mq.zx.b2";
        const string own = "mq.zx.c3";
        await _seed.ObserveAsync(src, Listing(merged, $"{t} Merged"), Listing(target, $"{t} Target"), Listing(own, $"{t} Own"));
        var (mergedId, targetId, ownId) = (await _seed.AppIdAsync(merged), await _seed.AppIdAsync(target), await _seed.AppIdAsync(own));
        Assert.Null(AppListQuery.Parse(q: merged, searchRequired: true).Search!.BooleanQuery);
        await h.ExecuteAsync("UPDATE Applications SET MergedIntoId = @targetId WHERE Id = @mergedId", new { mergedId, targetId });
        await h.BumpRevisionAsync();

        foreach (var sort in new string?[] { null, "updated", "score", "name", "created" })
        {
            var query = sort is null ? AppListQuery.Parse(q: merged, searchRequired: true) : AppListQuery.Parse(q: merged, sort: sort);
            Assert.Equal([targetId], (await h.Catalog.ListAppsAsync(query, CancellationToken.None)).Items.Select(a => a.Id));
        }

        Assert.Equal([targetId], (await h.Catalog.ListAppsAsync(AppListQuery.Parse(q: target, searchRequired: true), CancellationToken.None))
            .Items.Select(a => a.Id));
        Assert.Equal([ownId], (await h.Catalog.ListAppsAsync(AppListQuery.Parse(q: own, searchRequired: true), CancellationToken.None))
            .Items.Select(a => a.Id));

        // Published only through the merged application (its own listing excluded): found through the merge arm.
        await h.ExecuteAsync("""
            UPDATE VersionSources vs JOIN Versions ver ON ver.Id = vs.VersionId JOIN Variants v ON v.Id = ver.VariantId
            SET vs.Eligibility = 'Excluded' WHERE v.ApplicationId = @targetId
            """, new { targetId });
        await h.BumpRevisionAsync();
        Assert.Equal([targetId], (await h.Catalog.ListAppsAsync(AppListQuery.Parse(q: merged, searchRequired: true), CancellationToken.None))
            .Items.Select(a => a.Id));
    }
}
