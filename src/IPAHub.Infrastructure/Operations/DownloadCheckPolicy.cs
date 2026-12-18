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

    /// <summary>First retry after an inconclusive (Unknown) probe; doubles per further Unknown in a row, up to
    /// <see cref="Healthy"/>, so a host that keeps answering 5xx/429 is never probed more than hourly.</summary>
    public static readonly TimeSpan UnknownRetry = TimeSpan.FromHours(1);

    /// <summary>Retry after the probe never left this process (no free fetch slot): the upstream was not contacted.</summary>
    public static readonly TimeSpan LocalQueueRetry = TimeSpan.FromMinutes(10);

    /// <summary>Consecutive Unknown results looked at when backing off inconclusive probes (2^(n-1) h reaches 24 h at 6).</summary>
    public const int UnknownHistory = 6;

    /// <summary>An available link resets the failure count. Unknown (the probe could not tell: timeout, 429, 5xx, no
    /// free local fetch slot) is neutral and keeps it. Unavailable, Expired and Blocked count as a failed check.</summary>
    public static int FailuresAfter(LinkState result, int previousFailures) => result switch
    {
        LinkState.Available => 0,
        LinkState.Unknown => Math.Max(0, previousFailures),
        _ => Math.Max(0, previousFailures) + 1,
    };

    /// <summary>
    /// Available: 24 h ± up to 1 h. Unknown: see <see cref="UnknownDelay"/> (<paramref name="consecutiveFailures"/> is then
    /// the number of Unknown results in a row, this one included). Otherwise exponential backoff from 6 h (6, 12, 24, 48,
    /// 96 h …) capped at 7 days, ± up to 10 %. Never below one hour.
    /// </summary>
    public static TimeSpan NextDelay(LinkState result, int consecutiveFailures, long linkId)
    {
        if (result == LinkState.Unknown) return UnknownDelay(consecutiveFailures, linkId);
        var spread = Spread(linkId); // -1 … +1
        if (result == LinkState.Available || consecutiveFailures <= 0)
            return Healthy + TimeSpan.FromMinutes(60 * spread);

        var exponent = Math.Min(consecutiveFailures - 1, 16);
        var backoff = TimeSpan.FromTicks((long)Math.Min(MaxBackoff.Ticks, FirstRetry.Ticks * Math.Pow(2, exponent)));
        var jittered = backoff + TimeSpan.FromTicks((long)(backoff.Ticks * 0.1 * spread));
        if (jittered > MaxBackoff) jittered = MaxBackoff;
        return jittered < TimeSpan.FromHours(1) ? TimeSpan.FromHours(1) : jittered;
    }

    /// <summary>
    /// After an inconclusive probe: a short retry (1 h) that doubles per Unknown in a row (1, 2, 4, 8, 16 h) and is capped
    /// at <see cref="Healthy"/>, ± up to 10 %. The failure count is not touched (<see cref="FailuresAfter"/>).
    /// </summary>
    public static TimeSpan UnknownDelay(int consecutiveUnknown, long linkId)
    {
        var exponent = Math.Clamp(consecutiveUnknown - 1, 0, 16);
        var backoff = TimeSpan.FromTicks((long)Math.Min(Healthy.Ticks, UnknownRetry.Ticks * Math.Pow(2, exponent)));
        return backoff + TimeSpan.FromTicks((long)(backoff.Ticks * 0.1 * Spread(linkId)));
    }

    /// <summary>No free local fetch slot: retry in about <see cref="LocalQueueRetry"/> (± up to 50 %, spread by link so
    /// a saturated batch does not come back all at once).</summary>
    public static TimeSpan LocalQueueDelay(long linkId) =>
        LocalQueueRetry + TimeSpan.FromTicks((long)(LocalQueueRetry.Ticks * 0.5 * Spread(linkId)));

    /// <summary>Whether a link in this state can appear in exports (only Blocked and Expired cannot; spec §11).</summary>
    public static bool IsPublishable(LinkState state) =>
        PublicationPolicy.ListingIsPublishable(Eligibility.Eligible, RightsState.Permitted, state);

    /// <summary>True when a state change moves a link between publishable and non-publishable, so exports change.</summary>
    public static bool ChangesPublication(LinkState before, LinkState after) => IsPublishable(before) != IsPublishable(after);

    /// <summary>
    /// True when a state change keeps the link publishable but moves it into or out of Available. Exports carry one link
    /// per version and prefer an Available one (<c>CatalogReader</c>), so when the version has another link this can change
    /// which URL is exported (a dead link losing to a working one, or a newly confirmed link winning) even though the
    /// publishable set is the same. Moves across the publishable boundary are <see cref="ChangesPublication"/>.
    /// </summary>
    public static bool MayChangeExportedLink(LinkState before, LinkState after) =>
        IsPublishable(before) && IsPublishable(after) && (before == LinkState.Available) != (after == LinkState.Available);

    /// <summary>A retired link (its source no longer lists the URL) is not looked at again for about this long (± up to
    /// 10 %), so it leaves the due range instead of being re-read by every scan. Listing the URL again clears RetiredAt but
    /// not the parked time, and the link is exported again at once with the state it had when it was retired, so this is
    /// how stale that state can get: the daily check interval (<see cref="Healthy"/>), the same as for any other link,
    /// not the 7-day failure backoff (a dead URL could otherwise be published for a week after it is listed again). A
    /// retired link costs one row read and one update per day.</summary>
    public static readonly TimeSpan RetiredRecheck = Healthy;

    /// <summary>A link that cannot be checked for now (its source is not polled, is quarantined or blocked, or no listing
    /// of the link's version by that source can be published) is looked at again after about this long (± up to 10 %).</summary>
    public static readonly TimeSpan IdleRecheck = Healthy;

    /// <summary>When a link that cannot be checked now is looked at again: <see cref="RetiredRecheck"/> for a retired link,
    /// otherwise <see cref="IdleRecheck"/>, from 90 % to 110 % of it by link id (whole seconds) so parked links do not come
    /// back all at once. The scan parks links in one statement with the same integer formula
    /// (<c>seconds * (9000 + id MOD 2001) DIV 10000</c>), see <see cref="ParkSeconds"/>.</summary>
    public static TimeSpan ParkDelay(bool retired, long linkId) =>
        TimeSpan.FromSeconds(ParkSeconds((long)(retired ? RetiredRecheck : IdleRecheck).TotalSeconds, linkId));

    /// <summary><paramref name="intervalSeconds"/> scaled to 90–110 % by link id, in whole seconds (mirrored in SQL).</summary>
    public static long ParkSeconds(long intervalSeconds, long linkId) => intervalSeconds * (9000 + Math.Abs(linkId % 2001)) / 10000;

    /// <summary>Deterministic value in [-1, 1] from the link id.</summary>
    internal static double Spread(long linkId)
    {
        var h = (ulong)linkId * 0x9E3779B97F4A7C15UL;
        h ^= h >> 31;
        return (h % 2001) / 1000.0 - 1.0;
    }
}
