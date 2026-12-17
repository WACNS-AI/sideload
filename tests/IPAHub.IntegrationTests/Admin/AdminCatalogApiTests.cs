using System.Net;
using Dapper;
using System.Text.Json;
using IPAHub.Contracts.Admin;
using IPAHub.Domain;
using IPAHub.IntegrationTests.Infrastructure;
using static IPAHub.IntegrationTests.Admin.AdminTestData;

namespace IPAHub.IntegrationTests.Admin;

/// <summary>Moderation, merge/split, corrections, reports and download health.</summary>
public sealed class AdminCatalogApiTests(MySqlFixture db) : IClassFixture<MySqlFixture>
{
    [MySqlFact]
    public async Task Takedown_makes_listings_ineligible_records_it_and_queues_an_immediate_publish()
    {
        using var factory = new HostFactory(db);
        using var mod = factory.ClientAs("mo", "Moderator");
        var (_, appId, variantId, versionId, _) = await ListingAsync(db.Db, Unique("com.takedown."));
        var (other, _) = await ObservationAsync(db.Db, variantId, await SourceAsync(db.Db), "2.0", Eligibility.Excluded);
        await ClearDirtyAsync(db.Db);

        var result = await (await mod.PostJson("/catalog/moderate", new { targetType = "application", targetId = appId, action = "takedown", reason = "DMCA notice" }))
            .JsonAsync(HttpStatusCode.OK);
        Assert.Equal(2, result.GetProperty("affected").GetInt32()); // the excluded observation is taken down too
        Assert.True(result.GetProperty("publishQueued").GetBoolean());
        Assert.Equal("TakenDown", await EligibilityAsync(db.Db, versionId));
        Assert.Equal("TakenDown", await EligibilityAsync(db.Db, other));
        Assert.NotNull(await DirtySinceAsync(db.Db));

        var publish = await JobByKeyAsync(db.Db, "publish");
        Assert.NotNull(publish);
        Assert.Equal("Pending", publish.Value.State);
        Assert.Equal(0, publish.Value.Priority);
        Assert.True(publish.Value.DueAt <= DateTime.UtcNow.AddSeconds(5));
        Assert.Equal(1, await ScalarAsync<int>(db.Db,
            "SELECT COUNT(*) FROM ModerationActions WHERE TargetType = 'application' AND TargetId = @appId AND Action = 'takedown' AND ReversedAt IS NULL",
            new { appId }));
        Assert.Equal(1, await AuditCountAsync(db.Db, "catalog.takedown", appId.ToString(System.Globalization.CultureInfo.InvariantCulture)));

        // Include never lifts a takedown; restore does, and reverses the recorded action.
        var include = await (await mod.PostJson("/catalog/moderate", new { targetType = "application", targetId = appId, action = "include", reason = "try include" }))
            .JsonAsync(HttpStatusCode.OK);
        Assert.Equal(0, include.GetProperty("affected").GetInt32());
        Assert.Equal("TakenDown", await EligibilityAsync(db.Db, versionId));
        await (await mod.PostJson("/catalog/moderate", new { targetType = "application", targetId = appId, action = "restore", reason = "counter notice" }))
            .JsonAsync(HttpStatusCode.OK);
        Assert.Equal("Eligible", await EligibilityAsync(db.Db, versionId));
        Assert.Equal(0, await ScalarAsync<int>(db.Db,
            "SELECT COUNT(*) FROM ModerationActions WHERE TargetType = 'application' AND TargetId = @appId AND Action = 'takedown' AND ReversedAt IS NULL",
            new { appId }));
    }

