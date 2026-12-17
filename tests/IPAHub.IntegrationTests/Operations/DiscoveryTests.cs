using System.Text.Json;
using Dapper;
using IPAHub.Application.Ingestion;
using IPAHub.Application.Ports;
using IPAHub.Application.Sources;
using IPAHub.Application.Sources.Adapters;
using IPAHub.Domain;
using IPAHub.Host.Operations;
using IPAHub.Infrastructure.Http;
using IPAHub.Infrastructure.Operations;
using IPAHub.Infrastructure.Persistence;
using IPAHub.Infrastructure.Storage;
using IPAHub.IntegrationTests.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace IPAHub.IntegrationTests.Operations;

/// <summary>Discovery from snapshots, candidate validation and the discovery schedule, against real MySQL.</summary>
public sealed class DiscoveryTests(MySqlFixture db) : IClassFixture<MySqlFixture>, IDisposable
{
    private readonly string _storage = Path.Combine(Path.GetTempPath(), "ipahub-ops-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 10, 1, 0, 0, TimeSpan.Zero));
    private readonly FakeFetcher _fetcher = new();

    public void Dispose()
    {
        try { Directory.Delete(_storage, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private FileSnapshotStore Snapshots() => new(Options.Create(new StorageOptions { Root = _storage }), db.Db);

    private DiscoveryService Service(DiscoveryOptions? options = null) => new(
        db.Db, new SourceRepository(db.Db), Snapshots(), _fetcher, new AdapterRegistry([new AltStoreAdapter()]), new AuditLog(db.Db),
        Options.Create(options ?? new DiscoveryOptions()), Options.Create(new IngestionOptions()), Options.Create(new FetcherOptions()), _clock,
        NullLogger<DiscoveryService>.Instance);

    private static string Doc(string name, IEnumerable<object>? linked = null, int apps = 1) => JsonSerializer.Serialize(new
    {
        name,
        identifier = "com.fixture." + Guid.NewGuid().ToString("N")[..6],
        apps = Enumerable.Range(0, apps).Select(i => new
        {
            name = "SecretAppName" + i,
            bundleIdentifier = $"com.fixture.app{i}",
            developerName = "Dev",
            versions = new[] { new { version = "1.0", date = "2026-11-20", downloadURL = $"https://dl.example.com/{i}.ipa", size = 1000 } },
        }),
        sources = linked ?? [],
    });

    private async Task SaveSnapshotAsync(long sourceId, string json)
    {
        var body = OpsTestData.Utf8(json);
        await Snapshots().SaveAsync(sourceId, Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(body)), body, CancellationToken.None);
    }

    private async Task<List<(long Id, string Url, string State, long? FromId)>> CandidatesFromAsync(long sourceId)
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        return (await c.QueryAsync<(long, string, string, long?)>(
            "SELECT Id, Url, State, DiscoveredFromSourceId FROM DiscoveryCandidates WHERE DiscoveredFromSourceId = @sourceId ORDER BY Id",
            new { sourceId })).ToList();
    }

    [MySqlFact]
    public async Task Discovery_from_snapshot_creates_candidates_without_cycles_or_duplicates()
    {
        var now = _clock.GetUtcNow();
        var parentUrl = OpsTestData.UniqueUrl("agg.example.com");
        var parent = await OpsTestData.SourceAsync(db.Db, now, parentUrl);
        var selfUrl = OpsTestData.UniqueUrl("child.example.com");
        var self = await OpsTestData.SourceAsync(db.Db, now, selfUrl, parentId: parent);
        var knownSourceUrl = OpsTestData.UniqueUrl("known.example.com");
        await OpsTestData.SourceAsync(db.Db, now, knownSourceUrl);
        var knownCandidateUrl = OpsTestData.UniqueUrl("cand.example.com");
        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
            await c.ExecuteAsync("""
                INSERT INTO DiscoveryCandidates (Url, UrlHash, State, FirstSeenAt, LastSeenAt) VALUES (@u, @h, 'PendingReview', @t, @t)
                """, new { u = knownCandidateUrl, h = UrlCanonicalizer.Hash(knownCandidateUrl), t = now.UtcDateTime.AddDays(-1) });

        var e = OpsTestData.UniqueUrl("new.example.com");
        var f = OpsTestData.UniqueUrl("other.example.com");
        await SaveSnapshotAsync(self, Doc("Child", [
            parentUrl, // ancestor: cycle
            selfUrl, // itself
            knownSourceUrl,
            new { url = knownCandidateUrl },
            e,
            e.Replace("https://new.example.com", "HTTPS://NEW.EXAMPLE.COM:443", StringComparison.Ordinal), // same canonical URL
            new { url = f },
            "http://insecure.example.com/repo.json",
            "not a url",
        ]));

        var run = await Service().DiscoverFromSourceAsync(self, CancellationToken.None);
        Assert.Equal(2, run.Inserted);
        Assert.Equal(2, run.AlreadyKnown);

        var created = await CandidatesFromAsync(self);
        Assert.Equal([e, f], created.Select(x => x.Url).ToArray());
        Assert.All(created, x => Assert.Equal("Discovered", x.State));
        Assert.Equal(run.NewCandidateIds.Order(), created.Select(x => x.Id).Order());

        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
        {
            Assert.Equal(selfUrl, await c.ExecuteScalarAsync<string>(
                "SELECT DiscoveredFrom FROM DiscoveryCandidates WHERE Id = @id", new { id = created[0].Id }));
            // The already-known candidate was seen again.
            Assert.Equal(now.UtcDateTime, await c.ExecuteScalarAsync<DateTime>(
                "SELECT LastSeenAt FROM DiscoveryCandidates WHERE UrlHash = @h", new { h = UrlCanonicalizer.Hash(knownCandidateUrl) }));
            Assert.Equal(0, await c.ExecuteScalarAsync<int>(
                "SELECT COUNT(*) FROM DiscoveryCandidates WHERE UrlHash IN @h", new { h = new[] { UrlCanonicalizer.Hash(parentUrl), UrlCanonicalizer.Hash(selfUrl) } }));
        }

        // Idempotent: a second run adds nothing.
        var again = await Service().DiscoverFromSourceAsync(self, CancellationToken.None);
        Assert.Equal(0, again.Inserted);
        Assert.Equal(2, (await CandidatesFromAsync(self)).Count);
    }

    [MySqlFact]
    public async Task Discovery_caps_new_candidates_per_run_and_ignores_sources_without_snapshot()
    {
        var now = _clock.GetUtcNow();
        var src = await OpsTestData.SourceAsync(db.Db, now);
        Assert.Equal(0, (await Service().DiscoverFromSourceAsync(src, CancellationToken.None)).Inserted);

        await SaveSnapshotAsync(src, Doc("Agg", Enumerable.Range(0, 5).Select(_ => (object)OpsTestData.UniqueUrl("many.example.com"))));
        var run = await Service(new DiscoveryOptions { MaxCandidatesPerRun = 3 }).DiscoverFromSourceAsync(src, CancellationToken.None);
        Assert.Equal(3, run.Inserted);
        Assert.Equal(3, (await CandidatesFromAsync(src)).Count);
        // The rest arrive on the next run.
        Assert.Equal(2, (await Service(new DiscoveryOptions { MaxCandidatesPerRun = 3 }).DiscoverFromSourceAsync(src, CancellationToken.None)).Inserted);
    }

    private async Task<long> CandidateAsync(string url, long? fromSourceId = null)
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        return await c.ExecuteScalarAsync<long>("""
            INSERT INTO DiscoveryCandidates (Url, UrlHash, DiscoveredFromSourceId, DiscoveredFrom, State, FirstSeenAt, LastSeenAt)
            VALUES (@url, @hash, @fromSourceId, 'https://agg.example.com/x.json', 'Discovered', @t, @t);
            SELECT LAST_INSERT_ID();
            """, new { url, hash = UrlCanonicalizer.Hash(url), fromSourceId, t = _clock.GetUtcNow().UtcDateTime });
    }

    private sealed class CandidateRow
    {
        public string State { get; set; } = "";
        public string? DetectedFormat { get; set; }
        public string? DetectedName { get; set; }
        public int? DetectedEntryCount { get; set; }
        public string? Evidence { get; set; }
        public long? ApprovedSourceId { get; set; }
    }

    private async Task<CandidateRow> LoadCandidateAsync(long id)
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        return await c.QuerySingleAsync<CandidateRow>(
            "SELECT State, DetectedFormat, DetectedName, DetectedEntryCount, Evidence, ApprovedSourceId FROM DiscoveryCandidates WHERE Id = @id", new { id });
    }

