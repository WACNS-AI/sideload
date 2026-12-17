using Dapper;
using IPAHub.Application.Ports;
using IPAHub.Application.Publication;
using IPAHub.Domain;
using IPAHub.Host.Workers;
using IPAHub.Infrastructure.Admin;
using IPAHub.Infrastructure.Persistence;
using IPAHub.IntegrationTests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace IPAHub.IntegrationTests.Workers;

/// <summary>
/// The scheduler re-enqueues due sources and a dirty catalog every tick. A fetch or publish job that keeps failing must
/// keep its retry backoff and, once Dead, stay Dead; an operator's cancel must stick (spec §6).
/// </summary>
public sealed class SchedulerReenqueueTests(MySqlFixture db) : IClassFixture<MySqlFixture>
{
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 17, 10, 0, 0, TimeSpan.Zero));

    /// <summary>A source that is always due: ingestion threw before it could advance NextRunAt.</summary>
    private sealed class AlwaysDueSources(long id, DateTimeOffset dueAt) : ISourceRepository
    {
        public Task<IReadOnlyList<(long Id, DateTimeOffset DueAt)>> ListDueAsync(DateTimeOffset now, int max, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<(long Id, DateTimeOffset DueAt)>>([(id, dueAt)]);

        public Task<SourceRecord?> GetAsync(long sourceId, CancellationToken ct) => throw new NotSupportedException();
        public Task<SourceRecord?> FindByUrlHashAsync(string urlHash, CancellationToken ct) => throw new NotSupportedException();
        public Task<long> InsertAsync(SourceRecord source, CancellationToken ct) => throw new NotSupportedException();
        public Task ApplyFetchAsync(SourceFetchUpdate update, FetchHistoryRecord history, CancellationToken ct) => throw new NotSupportedException();
        public Task<int> CountChangesAsync(long sourceId, TimeSpan window, DateTimeOffset now, CancellationToken ct) => throw new NotSupportedException();
    }

    /// <summary>A catalog that has been dirty for a long time (a publication that keeps failing never clears it).</summary>
    private sealed class DirtyCatalog(DateTimeOffset since) : ICatalogState
    {
        public Task<(long Revision, DateTimeOffset? DirtySince)> GetAsync(CancellationToken ct) => Task.FromResult<(long, DateTimeOffset?)>((5, since));
        public Task MarkDirtyAsync(DateTimeOffset now, CancellationToken ct) => Task.CompletedTask;
        public Task ClearDirtyAsync(long publishedRevision, CancellationToken ct) => Task.CompletedTask;
    }

    private SchedulerService Scheduler(long sourceId) => new(
        new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
        new JobQueue(db.Db),
        new AlwaysDueSources(sourceId, _clock.GetUtcNow().AddHours(-1)),
        new DirtyCatalog(_clock.GetUtcNow().AddHours(-1)),
        Options.Create(new WorkerOptions()),
        Options.Create(new PublicationOptions()),
        _clock,
        NullLogger<SchedulerService>.Instance);

    private async Task<(string State, DateTime DueAt, int Attempts)> Job(string key)
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        return await c.QuerySingleAsync<(string, DateTime, int)>(
            "SELECT State, DueAt, Attempts FROM ScheduledJobs WHERE IdempotencyKey = @key", new { key });
    }

    private async Task<JobRecord> ClaimAsync(JobQueue q, JobType type, string key)
    {
        var claimed = await q.ClaimAsync("w1", [type], 10, TimeSpan.FromMinutes(5), _clock.GetUtcNow(), CancellationToken.None);
        return Assert.Single(claimed, j => j.IdempotencyKey == key);
    }

    [MySqlFact]
    public async Task Failing_fetch_and_publish_jobs_keep_their_backoff_and_stay_dead_across_ticks()
    {
        const long sourceId = 7101;
        var fetchKey = SchedulerService.FetchKey(sourceId);
        var scheduler = Scheduler(sourceId);
        var q = new JobQueue(db.Db);

        await scheduler.TickAsync(CancellationToken.None);
        Assert.Equal("Pending", (await Job(fetchKey)).State);
        Assert.Equal("Pending", (await Job(SchedulerService.PublishKey)).State);

        // Every attempt throws; the worker backs off 2^attempts minutes. Ticks every 30 s in between must not undo it.
        for (var attempt = 1; attempt <= 5; attempt++)
        {
            var job = await ClaimAsync(q, JobType.FetchSource, fetchKey);
            Assert.Equal(attempt, job.Attempts);
            var retryAt = _clock.GetUtcNow() + TimeSpan.FromMinutes(Math.Pow(2, attempt));
            await q.FailAsync(job.Id, "w1", "InvalidOperationException: adapter bug", retryAt, _clock.GetUtcNow(), CancellationToken.None);
            if (attempt == 5) break;

            for (var tick = 0; tick < 3; tick++)
            {
                _clock.Advance(SchedulerService.Tick);
                await scheduler.TickAsync(CancellationToken.None);
                var row = await Job(fetchKey);
                Assert.Equal("Pending", row.State);
                Assert.Equal(retryAt.UtcDateTime, row.DueAt);
            }

            _clock.SetUtcNow(retryAt);
        }

        Assert.Equal("Dead", (await Job(fetchKey)).State);
        for (var tick = 0; tick < 4; tick++)
        {
            _clock.Advance(SchedulerService.Tick);
            await scheduler.TickAsync(CancellationToken.None);
        }

        var dead = await Job(fetchKey);
        Assert.Equal("Dead", dead.State);
        Assert.Equal(5, dead.Attempts);

        // The publish job: an operator cancels it; the catalog stays dirty, yet the scheduler leaves it cancelled.
        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
        {
            await c.ExecuteAsync("""
                UPDATE ScheduledJobs SET State = 'Cancelled', LeaseOwner = NULL, LeaseExpiresAt = NULL, UpdatedAt = @now WHERE IdempotencyKey = @key
                """, new { now = _clock.GetUtcNow().UtcDateTime, key = SchedulerService.PublishKey });
        }

        for (var tick = 0; tick < 3; tick++)
        {
            _clock.Advance(SchedulerService.Tick);
            await scheduler.TickAsync(CancellationToken.None);
        }

        Assert.Equal("Cancelled", (await Job(SchedulerService.PublishKey)).State);

        // An explicit operator request still brings the source's fetch back (admin "refresh" uses the default mode).
        Assert.True(await q.EnqueueAsync(JobType.FetchSource, sourceId, AdminSourceService.FetchKey(sourceId), _clock.GetUtcNow(),
            AdminSourceService.RefreshPriority, null, CancellationToken.None));
        var revived = await Job(fetchKey);
        Assert.Equal("Pending", revived.State);
        Assert.Equal(0, revived.Attempts);
    }
}

/// <summary>The scheduler and the admin actions must name the same work, or an operator's refresh would not coalesce
/// with (or revive) the scheduler's job.</summary>
public sealed class SchedulerKeyTests
{
    [Fact]
    public void Scheduler_keys_match_the_keys_admin_actions_use()
    {
        Assert.Equal(AdminSourceService.FetchKey(42), SchedulerService.FetchKey(42));
        Assert.Equal(AdminCatalogService.PublishKey, SchedulerService.PublishKey);
    }
}
