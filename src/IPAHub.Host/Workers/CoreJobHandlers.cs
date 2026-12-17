using IPAHub.Application.Ingestion;
using IPAHub.Application.Ports;
using IPAHub.Application.Publication;
using IPAHub.Domain;

namespace IPAHub.Host.Workers;

/// <summary>Fetches one source. Scheduling of the next fetch is stored on the source row by the ingestion service.</summary>
public sealed class FetchSourceJobHandler(IngestionService ingestion, IJobQueue queue, TimeProvider clock) : IJobHandler
{
    public JobType Type => JobType.FetchSource;

    public async Task<JobHandlerResult> HandleAsync(JobRecord job, CancellationToken ct)
    {
        if (job.EntityId is not { } sourceId) return JobHandlerResult.Dead("FetchSource job without a source id.");
        var result = await ingestion.RunAsync(sourceId, job.CorrelationId, ct, jitter01: (job.Id % 1000) / 1000.0);

        // Discovery: links to other sources found in this document become review candidates (never auto-approved).
        if (result.LinkedSources.Count > 0)
            await queue.EnqueueAsync(JobType.Discovery, sourceId, $"discover-from:{sourceId}", clock.GetUtcNow(), 200, null, ct,
                mode: EnqueueMode.Recurring);

        // A failed fetch is not a failed job: the failure is recorded and the source rescheduled with backoff.
        return JobHandlerResult.Ok;
    }
}

public sealed class PublishJobHandler(PublicationService publication, TimeProvider clock) : IJobHandler
{
    public JobType Type => JobType.Publish;

    public async Task<JobHandlerResult> HandleAsync(JobRecord job, CancellationToken ct)
    {
        var outcome = await publication.PublishAsync(ct);
        return outcome.Error is null
            ? JobHandlerResult.Ok
            : JobHandlerResult.Retry(outcome.Error, clock.GetUtcNow().AddMinutes(Math.Min(30, 2 * job.Attempts)));
    }
}
