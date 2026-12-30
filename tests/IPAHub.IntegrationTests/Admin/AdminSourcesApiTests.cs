using System.Net;
using System.Text.Json;
using IPAHub.Domain;
using IPAHub.IntegrationTests.Infrastructure;
using static IPAHub.IntegrationTests.Admin.AdminTestData;

namespace IPAHub.IntegrationTests.Admin;

/// <summary>Sources, discovery candidates, refresh and bulk actions through the real host and MySQL.</summary>
public sealed class AdminSourcesApiTests(MySqlFixture db) : IClassFixture<MySqlFixture>
{
    [MySqlFact]
    public async Task Role_matrix_is_enforced()
    {
        using var factory = new HostFactory(db);
        var cand = await CandidateAsync(db.Db, $"https://cand.example.com/{Guid.NewGuid():N}.json");
        var (_, appId, _, _, _) = await ListingAsync(db.Db, Unique("com.roles."));

        using var anon = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync(Base + "/overview")).StatusCode);

        using var auditor = factory.ClientAs("audrey", "Auditor");
        Assert.Equal(HttpStatusCode.OK, (await auditor.Get("/sources")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await auditor.Get("/audit")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await auditor.PostJson("/sources", new { url = "https://x.example.com/a.json", reason = "add it" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await auditor.PostJson("/catalog/moderate", new { targetType = "application", targetId = appId, action = "exclude", reason = "nope" }))
            .StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await auditor.PostJson("/publications/generate", new { reason = "go now" })).StatusCode);

        using var moderator = factory.ClientAs("mo", "Moderator");
        Assert.Equal(HttpStatusCode.Forbidden,
            (await moderator.PostJson($"/candidates/{cand}/approve", new { reason = "looks fine", rights = "Permitted" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await moderator.PostJson("/publications/generate", new { reason = "go now" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK,
            (await moderator.PostJson("/catalog/moderate", new { targetType = "application", targetId = appId, action = "exclude", reason = "spam" }))
            .StatusCode);

        using var operatorClient = factory.ClientAs("op", "Operator");
        Assert.Equal(HttpStatusCode.Forbidden,
            (await operatorClient.PutJson("/settings", new { key = "Publication:RepositoryName", value = "Sideload role test", expectedVersion = 0, reason = "tune it" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await operatorClient.Get("/settings")).StatusCode);

        using var owner = factory.ClientAs("olivia", "Owner");
        Assert.Equal(HttpStatusCode.OK,
            (await owner.PutJson("/settings", new { key = "Publication:RepositoryName", value = "Sideload role test", expectedVersion = 0, reason = "tune it" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK,
            (await owner.PostJson($"/candidates/{cand}/approve", new { reason = "looks fine", rights = "Permitted" })).StatusCode);
    }

    [MySqlFact]
    public async Task Mutations_require_a_reason_of_three_to_a_thousand_characters()
    {
        using var factory = new HostFactory(db);
        using var op = factory.ClientAs("op", "Operator");
        var url = $"https://reason.example.com/{Guid.NewGuid():N}.json";
        await (await op.PostJson("/sources", new { url, reason = "" })).AssertProblemAsync(HttpStatusCode.BadRequest);
        await (await op.PostJson("/sources", new { url, reason = "ab" })).AssertProblemAsync(HttpStatusCode.BadRequest);
        await (await op.PostJson("/sources", new { url, reason = new string('x', 1001) })).AssertProblemAsync(HttpStatusCode.BadRequest);
        await (await op.PostJson("/sources", new { url })).AssertProblemAsync(HttpStatusCode.BadRequest);
        var id = await SourceAsync(db.Db, SourceStatus.PendingApproval);
        await (await op.PatchJson($"/sources/{id}", new { name = "renamed" })).AssertProblemAsync(HttpStatusCode.BadRequest);
        await (await op.PostJson($"/sources/{id}/refresh", new { reason = " " })).AssertProblemAsync(HttpStatusCode.BadRequest);
        Assert.Equal(0, await ScalarAsync<int>(db.Db, "SELECT COUNT(*) FROM Sources WHERE CanonicalUrl = @url", new { url }));
        await (await op.PostJson("/sources", new { url, reason = "abc" })).JsonAsync(HttpStatusCode.Created);
    }

    [MySqlFact]
    public async Task Create_canonicalizes_dedupes_redacts_and_audits()
    {
        using var factory = new HostFactory(db);
        using var op = factory.ClientAs("op", "Operator");
        var path = Guid.NewGuid().ToString("N");
        var created = await (await op.PostJson("/sources", new
        {
            url = $"HTTPS://Repo.Example.COM:443/{path}.json?sig=abc123",
            format = "altstore",
            reason = "publisher asked",
        })).JsonAsync(HttpStatusCode.Created);
        var id = created.GetProperty("id").GetInt64();
        Assert.Equal("PendingApproval", created.GetProperty("status").GetString());
        Assert.Equal("Unknown", created.GetProperty("rights").GetString());
        Assert.Equal("Unreviewed", created.GetProperty("trust").GetString());
        Assert.Equal("AltStore", created.GetProperty("format").GetString());
        Assert.Equal("repo.example.com", created.GetProperty("name").GetString());
        var shown = created.GetProperty("url").GetString()!;
        Assert.StartsWith($"https://repo.example.com/{path}.json?", shown, StringComparison.Ordinal);
        Assert.DoesNotContain("abc123", shown, StringComparison.Ordinal);

        // Same URL, different spelling: duplicate.
        await (await op.PostJson("/sources", new { url = $"https://repo.example.com/{path}.json?sig=abc123", reason = "again please" }))
            .AssertProblemAsync(HttpStatusCode.Conflict);
        // Another form of the same GitHub address is a duplicate; another branch is not.
        var gh = Guid.NewGuid().ToString("N");
        await (await op.PostJson("/sources", new { url = $"https://raw.githubusercontent.com/Owner/{gh}/main/apps.json", reason = "github" })).JsonAsync(HttpStatusCode.Created);
        await (await op.PostJson("/sources", new { url = $"https://github.com/owner/{gh}/raw/refs/heads/main/apps.json", reason = "same file" }))
            .AssertProblemAsync(HttpStatusCode.Conflict);
        await (await op.PostJson("/sources", new { url = $"https://raw.githubusercontent.com/owner/{gh}/dev/apps.json", reason = "other branch" })).JsonAsync(HttpStatusCode.Created);
        // An alias of an existing source is a duplicate too.
        var aliasUrl = $"https://alias.example.com/{Guid.NewGuid():N}.json";
        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
            await Dapper.SqlMapper.ExecuteAsync(c, "INSERT INTO SourceAliases (SourceId, Url, UrlHash, CreatedAt) VALUES (@id, @aliasUrl, @hash, UTC_TIMESTAMP(6))",
                new { id, aliasUrl, hash = UrlCanonicalizer.Hash(aliasUrl) });
        await (await op.PostJson("/sources", new { url = aliasUrl, reason = "alias" })).AssertProblemAsync(HttpStatusCode.Conflict);
        await (await op.PostJson("/sources", new { url = "http://plain.example.com/x.json", reason = "insecure" }))
            .AssertProblemAsync(HttpStatusCode.BadRequest);

        var idText = id.ToString(System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(1, await AuditCountAsync(db.Db, "source.create", idText));
        var audit = await (await op.Get($"/audit?action=source.create&targetId={idText}")).JsonAsync(HttpStatusCode.OK);
        var row = Assert.Single(audit.GetProperty("items").EnumerateArray());
        Assert.Equal("op", row.GetProperty("actor").GetString());
        Assert.Equal("publisher asked", row.GetProperty("reason").GetString());
        Assert.DoesNotContain("abc123", row.GetProperty("afterJson").GetString(), StringComparison.Ordinal);

        await (await op.Get("/sources/999999999")).AssertProblemAsync(HttpStatusCode.NotFound);
        Assert.Equal(id, (await (await op.Get($"/sources/{id}")).JsonAsync(HttpStatusCode.OK)).GetProperty("id").GetInt64());
    }

    [MySqlFact]
    public async Task Patch_validates_transitions_schedules_activation_and_marks_dirty_on_rights()
    {
        using var factory = new HostFactory(db);
        using var op = factory.ClientAs("op", "Operator");
        var id = await SourceAsync(db.Db, SourceStatus.PendingApproval, RightsState.Unknown);

        var before = DateTime.UtcNow.AddSeconds(-5);
        var active = await (await op.PatchJson($"/sources/{id}", new { status = "Active", reason = "reviewed" })).JsonAsync(HttpStatusCode.OK);
        Assert.Equal("Active", active.GetProperty("status").GetString());
        Assert.True(active.GetProperty("nextRunAt").GetDateTimeOffset().UtcDateTime >= before);

        await ClearDirtyAsync(db.Db);
        await (await op.PatchJson($"/sources/{id}", new { rights = "Permitted", rightsEvidence = "email from publisher", reason = "permission" }))
            .JsonAsync(HttpStatusCode.OK);
        Assert.NotNull(await DirtySinceAsync(db.Db));

        await ClearDirtyAsync(db.Db);
        var polled = await (await op.PatchJson($"/sources/{id}", new { pollOverrideMinutes = 60, reason = "slow host" })).JsonAsync(HttpStatusCode.OK);
        Assert.Equal(60, polled.GetProperty("pollOverrideMinutes").GetInt32());
        Assert.Null(await DirtySinceAsync(db.Db)); // a polling change does not touch publication
        var cleared = await (await op.PatchJson($"/sources/{id}", new { clearPollOverride = true, reason = "back to adaptive" })).JsonAsync(HttpStatusCode.OK);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, cleared.GetProperty("pollOverrideMinutes").ValueKind);

        await (await op.PatchJson($"/sources/{id}", new { pollOverrideMinutes = 1, reason = "too fast" })).AssertProblemAsync(HttpStatusCode.BadRequest);
        await (await op.PatchJson($"/sources/{id}", new { status = "Sleeping", reason = "bad status" })).AssertProblemAsync(HttpStatusCode.BadRequest);
        await (await op.PatchJson($"/sources/{id}", new { trust = "Blocked", reason = "malware report" })).JsonAsync(HttpStatusCode.OK);
        Assert.NotNull(await DirtySinceAsync(db.Db));

        await (await op.PatchJson($"/sources/{id}", new { status = "Retired", reason = "gone for good" })).JsonAsync(HttpStatusCode.OK);
        await (await op.PatchJson($"/sources/{id}", new { status = "Active", reason = "resurrect" })).AssertProblemAsync(HttpStatusCode.Conflict);
        await (await op.PatchJson($"/sources/{id}", new { status = "Discovered", reason = "restart" })).AssertProblemAsync(HttpStatusCode.Conflict);
        await (await op.PatchJson("/sources/999999999", new { name = "x", reason = "missing" })).AssertProblemAsync(HttpStatusCode.NotFound);

        var idText = id.ToString(System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(6, await AuditCountAsync(db.Db, "source.update", idText));
    }

    [MySqlFact]
    public async Task Granting_rights_makes_already_observed_pending_listings_eligible()
    {
        using var factory = new HostFactory(db);
        using var op = factory.ClientAs("op", "Operator");
        var source = await SourceAsync(db.Db, SourceStatus.Active, RightsState.Unknown);
        var app = await AppAsync(db.Db, Unique("com.rights."));
        var variant = await VariantAsync(db.Db, app, "default");
        var (pending, _) = await ObservationAsync(db.Db, variant, source, "1.0", Eligibility.PendingReview);
        var (excluded, _) = await ObservationAsync(db.Db, variant, source, "0.9", Eligibility.Excluded);

        await (await op.PatchJson($"/sources/{source}", new { rights = "Permitted", rightsEvidence = "license file", reason = "publisher allows it" }))
            .JsonAsync(HttpStatusCode.OK);
        Assert.Equal("Eligible", await EligibilityAsync(db.Db, pending));
        Assert.Equal("Excluded", await EligibilityAsync(db.Db, excluded)); // a moderation decision is never overridden
    }

    [MySqlFact]
    public async Task Approving_a_candidate_creates_an_active_source_and_queues_its_fetch()
    {
        using var factory = new HostFactory(db);
        using var op = factory.ClientAs("op", "Operator");
        var url = $"https://cand.example.com/{Guid.NewGuid():N}.json";
        var cand = await CandidateAsync(db.Db, url, detectedName: "Detected Repo");

        var list = await (await op.Get("/candidates?state=PendingReview&limit=200")).JsonAsync(HttpStatusCode.OK);
        Assert.Contains(list.GetProperty("items").EnumerateArray(), i => i.GetProperty("id").GetInt64() == cand);
        await (await op.Get("/candidates?state=Bogus")).AssertProblemAsync(HttpStatusCode.BadRequest);

        await (await op.PostJson($"/candidates/{cand}/approve", new { reason = "ok", rights = "Maybe" })).AssertProblemAsync(HttpStatusCode.BadRequest);
        var source = await (await op.PostJson($"/candidates/{cand}/approve", new { reason = "publisher confirmed", rights = "Permitted", trust = "CommunityReviewed" }))
            .JsonAsync(HttpStatusCode.OK);
        var sourceId = source.GetProperty("id").GetInt64();
        Assert.Equal("Active", source.GetProperty("status").GetString());
        Assert.Equal("Permitted", source.GetProperty("rights").GetString());
        Assert.Equal("CommunityReviewed", source.GetProperty("trust").GetString());
        Assert.Equal("Detected Repo", source.GetProperty("name").GetString());
        Assert.Equal("AltStore", source.GetProperty("format").GetString());

        var job = await JobByKeyAsync(db.Db, $"fetch:{sourceId}");
        Assert.NotNull(job);
        Assert.Equal("Pending", job.Value.State);
        Assert.Equal(10, job.Value.Priority);
        Assert.True(job.Value.DueAt <= DateTime.UtcNow.AddSeconds(5));

        Assert.Equal("Approved", await ScalarAsync<string>(db.Db, "SELECT State FROM DiscoveryCandidates WHERE Id = @cand", new { cand }));
        Assert.Equal(sourceId, await ScalarAsync<long>(db.Db, "SELECT ApprovedSourceId FROM DiscoveryCandidates WHERE Id = @cand", new { cand }));
        Assert.Equal(1, await AuditCountAsync(db.Db, "candidate.approve", cand.ToString(System.Globalization.CultureInfo.InvariantCulture)));

        await (await op.PostJson($"/candidates/{cand}/approve", new { reason = "again", rights = "Permitted" })).AssertProblemAsync(HttpStatusCode.Conflict);
        await (await op.PostJson($"/candidates/{cand}/reject", new { reason = "too late" })).AssertProblemAsync(HttpStatusCode.Conflict);

        // A second candidate for an already registered URL cannot be approved; it can be rejected.
        var dup = await CandidateAsync(db.Db, url.Replace("https://cand.", "https://CAND.", StringComparison.Ordinal) + "#frag");
        await (await op.PostJson($"/candidates/{dup}/approve", new { reason = "dup", rights = "Permitted" })).AssertProblemAsync(HttpStatusCode.Conflict);
        var rejected = await (await op.PostJson($"/candidates/{dup}/reject", new { reason = "duplicate of an approved source" })).JsonAsync(HttpStatusCode.OK);
        Assert.Equal("Rejected", rejected.GetProperty("state").GetString());
        await (await op.PostJson("/candidates/999999999/reject", new { reason = "missing" })).AssertProblemAsync(HttpStatusCode.NotFound);
    }

    [MySqlFact]
    public async Task Refresh_queues_a_fetch_job_and_never_fetches_directly()
    {
        using var factory = new HostFactory(db);
        using var op = factory.ClientAs("op", "Operator");
        var id = await SourceAsync(db.Db, SourceStatus.Active);
        var resp = await op.PostJson($"/sources/{id}/refresh", new { reason = "manual check" });
        var body = await resp.JsonAsync(HttpStatusCode.Accepted);
        Assert.Equal("FetchSource", body.GetProperty("job").GetString());
        var job = await JobByKeyAsync(db.Db, $"fetch:{id}");
        Assert.Equal("Pending", job!.Value.State);
        Assert.Equal(10, job.Value.Priority);
        Assert.Equal(0, await ScalarAsync<int>(db.Db, "SELECT COUNT(*) FROM SourceFetchHistory WHERE SourceId = @id", new { id }));
        var history = await (await op.Get($"/sources/{id}/history")).JsonAsync(HttpStatusCode.OK);
        Assert.Equal(0, history.GetArrayLength());

        var pending = await SourceAsync(db.Db, SourceStatus.PendingApproval);
        await (await op.PostJson($"/sources/{pending}/refresh", new { reason = "not yet" })).AssertProblemAsync(HttpStatusCode.Conflict);
        await (await op.PostJson("/sources/999999999/refresh", new { reason = "missing" })).AssertProblemAsync(HttpStatusCode.NotFound);
    }

    [MySqlFact]
    public async Task Bulk_preview_counts_without_changing_and_apply_changes()
    {
        using var factory = new HostFactory(db);
        using var op = factory.ClientAs("op", "Operator");
        var a = await SourceAsync(db.Db, SourceStatus.Active);
        var b = await SourceAsync(db.Db, SourceStatus.Degraded);
        var retired = await SourceAsync(db.Db, SourceStatus.Retired);
        var disabled = await SourceAsync(db.Db, SourceStatus.Disabled);
        long[] ids = [a, b, retired, disabled, 999_999_999];

        var preview = await (await op.PostJson("/sources/bulk", new { ids, action = "disable", reason = "maintenance", preview = true }))
            .JsonAsync(HttpStatusCode.OK);
        Assert.Equal(3, preview.GetProperty("affected").GetInt32()); // a, b, retired → Disabled; already-disabled and missing are not counted
        Assert.False(preview.GetProperty("applied").GetBoolean());
        Assert.Equal("Active", await ScalarAsync<string>(db.Db, "SELECT Status FROM Sources WHERE Id = @a", new { a }));

        await ClearDirtyAsync(db.Db);
        var applied = await (await op.PostJson("/sources/bulk", new { ids, action = "disable", reason = "maintenance", preview = false }))
            .JsonAsync(HttpStatusCode.OK);
        Assert.Equal(3, applied.GetProperty("affected").GetInt32());
        Assert.True(applied.GetProperty("applied").GetBoolean());
        Assert.Equal(4, await ScalarAsync<int>(db.Db, "SELECT COUNT(*) FROM Sources WHERE Id IN @ids AND Status = 'Disabled'", new { ids }));
        Assert.NotNull(await DirtySinceAsync(db.Db)); // a and b were publishable

        // A retired source cannot be re-enabled directly; disabled ones can.
        var retired2 = await SourceAsync(db.Db, SourceStatus.Retired);
        long[] some = [a, b, retired2];
        var enable = await (await op.PostJson("/sources/bulk", new { ids = some, action = "enable", reason = "back", preview = true }))
            .JsonAsync(HttpStatusCode.OK);
        Assert.Equal(2, enable.GetProperty("affected").GetInt32());
        await (await op.PostJson("/sources/bulk", new { ids = some, action = "enable", reason = "back", preview = false })).JsonAsync(HttpStatusCode.OK);
        Assert.Equal("Retired", await ScalarAsync<string>(db.Db, "SELECT Status FROM Sources WHERE Id = @retired2", new { retired2 }));
        Assert.NotNull(await ScalarAsync<DateTime?>(db.Db, "SELECT NextRunAt FROM Sources WHERE Id = @a", new { a }));
        var refresh = await (await op.PostJson("/sources/bulk", new { ids = some, action = "refresh", reason = "refresh all", preview = false }))
            .JsonAsync(HttpStatusCode.OK);
        Assert.Equal(2, refresh.GetProperty("affected").GetInt32()); // only polled sources
        Assert.NotNull(await JobByKeyAsync(db.Db, $"fetch:{a}"));
        Assert.Null(await JobByKeyAsync(db.Db, $"fetch:{retired2}"));

        await (await op.PostJson("/sources/bulk", new { ids, action = "explode", reason = "nope", preview = true })).AssertProblemAsync(HttpStatusCode.BadRequest);
        await (await op.PostJson("/sources/bulk", new { ids = Array.Empty<long>(), action = "disable", reason = "none", preview = true }))
            .AssertProblemAsync(HttpStatusCode.BadRequest);
        Assert.Equal(1, await ScalarAsync<int>(db.Db, "SELECT COUNT(*) FROM AuditLogs WHERE Action = 'source.bulk.disable'"));
    }

    [MySqlFact]
    public async Task Source_list_filters_and_pages_with_an_opaque_cursor()
    {
        using var factory = new HostFactory(db);
        using var auditor = factory.ClientAs("audrey", "Auditor");
        var marker = Guid.NewGuid().ToString("N");
        for (var i = 0; i < 5; i++) await SourceAsync(db.Db, SourceStatus.Offline, url: $"https://page.example.com/{marker}/{i}.json");

        var seen = new List<long>();
        string? cursor = null;
        do
        {
            var url = $"/sources?q={marker}&status=Offline&limit=2" + (cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(cursor));
            var page = await (await auditor.Get(url)).JsonAsync(HttpStatusCode.OK);
            seen.AddRange(page.GetProperty("items").EnumerateArray().Select(x => x.GetProperty("id").GetInt64()));
            cursor = page.GetProperty("nextCursor").GetString();
        }
        while (cursor is not null);

        Assert.Equal(5, seen.Count);
        Assert.Equal(seen.OrderByDescending(x => x), seen);
        await (await auditor.Get("/sources?cursor=garbage")).AssertProblemAsync(HttpStatusCode.BadRequest);
        await (await auditor.Get("/sources?limit=500")).AssertProblemAsync(HttpStatusCode.BadRequest);
        await (await auditor.Get("/sources?trust=Shady")).AssertProblemAsync(HttpStatusCode.BadRequest);
    }

    private static JsonElement Settings(JsonElement source)
    {
        var raw = source.GetProperty("settingsJson");
        return raw.ValueKind == JsonValueKind.Null ? raw : JsonDocument.Parse(raw.GetString()!).RootElement.Clone();
    }

    [MySqlFact]
    public async Task Source_settings_are_validated_persisted_returned_and_audited()
    {
        using var factory = new HostFactory(db);
        using var op = factory.ClientAs("op", "Operator");
        var url = $"https://api.github.com/repos/example/{Guid.NewGuid():N}/releases";
        var settingsJson = """{"name":"Example App","bundleId":"com.example.app","includePrereleases":false,"iconUrl":"https://cdn.example.com/i.png?sig=s3cret"}""";

        // Rejected shapes: unknown key, wrong types, invalid values, not an object, too large.
        foreach (var bad in new[]
                 {
                     """{"bundleId":"com.example.app","appName":"x"}""",
                     """{"bundleId":42}""",
                     """{"includePrereleases":"yes"}""",
                     """{"bundleId":"not a bundle"}""",
                     """{"iconUrl":"javascript:alert(1)"}""",
                     """{"category":"Weapons"}""",
                     """{"modification":"Pirated"}""",
                     """{"name":null}""",
                     """["com.example.app"]""",
                     "{not json",
                     "{\"name\":\"" + new string('x', 4100) + "\"}",
                 })
            await (await op.PostJson("/sources", new { url, format = "GitHubReleases", reason = "bad settings", settingsJson = bad }))
                .AssertProblemAsync(HttpStatusCode.BadRequest);
        Assert.Equal(0, await ScalarAsync<int>(db.Db, "SELECT COUNT(*) FROM Sources WHERE CanonicalUrl = @url", new { url }));

        var created = await (await op.PostJson("/sources", new { url, format = "GitHubReleases", reason = "single-app feed", settingsJson }))
            .JsonAsync(HttpStatusCode.Created);
        var id = created.GetProperty("id").GetInt64();
        var stored = Settings(created);
        Assert.Equal("com.example.app", stored.GetProperty("bundleId").GetString());
        Assert.Equal("Example App", stored.GetProperty("name").GetString());
        Assert.False(stored.GetProperty("includePrereleases").GetBoolean());
        Assert.Equal(4, stored.EnumerateObject().Count());
        Assert.NotNull(await ScalarAsync<string?>(db.Db, "SELECT SettingsJson FROM Sources WHERE Id = @id", new { id }));

        // Returned by get and list.
        Assert.Equal("com.example.app", Settings(await (await op.Get($"/sources/{id}")).JsonAsync(HttpStatusCode.OK)).GetProperty("bundleId").GetString());
        var list = await (await op.Get($"/sources?q={Uri.EscapeDataString(url)}")).JsonAsync(HttpStatusCode.OK);
        Assert.Equal("Example App", Settings(Assert.Single(list.GetProperty("items").EnumerateArray())).GetProperty("name").GetString());

        // A settings-only change is a change; it is audited with the icon URL redacted.
        var updated = await (await op.PatchJson($"/sources/{id}", new
        {
            settingsJson = """{"bundleId":"com.example.app","name":"Renamed","modification":"opensource","category":"utilities","subtitle":"Short","description":"Line one.\nLine two."}""",
            reason = "publisher renamed it",
        })).JsonAsync(HttpStatusCode.OK);
        var after = Settings(updated);
        Assert.Equal("Renamed", after.GetProperty("name").GetString());
        // Subtitle and description are adapter settings too (AdapterContext reads them), so the API accepts them.
        Assert.Equal("Short", after.GetProperty("subtitle").GetString());
        Assert.Equal("Line one.\nLine two.", after.GetProperty("description").GetString());
        Assert.Equal("OpenSource", after.GetProperty("modification").GetString());
        Assert.Equal("Utilities", after.GetProperty("category").GetString());
        Assert.False(after.TryGetProperty("includePrereleases", out _));
        await (await op.PatchJson($"/sources/{id}", new { settingsJson = """{"extra":1}""", reason = "bad key" })).AssertProblemAsync(HttpStatusCode.BadRequest);

        var idText = id.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var audit = await (await op.Get($"/audit?action=source.&targetType=Source&targetId={idText}")).JsonAsync(HttpStatusCode.OK);
        var entries = audit.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(2, entries.Count);
        Assert.All(entries, e => Assert.DoesNotContain("s3cret", e.GetRawText(), StringComparison.Ordinal));
        Assert.Contains("Renamed", entries.Single(e => e.GetProperty("action").GetString() == "source.update").GetProperty("afterJson").GetString(),
            StringComparison.Ordinal);

        // "" (or {}) clears.
        var cleared = await (await op.PatchJson($"/sources/{id}", new { settingsJson = "", reason = "no longer needed" })).JsonAsync(HttpStatusCode.OK);
        Assert.Equal(JsonValueKind.Null, cleared.GetProperty("settingsJson").ValueKind);
        Assert.Null(await ScalarAsync<string?>(db.Db, "SELECT SettingsJson FROM Sources WHERE Id = @id", new { id }));
    }
}
