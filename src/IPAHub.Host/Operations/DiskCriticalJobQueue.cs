using Dapper;
using IPAHub.Application.Ports;
using IPAHub.Domain;
using IPAHub.Infrastructure.Admin;
using IPAHub.Infrastructure.Operations;
using IPAHub.Infrastructure.Persistence;

namespace IPAHub.Host.Operations;

/// <summary>
/// The job queue as the worker sees it at the critical disk high-water mark (95 %, spec §3): source fetches and
/// publications are not claimed, because both write to the storage disk (source snapshots, publication generations), and
/// a full disk would break MySQL and the live generation. Discovery and download checks already pause from 85 %
/// (their schedulers and handlers); notifications, retention (which frees space), quality scoring and rollback keep running.
/// <para>Jobs are not failed or completed: they stay Pending with their attempts untouched, and the worker claims them
/// again as soon as usage drops below the mark. Failing them would use up their attempts (a Publish job would end Dead
/// and the scheduler's recurring enqueue never revives a Dead job). The disk incident turns Critical and says so
/// (<see cref="HealthMonitor.DiskCondition"/>). An unknown usage (the probe failed) stops nothing. Everything else is
/// passed through unchanged.</para>
/// <para>One exception: a publication an operator asked for (a takedown, "generate", ending a rollback pin; queued with
/// <see cref="AdminCatalogService.PublishPriority"/>) is still claimed. A takedown must leave every export promptly and
/// overrides grace periods (spec §10), and a generation is small next to the source snapshots that fetching writes.
/// Scheduled publications (lower priority) wait. <paramref name="requestedPublicationDue"/> answers whether such a request
/// is due; without it (no database) every publication waits.</para>
/// </summary>
public sealed class DiskCriticalJobQueue(
    IJobQueue inner,
    IDiskUsageProbe disk,
    TimeProvider clock,
    ILogger<DiskCriticalJobQueue> log,
    Func<DateTimeOffset, CancellationToken, Task<bool>>? requestedPublicationDue = null) : IJobQueue
{
    /// <summary>Job types not claimed while the disk is critical.</summary>
    public static readonly IReadOnlySet<JobType> DiskWritingTypes = new HashSet<JobType> { JobType.FetchSource, JobType.Publish };

    /// <summary>How long one disk reading is reused (the worker polls every couple of seconds per free slot).</summary>
    public static readonly TimeSpan SampleTtl = TimeSpan.FromSeconds(10);

    private readonly Lock _lock = new();
    private DateTimeOffset? _sampledAt;
    private bool _critical;

    public IJobQueue Inner => inner;

    /// <summary>Whether disk-writing jobs are held back now (a cached reading, refreshed every <see cref="SampleTtl"/>).</summary>
    public bool WritesPaused()
    {
        var now = clock.GetUtcNow();
        lock (_lock)
        {
            if (_sampledAt is { } at && now - at < SampleTtl && now >= at) return _critical;
        }

        var critical = HealthMonitor.StopsWrites(disk.Sample());
        lock (_lock)
        {
            if (critical != _critical)
            {
                if (critical) log.LogWarning("Storage disk at the critical mark: source fetching and publication paused");
                else log.LogInformation("Storage disk below the critical mark: source fetching and publication resumed");
            }

            _critical = critical;
            _sampledAt = now;
            return critical;
        }
    }

    public async Task<IReadOnlyList<JobRecord>> ClaimAsync(string workerId, IReadOnlyCollection<JobType> types, int max, TimeSpan lease,
        DateTimeOffset now, CancellationToken ct)
    {
        if (!types.Any(DiskWritingTypes.Contains) || !WritesPaused()) return await inner.ClaimAsync(workerId, types, max, lease, now, ct);
        var allowed = types.Where(t => !DiskWritingTypes.Contains(t)).ToList();
        if (types.Contains(JobType.Publish) && await RequestedPublicationDueAsync(now, ct))
        {
            log.LogWarning("Storage disk at the critical mark: running a publication an operator requested (takedown or generate)");
            allowed.Add(JobType.Publish);
        }

        return allowed.Count == 0 ? [] : await inner.ClaimAsync(workerId, allowed, max, lease, now, ct);
    }

    /// <summary>Whether an operator-requested publication is due. A failed lookup holds publication, as before.</summary>
    private async Task<bool> RequestedPublicationDueAsync(DateTimeOffset now, CancellationToken ct)
    {
        if (requestedPublicationDue is null) return false;
        try
        {
            return await requestedPublicationDue(now, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            log.LogWarning("Could not look for a requested publication at the critical disk mark: {Error}", ex.GetType().Name);
            return false;
        }
    }

    /// <summary>
    /// Whether a pending publication requested by an operator is due: the publication job (one row, key
    /// <see cref="AdminCatalogService.PublishKey"/>, shared with the scheduler) at <see cref="AdminCatalogService.PublishPriority"/>
    /// or more urgent. A request coalesces into a pending scheduled job by lowering its priority, so this also finds a
    /// takedown queued while a scheduled publication was waiting.
    /// </summary>
    public static async Task<bool> RequestedPublicationDueAsync(Db db, DateTimeOffset now, CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        return await c.ExecuteScalarAsync<long>(new CommandDefinition("""
            SELECT EXISTS (SELECT 1 FROM ScheduledJobs
                           WHERE JobType = @type AND State = 'Pending' AND DueAt <= @now AND Priority <= @priority)
            """, new { type = nameof(JobType.Publish), now = now.UtcDateTime, priority = AdminCatalogService.PublishPriority },
            cancellationToken: ct)) != 0;
    }

    public Task<bool> EnqueueAsync(JobType type, long? entityId, string idempotencyKey, DateTimeOffset dueAt, int priority, string? payloadJson,
        CancellationToken ct, int maxAttempts = 5, EnqueueMode mode = EnqueueMode.Request) =>
        inner.EnqueueAsync(type, entityId, idempotencyKey, dueAt, priority, payloadJson, ct, maxAttempts, mode);

    public Task ExtendLeaseAsync(long jobId, string workerId, TimeSpan lease, DateTimeOffset now, CancellationToken ct) =>
        inner.ExtendLeaseAsync(jobId, workerId, lease, now, ct);

    public Task CompleteAsync(long jobId, string workerId, DateTimeOffset now, CancellationToken ct) => inner.CompleteAsync(jobId, workerId, now, ct);

    public Task FailAsync(long jobId, string workerId, string error, DateTimeOffset? retryAt, DateTimeOffset now, CancellationToken ct) =>
        inner.FailAsync(jobId, workerId, error, retryAt, now, ct);

    public Task<int> RecoverExpiredLeasesAsync(DateTimeOffset now, CancellationToken ct) => inner.RecoverExpiredLeasesAsync(now, ct);

    public Task ReleaseAllAsync(string workerId, DateTimeOffset now, CancellationToken ct) => inner.ReleaseAllAsync(workerId, now, ct);

    /// <summary>
    /// Wraps the registered <see cref="IJobQueue"/> (registered before the host modules) in this guard, in place and with
    /// the same lifetime. Does nothing when no queue is registered or it is already wrapped.
    /// </summary>
    public static void Decorate(IServiceCollection services)
    {
        if (services.Any(d => d.ServiceType == typeof(Decorated))) return;
        var index = -1;
        for (var i = services.Count - 1; i >= 0; i--)
        {
            if (services[i].ServiceType != typeof(IJobQueue)) continue;
            index = i;
            break;
        }

        if (index < 0) return;
        var existing = services[index];
        services[index] = new ServiceDescriptor(typeof(IJobQueue), sp => new DiskCriticalJobQueue(
            CreateInner(sp, existing),
            sp.GetRequiredService<IDiskUsageProbe>(),
            sp.GetService<TimeProvider>() ?? TimeProvider.System,
            sp.GetRequiredService<ILogger<DiskCriticalJobQueue>>(),
            sp.GetService<Db>() is { } db ? (now, ct) => RequestedPublicationDueAsync(db, now, ct) : null), existing.Lifetime);
        services.AddSingleton<Decorated>();
    }

    /// <summary>Marks a service collection whose queue is already wrapped.</summary>
    private sealed class Decorated;

    private static IJobQueue CreateInner(IServiceProvider sp, ServiceDescriptor d) =>
        d.ImplementationInstance as IJobQueue
        ?? (IJobQueue?)d.ImplementationFactory?.Invoke(sp)
        ?? (IJobQueue)ActivatorUtilities.CreateInstance(sp, d.ImplementationType!);
}