    [MySqlFact]
    public async Task Moderation_scopes_and_validation()
    {
        using var factory = new HostFactory(db);
        using var mod = factory.ClientAs("mo", "Moderator");
        var (sourceId, _, variantId, versionId, linkId) = await ListingAsync(db.Db, Unique("com.scope."));
        var (second, _) = await ObservationAsync(db.Db, variantId, sourceId, "1.1");

        // Observation scope (addressed by its download link) touches only that version-source pair.
        var r = await (await mod.PostJson("/catalog/moderate", new { targetType = "observation", targetId = linkId, action = "exclude", reason = "broken build" }))
            .JsonAsync(HttpStatusCode.OK);
        Assert.Equal(1, r.GetProperty("affected").GetInt32());
        Assert.False(r.GetProperty("publishQueued").GetBoolean()); // only takedowns force an immediate publication
        Assert.Equal("Excluded", await EligibilityAsync(db.Db, versionId));
        Assert.Equal("Eligible", await EligibilityAsync(db.Db, second));

        await (await mod.PostJson("/catalog/moderate", new { targetType = "source", targetId = sourceId, action = "exclude", reason = "bad source" }))
            .JsonAsync(HttpStatusCode.OK);
        Assert.Equal("Excluded", await EligibilityAsync(db.Db, second));
        await (await mod.PostJson("/catalog/moderate", new { targetType = "variant", targetId = variantId, action = "include", reason = "reviewed ok" }))
            .JsonAsync(HttpStatusCode.OK);
        Assert.Equal("Eligible", await EligibilityAsync(db.Db, versionId));
        Assert.Equal("Eligible", await EligibilityAsync(db.Db, second));

        await (await mod.PostJson("/catalog/moderate", new { targetType = "version", targetId = 999_999_999, action = "exclude", reason = "missing" }))
            .AssertProblemAsync(HttpStatusCode.NotFound);
        await (await mod.PostJson("/catalog/moderate", new { targetType = "planet", targetId = versionId, action = "exclude", reason = "bad type" }))
            .AssertProblemAsync(HttpStatusCode.BadRequest);
        await (await mod.PostJson("/catalog/moderate", new { targetType = "version", targetId = versionId, action = "nuke", reason = "bad action" }))
            .AssertProblemAsync(HttpStatusCode.BadRequest);
        await (await mod.PostJson("/catalog/moderate", new { targetType = "version", targetId = versionId, action = "exclude", reason = "x" }))
            .AssertProblemAsync(HttpStatusCode.BadRequest);
        await (await mod.PostJson("/catalog/moderate", new { targetType = "version", targetId = versionId, action = "exclude", reason = "report", reportId = 999_999_999 }))
            .AssertProblemAsync(HttpStatusCode.NotFound);
    }

    [MySqlFact]
    public async Task Merge_is_reversible_with_unmerge()
    {
        using var factory = new HostFactory(db);
        using var mod = factory.ClientAs("mo", "Moderator");
        var bundle = Unique("com.merge.");
        var a = await AppAsync(db.Db, bundle, "Dup A");
        var b = await AppAsync(db.Db, bundle + ".alt", "Dup B");
        await ClearDirtyAsync(db.Db);

        var merged = await (await mod.PostJson("/catalog/merge", new { sourceId = a, targetId = b, reason = "same app" })).JsonAsync(HttpStatusCode.OK);
        Assert.Equal(b, merged.GetProperty("mergedIntoId").GetInt64());
        Assert.Equal(b, await ScalarAsync<long?>(db.Db, "SELECT MergedIntoId FROM Applications WHERE Id = @a", new { a }));
        Assert.NotNull(await DirtySinceAsync(db.Db));

        await (await mod.PostJson("/catalog/merge", new { sourceId = a, targetId = b, reason = "again" })).AssertProblemAsync(HttpStatusCode.Conflict);
        await (await mod.PostJson("/catalog/merge", new { sourceId = b, targetId = b, reason = "self" })).AssertProblemAsync(HttpStatusCode.BadRequest);
        var c = await AppAsync(db.Db, bundle + ".c", "Dup C");
        await (await mod.PostJson("/catalog/merge", new { sourceId = c, targetId = a, reason = "into merged" })).AssertProblemAsync(HttpStatusCode.Conflict);
        await (await mod.PostJson("/catalog/merge", new { sourceId = b, targetId = c, reason = "has dependants" })).AssertProblemAsync(HttpStatusCode.Conflict);
        await (await mod.PostJson("/catalog/merge", new { sourceId = 999_999_999, targetId = c, reason = "missing" })).AssertProblemAsync(HttpStatusCode.NotFound);

        var unmerged = await (await mod.PostJson("/catalog/unmerge", new { applicationId = a, reason = "different mods" })).JsonAsync(HttpStatusCode.OK);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, unmerged.GetProperty("mergedIntoId").ValueKind);
        Assert.Null(await ScalarAsync<long?>(db.Db, "SELECT MergedIntoId FROM Applications WHERE Id = @a", new { a }));
        await (await mod.PostJson("/catalog/unmerge", new { applicationId = a, reason = "again" })).AssertProblemAsync(HttpStatusCode.Conflict);