    [MySqlFact]
    public async Task Valid_candidate_goes_to_review_with_evidence_but_no_raw_content()
    {
        var id = await CandidateAsync(OpsTestData.UniqueUrl("valid.example.com"));
        _fetcher.Get = _ => FakeFetcher.Ok(Doc("Valid Repo", apps: 3));

        var r = await Service().ValidateCandidateAsync(id, 1, 3, CancellationToken.None);
        Assert.Equal(CandidateValidationOutcome.PendingReview, r.Outcome);

        var row = await LoadCandidateAsync(id);
        Assert.Equal("PendingReview", row.State);
        Assert.Equal("AltStore", row.DetectedFormat);
        Assert.Equal("Valid Repo", row.DetectedName);
        Assert.Equal(3, row.DetectedEntryCount);
        using var evidence = JsonDocument.Parse(row.Evidence!);
        Assert.Equal(3, evidence.RootElement.GetProperty("entries").GetInt32());
        Assert.Equal(200, evidence.RootElement.GetProperty("httpStatus").GetInt32());
        Assert.DoesNotContain("SecretAppName", row.Evidence, StringComparison.Ordinal);
        Assert.Null(row.ApprovedSourceId);

        // Already reviewed: a repeated job does nothing.
        Assert.Equal(CandidateValidationOutcome.NotApplicable, (await Service().ValidateCandidateAsync(id, 1, 3, CancellationToken.None)).Outcome);
    }

