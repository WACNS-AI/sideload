using System.Globalization;
using System.Text.Json;
using IPAHub.Application.Ports;
using IPAHub.Domain;
using IPAHub.Host.Workers;
using IPAHub.Infrastructure.Operations;
using IPAHub.Infrastructure.Telegram;
using Microsoft.Extensions.Options;

namespace IPAHub.Host.Operations;

/// <summary>Job keys used by the operations module. A key identifies one unit of work for <see cref="IJobQueue"/>.</summary>
public static class OperationsKeys
{
    public const string DiscoverFromPrefix = "discover-from:";
    public const string CandidatePrefix = "candidate:";
    public const string DownloadCheckPrefix = "dlcheck:";
    public const string RetentionPrefix = "retention:";
    public const string QualityPrefix = "quality:";
    public const string NotificationDrain = "notify:drain";

    public static string DiscoverFrom(long sourceId) => DiscoverFromPrefix + sourceId.ToString(CultureInfo.InvariantCulture);
    public static string Candidate(long candidateId) => CandidatePrefix + candidateId.ToString(CultureInfo.InvariantCulture);
    public static string DownloadCheck(long firstLinkId) => DownloadCheckPrefix + firstLinkId.ToString(CultureInfo.InvariantCulture);
    public static string Retention(DateTimeOffset now) => RetentionPrefix + now.UtcDateTime.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
    public static string Quality(DateTimeOffset now) => QualityPrefix + now.UtcDateTime.ToString("yyyyMMddHH", CultureInfo.InvariantCulture);
}

/// <summary>Payload of a DownloadCheck job.</summary>
public sealed record DownloadCheckPayload(IReadOnlyList<long> LinkIds)
{
    public string ToJson() => JsonSerializer.Serialize(this);

