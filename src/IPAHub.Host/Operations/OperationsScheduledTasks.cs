using Dapper;
using IPAHub.Application.Ports;
using IPAHub.Domain;
using IPAHub.Host.Workers;
using IPAHub.Infrastructure.Operations;
using IPAHub.Infrastructure.Persistence;
using IPAHub.Infrastructure.Telegram;
using Microsoft.Extensions.Options;

namespace IPAHub.Host.Operations;

/// <summary>Runs something at most once per interval per process (scheduler ticks every 30 s).</summary>
internal sealed class TickThrottle
{
    private readonly Lock _lock = new();
    private DateTimeOffset? _last;

    public bool ShouldRun(DateTimeOffset now, TimeSpan every)
    {
        lock (_lock)
        {
            if (_last is { } last && now - last < every && now >= last) return false;
            _last = now;
            return true;
        }
    }
}

/// <summary>
/// Every <see cref="DiscoveryOptions.IntervalHours"/> (6 h) each Active source gets a "discover-from" job, its due time
/// staggered by id across the window; candidates still Discovered (or left Validating by an interrupted run) get a validation job (immediately when they never
/// had one, e.g. a public submission; otherwise once per window). Paused at the major disk high-water mark.
/// </summary>
public sealed class DiscoveryScheduleTask(
    Db db,
    IJobQueue queue,
    OperationsStore store,
    IDiskUsageProbe disk,
    IOptions<DiscoveryOptions> options) : IScheduledTask
{
    private readonly TickThrottle _throttle = new();

    public async Task TickAsync(DateTimeOffset now, CancellationToken ct)
    {
        if (!_throttle.ShouldRun(now, TimeSpan.FromSeconds(60))) return;
        if (DiskPressure.PausesNonessentialWork(disk.Sample())) return;

        var window = TimeSpan.FromHours(Math.Clamp(options.Value.IntervalHours, 1, 168));
        var windowStart = new DateTimeOffset(now.UtcTicks - now.UtcTicks % window.Ticks, TimeSpan.Zero);
        var windowMinutes = (long)window.TotalMinutes;

        List<long> sourceIds, candidateIds;
        await using (var c = await db.OpenAsync(ct))
        {
            sourceIds = (await c.QueryAsync<long>(new CommandDefinition(
                "SELECT Id FROM Sources WHERE Status = 'Active' ORDER BY Id", cancellationToken: ct))).ToList();
            candidateIds = (await c.QueryAsync<long>(new CommandDefinition(
                // Validating too: a candidate whose validation was interrupted (crash, lost database) and whose job is no
                // longer live would otherwise stay Validating for ever. One with a live job is skipped below.
                "SELECT Id FROM DiscoveryCandidates WHERE State IN ('Discovered','Validating') ORDER BY Id LIMIT 500", cancellationToken: ct))).ToList();
        }

        var existing = await store.FindJobsAsync(
            sourceIds.Select(OperationsKeys.DiscoverFrom).Concat(candidateIds.Select(OperationsKeys.Candidate)).ToList(), ct);

        foreach (var id in sourceIds)
        {
            var key = OperationsKeys.DiscoverFrom(id);
            if (!DueThisWindow(existing.GetValueOrDefault(key), windowStart)) continue;
            var dueAt = windowStart + TimeSpan.FromMinutes(id % windowMinutes);
            await queue.EnqueueAsync(JobType.Discovery, id, key, dueAt, 200, null, ct);
        }

        foreach (var id in candidateIds)
        {
            var key = OperationsKeys.Candidate(id);
            if (!DueThisWindow(existing.GetValueOrDefault(key), windowStart)) continue;
            await queue.EnqueueAsync(JobType.Discovery, id, key, now, 150, null, ct, maxAttempts: DiscoveryJobPolicy.CandidateJobAttempts);
        }
    }

    /// <summary>No job yet, or the last one finished and was due before this window started.</summary>
    internal static bool DueThisWindow(ExistingJob? job, DateTimeOffset windowStart) =>
        job is null || !OperationsStore.IsLive(job.State) && job.DueAt < windowStart;
}

