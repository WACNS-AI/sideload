using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using IPAHub.Contracts;
using IPAHub.Contracts.Admin;
using IPAHub.Domain;
using IPAHub.Infrastructure.Admin;
using IPAHub.Infrastructure.Persistence;
using IPAHub.IntegrationTests.Api;
using IPAHub.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Mvc.Testing;
using static IPAHub.IntegrationTests.UnlistedAcceptance.Acceptance;

namespace IPAHub.IntegrationTests.UnlistedAcceptance;

/// <summary>
/// Both visibility transitions (design section 8) and an unlisted source created through the admin API, end to end
/// through the real host. Each fact builds its own world and host in the class's database.
/// </summary>
[Collection(PublicApiCollection.Name)]
public sealed class UnlistedTransitionTests(MySqlFixture db) : IClassFixture<MySqlFixture>
{
    private static async Task<JsonElement> OkJsonAsync(HttpResponseMessage r, string what, HttpStatusCode expected = HttpStatusCode.OK)
    {
        using (r)
        {
            var body = await r.Content.ReadAsStringAsync();
            Assert.True(r.StatusCode == expected, $"{what}: expected {(int)expected}, got {(int)r.StatusCode}: {Clip(body)}");
            return JsonDocument.Parse(body).RootElement.Clone();
        }
    }

    private static async Task<HttpStatusCode> StatusAsync(HttpClient client, string url)
    {
        using var r = await client.GetAsync(url);
        return r.StatusCode;
    }

    private static async Task<List<long>> PublicSourceIdsAsync(HttpClient client)
    {
        var ids = new List<long>();
        string? cursor = null;
        do
        {
            var page = await ApiSeed.GetAsync<Page<SourceSummary>>(client,
                "/api/v1/sources?limit=100" + (cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(cursor)));
            ids.AddRange(page.Items.Select(s => s.Id));
            cursor = page.NextCursor;
        }
        while (cursor is not null);
        return ids;
    }

