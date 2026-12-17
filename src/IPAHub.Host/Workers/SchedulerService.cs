using IPAHub.Application.Ports;
using IPAHub.Application.Publication;
using IPAHub.Domain;
using Microsoft.Extensions.Options;

namespace IPAHub.Host.Workers;

/// <summary>
/// Turns due work into durable jobs every tick (spec §6): due sources become FetchSource jobs; a dirty catalog
/// becomes a coalesced Publish job unless a rollback pins publication; a current generation missing on disk is
/// regenerated; expired leases are recovered. Several instances may run: idempotency keys stop duplicates.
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
    public const string PublishKey = "publish";

    public static string FetchKey(long sourceId) => $"fetch:{sourceId}";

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

        // Recurring enqueues: a job in retry backoff keeps its backoff, and a Dead or Cancelled job is not revived here
        // (only an operator retry or an explicit request does that), so a source or publication that fails every time
        // is not retried every tick.
        foreach (var (id, dueAt) in await sources.ListDueAsync(now, 200, ct))
            await queue.EnqueueAsync(JobType.FetchSource, id, FetchKey(id), dueAt < now ? now : dueAt, 100, null, ct, mode: EnqueueMode.Recurring);

        await using var scope = scopes.CreateAsyncScope();
        var gate = await PublishGateAsync(scope.ServiceProvider, ct);
        if (gate == PublishGate.PublishNow)
        {
            await queue.EnqueueAsync(JobType.Publish, null, PublishKey, now, 10, null, ct, maxAttempts: 3, mode: EnqueueMode.Recurring);
        }
        else if (gate == PublishGate.Open)
        {
            var (_, dirtySince) = await catalog.GetAsync(ct);
            if (dirtySince is { } since)
            {
                var o = publication.Value;
                var quietFor = TimeSpan.FromSeconds(o.CoalesceSeconds);
                var waited = now - since;
                if (waited >= quietFor || waited >= TimeSpan.FromSeconds(o.MaxDelaySeconds))
                    await queue.EnqueueAsync(JobType.Publish, null, PublishKey, now, 10, null, ct, maxAttempts: 3, mode: EnqueueMode.Recurring);
            }
        }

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
    }

    /// <summary>
    /// Whether to publish this tick (spec §11): <see cref="PublishGate.Held"/> while a rollback pins the current generation
    /// (a dirty catalog does not undo the rollback), <see cref="PublishGate.PublishNow"/> when the live generation is
    /// missing on disk or a takedown released the pin. When the check itself fails, the dirty-catalog rule applies as
    /// before: the publisher re-checks the pin under its lock, so a queued publication never replaces a pinned generation.
    /// </summary>
    private async Task<PublishGate> PublishGateAsync(IServiceProvider services, CancellationToken ct)
    {
        try
        {
            return services.GetService<PublicationService>() is { } publisher ? await publisher.CheckGateAsync(ct) : PublishGate.Open;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogError(ex, "Checking the publication pin failed; falling back to the dirty-catalog rule this tick");
            return PublishGate.Open;
        }
    }
}

/// <summary>Extra periodic enqueuers (discovery, download checks, retention, quality, backups) plug in here.
/// Called every scheduler tick; implementations decide whether anything is due and enqueue idempotently.</summary>
public interface IScheduledTask
{
    Task TickAsync(DateTimeOffset now, CancellationToken ct);
}
