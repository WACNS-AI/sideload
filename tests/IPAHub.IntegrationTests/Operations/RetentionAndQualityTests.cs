using Dapper;
using IPAHub.Domain;
using IPAHub.Host.Operations;
using IPAHub.Infrastructure.Operations;
using IPAHub.Infrastructure.Persistence;
using IPAHub.IntegrationTests.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace IPAHub.IntegrationTests.Operations;

/// <summary>Retention reads and deletes across whole tables, so it has its own database (class fixture) and one test.</summary>
public sealed class RetentionTests(MySqlFixture db) : IClassFixture<MySqlFixture>
{
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 15, 3, 0, 0, TimeSpan.Zero));

    private async Task<int> Count(string sql, object? p = null)
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        return await c.ExecuteScalarAsync<int>(sql, p);
    }

    private async Task Exec(string sql, object? p = null)
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        await c.ExecuteAsync(sql, p);
    }

    [MySqlFact]
    public async Task Retention_marks_absent_listings_and_prunes_in_batches()
    {
        var now = _clock.GetUtcNow();
        var src = await OpsTestData.SourceAsync(db.Db, now);
        var absentLong = await OpsTestData.ListingAsync(db.Db, src, now, absentSince: now.AddDays(-10));
        var absentPending = await OpsTestData.ListingAsync(db.Db, src, now, absentSince: now.AddDays(-10), eligibility: Eligibility.PendingReview);
        var absentShort = await OpsTestData.ListingAsync(db.Db, src, now, absentSince: now.AddDays(-2));
        var takenDown = await OpsTestData.ListingAsync(db.Db, src, now, absentSince: now.AddDays(-10), eligibility: Eligibility.TakenDown);
        var present = await OpsTestData.ListingAsync(db.Db, src, now);

        // Fetch history: X has 70 old rows (keep newest 50), Y has 10 old rows (keep all), Z has 60 recent + 30 old (old all go).
        var x = await OpsTestData.SourceAsync(db.Db, now);
        var y = await OpsTestData.SourceAsync(db.Db, now);
        var z = await OpsTestData.SourceAsync(db.Db, now);
        await OpsTestData.FetchAsync(db.Db, x, now.AddDays(-100), FetchOutcome.Changed, 70);
        await OpsTestData.FetchAsync(db.Db, y, now.AddDays(-100), FetchOutcome.Changed, 10);
        await OpsTestData.FetchAsync(db.Db, z, now.AddDays(-100), FetchOutcome.Changed, 30);
        await OpsTestData.FetchAsync(db.Db, z, now.AddDays(-10), FetchOutcome.Unchanged, 60);

        // Jobs and executions.
        foreach (var (key, state, age) in new[] { ("old-ok", "Succeeded", 8), ("old-cancel", "Cancelled", 9), ("old-dead", "Dead", 30), ("new-ok", "Succeeded", 2) })
            await Exec("""
                INSERT INTO ScheduledJobs (JobType, IdempotencyKey, State, DueAt, CreatedAt, UpdatedAt) VALUES ('Publish', @key, @state, @t, @t, @t)
                """, new { key = "ret-" + key, state, t = now.UtcDateTime.AddDays(-age) });
        // Cancelled recurring work (an operator's pause): kept while its source exists, so the cancel is not undone.
        var deletedSource = await OpsTestData.SourceAsync(db.Db, now);
        await Exec("DELETE FROM Sources WHERE Id = @deletedSource", new { deletedSource });
        foreach (var (type, entity, key) in new[] { ("FetchSource", (long?)src, $"fetch:{src}"), ("FetchSource", deletedSource, $"fetch:{deletedSource}"),
                     ("Publish", null, "publish"), ("Discovery", src, $"discover-from:{src}") })
            await Exec("""
                INSERT INTO ScheduledJobs (JobType, EntityId, IdempotencyKey, State, DueAt, CreatedAt, UpdatedAt) VALUES (@type, @entity, @key, 'Cancelled', @t, @t, @t)
                """, new { type, entity, key, t = now.UtcDateTime.AddDays(-40) });
        for (var i = 0; i < 12; i++)
            await Exec("""
                INSERT INTO JobExecutions (JobId, JobType, Attempt, StartedAt, WorkerId) VALUES (1, 'Publish', 1, @t, 'w')
                """, new { t = now.UtcDateTime.AddDays(i < 9 ? -40 : -5) });

        // Download checks and audit.
        var link = await OpsTestData.LinkAsync(db.Db, present, src, now);
        for (var i = 0; i < 8; i++)
            await Exec("INSERT INTO DownloadChecks (DownloadId, CheckedAt, Method, Result) VALUES (@link, @t, 'HEAD', 'Available')",
                new { link, t = now.UtcDateTime.AddDays(i < 6 ? -31 : -1) });
        await Exec("""
            INSERT INTO AuditLogs (At, ActorName, Action, TargetType) VALUES (@t, 'system', 'old.action', 'Test')
            """, new { t = now.UtcDateTime.AddYears(-3) });

        var revision = await OpsTestData.RevisionAsync(db.Db);
        var retention = new RetentionService(db.Db, new CatalogReader(db.Db, Options.Create(new CatalogOptions())),
            Options.Create(new RetentionOptions { BatchSize = 7 }), Options.Create(new CatalogOptions { AbsentGraceDays = 7 }), _clock,
            NullLogger<RetentionService>.Instance);
        var report = await retention.RunAsync(CancellationToken.None);

        async Task<string> EligibilityOf(long versionId)
        {
            await using var c = await db.Db.OpenAsync(CancellationToken.None);
            return await c.ExecuteScalarAsync<string>("SELECT Eligibility FROM VersionSources WHERE VersionId = @versionId", new { versionId }) ?? "";
        }

        Assert.Equal("Absent", await EligibilityOf(absentLong));
        Assert.Equal("Absent", await EligibilityOf(absentPending));
        Assert.Equal("Eligible", await EligibilityOf(absentShort));
        Assert.Equal("TakenDown", await EligibilityOf(takenDown)); // moderation is never undone
        Assert.Equal("Eligible", await EligibilityOf(present));
        Assert.Equal(2, report.ListingsMarkedAbsent);
        Assert.True(report.CatalogMarkedDirty);
        Assert.True(await OpsTestData.RevisionAsync(db.Db) > revision);
        Assert.Equal(1, await Count("SELECT COUNT(*) FROM VersionSources WHERE VersionId = @absentLong", new { absentLong })); // row kept

        Assert.Equal(50, await Count("SELECT COUNT(*) FROM SourceFetchHistory WHERE SourceId = @x", new { x }));
        Assert.Equal(10, await Count("SELECT COUNT(*) FROM SourceFetchHistory WHERE SourceId = @y", new { y }));
        Assert.Equal(60, await Count("SELECT COUNT(*) FROM SourceFetchHistory WHERE SourceId = @z", new { z }));
        // The 50 kept for X are its newest: rows 20..69 of 0..69 (one second apart).
        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
            Assert.Equal(now.UtcDateTime.AddDays(-100).AddSeconds(20),
                await c.ExecuteScalarAsync<DateTime>("SELECT MIN(StartedAt) FROM SourceFetchHistory WHERE SourceId = @x", new { x }));
        Assert.Equal(50, report.FetchHistoryDeleted);

        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
            Assert.Equal(["ret-new-ok", "ret-old-dead"],
                (await c.QueryAsync<string>("SELECT IdempotencyKey FROM ScheduledJobs WHERE IdempotencyKey LIKE 'ret-%' ORDER BY IdempotencyKey")).ToArray());
        // Regression: Cancelled "fetch:{id}" and "publish" rows were deleted after FinishedJobDays, so fetching or publication
        // resumed by itself a week after an operator cancelled it. A cancelled one-off job and the fetch job of a deleted
        // source still go.
        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
            Assert.Equal(new[] { $"fetch:{src}", "publish" }.Order(StringComparer.Ordinal),
                (await c.QueryAsync<string>("SELECT IdempotencyKey FROM ScheduledJobs WHERE State = 'Cancelled'")).Order(StringComparer.Ordinal));
        Assert.Equal(4, report.FinishedJobsDeleted); // ret-old-ok, ret-old-cancel, the deleted source's fetch, discover-from
        Assert.Equal(3, await Count("SELECT COUNT(*) FROM JobExecutions WHERE JobId = 1"));
        Assert.Equal(9, report.JobExecutionsDeleted); // more than one batch of 7
        Assert.Equal(2, await Count("SELECT COUNT(*) FROM DownloadChecks WHERE DownloadId = @link", new { link }));
        Assert.Equal(1, await Count("SELECT COUNT(*) FROM AuditLogs WHERE Action = 'old.action'"));

        // Running again changes nothing and does not mark the catalog dirty.
        var revision2 = await OpsTestData.RevisionAsync(db.Db);
        var second = await retention.RunAsync(CancellationToken.None);
        Assert.Equal(new RetentionReport(0, 0, 0, 0, 0, 0, false), second);
        Assert.Equal(revision2, await OpsTestData.RevisionAsync(db.Db));
    }

    [MySqlFact]
    public async Task Daily_retention_job_is_enqueued_once_per_day()
    {
        var store = new OperationsStore(db.Db, new ConfigurationBuilder().Build());
        var queue = new JobQueue(db.Db);
        var now = _clock.GetUtcNow().AddDays(30);
        await new RetentionScheduleTask(queue, store).TickAsync(now, CancellationToken.None);
        var key = OperationsKeys.Retention(now);
        Assert.Equal("retention:20270114", key);
        var job = (await store.FindJobsAsync([key], CancellationToken.None))[key];

        var claimed = await queue.ClaimAsync("w", [JobType.Retention], 10, TimeSpan.FromMinutes(5), now, CancellationToken.None);
        await queue.CompleteAsync(claimed.Single(j => j.IdempotencyKey == key).Id, "w", now, CancellationToken.None);

        // Later the same day a fresh task instance (e.g. after a restart) does not re-arm the finished job.
        await new RetentionScheduleTask(queue, store).TickAsync(now.AddHours(5), CancellationToken.None);
        Assert.Equal(JobState.Succeeded, (await store.FindJobsAsync([key], CancellationToken.None))[key].State);
        Assert.Equal(JobState.Pending, job.State);

        await new RetentionScheduleTask(queue, store).TickAsync(now.AddDays(1), CancellationToken.None);
        Assert.True(await store.JobExistsAsync(OperationsKeys.Retention(now.AddDays(1)), CancellationToken.None));
    }
}