    private async Task<(string State, DateTime DueAt)?> JobAsync(string key)
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        var rows = (await c.QueryAsync<(string, DateTime)>("SELECT State, DueAt FROM ScheduledJobs WHERE IdempotencyKey = @key", new { key })).ToList();
        return rows.Count == 0 ? null : rows[0];
    }

    [MySqlFact]
    public async Task Listed_to_unlisted_hides_the_source_at_once_and_from_the_next_publication()
    {
        var w = await MarkerWorld.SeedAsync(db);
        using var host = new HostFactory(db);
        var logs = new LogCapture();
        using var factory = Acceptance.Host(host, logs);
        using var client = Anonymous(factory);
        using var owner = As(factory, "owner", "Owner");
        using var operatorClient = As(factory, "op", "Operator");

        var before = await PublishAsync(factory);
        Assert.Equal(HttpStatusCode.OK, await StatusAsync(client, $"/api/v1/sources/{w.P2}"));
        Assert.Equal(HttpStatusCode.OK, await StatusAsync(client, $"/api/v1/apps/{w.B1AppId}"));
        Assert.Equal(HttpStatusCode.OK, await StatusAsync(client, $"/g/{before.Generation}/repo.json"));
        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
            await c.ExecuteAsync("DELETE FROM ScheduledJobs WHERE IdempotencyKey = @key", new { key = AdminCatalogService.PublishKey });

        // P2 becomes Unlisted.
        var dto = await OkJsonAsync(await operatorClient.PatchAsJsonAsync($"{AdminBase}/sources/{w.P2}",
            new { visibility = SourceVisibilities.Unlisted, reason = "move to a private feed" }), "PATCH visibility Unlisted");
        Assert.Equal(SourceVisibilities.Unlisted, dto.GetProperty("visibility").GetString());

        // The API hides it and the apps only it lists at once.
        Assert.Equal(HttpStatusCode.NotFound, await StatusAsync(client, $"/api/v1/sources/{w.P2}"));
        Assert.Equal(HttpStatusCode.NotFound, await StatusAsync(client, $"/api/v1/apps/{w.B1AppId}"));
        Assert.Equal(HttpStatusCode.NotFound, await StatusAsync(client, $"/api/v1/apps/{w.B2AppId}"));
        Assert.DoesNotContain(w.P2, await PublicSourceIdsAsync(client));
        Assert.Equal(HttpStatusCode.OK, await StatusAsync(client, $"/api/v1/apps/{w.A1AppId}"));

        // An immediate publication is queued.
        var job = await JobAsync(AdminCatalogService.PublishKey);
        Assert.True(job is not null, "No publish job was queued by the visibility change.");
        Assert.Equal("Pending", job!.Value.State);
        Assert.True(job.Value.DueAt <= DateTime.UtcNow.AddSeconds(5), $"The publish job is due only at {job.Value.DueAt:O}");

        // The previous generation contains P2: refused under /g/ at once, and no rollback to it.
        var after = await PublishAsync(factory);
        Assert.NotEqual(before.Generation, after.Generation);
        Assert.Equal(HttpStatusCode.NotFound, await StatusAsync(client, $"/g/{before.Generation}/repo.json"));
        Assert.Equal(HttpStatusCode.OK, await StatusAsync(client, $"/g/{after.Generation}/repo.json"));
        using (var refused = await operatorClient.PostAsJsonAsync($"{AdminBase}/publications/{before.PublicationId}/rollback",
                   new { reason = "older export" }))
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);

        // The new files and the custom feeds no longer carry it.
        var gone = new List<(string, string)>
        {
            ("P2's name", w.P2Name), ("P2's URL", w.P2Url), ("B1's bundle id", w.B1.Bundle), ("B2's bundle id", w.B2.Bundle),
            ("B1's download URL", w.B1.DownloadUrl),
        };
        var generationDir = Path.Combine(host.StorageRoot, "publications", "generations", after.Generation!);
        var files = FilesUnder(generationDir).ToList();
        Assert.Contains(files, f => f.Path == "repo.json");
        foreach (var (path, text) in files) AssertNoLeak($"file {after.Generation}/{path}", text, gone);
        foreach (var installer in InstallerKeys.All)
        {
            await SweepAsync(client, $"/custom/{installer}.json", HttpStatusCode.OK, gone);
            var bySource = await SweepAsync(client, $"/custom/{installer}.json?sources={w.P2}", HttpStatusCode.OK, gone);
            Assert.Empty(FeedEntries(installer, JsonDocument.Parse(bySource).RootElement));
        }

        // P2 can now have a private feed, and it carries its apps.
        var token = await IssueTokenAsync(owner, w.P2, expectRotated: false);
        using var feed = await client.GetAsync(FeedPath(token.Token, InstallerKeys.AltStore));
        var feedBody = await feed.Content.ReadAsStringAsync();
        Assert.True(feed.StatusCode == HttpStatusCode.OK, $"P2's feed: {(int)feed.StatusCode} {Clip(feedBody)}");
        AssertPrivateHeaders("P2's feed", feed);
        var entries = FeedEntries(InstallerKeys.AltStore, JsonDocument.Parse(feedBody).RootElement);
        Assert.Equal(new[] { w.B1.Bundle, w.B2.Bundle }.Order(StringComparer.Ordinal), entries.Keys.Order(StringComparer.Ordinal));
        AssertLogsClean("listed to unlisted", logs, [token.Token]);
    }

    [MySqlFact]
    public async Task Unlisted_to_listed_kills_the_feed_and_publishes_only_after_a_new_observation()
    {
        var w = await MarkerWorld.SeedAsync(db);
        using var host = new HostFactory(db);
        var logs = new LogCapture();
        using var factory = Acceptance.Host(host, logs);
        using var client = Anonymous(factory);
        using var owner = As(factory, "owner", "Owner");
        using var operatorClient = As(factory, "op", "Operator");
        var baseline = await MarkerSweepTests.NotFoundAsync(client, FeedPath(RandomToken(), InstallerKeys.AltStore), "a random token");
        var token = await IssueTokenAsync(owner, w.U, expectRotated: false);
        Assert.Equal(HttpStatusCode.OK, await StatusAsync(client, FeedPath(token.Token, InstallerKeys.AltStore)));
        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
        {
            await c.ExecuteAsync("DELETE FROM ScheduledJobs WHERE IdempotencyKey = @key", new { key = AdminSourceService.FetchKey(w.U) });
            // As after a real fetch: the fingerprint the transition must delete so the next fetch re-applies the document.
            await c.ExecuteAsync("""
                INSERT INTO SourceParseState (SourceId, ParseFingerprint, AdapterVersion, UpdatedAt)
                VALUES (@U, REPEAT('a', 64), 'altstore/1', UTC_TIMESTAMP(6))
                """, new { w.U });
        }

        var transition = DateTimeOffset.UtcNow;
        var dto = await OkJsonAsync(await operatorClient.PatchAsJsonAsync($"{AdminBase}/sources/{w.U}",
            new { visibility = SourceVisibilities.Listed, reason = "make it public" }), "PATCH visibility Listed");
        Assert.Equal(SourceVisibilities.Listed, dto.GetProperty("visibility").GetString());
        Assert.True(!dto.TryGetProperty("privateFeed", out var pf) || pf.ValueKind == JsonValueKind.Null, "The token survived the change to Listed.");

        // The old feed URL is dead at once, with the same 404 as any wrong token.
        foreach (var installer in InstallerKeys.All)
        {
            var (body, headers) = await MarkerSweepTests.NotFoundAsync(client, FeedPath(token.Token, installer), $"the token of a source made Listed ({installer})");
            Assert.Equal(baseline.Body, body);
            Assert.Equal(baseline.Headers, headers);
        }

        // The audit row says the token went; a refresh is forced (fetch queued, parse fingerprint gone).
        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
        {
            var afterJson = await c.ExecuteScalarAsync<string>(
                "SELECT AfterJson FROM AuditLogs WHERE Action = 'source.update' AND TargetType = 'Source' AND TargetId = @id ORDER BY Id DESC LIMIT 1",
                new { id = w.U.ToString(CultureInfo.InvariantCulture) });
            var tokenRevoked = JsonDocument.Parse(afterJson!).RootElement.EnumerateObject()
                .FirstOrDefault(p => string.Equals(p.Name, "TokenRevoked", StringComparison.OrdinalIgnoreCase));
            Assert.True(tokenRevoked.Value.ValueKind == JsonValueKind.True, $"source.update after-view lacks TokenRevoked = true: {afterJson}");
            AssertNoLeak("source.update audit row", afterJson!, [("the token", token.Token), ("the token's hash", IPAHub.Application.Publication.PrivateFeed.PrivateFeedToken.Hash(token.Token))]);
            Assert.Equal(0, await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM SourceParseState WHERE SourceId = @U", new { w.U }));
        }

        var fetch = await JobAsync(AdminSourceService.FetchKey(w.U));
        Assert.True(fetch is { State: "Pending" }, "No fetch of the source was queued by the change to Listed.");

        // Until the forced refresh applies, U's listings are not public.
        Assert.Equal(HttpStatusCode.NotFound, await StatusAsync(client, $"/api/v1/apps/{w.OnlyUAppId}"));
        Assert.Empty((await ApiSeed.GetAsync<Page<AppSummary>>(client, $"/api/v1/search?q={w.Marker}")).Items);
        var shared1 = await ApiSeed.GetAsync<AppDetail>(client, $"/api/v1/apps/{w.Shared1AppId}");
        Assert.Equal(w.PubShared1.Name, shared1.Name);
        var shared1Sources = await ApiSeed.GetAsync<List<AppSourceDto>>(client, $"/api/v1/apps/{w.Shared1AppId}/sources");
        Assert.Equal([w.P1], shared1Sources.Select(s => s.SourceId));

        // The refresh (as ingestion applies it): ONLY-U is adopted under U's name, first seen after the transition.
        await w.ObserveUAgainAsync(db, DateTimeOffset.UtcNow);
        var only = await ApiSeed.GetAsync<AppDetail>(client, $"/api/v1/apps/{w.OnlyUAppId}");
        Assert.Equal(w.OnlyU.Name, only.Name);
        Assert.Equal(w.OnlyU.Developer, only.Developer);
        Assert.True(only.CreatedAt >= transition, $"ONLY-U was created at {only.CreatedAt:O}, before the transition at {transition:O}");
        var version = Assert.Single((await ApiSeed.GetAsync<Page<VersionDto>>(client, $"/api/v1/apps/{w.OnlyUAppId}/versions")).Items);
        Assert.True(version.FirstSeenAt >= transition, $"ONLY-U's version first seen at {version.FirstSeenAt:O}, before the transition at {transition:O}");
        Assert.Equal(w.OnlyU.Released, version.ReleaseDate);
        Assert.Equal(w.OnlyU.Changelog, version.Changelog);
        Assert.Equal(HttpStatusCode.OK, await StatusAsync(client, $"/api/v1/sources/{w.U}"));
        Assert.Contains(w.U, await PublicSourceIdsAsync(client));

        // Its stated metadata is gone; nothing is a placeholder any more for its listings.
        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
        {
            Assert.Equal(0, await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM SourceListingMetadata WHERE SourceId = @U", new { w.U }));
            Assert.Equal(0, await c.ExecuteScalarAsync<int>("SELECT UnlistedOnly FROM Applications WHERE Id = @id", new { id = w.OnlyUAppId }));
        }

        AssertLogsClean("unlisted to listed", logs, [token.Token]);
    }

    [MySqlFact]
    public async Task An_unlisted_source_created_through_the_admin_api_is_public_at_no_moment()
    {
        var marker = "zzmk" + Guid.NewGuid().ToString("N")[..12];
        using var host = new HostFactory(db);
        var logs = new LogCapture();
        using var factory = Acceptance.Host(host, logs);
        using var client = Anonymous(factory);
        using var owner = As(factory, "owner", "Owner");
        using var operatorClient = As(factory, "op", "Operator");
        var url = $"https://{marker}.admin.example.com/feed.json";
        var name = $"Admin {marker.ToUpperInvariant()} Unlisted";
        var app = new StatedApp($"com.{marker}.adminonly", $"{marker} Admin Gizmo", $"Dev {marker}", null, $"About {marker}",
            $"https://{marker}.img.example.com/a.png", [], [$"{marker}tag"], AppCategory.Games, "1.0",
            new DateTimeOffset(2026, 11, 20, 9, 0, 0, TimeSpan.Zero), 4242, null, "16.0", $"Changes {marker}", $"https://{marker}.dl.example.com/a/1.0.ipa");
        var forbidden = new List<(string, string)> { ("the marker", marker), ("the name", name), ("the URL", url) };
        var statsBefore = await ApiSeed.GetAsync<StatisticsDto>(client, "/api/v1/statistics");

        async Task AssertHiddenAsync(string moment, long sourceId)
        {
            Assert.True(await StatusAsync(client, $"/api/v1/sources/{sourceId}") == HttpStatusCode.NotFound, $"{moment}: /api/v1/sources/{{id}} is not 404");
            await SweepAsync(client, $"/api/v1/sources?q={marker}", HttpStatusCode.OK, forbidden);
            await SweepAsync(client, $"/api/v1/search?q={marker}", HttpStatusCode.OK, forbidden);
            await SweepAsync(client, "/api/v1/sources?limit=100", HttpStatusCode.OK, forbidden);
            await SweepAsync(client, "/api/v1/apps?limit=100", HttpStatusCode.OK, forbidden);
            Assert.DoesNotContain(sourceId, await PublicSourceIdsAsync(client));
            var stats = await ApiSeed.GetAsync<StatisticsDto>(client, "/api/v1/statistics");
            Assert.True(stats.TotalSources == statsBefore.TotalSources && stats.Applications == statsBefore.Applications,
                $"{moment}: statistics moved ({statsBefore.TotalSources}/{statsBefore.Applications} -> {stats.TotalSources}/{stats.Applications})");
        }

        // Created Unlisted: pending approval, not public.
        var created = await OkJsonAsync(await operatorClient.PostAsJsonAsync($"{AdminBase}/sources",
            new { url, name, format = "AltStore", reason = "private source", visibility = SourceVisibilities.Unlisted }), "POST source", HttpStatusCode.Created);
        var id = created.GetProperty("id").GetInt64();
        Assert.Equal(SourceVisibilities.Unlisted, created.GetProperty("visibility").GetString());
        await AssertHiddenAsync("after creation", id);

        // An observation while pending.
        var sources = new SourceRepository(db.Db);
        var writer = new CatalogWriter(db.Db);
        await MarkerWorld.ObserveAsync(sources, writer, id, DateTimeOffset.UtcNow, app);
        await AssertHiddenAsync("after an observation while pending", id);

        // Approved (Active, Permitted): still Unlisted, still not public.
        var approved = await OkJsonAsync(await operatorClient.PatchAsJsonAsync($"{AdminBase}/sources/{id}",
            new { status = "Active", rights = "Permitted", rightsEvidence = "owner permission", reason = "approve" }), "PATCH approve");
        Assert.Equal(SourceVisibilities.Unlisted, approved.GetProperty("visibility").GetString());
        await AssertHiddenAsync("after approval", id);

        // The first fetch after approval.
        await MarkerWorld.ObserveAsync(sources, writer, id, DateTimeOffset.UtcNow, app);
        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
            await c.ExecuteAsync("UPDATE DownloadLinks SET State = 'Available' WHERE SourceId = @id", new { id });
        await AssertHiddenAsync("after the first fetch", id);
        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
        {
            var appId = await c.ExecuteScalarAsync<long>("SELECT Id FROM Applications WHERE CanonicalBundleId = @b", new { b = app.Bundle });
            Assert.Equal(HttpStatusCode.NotFound, await StatusAsync(client, $"/api/v1/apps/{appId}"));
        }

        // Published: no file carries it.
        var outcome = await PublishAsync(factory);
        foreach (var (path, text) in FilesUnder(Path.Combine(host.StorageRoot, "publications", "generations", outcome.Generation!)))
            AssertNoLeak($"file {outcome.Generation}/{path}", text, forbidden);

        // Its private feed carries the app under its own statement.
        var token = await IssueTokenAsync(owner, id, expectRotated: false);
        using var feed = await client.GetAsync(FeedPath(token.Token, InstallerKeys.LiveContainer));
        var feedBody = await feed.Content.ReadAsStringAsync();
        Assert.True(feed.StatusCode == HttpStatusCode.OK, $"the admin-created source's feed: {(int)feed.StatusCode} {Clip(feedBody)}");
        var entries = FeedEntries(InstallerKeys.LiveContainer, JsonDocument.Parse(feedBody).RootElement);
        AssertStated("the admin-created source's feed", InstallerKeys.LiveContainer, Assert.Single(entries).Value, app);
        AssertLogsClean("an admin-created unlisted source", logs, [token.Token]);
    }
}