/// <summary>
/// Enqueues one batch of due download links at a time ("dlcheck:{firstLinkId}", up to 200 links), within the hourly
/// budget. Off when DownloadChecks:Enabled is false; paused at the major disk high-water mark.
/// </summary>
public sealed class DownloadCheckScheduleTask(
    IJobQueue queue,
    OperationsStore store,
    DownloadCheckService checks,
    IDiskUsageProbe disk,
    IOptions<DownloadCheckOptions> options) : IScheduledTask
{
    private readonly TickThrottle _throttle = new();

    public async Task TickAsync(DateTimeOffset now, CancellationToken ct)
    {
        if (!_throttle.ShouldRun(now, TimeSpan.FromSeconds(60))) return;
        var o = options.Value;
        if (!await store.BoolSettingAsync("DownloadChecks:Enabled", o.Enabled, ct)) return;
        if (DiskPressure.PausesNonessentialWork(disk.Sample())) return;
        // One outstanding batch at a time, so batches never overlap on the same links.
        if (await store.CountLiveJobsAsync(JobType.DownloadCheck, ct) > 0) return;

        var maxPerHour = await store.IntSettingAsync("DownloadChecks:MaxPerHour", o.MaxPerHour, ct);
        var budget = Math.Min(Math.Clamp(o.BatchSize, 1, 200), maxPerHour - await checks.ChecksInLastHourAsync(now, ct));
        if (budget <= 0) return;

        var ids = await checks.ListDueAsync(now, budget, ct);
        if (ids.Count == 0) return;
        await queue.EnqueueAsync(JobType.DownloadCheck, null, OperationsKeys.DownloadCheck(ids[0]), now, 150, new DownloadCheckPayload(ids).ToJson(), ct,
            maxAttempts: 3);
    }
}

/// <summary>Daily retention job, key "retention:{yyyyMMdd}" (UTC).</summary>
public sealed class RetentionScheduleTask(IJobQueue queue, OperationsStore store) : IScheduledTask
{
    private readonly TickThrottle _throttle = new();

    public async Task TickAsync(DateTimeOffset now, CancellationToken ct)
    {
        if (!_throttle.ShouldRun(now, TimeSpan.FromMinutes(5))) return;
        var key = OperationsKeys.Retention(now);
        if (await store.JobExistsAsync(key, ct)) return;
        await queue.EnqueueAsync(JobType.Retention, null, key, now, 300, null, ct, maxAttempts: 3);
    }
}

/// <summary>Hourly quality scoring job, key "quality:{yyyyMMddHH}" (UTC).</summary>
public sealed class QualityScheduleTask(IJobQueue queue, OperationsStore store) : IScheduledTask
{
    private readonly TickThrottle _throttle = new();

    public async Task TickAsync(DateTimeOffset now, CancellationToken ct)
    {
        if (!_throttle.ShouldRun(now, TimeSpan.FromMinutes(1))) return;
        var key = OperationsKeys.Quality(now);
        if (await store.JobExistsAsync(key, ct)) return;
        await queue.EnqueueAsync(JobType.QualityScore, null, key, now, 250, null, ct, maxAttempts: 3);
    }
}

/// <summary>
/// "HealthMonitor": once per <see cref="HealthOptions.IntervalSeconds"/> evaluates alert conditions and reconciles
/// incidents, refreshes the metrics snapshot, and makes sure a delivery job exists while the outbox has due messages.
/// </summary>
public sealed class HealthMonitorTask(
    HealthMonitor monitor,
    MetricsSampler sampler,
    NotificationDispatcher dispatcher,
    IJobQueue queue,
    OperationsStore store,
    IOptions<HealthOptions> options,
    TimeProvider clock,
    ILogger<HealthMonitorTask> log) : IScheduledTask
{
    private readonly TickThrottle _throttle = new();

    public async Task TickAsync(DateTimeOffset now, CancellationToken ct)
    {
        if (!_throttle.ShouldRun(now, TimeSpan.FromSeconds(Math.Clamp(options.Value.IntervalSeconds, 10, 3600)))) return;

        try
        {
            await sampler.SampleAsync(now, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning(ex, "Metrics sampling failed");
        }

        await monitor.RunAsync(ct);

        // A fresh reading: messages queued by the evaluation above are stamped later than this tick's start.
        var after = clock.GetUtcNow();
        if (await dispatcher.HasDueAsync(after < now ? now : after, ct))
        {
            var job = (await store.FindJobsAsync([OperationsKeys.NotificationDrain], ct)).GetValueOrDefault(OperationsKeys.NotificationDrain);
            if (job is null || !OperationsStore.IsLive(job.State))
                await queue.EnqueueAsync(JobType.NotificationDelivery, null, OperationsKeys.NotificationDrain, after < now ? now : after, 50, null, ct,
                    maxAttempts: 3);
        }
    }
}

/// <summary>Every minute one "telegram-sync" job while there is a Telegram source or a stored file, so that a takedown removes
/// the copy soon. The run itself decides which channels are due.</summary>
public sealed class TelegramScheduleTask(IJobQueue queue, TelegramSyncService telegram, TelegramConnection connection) : IScheduledTask
{
    private readonly TickThrottle _throttle = new();

    public async Task TickAsync(DateTimeOffset now, CancellationToken ct)
    {
        if (!_throttle.ShouldRun(now, TimeSpan.FromSeconds(60))) return;
        await connection.CloseIdleAsync(ct);
        if (!await telegram.HasWorkAsync(ct)) return;
        // A request also revives a job that ran out of attempts, unlike a recurring enqueue.
        await queue.EnqueueAsync(JobType.TelegramSync, null, TelegramSyncService.JobKey, now, 120, null, ct);
    }
}
