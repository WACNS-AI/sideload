using IPAHub.Application.Ports;
using IPAHub.Domain;
using IPAHub.Host.Operations;
using IPAHub.Infrastructure.Operations;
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

    private DiskCriticalJobQueue Guard(RecordingQueue inner, FakeDisk disk) =>
        new(inner, disk, _clock, NullLogger<DiskCriticalJobQueue>.Instance);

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
