using Dapper;
using IPAHub.Application.Ports;
using IPAHub.Domain;
using IPAHub.Host.Operations;
using IPAHub.Infrastructure.Admin;
using IPAHub.Infrastructure.Operations;
using IPAHub.Infrastructure.Persistence;
using IPAHub.IntegrationTests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace IPAHub.IntegrationTests.Operations;

/// <summary>Spec gap: at the critical disk mark (95 %) only discovery and download checks paused; source fetching and
/// publication kept writing snapshots and generations to a nearly full disk. No database needed.</summary>
public sealed class DiskCriticalJobQueueTests
{
    private static readonly JobType[] WorkerTypes =
        [JobType.FetchSource, JobType.Publish, JobType.Discovery, JobType.DownloadCheck, JobType.Retention, JobType.NotificationDelivery];

    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 18, 8, 0, 0, TimeSpan.Zero));

    /// <summary>Records what the worker asked for; answers with one job per requested type.</summary>
    private sealed class RecordingQueue : IJobQueue
    {
        public List<IReadOnlyCollection<JobType>> Claims { get; } = [];
        public int Enqueued { get; private set; }

        public Task<IReadOnlyList<JobRecord>> ClaimAsync(string workerId, IReadOnlyCollection<JobType> types, int max, TimeSpan lease, DateTimeOffset now,
            CancellationToken ct)
        {
            Claims.Add(types.ToList());
            return Task.FromResult<IReadOnlyList<JobRecord>>(types.Select((t, i) => new JobRecord(i + 1, t, null, "k" + i, 1, 3, null, null, now)).ToList());
        }

        public Task<bool> EnqueueAsync(JobType type, long? entityId, string idempotencyKey, DateTimeOffset dueAt, int priority, string? payloadJson,
            CancellationToken ct, int maxAttempts = 5, EnqueueMode mode = EnqueueMode.Request)
        {
            Enqueued++;
            return Task.FromResult(true);
        }

        public Task ExtendLeaseAsync(long jobId, string workerId, TimeSpan lease, DateTimeOffset now, CancellationToken ct) => Task.CompletedTask;
        public Task CompleteAsync(long jobId, string workerId, DateTimeOffset now, CancellationToken ct) => Task.CompletedTask;
        public Task FailAsync(long jobId, string workerId, string error, DateTimeOffset? retryAt, DateTimeOffset now, CancellationToken ct) => Task.CompletedTask;
        public Task<int> RecoverExpiredLeasesAsync(DateTimeOffset now, CancellationToken ct) => Task.FromResult(0);
        public Task ReleaseAllAsync(string workerId, DateTimeOffset now, CancellationToken ct) => Task.CompletedTask;
    }

    private DiskCriticalJobQueue Guard(RecordingQueue inner, FakeDisk disk, Func<DateTimeOffset, CancellationToken, Task<bool>>? requested = null) =>
        new(inner, disk, _clock, NullLogger<DiskCriticalJobQueue>.Instance, requested);

    private Task<IReadOnlyList<JobRecord>> Claim(IJobQueue q, params JobType[] types) =>
        q.ClaimAsync("w", types.Length == 0 ? WorkerTypes : types, 4, TimeSpan.FromMinutes(5), _clock.GetUtcNow(), CancellationToken.None);

    [Fact]
    public async Task At_95_percent_fetches_and_publications_are_not_claimed_but_other_work_is()
    {
        var inner = new RecordingQueue();
        var queue = Guard(inner, new FakeDisk(96));

        var jobs = await Claim(queue);
        Assert.DoesNotContain(jobs, j => j.Type is JobType.FetchSource or JobType.Publish);
        Assert.Equal([JobType.Discovery, JobType.DownloadCheck, JobType.Retention, JobType.NotificationDelivery], inner.Claims[^1]);

        // Only disk-writing types asked for: nothing is claimed and the database is not asked at all.
        Assert.Empty(await Claim(queue, JobType.FetchSource, JobType.Publish));
        Assert.Single(inner.Claims);

        // Enqueueing still works (the scheduler keeps one pending job per source; it waits, attempts untouched).
        Assert.True(await queue.EnqueueAsync(JobType.FetchSource, 1, "fetch:1", _clock.GetUtcNow(), 100, null, CancellationToken.None));
        Assert.Equal(1, inner.Enqueued);
    }

    [Theory]
    [InlineData(94.9)]
    [InlineData(90)]
    [InlineData(40)]
    public async Task Below_the_critical_mark_everything_is_claimed(double used)
    {
        var inner = new RecordingQueue();
        var jobs = await Claim(Guard(inner, new FakeDisk(used)));
        Assert.Equal(WorkerTypes, inner.Claims.Single());
        Assert.Contains(jobs, j => j.Type == JobType.FetchSource);
        Assert.Contains(jobs, j => j.Type == JobType.Publish);
    }

    [Fact]
    public async Task Unknown_disk_usage_pauses_nothing()
    {
        var inner = new RecordingQueue();
        var disk = new FakeDisk(99) { UsedPercent = null };
        await Claim(Guard(inner, disk));
        Assert.Equal(WorkerTypes, inner.Claims.Single());
    }

    [Fact]
    public async Task The_disk_reading_is_reused_briefly_and_work_resumes_once_space_is_freed()
    {
        var inner = new RecordingQueue();
        var disk = new FakeDisk(97);
        var queue = Guard(inner, disk);
        Assert.True(queue.WritesPaused());

        disk.UsedPercent = 60;
        _clock.Advance(DiskCriticalJobQueue.SampleTtl / 2);
        Assert.True(queue.WritesPaused()); // cached reading

        _clock.Advance(DiskCriticalJobQueue.SampleTtl);
        Assert.False(queue.WritesPaused());
        Assert.Contains(await Claim(queue), j => j.Type == JobType.Publish);
    }

    /// <summary>Regression: at 95 % a takedown's publication (and "generate") was queued but never claimed, so taken-down
    /// entries stayed in the exports until space was freed (spec §10: remove promptly).</summary>
    [Fact]
    public async Task At_95_percent_a_publication_an_operator_requested_is_still_claimed()
    {
        var inner = new RecordingQueue();
        var asked = 0;
        var queue = Guard(inner, new FakeDisk(97), (_, _) =>
        {
            asked++;
            return Task.FromResult(true);
        });

        var jobs = await Claim(queue);
        Assert.Contains(jobs, j => j.Type == JobType.Publish);
        Assert.DoesNotContain(jobs, j => j.Type == JobType.FetchSource); // fetching stays paused
        Assert.Equal([JobType.Discovery, JobType.DownloadCheck, JobType.Retention, JobType.NotificationDelivery, JobType.Publish], inner.Claims[^1]);

        // Only fetches asked for: no lookup, nothing claimed.
        Assert.Empty(await Claim(queue, JobType.FetchSource));
        Assert.Equal(1, asked);
    }

    [Fact]
    public async Task At_95_percent_scheduled_publications_wait_and_a_failed_lookup_holds_them()
    {
        var inner = new RecordingQueue();
        Assert.DoesNotContain(await Claim(Guard(inner, new FakeDisk(97), (_, _) => Task.FromResult(false))), j => j.Type == JobType.Publish);

        var failing = Guard(inner, new FakeDisk(97), (_, _) => throw new InvalidOperationException("db down"));
        var jobs = await Claim(failing);
        Assert.DoesNotContain(jobs, j => j.Type is JobType.Publish or JobType.FetchSource);
        Assert.Contains(jobs, j => j.Type == JobType.Retention); // the rest of the work goes on

        // Below the mark the lookup is not needed.
        var below = Guard(inner, new FakeDisk(50), (_, _) => throw new InvalidOperationException("not called"));
        Assert.Contains(await Claim(below), j => j.Type == JobType.Publish);
    }

    [Fact]
    public void Decorate_wraps_the_registered_queue_once_and_keeps_its_lifetime()
    {
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(typeof(ILogger<>), typeof(Logger<>));
        services.AddSingleton<IDiskUsageProbe>(new FakeDisk(96));
        services.AddSingleton<TimeProvider>(_clock);
        services.AddSingleton<IJobQueue, RecordingQueue>();

        DiskCriticalJobQueue.Decorate(services);
        DiskCriticalJobQueue.Decorate(services); // idempotent

        Assert.Single(services, d => d.ServiceType == typeof(IJobQueue));
        Assert.Equal(ServiceLifetime.Singleton, services.Single(d => d.ServiceType == typeof(IJobQueue)).Lifetime);
        using var sp = services.BuildServiceProvider();
        var queue = Assert.IsType<DiskCriticalJobQueue>(sp.GetRequiredService<IJobQueue>());
        Assert.IsType<RecordingQueue>(queue.Inner);
        Assert.Same(queue, sp.GetRequiredService<IJobQueue>());
        Assert.True(queue.WritesPaused());
    }
}

