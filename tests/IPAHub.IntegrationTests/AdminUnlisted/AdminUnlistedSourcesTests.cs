using System.Net;
using System.Text.Json;
using IPAHub.Domain;
using IPAHub.Infrastructure.Admin;
using IPAHub.IntegrationTests.Api;
using IPAHub.IntegrationTests.Infrastructure;
using static IPAHub.IntegrationTests.Admin.AdminTestData;

namespace IPAHub.IntegrationTests.AdminUnlisted;

/// <summary>Visibility through the admin API and the side effects of both transitions (design sections 8 and 9), through
/// the real host and MySQL.</summary>
[Collection(PublicApiCollection.Name)]
public sealed class AdminUnlistedSourcesTests(MySqlFixture db) : IClassFixture<MySqlFixture>
{
    private readonly AdminUnlistedSeed _seed = new(db);

    private static string Text(long id) => id.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static async Task<string> ProblemDetailAsync(HttpResponseMessage response, HttpStatusCode expected)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected, $"Expected {(int)expected} but got {(int)response.StatusCode}: {body}");
        return JsonDocument.Parse(body).RootElement.GetProperty("detail").GetString()!;
    }

    private Task<string> StoredVisibilityAsync(long id) => _seed.ScalarAsync<string>("SELECT Visibility FROM Sources WHERE Id = @id", new { id });

    private async Task<JsonElement> LastAuditAsync(HttpClient c, string action, long id)
    {
        var audit = await (await c.Get($"/audit?action={action}&targetId={Text(id)}")).JsonAsync(HttpStatusCode.OK);
        return audit.GetProperty("items").EnumerateArray().First();
    }

    private static JsonElement Json(JsonElement row, string property) => JsonDocument.Parse(row.GetProperty(property).GetString()!).RootElement;

    // ------------------------------------------------------------------ create, approve, list

    [MySqlFact]
    public async Task Create_and_approve_take_a_visibility_that_defaults_to_listed()
    {
        using var factory = new HostFactory(db);
        using var op = factory.ClientAs("op", "Operator");

        var listed = await (await op.PostJson("/sources", new { url = $"https://a.example.com/{Guid.NewGuid():N}.json", reason = "add it" }))
            .JsonAsync(HttpStatusCode.Created);
        Assert.Equal("Listed", listed.GetProperty("visibility").GetString());
        Assert.Equal(JsonValueKind.Null, listed.GetProperty("privateFeed").ValueKind);
        Assert.Equal("Listed", await StoredVisibilityAsync(listed.GetProperty("id").GetInt64()));

        var unlisted = await (await op.PostJson("/sources",
                new { url = $"https://b.example.com/{Guid.NewGuid():N}.json", reason = "add it", visibility = "unlisted" }))
            .JsonAsync(HttpStatusCode.Created);
        var unlistedId = unlisted.GetProperty("id").GetInt64();
        Assert.Equal("Unlisted", unlisted.GetProperty("visibility").GetString());
        Assert.Equal("Unlisted", await StoredVisibilityAsync(unlistedId));
        var created = await LastAuditAsync(op, "source.create", unlistedId);
        Assert.Equal("Unlisted", Json(created, "afterJson").GetProperty("visibility").GetString());

        var badUrl = $"https://c.example.com/{Guid.NewGuid():N}.json";
        Assert.Equal("Unknown visibility.",
            await ProblemDetailAsync(await op.PostJson("/sources", new { url = badUrl, reason = "add it", visibility = "Hidden" }), HttpStatusCode.BadRequest));
        Assert.Equal(0, await _seed.ScalarAsync<int>("SELECT COUNT(*) FROM Sources WHERE CanonicalUrl = @badUrl", new { badUrl }));

        // Approval: Listed by default, Unlisted when asked, never public in between (the row is inserted Unlisted).
        var c1 = await CandidateAsync(db.Db, $"https://cand.example.com/{Guid.NewGuid():N}.json");
        var c2 = await CandidateAsync(db.Db, $"https://cand.example.com/{Guid.NewGuid():N}.json");
        var c3 = await CandidateAsync(db.Db, $"https://cand.example.com/{Guid.NewGuid():N}.json");
        var a1 = await (await op.PostJson($"/candidates/{c1}/approve", new { reason = "looks fine", rights = "Permitted" })).JsonAsync(HttpStatusCode.OK);
        Assert.Equal("Listed", a1.GetProperty("visibility").GetString());
        var a2 = await (await op.PostJson($"/candidates/{c2}/approve", new { reason = "looks fine", rights = "Permitted", visibility = "Unlisted" }))
            .JsonAsync(HttpStatusCode.OK);
        Assert.Equal("Unlisted", a2.GetProperty("visibility").GetString());
        Assert.Equal("Unlisted", await StoredVisibilityAsync(a2.GetProperty("id").GetInt64()));
        Assert.Equal("Unknown visibility.",
            await ProblemDetailAsync(await op.PostJson($"/candidates/{c3}/approve", new { reason = "looks fine", rights = "Permitted", visibility = "Secret" }),
                HttpStatusCode.BadRequest));
        Assert.Equal("PendingReview", await _seed.ScalarAsync<string>("SELECT State FROM DiscoveryCandidates WHERE Id = @c3", new { c3 }));
    }

    [MySqlFact]
    public async Task The_source_list_filters_by_visibility()
    {
        using var factory = new HostFactory(db);
        using var auditor = factory.ClientAs("audrey", "Auditor");
        var listed = await _seed.SourceAsync(SourceVisibility.Listed);
        var unlisted = await _seed.SourceAsync(SourceVisibility.Unlisted);

        static List<(long Id, string Visibility)> Items(JsonElement page) =>
            page.GetProperty("items").EnumerateArray().Select(i => (i.GetProperty("id").GetInt64(), i.GetProperty("visibility").GetString()!)).ToList();

        var onlyUnlisted = Items(await (await auditor.Get("/sources?visibility=Unlisted&limit=200")).JsonAsync(HttpStatusCode.OK));
        Assert.Contains((unlisted, "Unlisted"), onlyUnlisted);
        Assert.DoesNotContain(onlyUnlisted, i => i.Id == listed);
        Assert.All(onlyUnlisted, i => Assert.Equal("Unlisted", i.Visibility));

        var onlyListed = Items(await (await auditor.Get("/sources?visibility=listed&limit=200")).JsonAsync(HttpStatusCode.OK));
        Assert.Contains((listed, "Listed"), onlyListed);
        Assert.DoesNotContain(onlyListed, i => i.Id == unlisted);

        var all = Items(await (await auditor.Get("/sources?limit=200")).JsonAsync(HttpStatusCode.OK));
        Assert.Contains(all, i => i.Id == listed);
        Assert.Contains(all, i => i.Id == unlisted);

        Assert.Equal("Unknown visibility.", await ProblemDetailAsync(await auditor.Get("/sources?visibility=Private"), HttpStatusCode.BadRequest));
    }

    // ------------------------------------------------------------------ Listed -> Unlisted

    [MySqlFact]
    public async Task Making_a_source_unlisted_publishes_at_once_forces_a_fetch_and_sweeps_what_it_supplied()
    {
        using var factory = new HostFactory(db);
        using var op = factory.ClientAs("op", "Operator");
        var provider = await _seed.SourceAsync(SourceVisibility.Listed);
        var filler = await _seed.SourceAsync(SourceVisibility.Listed);
        var bundle = AdminUnlistedSeed.Bundle("tounlisted");
        var (kept, dropped) = (ApiSeed.Token(), ApiSeed.Token());
        await _seed.ObserveAsync(provider, AdminUnlistedSeed.Listing(bundle, "dl.example.com", description: null, tags: [kept]));
        await _seed.ObserveAsync(filler, AdminUnlistedSeed.Listing(bundle, "cdn.example.com", description: "Filled by the filler", tags: [dropped]));
        Assert.Equal(filler, await _seed.ScalarAsync<long?>("SELECT DescriptionSourceId FROM Applications WHERE CanonicalBundleId = @bundle", new { bundle }));
        Assert.Equal(new[] { kept, dropped }.Order(StringComparer.Ordinal), await _seed.TagsAsync(bundle));

        await _seed.AddParseStateAsync(filler);
        await _seed.DeleteJobAsync(AdminCatalogService.PublishKey);
        await _seed.DeleteJobAsync(AdminSourceService.FetchKey(filler));
        await ClearDirtyAsync(db.Db);
        var revision = await _seed.RevisionAsync();

        var after = await (await op.PatchJson($"/sources/{filler}", new { visibility = "Unlisted", reason = "owner asked to unlist" }))
            .JsonAsync(HttpStatusCode.OK);

        Assert.Equal("Unlisted", after.GetProperty("visibility").GetString());
        Assert.Equal("Unlisted", await StoredVisibilityAsync(filler));
        Assert.True(await _seed.RevisionAsync() > revision);
        Assert.NotNull(await DirtySinceAsync(db.Db));
        Assert.Equal("Pending", await _seed.JobStateAsync(AdminCatalogService.PublishKey));
        Assert.Equal("Pending", await _seed.JobStateAsync(AdminSourceService.FetchKey(filler)));
        Assert.Equal(0, await _seed.ParseStateCountAsync(filler));

        // The sweep ran after the commit: the description it filled under another provider is withheld, its tags left.
        Assert.Null(await _seed.ScalarAsync<string?>("SELECT Description FROM Applications WHERE CanonicalBundleId = @bundle", new { bundle }));
        Assert.Null(await _seed.ScalarAsync<long?>("SELECT DescriptionSourceId FROM Applications WHERE CanonicalBundleId = @bundle", new { bundle }));
        Assert.Equal([kept], await _seed.TagsAsync(bundle));

        var audit = await LastAuditAsync(op, "source.update", filler);
        Assert.Equal("Listed", Json(audit, "beforeJson").GetProperty("visibility").GetString());
        Assert.Equal("Unlisted", Json(audit, "afterJson").GetProperty("visibility").GetString());
        Assert.False(Json(audit, "afterJson").TryGetProperty("tokenRevoked", out _));
    }

    [MySqlFact]
    public async Task Patching_the_same_visibility_changes_nothing()
    {
        using var factory = new HostFactory(db);
        using var op = factory.ClientAs("op", "Operator");
        using var owner = factory.ClientAs("olivia", "Owner");
        var id = await _seed.SourceAsync(SourceVisibility.Unlisted);
        await (await owner.PostJson($"/sources/{id}/feed-token", new { reason = "hand it out" })).JsonAsync(HttpStatusCode.OK);
        var hash = await _seed.ScalarAsync<string>("SELECT FeedTokenHash FROM Sources WHERE Id = @id", new { id });
        await _seed.AddParseStateAsync(id);
        await _seed.DeleteJobAsync(AdminCatalogService.PublishKey);
        await _seed.DeleteJobAsync(AdminSourceService.FetchKey(id));
        await ClearDirtyAsync(db.Db);
        var revision = await _seed.RevisionAsync();

        var after = await (await op.PatchJson($"/sources/{id}", new { visibility = "Unlisted", reason = "no change really" })).JsonAsync(HttpStatusCode.OK);

        Assert.Equal("Unlisted", after.GetProperty("visibility").GetString());
        Assert.NotEqual(JsonValueKind.Null, after.GetProperty("privateFeed").ValueKind);
        Assert.Equal(hash, await _seed.ScalarAsync<string>("SELECT FeedTokenHash FROM Sources WHERE Id = @id", new { id }));
        Assert.Equal(revision, await _seed.RevisionAsync());
        Assert.Null(await DirtySinceAsync(db.Db));
        Assert.Null(await _seed.JobStateAsync(AdminCatalogService.PublishKey));
        Assert.Null(await _seed.JobStateAsync(AdminSourceService.FetchKey(id)));
        Assert.Equal(1, await _seed.ParseStateCountAsync(id));

        // A visibility alone is a change to ask for; an unknown one is refused before anything is read.
        Assert.Equal("Unknown visibility.",
            await ProblemDetailAsync(await op.PatchJson($"/sources/{id}", new { visibility = "Public", reason = "bad value" }), HttpStatusCode.BadRequest));
        Assert.Equal("Nothing to change.", await ProblemDetailAsync(await op.PatchJson($"/sources/{id}", new { reason = "nothing" }), HttpStatusCode.BadRequest));
    }

    // ------------------------------------------------------------------ Unlisted -> Listed

    [MySqlFact]
    public async Task Making_a_source_listed_revokes_its_token_drops_what_it_stated_and_holds_its_listings_until_observed()
    {
        using var factory = new HostFactory(db);
        using var op = factory.ClientAs("op", "Operator");
        using var owner = factory.ClientAs("olivia", "Owner");
        var id = await _seed.SourceAsync(SourceVisibility.Unlisted);
        var bundle = AdminUnlistedSeed.Bundle("tolisted");
        var listing = AdminUnlistedSeed.Listing(bundle, "dl.example.com");
        await _seed.ObserveAsync(id, listing);
        Assert.Equal(["Eligible"], await _seed.EligibilityAsync(id, bundle));
        Assert.Equal(1, await _seed.ScalarAsync<int>("SELECT COUNT(*) FROM SourceListingMetadata WHERE SourceId = @id", new { id }));
        Assert.Equal(1, await _seed.ScalarAsync<int>("SELECT COUNT(*) FROM VersionSources WHERE SourceId = @id AND StatedMinOS IS NOT NULL", new { id }));
        await (await owner.PostJson($"/sources/{id}/feed-token", new { reason = "hand it out" })).JsonAsync(HttpStatusCode.OK);
        await _seed.AddParseStateAsync(id);
        await _seed.DeleteJobAsync(AdminSourceService.FetchKey(id));
        await ClearDirtyAsync(db.Db);

        var after = await (await op.PatchJson($"/sources/{id}", new { visibility = "Listed", reason = "publisher agreed" })).JsonAsync(HttpStatusCode.OK);

        Assert.Equal("Listed", after.GetProperty("visibility").GetString());
        Assert.Equal(JsonValueKind.Null, after.GetProperty("privateFeed").ValueKind);
        Assert.Equal("Listed", await StoredVisibilityAsync(id));
        Assert.Equal(0, await _seed.ScalarAsync<int>(
            "SELECT COUNT(*) FROM Sources WHERE Id = @id AND (FeedTokenHash IS NOT NULL OR FeedTokenPrefix IS NOT NULL OR FeedTokenCreatedAt IS NOT NULL)",
            new { id }));
        Assert.Equal(0, await _seed.ScalarAsync<int>("SELECT COUNT(*) FROM SourceListingMetadata WHERE SourceId = @id", new { id }));
        Assert.Equal(0, await _seed.ScalarAsync<int>("""
            SELECT COUNT(*) FROM VersionSources WHERE SourceId = @id
              AND (StatedReleaseDate IS NOT NULL OR StatedMinOS IS NOT NULL OR StatedChangelog IS NOT NULL)
            """, new { id }));
        Assert.Equal(["PendingReview"], await _seed.EligibilityAsync(id, bundle));
        Assert.Equal("Pending", await _seed.JobStateAsync(AdminSourceService.FetchKey(id)));
        Assert.Equal(0, await _seed.ParseStateCountAsync(id));
        Assert.NotNull(await DirtySinceAsync(db.Db));

        var audit = await LastAuditAsync(op, "source.update", id);
        var beforeView = Json(audit, "beforeJson");
        var afterView = Json(audit, "afterJson");
        Assert.Equal("Unlisted", beforeView.GetProperty("visibility").GetString());
        Assert.StartsWith("ihf_", beforeView.GetProperty("feedToken").GetString(), StringComparison.Ordinal);
        Assert.Equal("Listed", afterView.GetProperty("visibility").GetString());
        Assert.Equal(JsonValueKind.Null, afterView.GetProperty("feedToken").ValueKind);
        Assert.True(afterView.GetProperty("tokenRevoked").GetBoolean());

        // The forced observation, now as a Listed source, adopts the placeholders and promotes the held rows.
        await _seed.ObserveAsync(id, listing);
        Assert.Equal(["Eligible"], await _seed.EligibilityAsync(id, bundle));
        Assert.Equal(0, await _seed.ScalarAsync<int>("SELECT UnlistedOnly FROM Applications WHERE CanonicalBundleId = @bundle", new { bundle }));
    }

    [MySqlFact]
    public async Task A_rights_grant_never_promotes_rows_on_placeholders()
    {
        using var factory = new HostFactory(db);
        using var op = factory.ClientAs("op", "Operator");
        var listedSource = await _seed.SourceAsync(SourceVisibility.Listed);
        var sameRequest = await _seed.SourceAsync(SourceVisibility.Unlisted, RightsState.Unknown);
        var laterRequest = await _seed.SourceAsync(SourceVisibility.Unlisted, RightsState.Unknown);

        // Each source lists one application only it knows (placeholders) and one a listed source created (no placeholders).
        var shared = AdminUnlistedSeed.Bundle("shared");
        await _seed.ObserveAsync(listedSource, AdminUnlistedSeed.Listing(shared, "dl.example.com"));
        var own1 = AdminUnlistedSeed.Bundle("own");
        var own2 = AdminUnlistedSeed.Bundle("own");
        var listings1 = new[] { AdminUnlistedSeed.Listing(own1, "a.example.com"), AdminUnlistedSeed.Listing(shared, "a.example.com") };
        var listings2 = new[] { AdminUnlistedSeed.Listing(own2, "b.example.com"), AdminUnlistedSeed.Listing(shared, "b.example.com") };
        await _seed.ObserveAsync(sameRequest, listings1);
        await _seed.ObserveAsync(laterRequest, listings2);
        Assert.Equal(1, await _seed.ScalarAsync<int>("SELECT UnlistedOnly FROM Applications WHERE CanonicalBundleId = @own1", new { own1 }));
        Assert.Equal(["PendingReview"], await _seed.EligibilityAsync(sameRequest, own1));

        // Listed and granted in one request: nothing is promoted; the forced observation does it.
        await (await op.PatchJson($"/sources/{sameRequest}", new { visibility = "Listed", rights = "Permitted", reason = "publisher agreed" }))
            .JsonAsync(HttpStatusCode.OK);
        Assert.Equal(["PendingReview"], await _seed.EligibilityAsync(sameRequest, own1));
        Assert.Equal(["PendingReview"], await _seed.EligibilityAsync(sameRequest, shared));

        // Listed first, granted later: only the row without placeholders is promoted.
        await (await op.PatchJson($"/sources/{laterRequest}", new { visibility = "Listed", reason = "publisher agreed" })).JsonAsync(HttpStatusCode.OK);
        await (await op.PatchJson($"/sources/{laterRequest}", new { rights = "Permitted", reason = "permission in writing" })).JsonAsync(HttpStatusCode.OK);
        Assert.Equal(["PendingReview"], await _seed.EligibilityAsync(laterRequest, own2));
        Assert.Equal(["Eligible"], await _seed.EligibilityAsync(laterRequest, shared));

        // The observations as Listed sources adopt the placeholders and promote the rest.
        await _seed.ObserveAsync(sameRequest, listings1);
        await _seed.ObserveAsync(laterRequest, listings2);
        Assert.Equal(["Eligible"], await _seed.EligibilityAsync(sameRequest, own1));
        Assert.Equal(["Eligible"], await _seed.EligibilityAsync(sameRequest, shared));
        Assert.Equal(["Eligible"], await _seed.EligibilityAsync(laterRequest, own2));
        Assert.Equal(0, await _seed.ScalarAsync<int>(
            "SELECT COUNT(*) FROM Applications WHERE CanonicalBundleId IN (@own1, @own2) AND UnlistedOnly = 1", new { own1, own2 }));
    }
}
