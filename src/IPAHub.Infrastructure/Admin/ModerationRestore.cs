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
/// <para>Unlisted sources: a listing of a Listed source whose application, variant or version is still a placeholder
/// (<c>UnlistedOnly = 1</c>; only possible between an Unlisted to Listed change and the source's next observation, see
/// <see cref="SourceVisibilityTransitions"/>) returns to PendingReview, never Eligible: that observation adopts the
/// placeholders and promotes it. A listing of an Unlisted source follows the normal rules (it is never public).</para>
/// <para>Coverage is the writer's (<c>source</c>, <c>application</c>, <c>variant</c>, <c>version</c>, and
/// <c>observation</c> = the version-source pair of a download link), except that an application action also covers the
/// variants of applications merged into it, the merge group the application is published as (<see cref="ApplicationMerges"/>).
/// The same replay keeps merges consistent: a merge imposes the target's standing actions on the merged application's
/// listings (<see cref="ImposeAsync"/>), and an unmerge returns them to what still covers them (<see cref="ApplyAsync"/>).</para>
/// </summary>
internal static class ModerationRestore
{
    private const int Chunk = 1000;
    private static readonly string[] Imposing = [ModerationActions.Exclude, ModerationActions.Takedown];
    private static readonly string[] Lifting = [ModerationActions.Include];

    /// <summary>The eligibility a taken-down listing gets after a restore, from the actions that still cover it. Pure.</summary>
    public static Eligibility Resolve(IEnumerable<(DateTime At, long Id, string Action)> covering, RightsState sourceRights) =>
        Lift(Imposed(covering), sourceRights, awaitsObservation: false);

    /// <summary>As <see cref="Resolve(IEnumerable{ValueTuple{DateTime, long, string}}, RightsState)"/>, for a listing
    /// that may still point at a placeholder: <paramref name="awaitsObservation"/> (<see cref="AwaitsObservation"/>) keeps
    /// it PendingReview where the normal rules would make it Eligible. Pure.</summary>
    public static Eligibility Resolve(IEnumerable<(DateTime At, long Id, string Action)> covering, RightsState sourceRights, bool awaitsObservation) =>
        Lift(Imposed(covering), sourceRights, awaitsObservation);

    /// <summary>True for a listing of a Listed source whose application, variant or version is still a placeholder: it
    /// waits for the source's next observation, which adopts the placeholders, before it may be published. Pure.</summary>
    public static bool AwaitsObservation(SourceVisibility sourceVisibility, bool onPlaceholder) =>
        onPlaceholder && sourceVisibility == SourceVisibility.Listed;

    /// <summary>A moderated listing returns to what still stands, or to the normal rules (by source rights) when nothing
    /// does; a listing that awaits its source's observation never becomes Eligible here.</summary>
    private static Eligibility Lift(Eligibility? imposed, RightsState sourceRights, bool awaitsObservation) => imposed switch
    {
        Eligibility.TakenDown => Eligibility.TakenDown,
        Eligibility.Excluded => Eligibility.Excluded,
        _ => sourceRights == RightsState.Permitted && !awaitsObservation ? Eligibility.Eligible : Eligibility.PendingReview,
    };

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

    /// <summary>The provenance rows of one version-source pair in one eligibility (all their external entries).</summary>
    public sealed class Row
    {
        public long VersionId { get; set; }
        public long SourceId { get; set; }
        public long VariantId { get; set; }
        public long ApplicationId { get; set; }
        public string RightsState { get; set; } = "";
        public string? Visibility { get; set; }
        /// <summary>The application, variant or version of the row is a placeholder (<c>UnlistedOnly = 1</c>).</summary>
        public bool OnPlaceholder { get; set; }
        public string Eligibility { get; set; } = "";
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
    public static Task<IReadOnlyList<Row>> LockTakenDownAsync(MySqlConnection c, MySqlTransaction tx, string scopeJoin, string scopeWhere, long id,
        CancellationToken ct) =>
        LockAsync(c, tx, scopeJoin, scopeWhere, id, [Eligibility.TakenDown], ct);

    /// <summary>Locks the rows of the scope that are in one of <paramref name="states"/>.</summary>
    public static async Task<IReadOnlyList<Row>> LockAsync(MySqlConnection c, MySqlTransaction tx, string scopeJoin, string scopeWhere, long id,
        IReadOnlyCollection<Eligibility> states, CancellationToken ct)
    {
        var rows = await c.QueryAsync<Row>(new CommandDefinition($"""
            SELECT vs.VersionId, vs.SourceId, ver.VariantId, v.ApplicationId, s.RightsState, s.Visibility,
                   NOT ({SourceVisibilityTransitions.NoPlaceholderSql}) AS OnPlaceholder, vs.Eligibility
            FROM VersionSources vs
            JOIN Versions ver ON ver.Id = vs.VersionId
            JOIN Variants v ON v.Id = ver.VariantId
            JOIN Applications a ON a.Id = v.ApplicationId
            JOIN Sources s ON s.Id = vs.SourceId
            {scopeJoin}
            WHERE {scopeWhere} AND vs.Eligibility IN @states
            FOR UPDATE OF vs
            """, new { id, states = states.Select(e => e.ToString()).ToArray() }, tx, cancellationToken: ct));
        return rows.DistinctBy(r => (r.VersionId, r.SourceId, r.Eligibility)).ToList();
    }

