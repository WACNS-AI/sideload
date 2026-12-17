using Dapper;
using IPAHub.Contracts.Admin;
using IPAHub.Domain;
using IPAHub.Infrastructure.Persistence;
using MySqlConnector;

namespace IPAHub.Infrastructure.Admin;

/// <summary>
/// What a <c>restore</c> does to the taken-down listings in its scope (spec §10). A restore reverses the takedowns of
/// its own target, and nothing else: a listing returns to the state the moderation actions that still stand give it,
/// replayed with the catalog writer's rules (<see cref="ModerationReplay.Replay"/>). Those actions are the unreversed
/// exclusions and takedowns covering the listing, plus every include (an include of a narrower scope lifts a broader
/// exclusion, as it did when it was taken). Restores are not replayed: a restore lifts only the takedowns it reversed,
/// so restoring a source never re-publishes a listing whose application is still taken down, and an earlier restore of
/// another scope never lifts a later takedown retroactively.
/// <para>So an observation excluded before its source was taken down stays Excluded when the source is restored, a
/// listing still covered by another takedown stays TakenDown, and only a listing no recorded action covers any more
/// returns to the normal rules: Eligible when its source's rights are Permitted, PendingReview otherwise (a restore
/// never approves a listing that was never approved).</para>
/// <para>Coverage is the writer's (<c>source</c>, <c>application</c>, <c>variant</c>, <c>version</c>, and
/// <c>observation</c> = the version-source pair of a download link), except that an application action also covers the
/// variants of applications merged into it, the merge group the application is published as (<see cref="ApplicationMerges"/>).</para>
/// </summary>
internal static class ModerationRestore
{
    private const int Chunk = 1000;
    private static readonly string[] Imposing = [ModerationActions.Exclude, ModerationActions.Takedown];
    private static readonly string[] Lifting = [ModerationActions.Include];

    /// <summary>The eligibility a taken-down listing gets after a restore, from the actions that still cover it. Pure.</summary>
    public static Eligibility Resolve(IEnumerable<(DateTime At, long Id, string Action)> covering, RightsState sourceRights)
    {
        var standing = covering.Where(a => a.Action != ModerationActions.Restore);
        return ModerationReplay.Replay(standing) switch
        {
            Eligibility.TakenDown => Eligibility.TakenDown,
            Eligibility.Excluded => Eligibility.Excluded,
            _ => sourceRights == RightsState.Permitted ? Eligibility.Eligible : Eligibility.PendingReview,
        };
    }

    /// <summary>The applications whose actions cover a variant of <paramref name="applicationId"/>: itself and every
    /// application along its merge chain (at most <see cref="ApplicationMerges.MaxDepth"/> hops, as the reader).</summary>
    public static IReadOnlyList<long> MergeChain(long applicationId, IReadOnlyDictionary<long, long> mergedInto)
    {
        var chain = new List<long> { applicationId };
        var current = applicationId;
        for (var hop = 0; hop < ApplicationMerges.MaxDepth && mergedInto.TryGetValue(current, out var next) && !chain.Contains(next); hop++)
        {
            chain.Add(next);
            current = next;
        }

        return chain;
    }

    /// <summary>A taken-down provenance pair in the restore's scope (all external entries of one version-source pair).</summary>
    public sealed class Row
    {
        public long VersionId { get; set; }
        public long SourceId { get; set; }
        public long VariantId { get; set; }
        public long ApplicationId { get; set; }
        public string RightsState { get; set; } = "";
    }

    private sealed class StandingAction
    {
        public long Id { get; set; }
        public DateTime At { get; set; }
        public string ActionName { get; set; } = "";
        public long ScopeKey { get; set; }
        public long SourceId { get; set; }
    }

    /// <summary>Locks the scope's taken-down rows (<c>FOR UPDATE OF vs</c>: only the provenance rows). Call before the
    /// restore reverses anything, so two concurrent restores of overlapping scopes serialize and the second one sees the
    /// first one's reversal instead of each keeping the other's takedown in force.</summary>
    public static async Task<IReadOnlyList<Row>> LockTakenDownAsync(MySqlConnection c, MySqlTransaction tx, string scopeJoin, string scopeWhere, long id,
        CancellationToken ct)
    {
        var rows = await c.QueryAsync<Row>(new CommandDefinition($"""
            SELECT vs.VersionId, vs.SourceId, ver.VariantId, v.ApplicationId, s.RightsState
            FROM VersionSources vs
            JOIN Versions ver ON ver.Id = vs.VersionId
            JOIN Variants v ON v.Id = ver.VariantId
            JOIN Sources s ON s.Id = vs.SourceId
            {scopeJoin}
            WHERE {scopeWhere} AND vs.Eligibility = @takenDown
            FOR UPDATE OF vs
            """, new { id, takenDown = nameof(Eligibility.TakenDown) }, tx, cancellationToken: ct));
        return rows.DistinctBy(r => (r.VersionId, r.SourceId)).ToList();
    }

