using Dapper;
using IPAHub.Application.Ports;
using IPAHub.Contracts.Admin;
using IPAHub.Domain;
using IPAHub.Infrastructure.Persistence;
using Microsoft.Extensions.Logging;

namespace IPAHub.Infrastructure.Admin;

/// <summary>POST /admin/sources/bulk-update: the same values on every source that matches a filter.</summary>
public sealed partial class AdminSourceService
{
    /// <summary>Sources per transaction of a bulk update: short enough that fetches never wait long for a source's row.</summary>
    public const int BulkUpdateBatch = 200;

    /// <summary>The checked fields of a <see cref="SourceBulkFields"/>; null is "not given".</summary>
    private sealed record BulkValues(SourceStatus? Status, RightsState? Rights, TrustState? Trust, SourceVisibility? Visibility)
    {
        public bool IsEmpty => Status is null && Rights is null && Trust is null && Visibility is null;

        public bool SameAs(SourceRecord s) => (Status ?? s.Status) == s.Status && (Rights ?? s.RightsState) == s.RightsState
            && (Trust ?? s.TrustState) == s.TrustState && (Visibility ?? s.Visibility) == s.Visibility;

        public bool CanApplyTo(SourceStatus current) => Status is not { } to || to == current || SourceLifecycle.CanTransitionByAdmin(current, to);

        public object AuditView() => new { Status = Status?.ToString(), Rights = Rights?.ToString(), Trust = Trust?.ToString(), Visibility = Visibility?.ToString() };
    }

    private const string BulkFilterSql = """
        (@status IS NULL OR Status = @status) AND (@rights IS NULL OR RightsState = @rights)
          AND (@trust IS NULL OR TrustState = @trust) AND (@visibility IS NULL OR Visibility = @visibility)
        """;

    /// <summary>Checks <paramref name="fields"/>. A blank value is an error, never "no filter": it would match everything.</summary>
    private static string? CheckBulkFields(SourceBulkFields? fields, string name, out BulkValues values)
    {
        values = new BulkValues(null, null, null, null);
        SourceStatus? status = null;
        RightsState? rights = null;
        TrustState? trust = null;
        if (fields?.Status is { } s)
        {
            if (!AdminValidation.TryParseName<SourceStatus>(s, out var v)) return $"Unknown status in {name}.";
            status = v;
        }

        if (fields?.Rights is { } r)
        {
            if (!AdminValidation.TryParseName<RightsState>(r, out var v)) return $"Unknown rights state in {name}.";
            rights = v;
        }

        if (fields?.VerificationStatus is { } t)
        {
            if (t.Trim().Equals("Verified", StringComparison.OrdinalIgnoreCase)) trust = TrustState.PublisherVerified;
            else if (AdminValidation.TryParseName<TrustState>(t, out var v)) trust = v;
            else return $"Unknown verificationStatus in {name}.";
        }

        SourceVisibility? visibility = fields?.Published is { } p ? p ? SourceVisibility.Listed : SourceVisibility.Unlisted : null;
        values = new BulkValues(status, rights, trust, visibility);
        return values.IsEmpty ? $"{name} needs at least one of status, rights, verificationStatus and published." : null;
    }