    /// <summary>
    /// Returns each locked moderated row to what the actions still covering it impose (<see cref="Resolve"/>). Used by a
    /// restore, after its own target's takedowns were marked reversed, and by an unmerge, whose application's rows are no
    /// longer covered by the former merge target's actions. Returns how many rows changed.
    /// </summary>
    public static Task<int> ApplyAsync(MySqlConnection c, MySqlTransaction tx, IReadOnlyList<Row> rows, CancellationToken ct) =>
        RecomputeAsync(c, tx, rows, (row, imposed) => Lift(imposed, EnumText.Parse<RightsState>(row.RightsState),
            AwaitsObservation(EnumText.Parse<SourceVisibility>(row.Visibility), row.OnPlaceholder)), ct);

    /// <summary>
    /// After a merge: the merged application's rows are now published under the target, so the target's standing
    /// application-scope takedown or exclusion applies to them (with the writer's precedence,
    /// <see cref="ModerationReplay.Merge"/>: TakenDown always wins, Excluded replaces anything but TakenDown). Nothing is
    /// lifted by a merge. Returns how many rows changed.
    /// </summary>
    public static Task<int> ImposeAsync(MySqlConnection c, MySqlTransaction tx, IReadOnlyList<Row> rows, CancellationToken ct) =>
        RecomputeAsync(c, tx, rows, (row, imposed) =>
        {
            var current = EnumText.Parse<Eligibility>(row.Eligibility);
            return imposed is { } i ? ModerationReplay.Merge(current, i) : current;
        }, ct);

    /// <summary>The moderation state the standing actions covering each row impose (restores not replayed), and the
    /// update to the eligibility <paramref name="decide"/> derives from it.</summary>
    private static async Task<int> RecomputeAsync(MySqlConnection c, MySqlTransaction tx, IReadOnlyList<Row> rows, Func<Row, Eligibility?, Eligibility> decide,
        CancellationToken ct)
    {
        if (rows.Count == 0) return 0;
        var merges = await ApplicationMerges.LoadAsync(c, tx, ct);
        var chains = rows.Select(r => r.ApplicationId).Distinct().ToDictionary(a => a, a => MergeChain(a, merges));

        var bySource = await LoadAsync(c, tx, ModerationTargetTypes.Source, rows.Select(r => r.SourceId), ct);
        var byApplication = await LoadAsync(c, tx, ModerationTargetTypes.Application, chains.Values.SelectMany(x => x), ct);
        var byVariant = await LoadAsync(c, tx, ModerationTargetTypes.Variant, rows.Select(r => r.VariantId), ct);
        var byVersion = await LoadAsync(c, tx, ModerationTargetTypes.Version, rows.Select(r => r.VersionId), ct);
        var byObservation = await LoadObservationsAsync(c, tx, rows.Select(r => r.VersionId), ct);

        var outcome = new Dictionary<(string From, Eligibility To, long SourceId), List<long>>();
        foreach (var r in rows)
        {
            var covering = new List<StandingAction>();
            covering.AddRange(bySource[r.SourceId]);
            foreach (var app in chains[r.ApplicationId]) covering.AddRange(byApplication[app]);
            covering.AddRange(byVariant[r.VariantId]);
            covering.AddRange(byVersion[r.VersionId]);
            covering.AddRange(byObservation[r.VersionId].Where(o => o.SourceId == r.SourceId));
            var imposed = Imposed(covering.DistinctBy(a => a.Id).Select(a => (a.At, a.Id, a.ActionName)));
            var to = decide(r, imposed);
            if (to.ToString() == r.Eligibility) continue;
            var key = (r.Eligibility, to, r.SourceId);
            (outcome.TryGetValue(key, out var list) ? list : outcome[key] = []).Add(r.VersionId);
        }

        var affected = 0;
        foreach (var ((from, to, sourceId), versions) in outcome)
        foreach (var chunk in versions.Chunk(Chunk))
            affected += await c.ExecuteAsync(new CommandDefinition("""
                UPDATE VersionSources SET Eligibility = @to
                WHERE SourceId = @sourceId AND VersionId IN @chunk AND Eligibility = @from
                """, new { to = to.ToString(), sourceId, chunk, from }, tx, cancellationToken: ct));
        return affected;
    }

    /// <summary>What the standing actions impose: <see cref="ModerationReplay.Replay"/> without restores (a restore
    /// lifts only the takedowns it reversed, which are no longer standing). Pure.</summary>
    public static Eligibility? Imposed(IEnumerable<(DateTime At, long Id, string Action)> covering) =>
        ModerationReplay.Replay(covering.Where(a => a.Action != ModerationActions.Restore));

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