    /// <summary>Applies the restore to the locked rows, after its own target's takedowns were marked reversed. Returns
    /// how many provenance rows left TakenDown.</summary>
    public static async Task<int> ApplyAsync(MySqlConnection c, MySqlTransaction tx, IReadOnlyList<Row> rows, CancellationToken ct)
    {
        if (rows.Count == 0) return 0;
        var merges = await ApplicationMerges.LoadAsync(c, tx, ct);
        var chains = rows.Select(r => r.ApplicationId).Distinct().ToDictionary(a => a, a => MergeChain(a, merges));

        var bySource = await LoadAsync(c, tx, ModerationTargetTypes.Source, rows.Select(r => r.SourceId), ct);
        var byApplication = await LoadAsync(c, tx, ModerationTargetTypes.Application, chains.Values.SelectMany(x => x), ct);
        var byVariant = await LoadAsync(c, tx, ModerationTargetTypes.Variant, rows.Select(r => r.VariantId), ct);
        var byVersion = await LoadAsync(c, tx, ModerationTargetTypes.Version, rows.Select(r => r.VersionId), ct);
        var byObservation = await LoadObservationsAsync(c, tx, rows.Select(r => r.VersionId), ct);

        var outcome = new Dictionary<(Eligibility To, long SourceId), List<long>>();
        foreach (var r in rows)
        {
            var covering = new List<StandingAction>();
            covering.AddRange(bySource[r.SourceId]);
            foreach (var app in chains[r.ApplicationId]) covering.AddRange(byApplication[app]);
            covering.AddRange(byVariant[r.VariantId]);
            covering.AddRange(byVersion[r.VersionId]);
            covering.AddRange(byObservation[r.VersionId].Where(o => o.SourceId == r.SourceId));
            var to = Resolve(covering.DistinctBy(a => a.Id).Select(a => (a.At, a.Id, a.ActionName)), EnumText.Parse<RightsState>(r.RightsState));
            if (to == Eligibility.TakenDown) continue;
            var key = (to, r.SourceId);
            (outcome.TryGetValue(key, out var list) ? list : outcome[key] = []).Add(r.VersionId);
        }

        var affected = 0;
        foreach (var ((to, sourceId), versions) in outcome)
        foreach (var chunk in versions.Chunk(Chunk))
            affected += await c.ExecuteAsync(new CommandDefinition("""
                UPDATE VersionSources SET Eligibility = @to
                WHERE SourceId = @sourceId AND VersionId IN @chunk AND Eligibility = @takenDown
                """, new { to = to.ToString(), sourceId, chunk, takenDown = nameof(Eligibility.TakenDown) }, tx, cancellationToken: ct));
        return affected;
    }

    private const string Standing = "((ma.Action IN @imposing AND ma.ReversedAt IS NULL) OR ma.Action IN @lifting)";

    private static async Task<ILookup<long, StandingAction>> LoadAsync(MySqlConnection c, MySqlTransaction tx, string targetType, IEnumerable<long> ids,
        CancellationToken ct)
    {
        var found = new List<StandingAction>();
        foreach (var chunk in ids.Distinct().Chunk(Chunk))
            found.AddRange(await c.QueryAsync<StandingAction>(new CommandDefinition($"""
                SELECT ma.Id, ma.At, ma.Action AS ActionName, ma.TargetId AS ScopeKey, 0 AS SourceId FROM ModerationActions ma
                WHERE ma.TargetType = @targetType AND ma.TargetId IN @chunk AND {Standing}
                """, new { targetType, chunk, imposing = Imposing, lifting = Lifting }, tx, cancellationToken: ct)));
        return found.ToLookup(a => a.ScopeKey);
    }

    /// <summary>Observation actions keyed by the VersionId of their link (with its SourceId).</summary>
    private static async Task<ILookup<long, StandingAction>> LoadObservationsAsync(MySqlConnection c, MySqlTransaction tx, IEnumerable<long> versionIds,
        CancellationToken ct)
    {
        var found = new List<StandingAction>();
        foreach (var chunk in versionIds.Distinct().Chunk(Chunk))
            found.AddRange(await c.QueryAsync<StandingAction>(new CommandDefinition($"""
                SELECT ma.Id, ma.At, ma.Action AS ActionName, l.VersionId AS ScopeKey, l.SourceId FROM ModerationActions ma
                JOIN DownloadLinks l ON l.Id = ma.TargetId
                WHERE ma.TargetType = @observation AND l.VersionId IN @chunk AND {Standing}
                """, new { observation = ModerationTargetTypes.Observation, chunk, imposing = Imposing, lifting = Lifting }, tx, cancellationToken: ct)));
        return found.ToLookup(a => a.ScopeKey);
    }
}