    [MySqlFact]
    public async Task Unreachable_or_unparseable_candidates_are_rejected_with_evidence()
    {
        var gone = await CandidateAsync(OpsTestData.UniqueUrl("gone.example.com"));
        _fetcher.Get = _ => FakeFetcher.Fail("http_404", permanent: true, 404);
        Assert.Equal(CandidateValidationOutcome.Rejected, (await Service().ValidateCandidateAsync(gone, 1, 3, CancellationToken.None)).Outcome);
        var row = await LoadCandidateAsync(gone);
        Assert.Equal("Rejected", row.State);
        Assert.Contains("http_404", row.Evidence, StringComparison.Ordinal);

        var flaky = await CandidateAsync(OpsTestData.UniqueUrl("flaky.example.com"));
        _fetcher.Get = _ => FakeFetcher.Fail("timeout", permanent: false);
        Assert.Equal(CandidateValidationOutcome.RetryLater, (await Service().ValidateCandidateAsync(flaky, 1, 3, CancellationToken.None)).Outcome);
        Assert.Equal("Discovered", (await LoadCandidateAsync(flaky)).State);
        Assert.Equal(CandidateValidationOutcome.Rejected, (await Service().ValidateCandidateAsync(flaky, 3, 3, CancellationToken.None)).Outcome);
        Assert.Contains("unreachable", (await LoadCandidateAsync(flaky)).Evidence, StringComparison.Ordinal);

        var junk = await CandidateAsync(OpsTestData.UniqueUrl("junk.example.com"));
        _fetcher.Get = _ => FakeFetcher.Ok("{ not json");
        Assert.Equal("invalid_json", (await Service().ValidateCandidateAsync(junk, 1, 3, CancellationToken.None)).Code);
        Assert.Equal("Rejected", (await LoadCandidateAsync(junk)).State);

        var other = await CandidateAsync(OpsTestData.UniqueUrl("other-format.example.com"));
        _fetcher.Get = _ => FakeFetcher.Ok("{\"hello\":\"world\"}");
        Assert.Equal("unsupported_format", (await Service().ValidateCandidateAsync(other, 1, 3, CancellationToken.None)).Code);
    }

