using IPAHub.Application.Ports;
using IPAHub.Application.Publication;
using IPAHub.Domain;
using Microsoft.Extensions.Options;

namespace IPAHub.Host.Workers;

/// <summary>
/// Turns due work into durable jobs once a minute (spec §6): due sources become FetchSource jobs; a dirty catalog
/// becomes a coalesced Publish job; expired leases are recovered. Several instances may run: idempotency keys stop
/// duplicates.
/// </summary>
public sealed class SchedulerService(
    IServiceScopeFactory scopes,
    IJobQueue queue,
    ISourceRepository sources,
    ICatalogState catalog,
    IOptions<WorkerOptions> workerOptions,
    IOptions<PublicationOptions> publication,
    TimeProvider clock,
    ILogger<SchedulerService> log) : BackgroundService
{
    public static readonly TimeSpan Tick = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!workerOptions.Value.Enabled) return;
        using var timer = new PeriodicTimer(Tick, clock);
        do
        {
            try
            {
                await TickAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogError(ex, "Scheduler tick failed");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    public async Task TickAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var recovered = await queue.RecoverExpiredLeasesAsync(now, ct);
        if (recovered > 0) log.LogWarning("Recovered {Count} expired job leases", recovered);

        foreach (var (id, dueAt) in await sources.ListDueAsync(now, 200, ct))
            await queue.EnqueueAsync(JobType.FetchSource, id, $"fetch:{id}", dueAt < now ? now : dueAt, 100, null, ct);

        var (revision, dirtySince) = await catalog.GetAsync(ct);
        if (dirtySince is { } since)
        {
            var o = publication.Value;
            var quietFor = TimeSpan.FromSeconds(o.CoalesceSeconds);
            var waited = now - since;
            if (waited >= quietFor || waited >= TimeSpan.FromSeconds(o.MaxDelaySeconds))
                await queue.EnqueueAsync(JobType.Publish, null, "publish", now, 10, null, ct, maxAttempts: 3);
        }

        await using var scope = scopes.CreateAsyncScope();
        foreach (var task in scope.ServiceProvider.GetServices<IScheduledTask>())
        {
            try
            {
                await task.TickAsync(now, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogError(ex, "Scheduled task {Task} failed", task.GetType().Name);
            }
        }

        _ = revision;
    }
}

/// <summary>Extra periodic enqueuers (discovery, download checks, retention, quality, backups) plug in here.
/// Called every scheduler tick; implementations decide whether anything is due and enqueue idempotently.</summary>
public interface IScheduledTask
{
    Task TickAsync(DateTimeOffset now, CancellationToken ct);
}