    /// <summary>
    /// A dry run counts; a real run changes every matched source that differs, with the rules, side effects and
    /// source.update audit row of <see cref="UpdateAsync"/>, in set-based statements. It works in transactions of
    /// <see cref="BulkUpdateBatch"/> sources. Each one locks its rows and filters them again, so a source someone else
    /// changed since the count is left alone. Batches that committed stay committed if a later one fails; one more audit
    /// row (source.bulk-update) records the request and how far it got.
    /// </summary>
    public async Task<AdminResult<SourceBulkUpdateResultDto>> BulkUpdateAsync(SourceBulkUpdateRequest req, AdminActor actor, CancellationToken ct)
    {
        if (AdminValidation.CheckReason(req.Reason) is { } reasonError) return AdminResult<SourceBulkUpdateResultDto>.Invalid(reasonError);
        if (CheckBulkFields(req.Filter, "filter", out var filter) is { } filterError) return AdminResult<SourceBulkUpdateResultDto>.Invalid(filterError);
        if (CheckBulkFields(req.Set, "set", out var set) is { } setError) return AdminResult<SourceBulkUpdateResultDto>.Invalid(setError);
        var dryRun = req.DryRun ?? true;
        if (req.ExpectedCount is < 0) return AdminResult<SourceBulkUpdateResultDto>.Invalid("expectedCount must not be negative.");
        if (!dryRun && req.ExpectedCount is null)
            return AdminResult<SourceBulkUpdateResultDto>.Invalid("expectedCount is required when dryRun is false. Send the matched count of a dry run.");

        List<SourceRecord> matched;
        await using (var c = await db.OpenAsync(ct))
            matched = (await c.QueryAsync<SourceRepository.Row>(new CommandDefinition(
                $"SELECT Id, Status, TrustState, RightsState, Visibility FROM Sources WHERE {BulkFilterSql} ORDER BY Id", BulkFilterArgs(filter),
                cancellationToken: ct))).Select(r => r.ToRecord()).ToList();

        var notAllowed = matched.Count(s => !set.CanApplyTo(s.Status));
        var targets = matched.Where(s => set.CanApplyTo(s.Status) && !set.SameAs(s)).Select(s => s.Id).ToList();
        if (dryRun)
        {
            static Dictionary<string, int> Count<T>(IEnumerable<T> values) where T : struct, Enum =>
                values.GroupBy(v => v).OrderBy(g => g.Key).ToDictionary(g => g.Key.ToString(), g => g.Count());
            return AdminResult<SourceBulkUpdateResultDto>.Ok(new SourceBulkUpdateResultDto(matched.Count, WouldUpdate: targets.Count, NotAllowed: notAllowed,
                ByStatus: Count(matched.Select(s => s.Status)), ByRights: Count(matched.Select(s => s.RightsState)),
                ByVerificationStatus: Count(matched.Select(s => s.TrustState))));
        }

        if (req.ExpectedCount != matched.Count)
            return AdminResult<SourceBulkUpdateResultDto>.Conflict(
                $"The filter matches {matched.Count} sources now, not {req.ExpectedCount}. Nothing was changed; do a dry run again.");
        if (notAllowed > 0)
            return AdminResult<SourceBulkUpdateResultDto>.Conflict(
                $"{notAllowed} of the {matched.Count} matched sources cannot move to {set.Status} from their current status. Nothing was changed; narrow the filter.");

        // From here on a closed connection does not stop the run halfway.
        var now = clock.GetUtcNow();
        var updated = 0;
        try
        {
            foreach (var batch in targets.Chunk(BulkUpdateBatch)) updated += await BulkUpdateBatchAsync(batch, filter, set, req.Reason!, actor, now);
        }
        finally
        {
            if (targets.Count > 0)
                await audit.AuditAsync(actor, "source.bulk-update", "Source", "bulk", req.Reason!, null,
                    new { Filter = filter.AuditView(), Set = set.AuditView(), Matched = matched.Count, Updated = updated }, now);
        }

        return AdminResult<SourceBulkUpdateResultDto>.Ok(new SourceBulkUpdateResultDto(matched.Count, Updated: updated));
    }

    private static DynamicParameters BulkFilterArgs(BulkValues filter)
    {
        var args = new DynamicParameters();
        args.Add("status", filter.Status?.ToString());
        args.Add("rights", filter.Rights?.ToString());
        args.Add("trust", filter.Trust?.ToString());
        args.Add("visibility", filter.Visibility?.ToString());
        return args;
    }