        var aText = a.ToString(System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(1, await AuditCountAsync(db.Db, "catalog.merge", aText));
        Assert.Equal(1, await AuditCountAsync(db.Db, "catalog.unmerge", aText));
        Assert.Equal(1, await ScalarAsync<int>(db.Db,
            "SELECT COUNT(*) FROM ModerationActions WHERE TargetId = @a AND Action = 'merge' AND ReversedAt IS NOT NULL", new { a }));
    }

    [MySqlFact]
    public async Task Split_moves_variants_into_a_new_application_with_the_same_bundle()
    {
        using var factory = new HostFactory(db);
        using var mod = factory.ClientAs("mo", "Moderator");
        var bundle = Unique("com.split.");
        var source = await SourceAsync(db.Db);
        var app = await AppAsync(db.Db, bundle, "Original");
        var keep = await VariantAsync(db.Db, app, "original");
        var move = await VariantAsync(db.Db, app, "tweaked-by-x");
        await ObservationAsync(db.Db, keep, source, "1.0");
        await ObservationAsync(db.Db, move, source, "1.0-x");
        var otherApp = await AppAsync(db.Db, bundle + ".other");
        var foreign = await VariantAsync(db.Db, otherApp, "foreign");

        await (await mod.PostJson("/catalog/split", new { applicationId = app, variantIds = new[] { move, foreign }, newName = "X", reason = "split" }))
            .AssertProblemAsync(HttpStatusCode.BadRequest);
        await (await mod.PostJson("/catalog/split", new { applicationId = app, variantIds = new[] { keep, move }, newName = "X", reason = "all of it" }))
            .AssertProblemAsync(HttpStatusCode.Conflict);
        await (await mod.PostJson("/catalog/split", new { applicationId = app, variantIds = new[] { move }, newName = " ", reason = "no name" }))
            .AssertProblemAsync(HttpStatusCode.BadRequest);

        var created = await (await mod.PostJson("/catalog/split", new { applicationId = app, variantIds = new[] { move }, newName = "Tweaked by X", reason = "distinct mod" }))
            .JsonAsync(HttpStatusCode.OK);
        var newId = created.GetProperty("id").GetInt64();
        Assert.NotEqual(app, newId);
        Assert.Equal(bundle, created.GetProperty("bundleId").GetString());
        Assert.Equal("Tweaked by X", created.GetProperty("name").GetString());
        Assert.Equal(1, created.GetProperty("variantCount").GetInt32());
        Assert.Equal(newId, await ScalarAsync<long>(db.Db, "SELECT ApplicationId FROM Variants WHERE Id = @move", new { move }));
        Assert.Equal(app, await ScalarAsync<long>(db.Db, "SELECT ApplicationId FROM Variants WHERE Id = @keep", new { keep }));
        Assert.NotNull(await ScalarAsync<DateTime?>(db.Db, "SELECT LatestReleaseDate FROM Applications WHERE Id = @newId", new { newId }));
        Assert.Equal(1, await AuditCountAsync(db.Db, "catalog.split", app.ToString(System.Globalization.CultureInfo.InvariantCulture)));
    }

