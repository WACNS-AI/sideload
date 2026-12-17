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
    /// <summary>First delay before retrying to record a job's outcome after a database error; doubles per retry
    /// (<see cref="JobWorker.OutcomeRecordAttempts"/> tries in all, about 15 s with the default).</summary>
    public int OutcomeRetryMilliseconds { get; set; } = 500;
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

    /// <summary>Tries to record a job's outcome this many times before leaving it to its lease.</summary>
    public const int OutcomeRecordAttempts = 6;

    private async Task RunAsync(JobRecord job, Type handlerType, TimeSpan lease, CancellationToken stoppingToken)
    {
        using var logScope = log.BeginScope(new Dictionary<string, object?> { ["CorrelationId"] = job.CorrelationId, ["JobId"] = job.Id, ["JobType"] = job.Type });
        using var heartbeatCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var heartbeat = HeartbeatAsync(job.Id, lease, heartbeatCts.Token);
        try
        {
            JobHandlerResult result;
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var handler = (IJobHandler)scope.ServiceProvider.GetRequiredService(handlerType);
                result = await handler.HandleAsync(job, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return; // Released in ExecuteAsync's finally.
            }
            catch (Exception ex)
            {
                log.LogError(ex, "Job {JobId} ({JobType}) failed", job.Id, job.Type);
                var backoff = TimeSpan.FromMinutes(Math.Min(60, Math.Pow(2, job.Attempts)));
                result = JobHandlerResult.Retry(ex.GetType().Name + ": " + ex.Message, clock.GetUtcNow() + backoff);
            }

            // Recorded separately from the handler: a database error while recording a success must never turn the
            // finished work into a failed attempt (which would run it again, or mark it Dead on its last attempt).
            await RecordOutcomeAsync(job, result);
        }
        finally
        {
            await heartbeatCts.CancelAsync();
            try { await heartbeat; } catch (OperationCanceledException) { }
        }
    }

    /// <summary>Records the outcome, retrying transient database errors with a doubling delay while the heartbeat keeps
    /// the lease. If it still cannot be recorded the job keeps its lease until it expires; lease recovery then makes it
    /// runnable again (at-least-once, so handlers are idempotent).</summary>
    private async Task RecordOutcomeAsync(JobRecord job, JobHandlerResult result)
    {
        var delay = TimeSpan.FromMilliseconds(Math.Max(1, _o.OutcomeRetryMilliseconds));
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var now = clock.GetUtcNow();
                if (result.Success) await queue.CompleteAsync(job.Id, _o.WorkerId, now, CancellationToken.None);
                else await queue.FailAsync(job.Id, _o.WorkerId, result.Error ?? "failed", result.RetryAt, now, CancellationToken.None);
                return;
            }
            catch (Exception ex) when (attempt < OutcomeRecordAttempts)
            {
                log.LogWarning(ex, "Recording the outcome of job {JobId} ({JobType}) failed (try {Try} of {Tries}); retrying",
                    job.Id, job.Type, attempt, OutcomeRecordAttempts);
                await Task.Delay(delay, CancellationToken.None);
                delay *= 2;
            }
            catch (Exception ex)
            {
                if (result.Success)
                    log.LogError(ex, "Job {JobId} ({JobType}) succeeded but its completion could not be recorded; it keeps its lease until the lease expires and then runs again",
                        job.Id, job.Type);
                else
                    log.LogError(ex, "Job {JobId} ({JobType}) failed and the failure could not be recorded; it keeps its lease until the lease expires",
                        job.Id, job.Type);
                return;
            }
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
