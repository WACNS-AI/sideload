using IPAHub.Domain;

namespace IPAHub.Infrastructure.Operations;

/// <summary>
/// When to probe a download link again (spec §6: staggered daily; §9: unknown is distinct from dead). Pure: the
/// jitter is derived from the link id so every worker computes the same schedule.
/// </summary>
public static class DownloadCheckPolicy
{
    public static readonly TimeSpan Healthy = TimeSpan.FromHours(24);
    public static readonly TimeSpan FirstRetry = TimeSpan.FromHours(6);
    public static readonly TimeSpan MaxBackoff = TimeSpan.FromDays(7);

    /// <summary>An available link resets the failure count; anything else (including Unknown, which means the probe
    /// could not tell) counts as a failed check for scheduling purposes only.</summary>
    public static int FailuresAfter(LinkState result, int previousFailures) =>
        result == LinkState.Available ? 0 : Math.Max(0, previousFailures) + 1;

    /// <summary>
    /// Available: 24 h ± up to 1 h. Otherwise exponential backoff from 6 h (6, 12, 24, 48, 96 h …) capped at 7 days,
    /// ± up to 10 %. Never below one hour.
    /// </summary>
    public static TimeSpan NextDelay(LinkState result, int consecutiveFailures, long linkId)
    {
        var spread = Spread(linkId); // -1 … +1
        if (result == LinkState.Available || consecutiveFailures <= 0)
            return Healthy + TimeSpan.FromMinutes(60 * spread);

        var exponent = Math.Min(consecutiveFailures - 1, 16);
        var backoff = TimeSpan.FromTicks((long)Math.Min(MaxBackoff.Ticks, FirstRetry.Ticks * Math.Pow(2, exponent)));
        var jittered = backoff + TimeSpan.FromTicks((long)(backoff.Ticks * 0.1 * spread));
        if (jittered > MaxBackoff) jittered = MaxBackoff;
        return jittered < TimeSpan.FromHours(1) ? TimeSpan.FromHours(1) : jittered;
    }

    /// <summary>Whether a link in this state can appear in exports (only Blocked and Expired cannot; spec §11).</summary>
    public static bool IsPublishable(LinkState state) =>
        PublicationPolicy.ListingIsPublishable(Eligibility.Eligible, RightsState.Permitted, state);

    /// <summary>True when a state change moves a link between publishable and non-publishable, so exports change.</summary>
    public static bool ChangesPublication(LinkState before, LinkState after) => IsPublishable(before) != IsPublishable(after);

    /// <summary>Deterministic value in [-1, 1] from the link id.</summary>
    internal static double Spread(long linkId)
    {
        var h = (ulong)linkId * 0x9E3779B97F4A7C15UL;
        h ^= h >> 31;
        return (h % 2001) / 1000.0 - 1.0;
    }
}