    [MySqlFact]
    public async Task Corrections_lock_category_and_update_variants()
    {
        using var factory = new HostFactory(db);
        using var mod = factory.ClientAs("mo", "Moderator");
        var app = await AppAsync(db.Db, Unique("com.correct."));
        var variant = await VariantAsync(db.Db, app, "default");

        var corrected = await (await mod.PatchJson($"/catalog/apps/{app}", new
        {
            name = "Proper Name",
            category = "emulators",
            iconUrl = "https://cdn.example.com/icon.png",
            reason = "wrong category upstream",
        })).JsonAsync(HttpStatusCode.OK);
        Assert.Equal("Proper Name", corrected.GetProperty("name").GetString());
        Assert.Equal("Emulators", corrected.GetProperty("category").GetString());
        Assert.True(corrected.GetProperty("categoryLocked").GetBoolean());

        var unlocked = await (await mod.PatchJson($"/catalog/apps/{app}", new { unlockCategory = true, description = "", reason = "let upstream decide" }))
            .JsonAsync(HttpStatusCode.OK);
        Assert.False(unlocked.GetProperty("categoryLocked").GetBoolean());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, unlocked.GetProperty("description").ValueKind);
        await (await mod.PatchJson($"/catalog/apps/{app}", new { category = "Weapons", reason = "bad" })).AssertProblemAsync(HttpStatusCode.BadRequest);
        await (await mod.PatchJson($"/catalog/apps/{app}", new { iconUrl = "javascript:alert(1)", reason = "bad icon" })).AssertProblemAsync(HttpStatusCode.BadRequest);
        await (await mod.PatchJson($"/catalog/apps/{app}", new { reason = "nothing" })).AssertProblemAsync(HttpStatusCode.BadRequest);
        await (await mod.PatchJson("/catalog/apps/999999999", new { name = "x", reason = "missing" })).AssertProblemAsync(HttpStatusCode.NotFound);

