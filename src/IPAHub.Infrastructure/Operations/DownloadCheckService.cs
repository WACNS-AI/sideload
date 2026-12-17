using Dapper;
using IPAHub.Application.Ports;
using IPAHub.Domain;
using IPAHub.Infrastructure.Persistence;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace IPAHub.Infrastructure.Operations;

public sealed record DownloadCheckBatchResult(int Checked, int SkippedNotDue, int SkippedBudget, int StateChanges, bool CatalogMarkedDirty);

/// <summary>
/// Download link availability (spec §9): HEAD, or a one-byte range GET where HEAD is refused — never the whole file
/// (<see cref="ISafeFetcher.ProbeAsync"/>). Unknown (could not tell: timeout, 5xx, 429) is kept distinct from
/// Unavailable (404/410/DNS) and Expired (401/403, typically an expired signed URL). A link moving between publishable
/// and non-publishable states marks the catalog dirty once per batch.
/// </summary>
public sealed class DownloadCheckService(
    Db db,
    ISafeFetcher fetcher,
    ICatalogState catalog,
    OperationsMetrics metrics,
    IOptions<DownloadCheckOptions> options,
    TimeProvider clock,
    ILogger<DownloadCheckService> log)
{
    private readonly DownloadCheckOptions _o = options.Value;

    private sealed class LinkRow
    {
        public long Id { get; set; }
        public string Url { get; set; } = "";
        public string State { get; set; } = "";
        public int ConsecutiveFailures { get; set; }
        public DateTime? NextCheckAt { get; set; }
    }

    /// <summary>Links whose check is due, never-checked first (NULL sorts first), then oldest due. Only links of sources that are polled and not quarantined or
    /// blocked are checked (spec §9: subject to permission and rate limits).</summary>
    public async Task<IReadOnlyList<long>> ListDueAsync(DateTimeOffset now, int max, CancellationToken ct)
    {
        if (max <= 0) return [];
        await using var c = await db.OpenAsync(ct);
        var ids = await c.QueryAsync<long>(new CommandDefinition("""
            SELECT l.Id FROM DownloadLinks l
            JOIN Sources s ON s.Id = l.SourceId
            WHERE (l.NextCheckAt IS NULL OR l.NextCheckAt <= @now)
              AND s.Status IN ('Active','Degraded','Offline')
              AND s.TrustState NOT IN ('Quarantined','Blocked')
            ORDER BY l.NextCheckAt, l.Id
            LIMIT @max
            """, new { now = now.UtcDateTime, max }, cancellationToken: ct));
        return ids.ToList();
    }

    /// <summary>Checks performed in the rolling hour before <paramref name="now"/> (the MaxPerHour budget).</summary>
    public async Task<int> ChecksInLastHourAsync(DateTimeOffset now, CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        return await c.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT COUNT(*) FROM DownloadChecks WHERE CheckedAt > @since", new { since = (now - TimeSpan.FromHours(1)).UtcDateTime },
            cancellationToken: ct));
    }

    /// <summary>Probes the given links. Idempotent: a link whose next check is no longer due (already checked by an
    /// earlier attempt of the same job) is skipped. Stops when the hourly budget is used up.</summary>
    public async Task<DownloadCheckBatchResult> RunBatchAsync(IReadOnlyList<long> linkIds, int maxPerHour, CancellationToken ct)
    {
        var start = clock.GetUtcNow();
        var budget = Math.Max(0, maxPerHour - await ChecksInLastHourAsync(start, ct));

        List<LinkRow> rows;
        await using (var c = await db.OpenAsync(ct))
        {
            rows = [];
            foreach (var chunk in linkIds.Distinct().Chunk(500))
                rows.AddRange(await c.QueryAsync<LinkRow>(new CommandDefinition(
                    "SELECT Id, Url, State, ConsecutiveFailures, NextCheckAt FROM DownloadLinks WHERE Id IN @chunk ORDER BY Id",
                    new { chunk }, cancellationToken: ct)));
        }

        var due = rows.Where(r => r.NextCheckAt is null || SourceRepository.Utc(r.NextCheckAt)!.Value <= start).ToList();
        var skippedNotDue = rows.Count - due.Count;
        var toCheck = due.Take(budget).ToList();
        var skippedBudget = due.Count - toCheck.Count;

        var changes = 0;
        var publicationChanged = 0;
        var dirty = false;
        var deadline = TimeSpan.FromSeconds(Math.Clamp(_o.ProbeDeadlineSeconds, 2, 120));
        using var gate = new SemaphoreSlim(Math.Clamp(_o.ProbeConcurrency, 1, 16));
        try
        {
            await Task.WhenAll(toCheck.Select(async row =>
            {
                await gate.WaitAsync(ct);
                try
                {
                    var (changed, publication) = await CheckOneAsync(row, deadline, ct);
                    if (changed) Interlocked.Increment(ref changes);
                    if (publication) Interlocked.Increment(ref publicationChanged);
                }
                finally
                {
                    gate.Release();
                }
            }));
        }
        finally
        {
            // Links already updated are not due again, so a rerun would never mark the catalog: mark it even when the
            // batch was interrupted (shutdown, database error) after some links changed.
            if (Volatile.Read(ref publicationChanged) > 0)
            {
                await catalog.MarkDirtyAsync(clock.GetUtcNow(), CancellationToken.None);
                dirty = true;
            }
        }

        if (toCheck.Count > 0)
            log.LogInformation("Download checks: {Checked} checked, {Changed} state changes, {NotDue} not due, {OverBudget} over the hourly budget",
                toCheck.Count, changes, skippedNotDue, skippedBudget);
        return new DownloadCheckBatchResult(toCheck.Count, skippedNotDue, skippedBudget, changes, dirty);
    }

    private async Task<(bool Changed, bool PublicationChanged)> CheckOneAsync(LinkRow row, TimeSpan deadline, CancellationToken ct)
    {
        LinkProbeResult probe;
        try
        {
            probe = await fetcher.ProbeAsync(row.Url, deadline, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // A probe that blew up tells us nothing about the link.
            log.LogWarning("Probe of link {LinkId} ({Url}) failed: {Error}", row.Id, UrlCanonicalizer.Redact(row.Url), ex.GetType().Name);
            probe = new LinkProbeResult(LinkState.Unknown, null, "none", null, TimeSpan.Zero, "probe_error");
        }

        var now = clock.GetUtcNow();
        var before = EnumText.Parse<LinkState>(row.State);
        // Unknown means the probe could not tell (timeout, 429, 5xx): the check is recorded and backs off, but the last
        // known state stands, so an inconclusive probe never flips a link in or out of exports.
        var after = probe.State == LinkState.Unknown ? before : probe.State;
        var failures = DownloadCheckPolicy.FailuresAfter(probe.State, row.ConsecutiveFailures);
        var next = now + DownloadCheckPolicy.NextDelay(probe.State, failures, row.Id);
        var method = probe.Method.Length > 16 ? probe.Method[..16] : probe.Method;

        await db.InTransactionAsync(async (c, tx) =>
        {
            await c.ExecuteAsync(new CommandDefinition("""
                INSERT INTO DownloadChecks (DownloadId, CheckedAt, Method, HttpStatus, Result, LatencyMs)
                VALUES (@id, @now, @method, @status, @result, @latency)
                """, new
            {
                id = row.Id,
                now = now.UtcDateTime,
                method,
                status = probe.HttpStatus,
                result = probe.State.ToString(),
                latency = (int)Math.Min(int.MaxValue, Math.Max(0, probe.Latency.TotalMilliseconds)),
            }, tx, cancellationToken: ct));
            await c.ExecuteAsync(new CommandDefinition("""
                UPDATE DownloadLinks SET State = @state, LastCheckedAt = @now, ConsecutiveFailures = @failures, NextCheckAt = @next
                WHERE Id = @id
                """, new { id = row.Id, state = after.ToString(), now = now.UtcDateTime, failures, next = next.UtcDateTime }, tx,
                cancellationToken: ct));
            return 0;
        }, ct);

        metrics.DownloadChecks.Add(1, new KeyValuePair<string, object?>("result", probe.State.ToString()));
        return (before != after, DownloadCheckPolicy.ChangesPublication(before, after));
    }
}
