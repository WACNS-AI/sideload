namespace IPAHub.Infrastructure.Identity;

/// <summary>
/// Login throttling (spec §14). The design avoids the classic lockout denial of service, where anyone who knows a user
/// name (the bootstrap account is always "owner") keeps the real user out by sending wrong passwords:
/// <list type="number">
/// <item><b>Hard lock per (account, client network).</b> The network is the client's IPv4 /24 or IPv6 /64
/// (<see cref="LoginNetwork"/>). After <see cref="Threshold"/> consecutive failures from one network, that network is
/// locked out of that account for 15 minutes; each further failure after a lock expires doubles the lock, capped at
/// 24 hours. An attacker therefore only locks out their own network. The real user, signing in from any other
/// network, is unaffected.</item>
/// <item><b>Account-wide soft limit.</b> Failures from all networks are also counted per account. Once
/// <see cref="AccountSoftLimit"/> of them happen within <see cref="FailureWindow"/> (a distributed guessing attack),
/// the account is restricted for <see cref="FailureWindow"/> after the latest failure. While restricted, the password
/// is still evaluated for a network that the account signed in from within <see cref="KnownNetworkRetention"/>, or
/// that has no failure of its own within <see cref="FailureWindow"/>. A network that has already failed recently is
/// refused without the password being evaluated, unless it presents a correct password <i>and</i> a valid TOTP code
/// (MFA accounts; failures then get the same answer whichever factor was wrong). Under a distributed attack each
/// attacking network therefore gets one guess per window, and the real user, who has not failed from their own network,
/// is never refused unevaluated. The worst case is a user without MFA who mistypes once from an unfamiliar network
/// during an attack: that network waits out the window.</item>
/// <item><b>Decay.</b> Each counter restarts when its previous failure is older than <see cref="FailureWindow"/>,
/// so an attacker sending one request a day cannot hold an escalated lock forever.</item>
/// </list>
/// A successful sign-in clears the account-wide counter and the counter of the network it came from, but not those of
/// other networks. Attempts refused because of a lock are not counted. An owner password reset clears everything.
/// The client address is the one ASP.NET Core sees after the forwarded-headers middleware. Behind a reverse proxy
/// that is not trusted (ForwardedHeaders:KnownNetworks), every client shares one network, and the scheme falls back
/// to plain per-account behaviour.
/// </summary>
public static class LockoutPolicy
{
    public const int Threshold = 5;
    public static readonly TimeSpan BaseLockout = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan MaxLockout = TimeSpan.FromHours(24);

    /// <summary>Failures across all networks within <see cref="FailureWindow"/> that restrict the account.</summary>
    public const int AccountSoftLimit = 20;

    /// <summary>A failure counter restarts when its previous failure is older than this.</summary>
    public static readonly TimeSpan FailureWindow = TimeSpan.FromHours(24);

    /// <summary>How long a successful sign-in keeps a network "known", and how long throttle rows are kept.</summary>
    public static readonly TimeSpan KnownNetworkRetention = TimeSpan.FromDays(90);

    /// <summary>Lock duration for a network after its <paramref name="consecutiveFailures"/>-th failure, or null for no lock.</summary>
    public static TimeSpan? LockoutFor(int consecutiveFailures)
    {
        if (consecutiveFailures < Threshold) return null;
        var doublings = consecutiveFailures - Threshold;
        // 15 min * 2^7 = 32 h > 24 h, so anything from 7 doublings up is the cap; avoids overflow for large counts.
        if (doublings >= 7) return MaxLockout;
        var d = BaseLockout * Math.Pow(2, doublings);
        return d > MaxLockout ? MaxLockout : d;
    }

    /// <summary>How long the account-wide restriction lasts after a failure that brought the account-wide count
    /// to <paramref name="accountFailures"/>, or null when the account is not restricted.</summary>
    public static TimeSpan? AccountRestrictionFor(int accountFailures) => accountFailures >= AccountSoftLimit ? FailureWindow : null;
}
