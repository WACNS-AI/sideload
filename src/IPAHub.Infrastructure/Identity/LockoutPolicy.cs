namespace IPAHub.Infrastructure.Identity;

/// <summary>
/// Per-account login throttling (spec §14): after 5 consecutive failures the account locks for 15 minutes; each
/// further failure after a lock expires doubles the lock, capped at 24 hours. A successful login resets the counter.
/// Failures while locked are not counted (the attempt is refused before the password is checked).
/// </summary>
public static class LockoutPolicy
{
    public const int Threshold = 5;
    public static readonly TimeSpan BaseLockout = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan MaxLockout = TimeSpan.FromHours(24);

    /// <summary>Lock duration after the <paramref name="consecutiveFailures"/>-th failure, or null for no lock.</summary>
    public static TimeSpan? LockoutFor(int consecutiveFailures)
    {
        if (consecutiveFailures < Threshold) return null;
        var doublings = consecutiveFailures - Threshold;
        // 15 min * 2^7 = 32 h > 24 h, so anything from 7 doublings up is the cap; avoids overflow for large counts.
        if (doublings >= 7) return MaxLockout;
        var d = BaseLockout * Math.Pow(2, doublings);
        return d > MaxLockout ? MaxLockout : d;
    }
}