    [MySqlFact]
    public async Task Auto_approval_only_for_allowlisted_hosts_and_with_rights_unknown()
    {
        var now = _clock.GetUtcNow();
        var parent = await OpsTestData.SourceAsync(db.Db, now);
        var url = OpsTestData.UniqueUrl("trusted.example.org");
        var id = await CandidateAsync(url, parent);
        _fetcher.Get = _ => FakeFetcher.Ok(Doc("Trusted"));

        var r = await Service(new DiscoveryOptions { AutoApproveHosts = ["TRUSTED.example.org"] }).ValidateCandidateAsync(id, 1, 3, CancellationToken.None);
        Assert.Equal(CandidateValidationOutcome.AutoApproved, r.Outcome);
        var source = await new SourceRepository(db.Db).GetAsync(r.SourceId!.Value, CancellationToken.None);
        Assert.NotNull(source);
        Assert.Equal(url, source.CanonicalUrl);
        Assert.Equal(RightsState.Unknown, source.RightsState); // nothing publishes until a human sets rights
        Assert.Equal(SourceStatus.Active, source.Status);
        Assert.Equal(parent, source.ParentSourceId);
        Assert.False(PublicationPolicy.SourceIsPublishable(source.Status, source.TrustState, source.RightsState));
        var row = await LoadCandidateAsync(id);
        Assert.Equal("Approved", row.State);
        Assert.Equal(source.Id, row.ApprovedSourceId);

        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
            Assert.Equal(1, await c.ExecuteScalarAsync<int>(
                "SELECT COUNT(*) FROM AuditLogs WHERE Action = 'discovery.auto_approve' AND TargetId = @t", new { t = source.Id.ToString() }));

        // Same host but not allowlisted elsewhere: review.
        var other = await CandidateAsync(OpsTestData.UniqueUrl("untrusted.example.org"));
        var r2 = await Service(new DiscoveryOptions { AutoApproveHosts = ["trusted.example.org"] }).ValidateCandidateAsync(other, 1, 3, CancellationToken.None);
        Assert.Equal(CandidateValidationOutcome.PendingReview, r2.Outcome);
    }

