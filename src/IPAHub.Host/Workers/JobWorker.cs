using IPAHub.Application.Ports;
using IPAHub.Domain;
using Microsoft.Extensions.Options;

namespace IPAHub.Host.Workers;

public sealed class WorkerOptions
{
    public const string Section = "Worker";
    /// <summary>Turn background processing off (e.g. an API-only replica or tests).</summary>
    public bool Enabled { get; set; } = true;
    public int Concurrency { get; set; } = 4;
    public int LeaseSeconds { get; set; } = 300;
    public int PollMilliseconds { get; set; } = 2000;
    public string WorkerId { get; set; } = $"{Environment.MachineName}-{Environment.ProcessId}";
}

/// <summary>Result of one job attempt.</summary>
public sealed record JobHandlerResult(bool Success, string? Error = null, DateTimeOffset? RetryAt = null)
{
    public static readonly JobHandlerResult Ok = new(true);
    public static JobHandlerResult Retry(string error, DateTimeOffset at) => new(false, error, at);
    public static JobHandlerResult Dead(string error) => new(false, error);
}

/// <summary>Handles one job type. Handlers must be idempotent (at-least-once delivery, spec §6).</summary>
public interface IJobHandler
{
    JobType Type { get; }
    Task<JobHandlerResult> HandleAsync(JobRecord job, CancellationToken ct);
}

/// <summary>
/// Claims due jobs with leases and runs them with bounded concurrency (spec §6). On shutdown it stops claiming,
/// lets running jobs finish within the host's shutdown timeout, and releases any leases it still holds.
/// </summary>
public sealed class JobWorker(
    IServiceScopeFactory scopes,
    IJobQueue queue,
    IOptions<WorkerOptions> options,
    TimeProvider clock,
    ILogger<JobWorker> log) : BackgroundService
{
    private readonly WorkerOptions _o = options.Value;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_o.Enabled) return;
        Dictionary<JobType, Type> handlerTypes;
        using (var scope = scopes.CreateScope())
            handlerTypes = scope.ServiceProvider.GetServices<IJobHandler>().ToDictionary(h => h.Type, h => h.GetType());
        if (handlerTypes.Count == 0) return;

        var running = new List<Task>();
        var lease = TimeSpan.FromSeconds(_o.LeaseSeconds);
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                running.RemoveAll(t => t.IsCompleted);
                var free = _o.Concurrency - running.Count;
                if (free > 0)
                {
                    IReadOnlyList<JobRecord> jobs;
                    try
                    {
                        jobs = await queue.ClaimAsync(_o.WorkerId, handlerTypes.Keys.ToList(), free, lease, clock.GetUtcNow(), stoppingToken);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        log.LogError(ex, "Claiming jobs failed; retrying shortly");
                        jobs = [];
                        await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken);
                    }

                    foreach (var job in jobs) running.Add(RunAsync(job, handlerTypes[job.Type], lease, stoppingToken));
                    if (jobs.Count > 0) continue;
                }

                var delay = Task.Delay(_o.PollMilliseconds, stoppingToken);
                if (running.Count > 0) await Task.WhenAny(Task.WhenAny(running), delay);
                else await delay;
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            try
            {
                await Task.WhenAll(running).WaitAsync(TimeSpan.FromSeconds(20), CancellationToken.None);
            }
            catch (Exception)
            {
                // Jobs that did not finish keep their lease until released below.
            }

            await queue.ReleaseAllAsync(_o.WorkerId, clock.GetUtcNow(), CancellationToken.None);
        }
    }

    private async Task RunAsync(JobRecord job, Type handlerType, TimeSpan lease, CancellationToken stoppingToken)
    {
        using var logScope = log.BeginScope(new Dictionary<string, object?> { ["CorrelationId"] = job.CorrelationId, ["JobId"] = job.Id, ["JobType"] = job.Type });
        using var heartbeatCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var heartbeat = HeartbeatAsync(job.Id, lease, heartbeatCts.Token);
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var handler = (IJobHandler)scope.ServiceProvider.GetRequiredService(handlerType);
            var result = await handler.HandleAsync(job, stoppingToken);
            if (result.Success) await queue.CompleteAsync(job.Id, _o.WorkerId, clock.GetUtcNow(), CancellationToken.None);
            else await queue.FailAsync(job.Id, _o.WorkerId, result.Error ?? "failed", result.RetryAt, clock.GetUtcNow(), CancellationToken.None);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Released in ExecuteAsync's finally.
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Job {JobId} ({JobType}) failed", job.Id, job.Type);
            var backoff = TimeSpan.FromMinutes(Math.Min(60, Math.Pow(2, job.Attempts)));
            await queue.FailAsync(job.Id, _o.WorkerId, ex.GetType().Name + ": " + ex.Message, clock.GetUtcNow() + backoff, clock.GetUtcNow(),
                CancellationToken.None);
        }
        finally
        {
            await heartbeatCts.CancelAsync();
            try { await heartbeat; } catch (OperationCanceledException) { }
        }
    }

    private async Task HeartbeatAsync(long jobId, TimeSpan lease, CancellationToken ct)
    {
        var every = TimeSpan.FromTicks(lease.Ticks / 3);
        while (!ct.IsCancellationRequested)
        {
            await Task.Delay(every, ct);
            try
            {
                await queue.ExtendLeaseAsync(jobId, _o.WorkerId, lease, clock.GetUtcNow(), ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogWarning(ex, "Lease heartbeat failed for job {JobId}", jobId);
            }
        }
    }
}