/// <summary>The lookup against the real job table: a takedown (request-mode enqueue at the admin priority) is let through at
/// 95 %, a scheduled publication is not, through the queue as the host wires it (<see cref="DiskCriticalJobQueue.Decorate"/>).</summary>
public sealed class DiskCriticalRequestedPublicationTests(MySqlFixture db) : IClassFixture<MySqlFixture>
{
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 18, 8, 0, 0, TimeSpan.Zero));

    private IJobQueue Queue(double usedPercent)
    {
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(typeof(ILogger<>), typeof(Logger<>));
        services.AddSingleton<IDiskUsageProbe>(new FakeDisk(usedPercent));
        services.AddSingleton<TimeProvider>(_clock);
        services.AddSingleton(db.Db);
        services.AddSingleton<IJobQueue, JobQueue>();
        DiskCriticalJobQueue.Decorate(services);
        return services.BuildServiceProvider().GetRequiredService<IJobQueue>();
    }

    private Task<IReadOnlyList<JobRecord>> Claim(IJobQueue q) =>
        q.ClaimAsync("w", [JobType.FetchSource, JobType.Publish], 4, TimeSpan.FromMinutes(5), _clock.GetUtcNow(), CancellationToken.None);

    [MySqlFact]
    public async Task A_takedown_publication_runs_at_95_percent_but_a_scheduled_one_and_fetches_wait()
    {
        var now = _clock.GetUtcNow();
        var queue = Queue(97);
        // As the scheduler queues them: a recurring publication (priority 10) and a source fetch.
        await queue.EnqueueAsync(JobType.Publish, null, AdminCatalogService.PublishKey, now, 10, null, CancellationToken.None, 3, EnqueueMode.Recurring);
        await queue.EnqueueAsync(JobType.FetchSource, 1, "fetch:1", now, 100, null, CancellationToken.None, mode: EnqueueMode.Recurring);
        Assert.False(await DiskCriticalJobQueue.RequestedPublicationDueAsync(db.Db, now, CancellationToken.None));
        Assert.Empty(await Claim(queue));

        // A takedown queues an immediate publication in its own transaction: it coalesces into the pending job.
        await db.Db.InTransactionAsync(async (c, tx) =>
        {
            await AdminTransactional.EnqueuePublishAsync(c, tx, now, CancellationToken.None);
            return 0;
        }, CancellationToken.None);
        Assert.True(await DiskCriticalJobQueue.RequestedPublicationDueAsync(db.Db, now, CancellationToken.None));
        Assert.False(await DiskCriticalJobQueue.RequestedPublicationDueAsync(db.Db, now.AddDays(-1), CancellationToken.None)); // not due then

        var claimed = Assert.Single(await Claim(queue));
        Assert.Equal(JobType.Publish, claimed.Type);
        await using var conn = await db.Db.OpenAsync(CancellationToken.None);
        Assert.Equal("Pending", await conn.ExecuteScalarAsync<string>("SELECT State FROM ScheduledJobs WHERE IdempotencyKey = 'fetch:1'"));
    }
}
