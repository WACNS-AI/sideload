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
/// Unavailable (404/410/DNS) and Expired (401/403, typically an expired signed URL); it is neutral (no failure counted,
/// state kept) and retried soon. A probe that found no free local fetch slot is not a check at all. A link moving between publishable
/// and non-publishable states marks the catalog dirty once per batch, and so does a link moving into or out of Available
/// while its version has another link (exports prefer the Available link, so the exported URL can change).
/// <para>Retired links (<c>DownloadLinks.RetiredAt</c>: the source still lists the version but no longer this URL) are
/// never published, so they are never checked: they are neither listed as due nor probed when a batch names them (a link
/// can be retired between listing and running), and the due scan parks them out of the due range (see <see cref="ListDueAsync"/>).
/// A link listed again is no longer retired and is checked again at the latest when its parked time comes (about a day,
/// <see cref="DownloadCheckPolicy.RetiredRecheck"/>).</para>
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
        public long VersionId { get; set; }
        public string Url { get; set; } = "";
        public string State { get; set; } = "";
        public int ConsecutiveFailures { get; set; }
        public DateTime? NextCheckAt { get; set; }
    }

    /// <summary>Rows of the due range a scan looks at beyond the batch it returns. Links among them that cannot be checked
    /// are parked (moved out of the due range), so a backlog of such links drains by about this many per scan instead of
    /// being walked by every scan.</summary>
    public const int ParkPerScan = 2000;

    /// <summary>Whether link <c>l</c> of source <c>s</c> can be checked now: not retired, its source polled and not
    /// quarantined or blocked, and at least one listing of its version by that source still publishable or awaiting review
    /// (a version the source stopped listing, past its grace period, is 'Absent'). A constant SQL fragment, no values.</summary>
    private const string CheckableSql = """
        l.RetiredAt IS NULL
        AND s.Status IN ('Active','Degraded','Offline')
        AND s.TrustState NOT IN ('Quarantined','Blocked')
        AND EXISTS (SELECT 1 FROM VersionSources vs
                    WHERE vs.VersionId = l.VersionId AND vs.SourceId = l.SourceId AND vs.Eligibility IN ('Eligible','PendingReview'))
        """;

    /// <summary>Links whose check is due, never-checked first (NULL sorts first), then oldest due. Only links that can be
    /// checked are returned (see <see cref="CheckableSql"/>; spec §9: subject to permission and rate limits).
    /// <para>The scan reads the head of the due range (at most <paramref name="max"/> + <see cref="ParkPerScan"/> rows) and
    /// parks the links in it that cannot be checked: their next check moves to about <see cref="DownloadCheckPolicy.RetiredRecheck"/>
    /// (retired) or <see cref="DownloadCheckPolicy.IdleRecheck"/> (source not polled, listing absent or moderated) from now.
    /// Without that, their next check stays in the past for ever and every
    /// scan walks past all of them (index entry, row lookup and source join each) before it finds a due link. A link that
    /// becomes checkable again (listed again, source re-enabled) is checked when its parked time comes, within about a day
    /// (the daily check interval, so its exported state is no staler than any other link's).</para></summary>
    public async Task<IReadOnlyList<long>> ListDueAsync(DateTimeOffset now, int max, CancellationToken ct)
    {
        if (max <= 0) return [];
        await using var c = await db.OpenAsync(ct);
        var rows = (await c.QueryAsync<(long Id, long Checkable)>(new CommandDefinition($"""
            SELECT l.Id, CAST(({CheckableSql}) AS SIGNED) AS Checkable FROM DownloadLinks l
            JOIN Sources s ON s.Id = l.SourceId
            WHERE (l.NextCheckAt IS NULL OR l.NextCheckAt <= @now)
            ORDER BY l.NextCheckAt, l.Id
            LIMIT @scan
            """, new { now = now.UtcDateTime, scan = max + ParkPerScan }, cancellationToken: ct))).ToList();

        var park = rows.Where(r => r.Checkable == 0).Select(r => r.Id).ToArray();
        if (park.Length > 0)
        {
            // Same spread as DownloadCheckPolicy.ParkDelay: seconds * (9000 + id MOD 2001) DIV 10000. Decided from the scan
            // above; the statement touches only DownloadLinks rows (no locks on Sources or VersionSources, which ingestion
            // writes before it touches links), guarded by "still due". A link that became checkable in between waits one
            // park interval.
            var parked = await c.ExecuteAsync(new CommandDefinition("""
                UPDATE DownloadLinks
                SET NextCheckAt = DATE_ADD(@now, INTERVAL
                    (CASE WHEN RetiredAt IS NOT NULL THEN @retiredSeconds ELSE @idleSeconds END) * (9000 + MOD(Id, 2001)) DIV 10000 SECOND)
                WHERE Id IN @park AND (NextCheckAt IS NULL OR NextCheckAt <= @now)
                """, new
            {
                now = now.UtcDateTime,
                park,
                retiredSeconds = (long)DownloadCheckPolicy.RetiredRecheck.TotalSeconds,
                idleSeconds = (long)DownloadCheckPolicy.IdleRecheck.TotalSeconds,
            }, cancellationToken: ct));
            if (parked > 0) log.LogDebug("Download checks: parked {Parked} links that cannot be checked now", parked);
        }

        return rows.Where(r => r.Checkable != 0).Select(r => r.Id).Take(max).ToList();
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
    /// earlier attempt of the same job) is skipped, and so is a link retired since it was listed (not counted at all).
    /// Stops when the hourly budget is used up.</summary>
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
                    "SELECT Id, VersionId, Url, State, ConsecutiveFailures, NextCheckAt FROM DownloadLinks WHERE Id IN @chunk AND RetiredAt IS NULL ORDER BY Id",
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
        if (probe.State == LinkState.Unknown && probe.ErrorCode == FetchErrorCodes.LocalQueueTimeout)
        {
            // No free local fetch slot: the upstream was never contacted, so this is not a check (no history row, no
            // budget, no failure). Only the next check moves, a few minutes out.
            await using var c = await db.OpenAsync(ct);
            await c.ExecuteAsync(new CommandDefinition(
                "UPDATE DownloadLinks SET NextCheckAt = @next WHERE Id = @id",
                new { id = row.Id, next = (now + DownloadCheckPolicy.LocalQueueDelay(row.Id)).UtcDateTime }, cancellationToken: ct));
            return (false, false);
        }

        // Unknown means the probe could not tell (timeout, 429, 5xx): the check is recorded and retried soon (backing off
        // while the results stay inconclusive), but it is neutral: the failure count and the last known state stand, so an
        // inconclusive probe never flips a link in or out of exports nor lengthens its failure backoff.
        var after = probe.State == LinkState.Unknown ? before : probe.State;
        var failures = DownloadCheckPolicy.FailuresAfter(probe.State, row.ConsecutiveFailures);
        var next = now + (probe.State == LinkState.Unknown
            ? DownloadCheckPolicy.UnknownDelay(await UnknownRunAsync(row.Id, ct) + 1, row.Id)
            : DownloadCheckPolicy.NextDelay(probe.State, failures, row.Id));
        var method = probe.Method.Length > 16 ? probe.Method[..16] : probe.Method;
        // Decided before the link is updated: once it is, the link is no longer due, so an interrupted run could not redo it.
        var publication = DownloadCheckPolicy.ChangesPublication(before, after)
            || DownloadCheckPolicy.MayChangeExportedLink(before, after) && await HasOtherLinkAsync(row, ct);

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
        return (before != after, publication);
    }

    /// <summary>Whether the link's version has another link that is not retired. Exports carry one link per version and
    /// prefer an Available one, so a link moving into or out of Available can change the exported URL only then.</summary>
    private async Task<bool> HasOtherLinkAsync(LinkRow row, CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        return await c.ExecuteScalarAsync<long>(new CommandDefinition(
            "SELECT EXISTS (SELECT 1 FROM DownloadLinks WHERE VersionId = @versionId AND Id <> @id AND RetiredAt IS NULL)",
            new { versionId = row.VersionId, id = row.Id }, cancellationToken: ct)) != 0;
    }

    /// <summary>How many of the link's most recent checks were Unknown in a row (at most <see cref="DownloadCheckPolicy.UnknownHistory"/>).</summary>
    private async Task<int> UnknownRunAsync(long linkId, CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        var recent = await c.QueryAsync<string>(new CommandDefinition(
            "SELECT Result FROM DownloadChecks WHERE DownloadId = @linkId ORDER BY CheckedAt DESC, Id DESC LIMIT @take",
            new { linkId, take = DownloadCheckPolicy.UnknownHistory }, cancellationToken: ct));
        return recent.TakeWhile(r => r == nameof(LinkState.Unknown)).Count();
    }
}
