using Dapper;
using IPAHub.Application.Ports;
using IPAHub.Infrastructure.Persistence;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace IPAHub.Infrastructure.Operations;

public sealed record RetentionReport(
    int ListingsMarkedAbsent,
    int FetchHistoryDeleted,
    int JobExecutionsDeleted,
    int FinishedJobsDeleted,
    int DownloadChecksDeleted,
    int NotificationsDeleted,
    bool CatalogMarkedDirty);

/// <summary>
/// Daily retention (spec §8, §15). Listings absent beyond the grace period become Eligibility 'Absent' (rows are kept,
/// never deleted); operational history is pruned in batches of <see cref="RetentionOptions.BatchSize"/> rows so no
/// statement holds locks for long. Audit logs are never pruned. Cancelled recurring jobs (an operator's pause of a source's
/// fetching or of publication) are kept, see <see cref="FinishedJobSql"/>.
/// </summary>
public sealed class RetentionService(
    Db db,
    ICatalogState catalog,
    IOptions<RetentionOptions> options,
    IOptions<CatalogOptions> catalogOptions,
    TimeProvider clock,
    ILogger<RetentionService> log)
{
    /// <summary>Safety stop for one run of one table; the next daily run continues.</summary>
    private const int MaxBatchesPerTable = 2000;

    private readonly RetentionOptions _o = options.Value;

    /// <summary>
    /// Finished jobs that may be deleted (a constant SQL fragment, no values): Succeeded ones, and Cancelled ones except the
    /// cancelled recurring work of the scheduler. The scheduler re-enqueues "fetch:{sourceId}" and "publish" in Recurring
    /// mode, which never re-arms a Cancelled job, and skips a source whose fetch job is Cancelled: an operator's cancel is a
    /// lasting pause until an operator retries it or an explicit request re-arms it. Deleting the row would end that pause
    /// silently (the next enqueue finds no row and inserts a fresh job), so those rows stay while their source exists; the
    /// cancelled fetch job of a deleted source goes. Keys as SchedulerService.FetchKey / SchedulerService.PublishKey.
    /// </summary>
    internal const string FinishedJobSql = """
        (State = 'Succeeded'
         OR State = 'Cancelled' AND IdempotencyKey <> 'publish'
            AND (IdempotencyKey NOT LIKE 'fetch:%'
                 OR NOT EXISTS (SELECT 1 FROM Sources s WHERE s.Id = ScheduledJobs.EntityId)))
        """;

    public async Task<RetentionReport> RunAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var batch = Math.Clamp(_o.BatchSize, 1, 50_000);

        var (absent, wasPublishable) = await MarkAbsentAsync(now, batch, ct);
        var dirty = false;
        if (wasPublishable > 0)
        {
            await catalog.MarkDirtyAsync(now, ct);
            dirty = true;
        }

        var fetches = await PruneFetchHistoryAsync(now.UtcDateTime.AddDays(-Math.Max(1, _o.FetchHistoryDays)), Math.Max(0, _o.FetchHistoryKeepPerSource),
            batch, ct);
        var executions = await DeleteBatchedAsync(
            "SELECT Id FROM JobExecutions WHERE StartedAt < @cutoff ORDER BY Id LIMIT @batch",
            "DELETE FROM JobExecutions WHERE Id IN @ids",
            now.UtcDateTime.AddDays(-Math.Max(1, _o.JobExecutionDays)), batch, ct);
        var jobs = await DeleteBatchedAsync(
            $"SELECT Id FROM ScheduledJobs WHERE {FinishedJobSql} AND UpdatedAt < @cutoff ORDER BY Id LIMIT @batch",
            $"DELETE FROM ScheduledJobs WHERE Id IN @ids AND {FinishedJobSql}",
            now.UtcDateTime.AddDays(-Math.Max(1, _o.FinishedJobDays)), batch, ct);
        var checks = await DeleteBatchedAsync(
            "SELECT Id FROM DownloadChecks WHERE CheckedAt < @cutoff ORDER BY Id LIMIT @batch",
            "DELETE FROM DownloadChecks WHERE Id IN @ids",
            now.UtcDateTime.AddDays(-Math.Max(1, _o.DownloadCheckDays)), batch, ct);
        var outbox = await DeleteBatchedAsync(
            "SELECT Id FROM NotificationOutbox WHERE State IN ('Sent','Failed') AND CreatedAt < @cutoff ORDER BY Id LIMIT @batch",
            "DELETE FROM NotificationOutbox WHERE Id IN @ids AND State IN ('Sent','Failed')",
            now.UtcDateTime.AddDays(-Math.Max(1, _o.NotificationDays)), batch, ct);

        var report = new RetentionReport(absent, fetches, executions, jobs, checks, outbox, dirty);
        log.LogInformation("Retention: {Report}", report);
        return report;
    }

    /// <summary>Eligible or pending listings absent longer than Catalog:AbsentGraceDays become 'Absent'. Moderation
    /// outcomes (Excluded, TakenDown) are never touched; ingestion turns 'Absent' back when the source lists it again.</summary>
    private async Task<(int Changed, int WasEligible)> MarkAbsentAsync(DateTimeOffset now, int batch, CancellationToken ct)
    {
        var cutoff = now.UtcDateTime.AddDays(-Math.Max(0, catalogOptions.Value.AbsentGraceDays));
        int changed = 0, wasEligible = 0;
        await using var c = await db.OpenAsync(ct);
        for (var i = 0; i < MaxBatchesPerTable; i++)
        {
            var rows = (await c.QueryAsync<(long VersionId, long SourceId, string ExternalEntryId, string Eligibility)>(new CommandDefinition("""
                SELECT VersionId, SourceId, ExternalEntryId, Eligibility FROM VersionSources
                WHERE AbsentSince IS NOT NULL AND AbsentSince < @cutoff AND Eligibility IN ('Eligible','PendingReview')
                LIMIT @batch
                """, new { cutoff, batch }, cancellationToken: ct))).ToList();
            if (rows.Count == 0) break;

            foreach (var group in rows.GroupBy(r => r.Eligibility))
            foreach (var chunk in group.Chunk(500))
            {
                // Composite keys: one UPDATE per row inside a transaction keeps the statement simple and parameterized.
                await using var tx = await c.BeginTransactionAsync(ct);
                var n = 0;
                foreach (var r in chunk)
                    n += await c.ExecuteAsync(new CommandDefinition("""
                        UPDATE VersionSources SET Eligibility = 'Absent'
                        WHERE VersionId = @VersionId AND SourceId = @SourceId AND ExternalEntryId = @ExternalEntryId
                          AND AbsentSince IS NOT NULL AND AbsentSince < @cutoff AND Eligibility IN ('Eligible','PendingReview')
                        """, new { r.VersionId, r.SourceId, r.ExternalEntryId, cutoff }, tx, cancellationToken: ct));
                await tx.CommitAsync(ct);
                changed += n;
                if (group.Key == "Eligible") wasEligible += n;
            }

            if (rows.Count < batch) break;
        }

        return (changed, wasEligible);
    }

    /// <summary>Fetch history older than the cutoff, except the newest <paramref name="keepPerSource"/> rows of each source.</summary>
    private async Task<int> PruneFetchHistoryAsync(DateTime cutoff, int keepPerSource, int batch, CancellationToken ct)
    {
        var deleted = 0;
        await using var c = await db.OpenAsync(ct);
        var sourceIds = (await c.QueryAsync<long>(new CommandDefinition(
            "SELECT DISTINCT SourceId FROM SourceFetchHistory WHERE StartedAt < @cutoff", new { cutoff }, cancellationToken: ct))).ToList();
        foreach (var sourceId in sourceIds)
        {
            // The oldest row that must be kept: the keepPerSource-th newest. Everything older than both it and the cutoff goes.
            (DateTime StartedAt, long Id)? floor = null;
            if (keepPerSource > 0)
            {
                floor = await c.QuerySingleOrDefaultAsync<(DateTime, long)?>(new CommandDefinition("""
                    SELECT StartedAt, Id FROM SourceFetchHistory WHERE SourceId = @sourceId
                    ORDER BY StartedAt DESC, Id DESC LIMIT 1 OFFSET @offset
                    """, new { sourceId, offset = keepPerSource - 1 }, cancellationToken: ct));
                if (floor is null) continue; // fewer rows than the minimum to keep
            }

            for (var i = 0; i < MaxBatchesPerTable; i++)
            {
                var ids = (await c.QueryAsync<long>(new CommandDefinition("""
                    SELECT Id FROM SourceFetchHistory
                    WHERE SourceId = @sourceId AND StartedAt < @cutoff
                      AND (@hasFloor = 0 OR StartedAt < @floorStarted OR (StartedAt = @floorStarted AND Id < @floorId))
                    ORDER BY StartedAt, Id
                    LIMIT @batch
                    """, new
                {
                    sourceId,
                    cutoff,
                    hasFloor = floor is null ? 0 : 1,
                    floorStarted = floor?.StartedAt ?? DateTime.MinValue,
                    floorId = floor?.Id ?? 0,
                    batch,
                }, cancellationToken: ct))).ToArray();
                if (ids.Length == 0) break;
                deleted += await c.ExecuteAsync(new CommandDefinition("DELETE FROM SourceFetchHistory WHERE Id IN @ids", new { ids }, cancellationToken: ct));
                if (ids.Length < batch) break;
            }
        }

        return deleted;
    }

    private async Task<int> DeleteBatchedAsync(string selectSql, string deleteSql, DateTime cutoff, int batch, CancellationToken ct)
    {
        var deleted = 0;
        await using var c = await db.OpenAsync(ct);
        for (var i = 0; i < MaxBatchesPerTable; i++)
        {
            var ids = (await c.QueryAsync<long>(new CommandDefinition(selectSql, new { cutoff, batch }, cancellationToken: ct))).ToArray();
            if (ids.Length == 0) break;
            deleted += await c.ExecuteAsync(new CommandDefinition(deleteSql, new { ids }, cancellationToken: ct));
            if (ids.Length < batch) break;
        }

        return deleted;
    }
}