/// <summary>Quality scoring reads every approved source, so it has its own database.</summary>
public sealed class QualityTests(MySqlFixture db) : IClassFixture<MySqlFixture>
{
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero));

    [MySqlFact]
    public async Task Quality_scores_are_written_from_observations()
    {
        var now = _clock.GetUtcNow();
        var src = await OpsTestData.SourceAsync(db.Db, now, lastSuccess: now.AddHours(-2));
        await OpsTestData.FetchAsync(db.Db, src, now.AddDays(-1), FetchOutcome.Changed, 4);
        await OpsTestData.FetchAsync(db.Db, src, now.AddDays(-2), FetchOutcome.Unchanged, 2);
        await OpsTestData.FetchAsync(db.Db, src, now.AddDays(-3), FetchOutcome.NotModified, 2);
        await OpsTestData.FetchAsync(db.Db, src, now.AddDays(-4), FetchOutcome.Rejected);
        await OpsTestData.FetchAsync(db.Db, src, now.AddDays(-5), FetchOutcome.TransientFailure);
        await OpsTestData.FetchAsync(db.Db, src, now.AddDays(-20), FetchOutcome.PermanentFailure, 5); // outside the window

        var complete = await OpsTestData.ListingAsync(db.Db, src, now, complete: true);
        var partial = await OpsTestData.ListingAsync(db.Db, src, now, complete: false);
        await OpsTestData.ListingAsync(db.Db, src, now, complete: false, absentSince: now.AddDays(-1)); // not current: ignored
        await OpsTestData.LinkAsync(db.Db, complete, src, now, LinkState.Available, lastCheckedAt: now);
        await OpsTestData.LinkAsync(db.Db, complete, src, now, LinkState.Available, lastCheckedAt: now);
        await OpsTestData.LinkAsync(db.Db, partial, src, now, LinkState.Available, lastCheckedAt: now);
        await OpsTestData.LinkAsync(db.Db, partial, src, now, LinkState.Expired, lastCheckedAt: now);
        await OpsTestData.LinkAsync(db.Db, partial, src, now, LinkState.Unknown); // never checked

        var few = await OpsTestData.SourceAsync(db.Db, now, lastSuccess: now);
        await OpsTestData.FetchAsync(db.Db, few, now.AddHours(-1), FetchOutcome.Changed, 2);

        var revision = await OpsTestData.RevisionAsync(db.Db);
        var result = await new QualityService(db.Db, new CatalogReader(db.Db, Options.Create(new CatalogOptions())), _clock,
            NullLogger<QualityService>.Instance).RunAsync(CancellationToken.None);
        Assert.Equal(2, result.Sources);

        var expected = QualityScore.Compute(new QualityInputs(80, 100, 85.7, 75, 50, 10));
        Assert.Equal(82.1, expected.Score);
        Dictionary<long, (long Id, decimal? Score, int Samples)> rows;
        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
            rows = (await c.QueryAsync<(long Id, decimal? Score, int Samples)>(
                "SELECT Id, QualityScore, QualitySamples FROM Sources WHERE Id IN @ids", new { ids = new[] { src, few } })).ToDictionary(r => r.Id);
        Assert.Equal(82.1m, rows[src].Score);
        Assert.Equal(10, rows[src].Samples);
        Assert.Null(rows[few].Score); // too few samples: unknown, not a number
        Assert.Equal(2, rows[few].Samples);

        // A band moved (unknown → good) for a publishable source, so exports are refreshed.
        Assert.True(result.CatalogMarkedDirty);
        Assert.True(await OpsTestData.RevisionAsync(db.Db) > revision);

        // Same observations an hour later: same scores, no new dirty mark.
        _clock.Advance(TimeSpan.FromHours(1));
        var again = await new QualityService(db.Db, new CatalogReader(db.Db, Options.Create(new CatalogOptions())), _clock,
            NullLogger<QualityService>.Instance).RunAsync(CancellationToken.None);
        Assert.False(again.CatalogMarkedDirty);
    }
}
