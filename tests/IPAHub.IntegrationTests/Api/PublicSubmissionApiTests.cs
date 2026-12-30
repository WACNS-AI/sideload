using System.Net;
using System.Text;
using System.Text.Json;
using Dapper;
using IPAHub.Application.Ports;
using IPAHub.Application.Publication;
using IPAHub.Contracts;
using IPAHub.Domain;
using IPAHub.IntegrationTests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using static IPAHub.IntegrationTests.Api.ApiSeed;

namespace IPAHub.IntegrationTests.Api;

/// <summary>Source submissions, reports, status and publication metadata. Submissions and reports share the "submit"
/// rate limit (5 per hour per client), so each test boots its own host and stays within it.</summary>
[Collection(PublicApiCollection.Name)]
public sealed class PublicSubmissionApiTests(MySqlFixture db) : IClassFixture<MySqlFixture>
{
    private readonly ApiSeed _seed = new(db);

    [MySqlFact]
    public async Task Submit_creates_a_candidate_and_dedupes()
    {
        using var factory = new HostFactory(db);
        using var client = factory.CreateClient();
        var t = Token();
        var sourcesBefore = await Count("SELECT COUNT(*) FROM Sources");

        var created = await PostAsync(client, "/api/v1/sources/submit",
            new SubmitSourceRequest($"https://Repo.Example.com/{t}/apps.json?sig=secret", "Great repo", "me@example.com", true));
        Assert.Equal(HttpStatusCode.Accepted, created.StatusCode);
        var body = JsonSerializer.Deserialize<SubmitSourceResponse>(await created.Content.ReadAsStringAsync(), Json)!;
        Assert.Equal("Received", body.State);
        Assert.Equal("no-store", created.Headers.CacheControl?.ToString());

        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
        {
            var row = await c.QuerySingleAsync<(string Url, string State, string SubmittedBy, string Evidence)>(
                "SELECT Url, State, SubmittedBy, Evidence FROM DiscoveryCandidates WHERE Id = @id", new { id = body.CandidateId });
            Assert.Equal($"https://repo.example.com/{t}/apps.json?sig=secret", row.Url); // canonical, query kept for review
            Assert.Equal("Discovered", row.State);
            Assert.Equal("public", row.SubmittedBy);
            Assert.Contains("Great repo", row.Evidence, StringComparison.Ordinal);
            var job = await c.QuerySingleAsync<(string JobType, long EntityId, string State)>(
                "SELECT JobType, EntityId, State FROM ScheduledJobs WHERE IdempotencyKey = @k", new { k = $"candidate:{body.CandidateId}" });
            Assert.Equal(("Discovery", body.CandidateId, "Pending"), job);
        }

        // Same URL in another spelling: the existing candidate, no second row or job, and the same answer as a new one.
        var again = await PostAsync(client, "/api/v1/sources/submit", new SubmitSourceRequest($"https://repo.example.com:443/{t}/apps.json?sig=secret#x", null, null, true));
        Assert.Equal(HttpStatusCode.Accepted, again.StatusCode);
        Assert.Equal(body, JsonSerializer.Deserialize<SubmitSourceResponse>(await again.Content.ReadAsStringAsync(), Json)!);
        Assert.Equal(1, await Count("SELECT COUNT(*) FROM DiscoveryCandidates WHERE Url LIKE CONCAT('%', @t, '%')", new { t }));

        // A URL that is a source of the public directory: 409.
        var existing = await _seed.SourceAsync($"Known {t}", RightsState.Permitted);
        string url;
        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
            url = await c.ExecuteScalarAsync<string>("SELECT CanonicalUrl FROM Sources WHERE Id = @existing", new { existing }) ?? "";
        Assert.Equal(HttpStatusCode.Conflict, (await PostAsync(client, "/api/v1/sources/submit", new SubmitSourceRequest(url, null, null, true))).StatusCode);

        // Never a source.
        Assert.Equal(sourcesBefore + 1, await Count("SELECT COUNT(*) FROM Sources"));

        // Rights not confirmed: 400.
        var noRights = await PostAsync(client, "/api/v1/sources/submit", new SubmitSourceRequest($"https://repo.example.com/{t}/other.json", null, null, false));
        Assert.Equal(HttpStatusCode.BadRequest, noRights.StatusCode);
        Assert.Contains("rightsConfirmed", await noRights.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        Assert.Equal(HttpStatusCode.Accepted,
            (await PostAsync(client, "/api/v1/sources/submit", new SubmitSourceRequest($"https://repo.example.com/{t}/second.json", null, null, true))).StatusCode);

        // Sixth submission within the hour is rate-limited.
        Assert.Equal(HttpStatusCode.TooManyRequests,
            (await PostAsync(client, "/api/v1/sources/submit", new SubmitSourceRequest($"https://repo.example.com/{t}/x.json", null, null, true))).StatusCode);
    }

    [MySqlFact]
    public async Task Submit_does_not_reveal_unpublished_sources_or_review_outcomes()
    {
        using var factory = new HostFactory(db);
        using var client = factory.CreateClient();
        var t = Token();
        var blocked = await _seed.SourceAsync($"Blocked {t}", RightsState.Permitted, SourceStatus.Active, TrustState.Blocked);
        var pending = await _seed.SourceAsync($"Pending {t}", RightsState.Permitted, SourceStatus.PendingApproval);
        string blockedUrl, pendingUrl;
        var aliasUrl = $"https://alias.example.com/{t}/repo.json";
        var rejectedUrl = $"https://repo.example.com/{t}/rejected.json";
        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
        {
            blockedUrl = await c.ExecuteScalarAsync<string>("SELECT CanonicalUrl FROM Sources WHERE Id = @blocked", new { blocked }) ?? "";
            pendingUrl = await c.ExecuteScalarAsync<string>("SELECT CanonicalUrl FROM Sources WHERE Id = @pending", new { pending }) ?? "";
            await c.ExecuteAsync("INSERT INTO SourceAliases (SourceId, Url, UrlHash, CreatedAt) VALUES (@blocked, @aliasUrl, @hash, UTC_TIMESTAMP(6))",
                new { blocked, aliasUrl, hash = UrlCanonicalizer.Hash(aliasUrl) });
            await c.ExecuteAsync("""
                INSERT INTO DiscoveryCandidates (Url, UrlHash, SubmittedBy, State, FirstSeenAt, LastSeenAt)
                VALUES (@rejectedUrl, @hash, 'public', 'Rejected', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6))
                """, new { rejectedUrl, hash = UrlCanonicalizer.Hash(rejectedUrl) });
        }

        var unknown = await PostAsync(client, "/api/v1/sources/submit", new SubmitSourceRequest($"https://repo.example.com/{t}/new.json", null, null, true));
        Assert.Equal(HttpStatusCode.Accepted, unknown.StatusCode);
        var expected = JsonSerializer.Deserialize<SubmitSourceResponse>(await unknown.Content.ReadAsStringAsync(), Json)!;

        // A blocked or pending source, an alias of one, and an already rejected candidate: answered exactly like an
        // unknown URL (status, state, message); only the candidate id differs.
        foreach (var url in new[] { blockedUrl, pendingUrl, aliasUrl, rejectedUrl })
        {
            var resp = await PostAsync(client, "/api/v1/sources/submit", new SubmitSourceRequest(url, null, null, true));
            var text = await resp.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.Accepted, resp.StatusCode);
            var body = JsonSerializer.Deserialize<SubmitSourceResponse>(text, Json)!;
            Assert.Equal((expected.State, expected.Message), (body.State, body.Message));
            Assert.DoesNotContain("Rejected", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("registered", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("awaiting", text, StringComparison.OrdinalIgnoreCase);
        }

        // The unpublished source's URL became a candidate for discovery to mark as a duplicate; no source was created.
        Assert.Equal(1, await Count("SELECT COUNT(*) FROM DiscoveryCandidates WHERE UrlHash = @h", new { h = UrlCanonicalizer.Hash(blockedUrl) }));
        Assert.Equal("Rejected", await Scalar<string>("SELECT State FROM DiscoveryCandidates WHERE UrlHash = @h", new { h = UrlCanonicalizer.Hash(rejectedUrl) }));
    }

    [MySqlFact]
    public async Task Submit_recognises_another_form_of_a_published_sources_address()
    {
        using var factory = new HostFactory(db);
        using var client = factory.CreateClient();
        var t = Token();
        var id = await _seed.SourceAsync($"Listed {t}", RightsState.Permitted);
        var url = $"https://raw.githubusercontent.com/o/{t}/main/apps.json";
        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
            await c.ExecuteAsync("UPDATE Sources SET CanonicalUrl = @url, UrlHash = @hash WHERE Id = @id", new { id, url, hash = UrlCanonicalizer.Hash(url) });

        var resp = await PostAsync(client, "/api/v1/sources/submit",
            new SubmitSourceRequest($"https://cdn.jsdelivr.net/gh/o/{t}@main/apps.json", null, null, true));
        Assert.Equal(HttpStatusCode.Conflict, resp.StatusCode);
        Assert.Equal(0, await Count($"SELECT COUNT(*) FROM DiscoveryCandidates WHERE Url LIKE '%{t}%'"));
    }

    [MySqlFact]
    public async Task Submit_rejects_unsafe_urls()
    {
        using var factory = new HostFactory(db);
        using var client = factory.CreateClient();
        foreach (var url in new[] { "http://repo.example.com/a.json", "https://127.0.0.1/a.json", "https://[::1]/a.json", "https://169.254.169.254/latest", "ftp://x.example.com/a" })
        {
            var resp = await PostAsync(client, "/api/v1/sources/submit", new SubmitSourceRequest(url, null, null, true));
            Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
            Assert.Equal("application/problem+json", resp.Content.Headers.ContentType?.MediaType);
        }

        Assert.Equal(0, await Count("SELECT COUNT(*) FROM DiscoveryCandidates WHERE Url LIKE '%127.0.0.1%' OR Url LIKE '%169.254%' OR Url LIKE '%[::1]%'"));
    }

    [MySqlFact]
    public async Task Submit_rejects_malformed_bodies()
    {
        using var factory = new HostFactory(db);
        using var client = factory.CreateClient();
        foreach (var json in new[] { "{}", "{\"url\":null,\"rightsConfirmed\":true}", "not json", "{\"url\":\"https://a.example.com/x\",\"rightsConfirmed\":\"yes\"}" })
        {
            var resp = await client.PostAsync("/api/v1/sources/submit", new StringContent(json, Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
            Assert.DoesNotContain("   at ", await resp.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }
    }

    [MySqlFact]
    public async Task Report_is_stored_with_a_pseudonymous_hash()
    {
        using var factory = new HostFactory(db);
        using var client = factory.CreateClient();
        var t = Token();
        var ok = await PostAsync(client, "/api/v1/reports", new ReportRequest("broken_link", "download", 42, $"The link is dead {t}", "x@example.com"));
        Assert.Equal(HttpStatusCode.Accepted, ok.StatusCode);
        var resp = JsonSerializer.Deserialize<ReportResponse>(await ok.Content.ReadAsStringAsync(), Json)!;
        Assert.Equal("Open", resp.State);
        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
        {
            var row = await c.QuerySingleAsync<(string Kind, string TargetType, long TargetId, string Message, string? ReporterHash)>(
                "SELECT Kind, TargetType, TargetId, Message, ReporterHash FROM Reports WHERE Id = @id", new { id = resp.Id });
            Assert.Equal(("broken_link", "download", 42L), (row.Kind, row.TargetType, row.TargetId));
            Assert.Equal($"The link is dead {t}", row.Message);
            Assert.Matches("^[0-9a-f]{64}$", row.ReporterHash);
        }

        foreach (var bad in new[]
                 {
                     new ReportRequest("spam", "application", 1, "Long enough message here", null),
                     new ReportRequest("abuse", "user", 1, "Long enough message here", null),
                     new ReportRequest("abuse", "application", 1, "short", null),
                     new ReportRequest("abuse", "application", -1, "Long enough message here", null),
                 })
            Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(client, "/api/v1/reports", bad)).StatusCode);

        Assert.Equal(1, await Count("SELECT COUNT(*) FROM Reports WHERE Message LIKE CONCAT('%', @t, '%')", new { t }));
    }

    [MySqlFact]
    public async Task Report_message_length_is_bounded()
    {
        using var factory = new HostFactory(db);
        using var client = factory.CreateClient();
        Assert.Equal(HttpStatusCode.BadRequest,
            (await PostAsync(client, "/api/v1/reports", new ReportRequest("other", "source", 1, new string('x', 4001), null))).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted,
            (await PostAsync(client, "/api/v1/reports", new ReportRequest("Takedown", "Application", 7, new string('y', 4000), null))).StatusCode);
        // targetId is optional (nullable in the contract and the table).
        Assert.Equal(HttpStatusCode.Accepted,
            (await PostAsync(client, "/api/v1/reports", new ReportRequest("other", "application", null, "Generic correction request", null))).StatusCode);
    }

    [MySqlFact]
    public async Task Status_statistics_publications_and_repositories()
    {
        using var factory = new HostFactory(db);
        using var client = factory.CreateClient();
        var t = Token();
        var src = await _seed.SourceAsync($"Status {t}", RightsState.Permitted);
        await _seed.ObserveAsync(src, Listing($"com.{t}.status", $"{t} Status"));
        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
            await c.ExecuteAsync("""
                INSERT INTO ScheduledJobs (JobType, EntityId, IdempotencyKey, State, Priority, DueAt, CreatedAt, UpdatedAt)
                VALUES ('FetchSource', @src, @key, 'Pending', 100, @due, UTC_TIMESTAMP(6), UTC_TIMESTAMP(6))
                """, new { src, key = $"status-test:{t}", due = DateTime.UtcNow.AddMinutes(-10) });

        var status = await GetAsync<StatusDto>(client, "/api/v1/status");
        Assert.Equal("ok", status.Database);
        Assert.True(status.QueueDepth >= 1);
        Assert.True(status.OldestJobAgeSeconds >= 590);
        Assert.True(status.SourcesActive >= 1);
        Assert.NotNull(status.CatalogDirtySince);

        var json = await client.GetAsync("/status.json");
        Assert.Equal(HttpStatusCode.OK, json.StatusCode);
        Assert.Equal("public, max-age=60", json.Headers.CacheControl?.ToString());
        var fromRoot = JsonSerializer.Deserialize<StatusDto>(await json.Content.ReadAsStringAsync(), Json)!;
        Assert.Equal(status.CatalogRevision, fromRoot.CatalogRevision);

        // Publish, then the current publication's files are listed with absolute URLs.
        // (Only the AltStore exporters exist in this module's build, so publish the two editions they serve.)
        var sp = factory.Services;
        var reader = sp.GetRequiredService<ICatalogReader>();
        var publisher = new PublicationService(reader, sp.GetRequiredService<ICatalogState>(), sp.GetRequiredService<IPublicationRepository>(),
            sp.GetRequiredService<IPublicationStore>(), sp.GetServices<ICatalogExporter>(), new TwoEditions(),
            sp.GetRequiredService<IOptions<PublicationOptions>>(), TimeProvider.System, NullLogger<PublicationService>.Instance);
        var outcome = await publisher.PublishAsync(CancellationToken.None, force: true);
        Assert.True(outcome.Published, outcome.Error);

        var repos = await GetAsync<List<RepositoryLinkDto>>(client, "/api/v1/repositories");
        var main = Assert.Single(repos, r => r.Key == "repo");
        Assert.Equal("https://hub.test/repo.json", main.Url);
        Assert.True(main.Entries >= 1);
        Assert.True(main.SizeBytes > 0);
        Assert.Contains(repos, r => r.Url == "https://hub.test/sources.json");
        Assert.Equal(repos.Select(r => r.Key).Order(StringComparer.Ordinal), repos.Select(r => r.Key));

        var pubs = await GetAsync<List<PublicationDto>>(client, "/api/v1/publications");
        Assert.Equal("Current", pubs[0].State);
        var after = await GetAsync<StatusDto>(client, "/status.json");
        Assert.Equal("ok", after.Status);
        Assert.Equal(pubs[0].Id, after.Publication!.Id);
        Assert.True(after.Publication.AgeSeconds >= 0);

        var stats = await GetAsync<StatisticsDto>(client, "/api/v1/statistics");
        Assert.Equal(pubs[0].CompletedAt, stats.LastPublicationAt);
        Assert.True(stats.Applications >= 1);
    }

    private sealed class TwoEditions : IEditionCatalog
    {
        public IReadOnlyList<EditionDefinition> Editions { get; } =
        [
            new("repo.json", "altstore", new ExportFilter { Key = "all" }),
            new("repo.games.json", "altstore", new ExportFilter { Key = "games", Categories = new HashSet<AppCategory> { AppCategory.Games } }),
        ];
    }

    private async Task<long> Count(string sql, object? args = null)
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        return await c.ExecuteScalarAsync<long>(sql, args);
    }

    private async Task<T?> Scalar<T>(string sql, object? args = null)
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        return await c.ExecuteScalarAsync<T>(sql, args);
    }
}