    /// <summary>One transaction of a bulk update: the steps of <see cref="UpdateAsync"/>, in its order, for a set of sources.</summary>
    private async Task<int> BulkUpdateBatchAsync(long[] ids, BulkValues filter, BulkValues set, string reason, AdminActor actor, DateTimeOffset now)
    {
        var ct = CancellationToken.None;
        int updated;
        long[] moved;
        await using (var c = await db.OpenAsync(ct))
        {
            (updated, moved) = await CatalogWriter.InTransactionAsync(c, async tx =>
            {
                var args = BulkFilterArgs(filter);
                args.Add("ids", ids);
                var changes = (await c.QueryAsync<SourceRepository.Row>(new CommandDefinition(
                        $"SELECT {SourceRepository.Columns} FROM Sources WHERE Id IN @ids AND {BulkFilterSql} ORDER BY Id FOR UPDATE", args, tx, cancellationToken: ct)))
                    .Select(r => r.ToRecord()).Where(s => set.CanApplyTo(s.Status) && !set.SameAs(s))
                    .Select(b => (Before: b, After: b with
                    {
                        Status = set.Status ?? b.Status,
                        TrustState = set.Trust ?? b.TrustState,
                        RightsState = set.Rights ?? b.RightsState,
                        Visibility = set.Visibility ?? b.Visibility,
                    })).ToList();
                if (changes.Count == 0) return (0, Array.Empty<long>());

                // NextRunAt is assigned first: MySQL evaluates left to right, and it reads the old status.
                await c.ExecuteAsync(new CommandDefinition("""
                    UPDATE Sources SET
                      NextRunAt = IF(@status = 'Active' AND Status <> 'Active', @now, NextRunAt),
                      Status = COALESCE(@status, Status), TrustState = COALESCE(@trust, TrustState), RightsState = COALESCE(@rights, RightsState),
                      UpdatedAt = @now, RowVersion = RowVersion + 1
                    WHERE Id IN @changed
                    """, new
                {
                    status = set.Status?.ToString(),
                    trust = set.Trust?.ToString(),
                    rights = set.Rights?.ToString(),
                    now = now.UtcDateTime,
                    changed = changes.Select(x => x.Before.Id).ToArray(),
                }, tx, cancellationToken: ct));

                var transitions = changes.Where(x => x.Before.Visibility != x.After.Visibility).ToList();
                var transitionIds = transitions.Select(x => x.Before.Id).ToArray();
                if (transitionIds.Length > 0)
                {
                    await SourceVisibilityTransitions.ApplyAsync(c, tx, transitionIds, set.Visibility!.Value, now.UtcDateTime, ct);
                    if (set.Visibility == SourceVisibility.Unlisted) await AdminTransactional.EnqueuePublishAsync(c, tx, now, ct);
                    var polled = transitions.Where(x => SourceLifecycle.IsPolled(x.After.Status)).Select(x => x.Before.Id).ToArray();
                    if (polled.Length > 0) await AdminTransactional.EnqueueFetchesAsync(c, tx, polled, now, RefreshPriority, FetchMaxAttempts, ct);
                }

                foreach (var grant in changes.GroupBy(x => RightsGrantPromotionSql(x.Before, x.After)).Where(g => g.Key is not null))
                    await c.ExecuteAsync(new CommandDefinition(grant.Key!, new { ids = grant.Select(x => x.Before.Id).ToArray() }, tx, cancellationToken: ct));

                if (changes.Any(x => AffectsPublication(x.Before, x.After))) await AdminTransactional.MarkCatalogDirtyAsync(c, tx, now, ct);

                var settings = (await c.QueryAsync<(long Id, string? Json)>(new CommandDefinition(
                    "SELECT Id, SettingsJson FROM Sources WHERE Id IN @changed", new { changed = changes.Select(x => x.Before.Id).ToArray() }, tx,
                    cancellationToken: ct))).ToDictionary(r => r.Id, r => r.Json);
                await audit.AuditManyAsync(c, tx, actor, "source.update", "Source", reason, changes.Select(x =>
                {
                    var tokenCleared = x.Before.Visibility == SourceVisibility.Unlisted && x.After.Visibility == SourceVisibility.Listed
                        && x.Before.FeedTokenPrefix is not null;
                    var after = AdminSupport.AuditView(tokenCleared ? x.After with { FeedTokenPrefix = null } : x.After, settings[x.Before.Id]);
                    return (Id(x.Before.Id), (object?)AdminSupport.AuditView(x.Before, settings[x.Before.Id]), (object?)(tokenCleared ? WithTokenRevoked(after) : after));
                }).ToList(), now);
                return (changes.Count, transitionIds);
            }, ct);
        }

        // After the commit and best effort, for the reasons given in UpdateAsync.
        if (moved.Length > 0)
        {
            try
            {
                await SourcePublicationSweep.ApplyAsync(db, moved, now, ct);
            }
#pragma warning disable CA1031 // The change is committed; the sweep is a best-effort follow-up.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                _log.LogWarning(ex, "The publication sweep after a bulk visibility change of {Count} sources failed; their next observation applies the same rule.",
                    moved.Length);
            }
        }

        return updated;
    }
}