    /// <summary>Regression: an admin rejection made while the candidate was being fetched was overridden by auto-approval,
    /// creating an Active, polled source from a rejected URL.</summary>
    [MySqlFact]
    public async Task Auto_approval_does_not_override_a_rejection_made_during_validation()
    {
        var url = OpsTestData.UniqueUrl("trusted-race.example.org");
        var id = await CandidateAsync(url);
        _fetcher.Get = _ =>
        {
            // The admin rejects while the fetch is in flight (the candidate is Validating, which is reviewable).
            using var c = new MySqlConnector.MySqlConnection(db.ConnectionString);
            c.Open();
            Assert.Equal("Validating", c.ExecuteScalar<string>("SELECT State FROM DiscoveryCandidates WHERE Id = @id", new { id }));
            c.Execute("UPDATE DiscoveryCandidates SET State = 'Rejected', ReviewNote = 'not wanted' WHERE Id = @id", new { id });
            return FakeFetcher.Ok(Doc("Trusted race"));
        };

        var r = await Service(new DiscoveryOptions { AutoApproveHosts = ["trusted-race.example.org"] }).ValidateCandidateAsync(id, 1, 3, CancellationToken.None);
        Assert.Equal(CandidateValidationOutcome.NotApplicable, r.Outcome);
        Assert.Equal("already_rejected", r.Code);
        Assert.Null(r.SourceId);

        var row = await LoadCandidateAsync(id);
        Assert.Equal("Rejected", row.State);
        Assert.Null(row.ApprovedSourceId);
        await using var conn = await db.Db.OpenAsync(CancellationToken.None);
        Assert.Equal(0, await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM Sources WHERE UrlHash = @h", new { h = UrlCanonicalizer.Hash(url) }));
        Assert.Equal(0, await conn.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM AuditLogs WHERE Action = 'discovery.auto_approve' AND JSON_EXTRACT(AfterJson, '$.candidateId') = @id", new { id }));
    }

    [MySqlFact]
    public async Task Auto_approval_of_a_url_that_became_a_source_is_a_duplicate()
    {
        var url = OpsTestData.UniqueUrl("trusted-dup.example.org");
        var id = await CandidateAsync(url);
        long sourceId = 0;
        _fetcher.Get = _ =>
        {
            sourceId = OpsTestData.SourceAsync(db.Db, _clock.GetUtcNow(), url).GetAwaiter().GetResult();
            return FakeFetcher.Ok(Doc("Trusted dup"));
        };

        var r = await Service(new DiscoveryOptions { AutoApproveHosts = ["trusted-dup.example.org"] }).ValidateCandidateAsync(id, 1, 3, CancellationToken.None);
        Assert.Equal(CandidateValidationOutcome.Duplicate, r.Outcome);
        Assert.Equal(sourceId, r.SourceId);
        Assert.Equal("Duplicate", (await LoadCandidateAsync(id)).State);
    }

    [MySqlFact]
    public async Task Candidate_that_is_already_a_source_is_a_duplicate()
    {
        var url = OpsTestData.UniqueUrl("dup.example.com");
        var src = await OpsTestData.SourceAsync(db.Db, _clock.GetUtcNow(), url);
        var id = await CandidateAsync(url);
        var r = await Service().ValidateCandidateAsync(id, 1, 3, CancellationToken.None);
        Assert.Equal(CandidateValidationOutcome.Duplicate, r.Outcome);
        Assert.Equal(src, r.SourceId);
        Assert.Equal(0, _fetcher.Gets);
    }

    [MySqlFact]
    public async Task Schedule_enqueues_once_per_window_and_rearms_in_the_next()
    {
        var now = _clock.GetUtcNow();
        var src = await OpsTestData.SourceAsync(db.Db, now);
        var cand = await CandidateAsync(OpsTestData.UniqueUrl("sched.example.com"));
        var queue = new JobQueue(db.Db);
        var store = new OperationsStore(db.Db, new ConfigurationBuilder().Build());
        var task = new DiscoveryScheduleTask(db.Db, queue, store, new FakeDisk(40), Options.Create(new DiscoveryOptions()));

        await task.TickAsync(now, CancellationToken.None);
        var jobs = await store.FindJobsAsync([OperationsKeys.DiscoverFrom(src), OperationsKeys.Candidate(cand)], CancellationToken.None);
        Assert.Equal(JobState.Pending, jobs[OperationsKeys.DiscoverFrom(src)].State);
        Assert.Equal(JobState.Pending, jobs[OperationsKeys.Candidate(cand)].State);
        // Staggered by id within the 6-hour window that started at 00:00.
        Assert.Equal(new DateTimeOffset(2026, 12, 10, 0, 0, 0, TimeSpan.Zero).AddMinutes(src % 360), jobs[OperationsKeys.DiscoverFrom(src)].DueAt);

        // Run both jobs to completion.
        var claimed = await queue.ClaimAsync("w", [JobType.Discovery], 1000, TimeSpan.FromMinutes(5), now.AddHours(6), CancellationToken.None);
        foreach (var j in claimed.Where(j => j.EntityId == src || j.EntityId == cand))
            await queue.CompleteAsync(j.Id, "w", now, CancellationToken.None);

        // Later in the same window: nothing is re-armed.
        await task.TickAsync(now.AddHours(2), CancellationToken.None);
        jobs = await store.FindJobsAsync([OperationsKeys.DiscoverFrom(src), OperationsKeys.Candidate(cand)], CancellationToken.None);
        Assert.Equal(JobState.Succeeded, jobs[OperationsKeys.DiscoverFrom(src)].State);
        Assert.Equal(JobState.Succeeded, jobs[OperationsKeys.Candidate(cand)].State);

        // Next window: discovery runs again; the candidate (still Discovered) is retried.
        await task.TickAsync(now.AddHours(6), CancellationToken.None);
        jobs = await store.FindJobsAsync([OperationsKeys.DiscoverFrom(src), OperationsKeys.Candidate(cand)], CancellationToken.None);
        Assert.Equal(JobState.Pending, jobs[OperationsKeys.DiscoverFrom(src)].State);
        Assert.Equal(JobState.Pending, jobs[OperationsKeys.Candidate(cand)].State);
    }

    [MySqlFact]
    public async Task Schedule_pauses_under_disk_pressure()
    {
        var now = _clock.GetUtcNow().AddDays(3);
        var src = await OpsTestData.SourceAsync(db.Db, now);
        var store = new OperationsStore(db.Db, new ConfigurationBuilder().Build());
        var task = new DiscoveryScheduleTask(db.Db, new JobQueue(db.Db), store, new FakeDisk(90), Options.Create(new DiscoveryOptions()));
        await task.TickAsync(now, CancellationToken.None);
        Assert.False(await store.JobExistsAsync(OperationsKeys.DiscoverFrom(src), CancellationToken.None));
    }

    private DiscoveryJobHandler Handler(JobQueue queue, double diskPercent) => new(Service(), queue, new FakeDisk(diskPercent),
        Options.Create(new DiscoveryOptions()), _clock, NullLogger<DiscoveryJobHandler>.Instance);

    [MySqlFact]
    public async Task Job_handler_dispatches_on_the_key_fans_out_candidates_and_pauses_on_disk_pressure()
    {
        var now = _clock.GetUtcNow();
        var queue = new JobQueue(db.Db);
        var store = new OperationsStore(db.Db, new ConfigurationBuilder().Build());
        var src = await OpsTestData.SourceAsync(db.Db, now);
        var linkedA = OpsTestData.UniqueUrl("fan-a.example.com");
        var linkedB = OpsTestData.UniqueUrl("fan-b.example.com");
        await SaveSnapshotAsync(src, Doc("Fan", [linkedA, linkedB]));

        // Disk at 90 %: a successful no-op (no retry, so the job never goes Dead), nothing discovered.
        var paused = await Handler(queue, 90).HandleAsync(
            new JobRecord(1, JobType.Discovery, src, OperationsKeys.DiscoverFrom(src), 1, 5, null, null, now), CancellationToken.None);
        Assert.True(paused.Success);
        Assert.Empty(await CandidatesFromAsync(src));

        // "discover-from:" reads the snapshot and enqueues one validation job per new candidate.
        var run = await Handler(queue, 40).HandleAsync(
            new JobRecord(2, JobType.Discovery, src, OperationsKeys.DiscoverFrom(src), 1, 5, null, null, now), CancellationToken.None);
        Assert.True(run.Success);
        var created = await CandidatesFromAsync(src);
        Assert.Equal(2, created.Count);
        var jobs = await store.FindJobsAsync(created.Select(c => OperationsKeys.Candidate(c.Id)).ToList(), CancellationToken.None);
        Assert.Equal(2, jobs.Count);
        Assert.All(jobs.Values, j => Assert.Equal(JobState.Pending, j.State));

        // "candidate:" validates; a valid document goes to review.
        _fetcher.Get = _ => FakeFetcher.Ok(Doc("Fanned"));
        var first = created[0].Id;
        Assert.True((await Handler(queue, 40).HandleAsync(
            new JobRecord(3, JobType.Discovery, first, OperationsKeys.Candidate(first), 1, 5, null, null, now), CancellationToken.None)).Success);
        Assert.Equal("PendingReview", (await LoadCandidateAsync(first)).State);

        // A transient failure asks the worker to retry later, before the job's own attempts run out.
        _fetcher.Get = _ => FakeFetcher.Fail("timeout", permanent: false);
        var second = created[1].Id;
        var retry = await Handler(queue, 40).HandleAsync(
            new JobRecord(4, JobType.Discovery, second, OperationsKeys.Candidate(second), 1, 5, null, null, now), CancellationToken.None);
        Assert.False(retry.Success);
        Assert.Equal(now.AddMinutes(30), retry.RetryAt);
        var last = await Handler(queue, 40).HandleAsync(
            new JobRecord(5, JobType.Discovery, second, OperationsKeys.Candidate(second), 3, 5, null, null, now), CancellationToken.None);
        Assert.True(last.Success); // the candidate is rejected; the job itself completes
        Assert.Equal("Rejected", (await LoadCandidateAsync(second)).State);

        // Unknown key shape: dead, not retried forever.
        var bogus = await Handler(queue, 40).HandleAsync(
            new JobRecord(6, JobType.Discovery, src, "something-else:1", 1, 5, null, null, now), CancellationToken.None);
        Assert.False(bogus.Success);
        Assert.Null(bogus.RetryAt);
    }
}