        var v = await (await mod.PatchJson($"/catalog/variants/{variant}", new { label = "Tweaked", modification = "modified", provenance = "Conflicting", reason = "checked" }))
            .JsonAsync(HttpStatusCode.OK);
        Assert.Equal("Tweaked", v.GetProperty("label").GetString());
        Assert.Equal("Modified", v.GetProperty("modification").GetString());
        Assert.Equal("Conflicting", v.GetProperty("provenance").GetString());
        await (await mod.PatchJson($"/catalog/variants/{variant}", new { modification = "Pirated", reason = "bad" })).AssertProblemAsync(HttpStatusCode.BadRequest);
        Assert.Equal(1, await AuditCountAsync(db.Db, "catalog.variant.update", variant.ToString(System.Globalization.CultureInfo.InvariantCulture)));
    }

    [MySqlFact]
    public async Task Reports_resolve_once_and_download_health_redacts_urls()
    {
        using var factory = new HostFactory(db);
        using var mod = factory.ClientAs("mo", "Moderator");
        long reportId;
        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
            reportId = await c.ExecuteScalarAsync<long>("""
                INSERT INTO Reports (Kind, TargetType, TargetId, Message, State, CreatedAt) VALUES ('broken_link', 'application', 1, 'dead link', 'Open', UTC_TIMESTAMP(6));
                SELECT LAST_INSERT_ID();
                """);

        var open = await (await mod.Get("/reports?state=open")).JsonAsync(HttpStatusCode.OK);
        Assert.Contains(open.GetProperty("items").EnumerateArray(), r => r.GetProperty("id").GetInt64() == reportId);
        await (await mod.PostJson($"/reports/{reportId}/resolve", new { resolution = "fixed", state = "Pending", reason = "bad state" }))
            .AssertProblemAsync(HttpStatusCode.BadRequest);
        var resolved = await (await mod.PostJson($"/reports/{reportId}/resolve", new { resolution = "link replaced upstream", state = "resolved", reason = "verified" }))
            .JsonAsync(HttpStatusCode.OK);
        Assert.Equal("Resolved", resolved.GetProperty("state").GetString());
        await (await mod.PostJson($"/reports/{reportId}/resolve", new { resolution = "again", state = "Resolved", reason = "twice" }))
            .AssertProblemAsync(HttpStatusCode.Conflict);

        var (_, _, _, _, linkId) = await ListingAsync(db.Db, Unique("com.dl."));
        var downloads = await (await mod.Get("/downloads?state=Available&limit=200")).JsonAsync(HttpStatusCode.OK);
        var link = Assert.Single(downloads.GetProperty("items").EnumerateArray(), d => d.GetProperty("linkId").GetInt64() == linkId);
        var shown = link.GetProperty("urlRedacted").GetString()!;
        Assert.DoesNotContain("secret-signature", shown, StringComparison.Ordinal);
        Assert.StartsWith("https://dl.example.com/", shown, StringComparison.Ordinal);
        await (await mod.Get("/downloads?state=Wobbly")).AssertProblemAsync(HttpStatusCode.BadRequest);
    }

    [MySqlFact]
    public async Task Report_list_filters_by_state_and_kind_on_the_server()
    {
        using var factory = new HostFactory(db);
        using var auditor = factory.ClientAs("audrey", "Auditor");
        long abuse, broken;
        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
        {
            abuse = await c.ExecuteScalarAsync<long>("""
                INSERT INTO Reports (Kind, TargetType, TargetId, Message, State, CreatedAt) VALUES ('abuse', 'download', 7, 'abusive listing', 'Open', UTC_TIMESTAMP(6));
                SELECT LAST_INSERT_ID();
                """);
            broken = await c.ExecuteScalarAsync<long>("""
                INSERT INTO Reports (Kind, TargetType, TargetId, Message, State, CreatedAt) VALUES ('broken_link', 'version', 8, 'link is dead', 'Dismissed', UTC_TIMESTAMP(6));
                SELECT LAST_INSERT_ID();
                """);
        }

        var abuseOnly = await (await auditor.Get("/reports?kind=ABUSE&limit=200")).JsonAsync(HttpStatusCode.OK);
        var items = abuseOnly.GetProperty("items").EnumerateArray().ToList();
        Assert.Contains(items, r => r.GetProperty("id").GetInt64() == abuse);
        Assert.All(items, r => Assert.Equal("abuse", r.GetProperty("kind").GetString()));

        var dismissedBroken = await (await auditor.Get("/reports?state=dismissed&kind=broken_link&limit=200")).JsonAsync(HttpStatusCode.OK);
        var both = dismissedBroken.GetProperty("items").EnumerateArray().ToList();
        Assert.Contains(both, r => r.GetProperty("id").GetInt64() == broken);
        Assert.All(both, r =>
        {
            Assert.Equal("Dismissed", r.GetProperty("state").GetString());
            Assert.Equal("broken_link", r.GetProperty("kind").GetString());
        });

        await (await auditor.Get("/reports?kind=spam")).AssertProblemAsync(HttpStatusCode.BadRequest);
        await (await auditor.Get("/reports?state=Closed")).AssertProblemAsync(HttpStatusCode.BadRequest);
    }

    [MySqlFact]
    public async Task Admin_app_read_shows_unpublished_apps_with_eligibility_and_merges()
    {
        using var factory = new HostFactory(db);
        using var auditor = factory.ClientAs("audrey", "Auditor");
        var bundle = Unique("com.adminread.");
        var permitted = await SourceAsync(db.Db);
        var unknownRights = await SourceAsync(db.Db, rights: RightsState.Unknown);
        var app = await AppAsync(db.Db, bundle, "Hidden App");
        var variant = await VariantAsync(db.Db, app, "default");
        await ObservationAsync(db.Db, variant, permitted, "1.0", Eligibility.Excluded);
        await ObservationAsync(db.Db, variant, unknownRights, "1.1", Eligibility.Eligible);
        await ObservationAsync(db.Db, variant, unknownRights, "1.2", Eligibility.PendingReview);

        // Nothing of it is public, but the admin read shows all of it.
        Assert.Equal(HttpStatusCode.NotFound, (await auditor.GetAsync($"/api/v1/apps/{app}")).StatusCode);
        var detail = await (await auditor.Get($"/catalog/apps/{app}")).JsonAsync(HttpStatusCode.OK);
        Assert.Equal(bundle, detail.GetProperty("bundleId").GetString());
        Assert.False(detail.GetProperty("publishable").GetBoolean());
        Assert.Equal(JsonValueKind.Null, detail.GetProperty("mergedIntoId").ValueKind);
        var v = Assert.Single(detail.GetProperty("variants").EnumerateArray());
        Assert.Equal(variant, v.GetProperty("id").GetInt64());
        Assert.Equal(3, v.GetProperty("versionCount").GetInt32());
        var elig = v.GetProperty("eligibility");
        Assert.Equal(ListingEligibilities.All.Order(), elig.EnumerateObject().Select(p => p.Name).Order());
        Assert.Equal(1, elig.GetProperty("Excluded").GetInt32());
        Assert.Equal(1, elig.GetProperty("Eligible").GetInt32());
        Assert.Equal(1, elig.GetProperty("PendingReview").GetInt32());
        Assert.Equal(0, elig.GetProperty("TakenDown").GetInt32());
        Assert.Equal(0, v.GetProperty("publishableObservations").GetInt32()); // the eligible one is on a source without rights
        var sources = detail.GetProperty("sources").EnumerateArray().ToList();
        Assert.Equal(2, sources.Count);
        Assert.True(sources.Single(s => s.GetProperty("sourceId").GetInt64() == permitted).GetProperty("sourcePublishable").GetBoolean());
        var noRights = sources.Single(s => s.GetProperty("sourceId").GetInt64() == unknownRights);
        Assert.False(noRights.GetProperty("sourcePublishable").GetBoolean());
        Assert.Equal(2, noRights.GetProperty("versionCount").GetInt32());

        // Including the excluded observation on the permitted source makes the app publishable.
        using var mod = factory.ClientAs("mo", "Moderator");
        await (await mod.PostJson("/catalog/moderate", new { targetType = ModerationTargetTypes.Source, targetId = permitted, action = ModerationActions.Include, reason = "reviewed" }))
            .JsonAsync(HttpStatusCode.OK);
        detail = await (await auditor.Get($"/catalog/apps/{app}")).JsonAsync(HttpStatusCode.OK);
        Assert.True(detail.GetProperty("publishable").GetBoolean());
        Assert.Equal(1, detail.GetProperty("variants")[0].GetProperty("publishableObservations").GetInt32());

        // Merge: the merged app reports its target, the target lists it, and unmerge reverses both.
        var target = await AppAsync(db.Db, bundle + ".target", "Target");
        await (await mod.PostJson("/catalog/merge", new { sourceId = app, targetId = target, reason = "same app" })).JsonAsync(HttpStatusCode.OK);
        detail = await (await auditor.Get($"/catalog/apps/{app}")).JsonAsync(HttpStatusCode.OK);
        Assert.Equal(target, detail.GetProperty("mergedIntoId").GetInt64());
        Assert.False(detail.GetProperty("publishable").GetBoolean());
        var targetDetail = await (await auditor.Get($"/catalog/apps/{target}")).JsonAsync(HttpStatusCode.OK);
        Assert.Equal([app], targetDetail.GetProperty("mergedFromIds").EnumerateArray().Select(x => x.GetInt64()));
        await (await mod.PostJson("/catalog/unmerge", new { applicationId = app, reason = "different apps" })).JsonAsync(HttpStatusCode.OK);
        targetDetail = await (await auditor.Get($"/catalog/apps/{target}")).JsonAsync(HttpStatusCode.OK);
        Assert.Equal(0, targetDetail.GetProperty("mergedFromIds").GetArrayLength());

        await (await auditor.Get("/catalog/apps/999999999")).AssertProblemAsync(HttpStatusCode.NotFound);
    }
}