    public static DownloadCheckPayload? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return JsonSerializer.Deserialize<DownloadCheckPayload>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>
/// Discovery jobs (spec §5). One handler per job type (the worker maps types to handlers), so the idempotency key says
/// which kind: "discover-from:{sourceId}" reads links from a source's last snapshot, "candidate:{id}" validates one
/// candidate. Both are skipped (successfully) while disk usage is at or above the major high-water mark.
/// </summary>
public sealed class DiscoveryJobHandler(
    DiscoveryService discovery,
    IJobQueue queue,
    IDiskUsageProbe disk,
    IOptions<DiscoveryOptions> options,
    TimeProvider clock,
    ILogger<DiscoveryJobHandler> log) : IJobHandler
{
    public JobType Type => JobType.Discovery;

    public async Task<JobHandlerResult> HandleAsync(JobRecord job, CancellationToken ct)
    {
        if (job.EntityId is not { } id) return JobHandlerResult.Dead("Discovery job without an entity id.");
        if (DiskPressure.PausesNonessentialWork(disk.Sample()))
        {
            log.LogWarning("Disk usage is high; discovery job {Key} skipped", job.IdempotencyKey);
            return JobHandlerResult.Ok;
        }

        if (job.IdempotencyKey.StartsWith(OperationsKeys.CandidatePrefix, StringComparison.Ordinal))
        {
            // Validation attempts are counted on the candidate, not by job attempts, so a deferral or an unexpected error
            // never uses one up.
            var result = await discovery.ValidateCandidateAsync(id, Math.Clamp(options.Value.ValidationAttempts, 1, 20), ct);
            var now = clock.GetUtcNow();
            return result.Outcome switch
            {
                CandidateValidationOutcome.Deferred => RetryCandidate(job, id, "no free fetch slot: " + result.Code, now + DeferralDelay(job.Attempts)),
                CandidateValidationOutcome.RetryLater when result.Code == DiscoveryService.ValidationErrorCode =>
                    // An unexpected error is ours, not the candidate's: keep retrying with backoff; a job that runs out of
                    // attempts goes Dead and raises the dead-jobs incident, and the schedule re-arms it in a later window.
                    JobHandlerResult.Retry("candidate validation failed: " + result.Code, now + ErrorDelay(job.Attempts)),
                CandidateValidationOutcome.RetryLater => RetryCandidate(job, id, "candidate unreachable: " + result.Code,
                    now.AddMinutes(30 * Math.Max(1, job.Attempts))),
                _ => JobHandlerResult.Ok,
            };
        }

        if (job.IdempotencyKey.StartsWith(OperationsKeys.DiscoverFromPrefix, StringComparison.Ordinal))
        {
            var run = await discovery.DiscoverFromSourceAsync(id, ct);
            var now = clock.GetUtcNow();
            for (var i = 0; i < run.NewCandidateIds.Count; i++)
                await queue.EnqueueAsync(JobType.Discovery, run.NewCandidateIds[i], OperationsKeys.Candidate(run.NewCandidateIds[i]), now.AddSeconds(10 * i),
                    150, null, ct, maxAttempts: DiscoveryJobPolicy.CandidateJobAttempts);
            return JobHandlerResult.Ok;
        }

        return JobHandlerResult.Dead("Unknown discovery job key.");
    }

    /// <summary>Short retry after a deferral (no free local fetch slot): 2, 4, 6 … minutes, at most 30.</summary>
    internal static TimeSpan DeferralDelay(int jobAttempt) => TimeSpan.FromMinutes(Math.Min(30, 2 * Math.Max(1, jobAttempt)));

    /// <summary>Backoff after an unexpected validation error: 5, 10, 20 … minutes, at most 6 hours.</summary>
    internal static TimeSpan ErrorDelay(int jobAttempt) => TimeSpan.FromMinutes(Math.Min(360, 5 * Math.Pow(2, Math.Clamp(jobAttempt - 1, 0, 10))));

    /// <summary>
    /// Retries the candidate job, unless this was its last attempt: then the job succeeds and the candidate (still
    /// Discovered, its progress in the evidence) is picked up again by the discovery schedule, instead of a Dead job that
    /// would raise an incident for an upstream or local capacity problem.
    /// </summary>
    private JobHandlerResult RetryCandidate(JobRecord job, long candidateId, string error, DateTimeOffset retryAt)
    {
        if (job.Attempts < job.MaxAttempts) return JobHandlerResult.Retry(error, retryAt);
        log.LogInformation("Discovery: candidate {CandidateId} still pending after {Attempts} job attempts ({Error}); left for the next discovery window",
            candidateId, job.Attempts, error);
        return JobHandlerResult.Ok;
    }
}

/// <summary>Constants shared by the discovery job handler and schedule.</summary>
public static class DiscoveryJobPolicy
{
    /// <summary>Job attempts of a candidate validation job (deferrals use attempts too, so more than the validation attempts).</summary>
    public const int CandidateJobAttempts = 10;
}

public sealed class DownloadCheckJobHandler(
    DownloadCheckService checks,
    OperationsStore store,
    IDiskUsageProbe disk,
    IOptions<DownloadCheckOptions> options,
    ILogger<DownloadCheckJobHandler> log) : IJobHandler
{
    public JobType Type => JobType.DownloadCheck;

    public async Task<JobHandlerResult> HandleAsync(JobRecord job, CancellationToken ct)
    {
        if (!await store.BoolSettingAsync("DownloadChecks:Enabled", options.Value.Enabled, ct)) return JobHandlerResult.Ok;
        if (DiskPressure.PausesNonessentialWork(disk.Sample()))
        {
            log.LogWarning("Disk usage is high; download check batch {Key} skipped", job.IdempotencyKey);
            return JobHandlerResult.Ok;
        }

        var payload = DownloadCheckPayload.Parse(job.PayloadJson);
        if (payload is null || payload.LinkIds.Count == 0) return JobHandlerResult.Dead("DownloadCheck job without link ids.");
        var maxPerHour = await store.IntSettingAsync("DownloadChecks:MaxPerHour", options.Value.MaxPerHour, ct);
        await checks.RunBatchAsync(payload.LinkIds, maxPerHour, ct);
        return JobHandlerResult.Ok;
    }
}

public sealed class RetentionJobHandler(RetentionService retention) : IJobHandler
{
    public JobType Type => JobType.Retention;

    public async Task<JobHandlerResult> HandleAsync(JobRecord job, CancellationToken ct)
    {
        await retention.RunAsync(ct);
        return JobHandlerResult.Ok;
    }
}

public sealed class TelegramSyncJobHandler(TelegramSyncService telegram) : IJobHandler
{
    public JobType Type => JobType.TelegramSync;

    public async Task<JobHandlerResult> HandleAsync(JobRecord job, CancellationToken ct)
    {
        await telegram.RunAsync(ct);
        return JobHandlerResult.Ok;
    }
}

public sealed class QualityJobHandler(QualityService quality) : IJobHandler
{
    public JobType Type => JobType.QualityScore;

    public async Task<JobHandlerResult> HandleAsync(JobRecord job, CancellationToken ct)
    {
        await quality.RunAsync(ct);
        return JobHandlerResult.Ok;
    }
}

public sealed class NotificationDeliveryJobHandler(NotificationDispatcher dispatcher) : IJobHandler
{
    public JobType Type => JobType.NotificationDelivery;

    public async Task<JobHandlerResult> HandleAsync(JobRecord job, CancellationToken ct)
    {
        // Per-row failures are tracked on the outbox rows themselves; the job only fails on infrastructure errors.
        await dispatcher.DrainAsync(ct);
        return JobHandlerResult.Ok;
    }
}
