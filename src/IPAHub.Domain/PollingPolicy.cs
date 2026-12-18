namespace IPAHub.Domain;

public enum ActivityTier
{
    ExtremelyActive,
    HighlyActive,
    Active,
    Normal,
    Low,
    Inactive,
    Dormant,
}

/// <summary>Adaptive polling (spec §6). Pure: randomness is passed in so tests are deterministic.</summary>
public static class PollingPolicy
{
    public static readonly TimeSpan MinimumInterval = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan MaximumBackoff = TimeSpan.FromHours(24);
    /// <summary>Wait after a permanent failure (401/403/404/410/451, blocked destination, bad URL). Retrying sooner will
    /// not fix these (spec §6: do not retry permanent failures indiscriminately), so they skip the transient backoff.</summary>
    public static readonly TimeSpan PermanentFailureDelay = TimeSpan.FromHours(24);

    public static TimeSpan IntervalFor(ActivityTier tier) => tier switch
    {
        ActivityTier.ExtremelyActive => TimeSpan.FromMinutes(5),
        ActivityTier.HighlyActive => TimeSpan.FromMinutes(10),
        ActivityTier.Active => TimeSpan.FromMinutes(15),
        ActivityTier.Normal => TimeSpan.FromMinutes(30),
        ActivityTier.Low => TimeSpan.FromHours(1),
        ActivityTier.Inactive => TimeSpan.FromHours(6),
        _ => TimeSpan.FromHours(24),
    };

    /// <summary>Tier from how many content changes were observed in the last 7 days.</summary>
    public static ActivityTier TierFromChanges(int changesLast7Days, TimeSpan? sinceLastChange)
    {
        if (sinceLastChange is { } since && since > TimeSpan.FromDays(90)) return ActivityTier.Dormant;
        if (sinceLastChange is { } s2 && s2 > TimeSpan.FromDays(30)) return ActivityTier.Inactive;
        return changesLast7Days switch
        {
            >= 100 => ActivityTier.ExtremelyActive,
            >= 40 => ActivityTier.HighlyActive,
            >= 14 => ActivityTier.Active,
            >= 4 => ActivityTier.Normal,
            >= 1 => ActivityTier.Low,
            _ => ActivityTier.Inactive,
        };
    }

    /// <summary>
    /// Next delay after a fetch. Success: the tier interval, never below <paramref name="minimum"/> (an admin override
    /// or the 5-minute floor). Failure: exponential backoff from the tier interval, capped at 24 h, with ±20 % jitter.
    /// A Retry-After from the upstream wins when it is longer, capped at 24 h (spec §6).
    /// A permanent failure (<paramref name="permanentFailure"/>) waits <see cref="PermanentFailureDelay"/> with ±10 %
    /// jitter from the first failure on, whatever the tier, the failure count or a Retry-After; only a longer
    /// administrative <paramref name="minimum"/> extends it.
    /// </summary>
    public static TimeSpan NextDelay(ActivityTier tier, int consecutiveFailures, TimeSpan? retryAfter, double jitter01,
        TimeSpan? minimum = null, bool permanentFailure = false)
    {
        var floor = minimum is { } m && m > MinimumInterval ? m : MinimumInterval;
        if (permanentFailure)
        {
            var permanent = TimeSpan.FromSeconds(PermanentFailureDelay.TotalSeconds * (0.9 + 0.2 * Math.Clamp(jitter01, 0, 1)));
            return permanent < floor ? floor : permanent;
        }

        var baseInterval = IntervalFor(tier);
        if (baseInterval < floor) baseInterval = floor;

        TimeSpan delay;
        if (consecutiveFailures <= 0)
        {
            delay = baseInterval;
        }
        else
        {
            var exp = Math.Min(consecutiveFailures - 1, 10);
            var backoff = TimeSpan.FromMinutes(Math.Max(5, baseInterval.TotalMinutes / 2) * Math.Pow(2, exp));
            delay = backoff > MaximumBackoff ? MaximumBackoff : backoff;
        }

        var j = 0.8 + 0.4 * Math.Clamp(jitter01, 0, 1);
        delay = TimeSpan.FromSeconds(delay.TotalSeconds * j);
        if (delay > MaximumBackoff) delay = MaximumBackoff;
        if (delay < floor) delay = floor;

        if (retryAfter is { } ra && ra > delay) delay = ra > MaximumBackoff ? MaximumBackoff : ra;
        return delay;
    }
}
