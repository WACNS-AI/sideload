namespace IPAHub.Domain;

/// <summary>
/// Allowed source status transitions (spec §5). Operational states move automatically; administrative states
/// (Disabled, Quarantined, Retired) are only entered or left by an administrator action.
/// </summary>
public static class SourceLifecycle
{
    private static readonly Dictionary<SourceStatus, SourceStatus[]> Automatic = new()
    {
        [SourceStatus.Discovered] = [SourceStatus.Validating],
        [SourceStatus.Validating] = [SourceStatus.PendingApproval, SourceStatus.Offline],
        [SourceStatus.PendingApproval] = [],
        [SourceStatus.Active] = [SourceStatus.Degraded, SourceStatus.Offline],
        [SourceStatus.Degraded] = [SourceStatus.Active, SourceStatus.Offline],
        [SourceStatus.Offline] = [SourceStatus.Active, SourceStatus.Degraded],
        [SourceStatus.Disabled] = [],
        [SourceStatus.Quarantined] = [],
        [SourceStatus.Retired] = [],
    };

    private static readonly HashSet<SourceStatus> Administrative =
        [SourceStatus.Disabled, SourceStatus.Quarantined, SourceStatus.Retired];

    public static bool IsAdministrative(SourceStatus s) => Administrative.Contains(s);

    /// <summary>States whose sources the scheduler fetches.</summary>
    public static bool IsPolled(SourceStatus s) =>
        s is SourceStatus.Active or SourceStatus.Degraded or SourceStatus.Offline or SourceStatus.Validating;

    /// <summary>States whose last good data may still be published (subject to freshness and eligibility).</summary>
    public static bool MayPublish(SourceStatus s) =>
        s is SourceStatus.Active or SourceStatus.Degraded or SourceStatus.Offline;

    public static bool CanTransitionAutomatically(SourceStatus from, SourceStatus to) =>
        from == to || (Automatic.TryGetValue(from, out var next) && next.Contains(to));

    /// <summary>Administrators may move a source anywhere except back to the pre-review states.</summary>
    public static bool CanTransitionByAdmin(SourceStatus from, SourceStatus to)
    {
        if (to is SourceStatus.Discovered) return false;
        // A retired source can only be brought back for review or kept disabled.
        if (from == SourceStatus.Retired) return to is SourceStatus.Retired or SourceStatus.Disabled or SourceStatus.PendingApproval;
        return true;
    }

    /// <summary>
    /// Health-driven status after a fetch. Never retires on failure (spec §5: never infer retirement from a single
    /// failure). Administrative states are never changed by fetch results.
    /// </summary>
    public static SourceStatus AfterFetch(SourceStatus current, FetchOutcome outcome, int consecutiveFailures,
        int degradedAfter = 2, int offlineAfter = 6)
    {
        if (IsAdministrative(current) || current == SourceStatus.PendingApproval) return current;
        if (current == SourceStatus.Validating)
            return outcome is FetchOutcome.Changed or FetchOutcome.Unchanged or FetchOutcome.NotModified
                ? SourceStatus.PendingApproval
                : consecutiveFailures >= offlineAfter ? SourceStatus.Offline : SourceStatus.Validating;

        return outcome switch
        {
            FetchOutcome.Changed or FetchOutcome.Unchanged or FetchOutcome.NotModified => SourceStatus.Active,
            _ when consecutiveFailures >= offlineAfter => SourceStatus.Offline,
            _ when consecutiveFailures >= degradedAfter => SourceStatus.Degraded,
            _ => current,
        };
    }
}
