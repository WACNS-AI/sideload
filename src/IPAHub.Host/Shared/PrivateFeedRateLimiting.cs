using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace IPAHub.Host.Shared;

/// <summary>
/// Rate limits of the private feed route (<c>/private/{token}/{installer}.json</c>, spec §10), per client network
/// (<see cref="RateLimits.ClientNetwork"/>; IPv6 by /64) and never by token:
/// <list type="bullet">
/// <item>the endpoint policy <see cref="Policy"/>: <see cref="PerMinuteKey"/> requests per minute (default
/// <see cref="DefaultPerMinute"/>), answered 429 by the shared rejection handler of <see cref="RateLimits"/>;</item>
/// <item>the failed-lookup budget (<see cref="PrivateFeedFailureThrottle"/>): every 404 of the handler takes one of
/// <see cref="FailuresPerWindowKey"/> (default <see cref="DefaultFailuresPerWindow"/>) per
/// <see cref="FailureWindowMinutesKey"/> minutes (default <see cref="DefaultFailureWindowMinutes"/>), and a lookup still in
/// progress holds one until it ends (so concurrent guesses count before they fail); once they are used up,
/// every request of that network to the route is answered 429 before its token is looked at, whatever the token, until the
/// window ends. Guessing tokens is therefore limited, and the 429 says nothing about the token presented.</item>
/// </list>
/// The three keys are read once at start-up (<see cref="IConfiguration"/>) and are not in appsettings.json. Everything is
/// in memory; partition keys are never logged.
/// </summary>
public static class PrivateFeedRateLimiting
{
    public const string Policy = "private-feed";
    public const string PartitionPrefix = "private-feed:ip:";

    public const string PerMinuteKey = "RateLimits:PrivateFeedPerMinute";
    public const string FailuresPerWindowKey = "RateLimits:PrivateFeedFailuresPerWindow";
    public const string FailureWindowMinutesKey = "RateLimits:PrivateFeedFailureWindowMinutes";

    public const int DefaultPerMinute = 60;
    public const int DefaultFailuresPerWindow = 20;
    public const int DefaultFailureWindowMinutes = 10;

    /// <summary>Registers the <see cref="Policy"/> policy and the <see cref="PrivateFeedFailureThrottle"/>. Safe to call more
    /// than once. Does not touch <see cref="RateLimits.AddIpaHubRateLimiting"/>: the policy is added to the same
    /// <see cref="RateLimiterOptions"/> from here.</summary>
    public static IServiceCollection AddPrivateFeedRateLimiting(this IServiceCollection services)
    {
        if (services.Any(d => d.ServiceType == typeof(PrivateFeedFailureThrottle))) return services;

        services.AddOptions<RateLimiterOptions>().Configure<IConfiguration>((o, config) =>
        {
            var perMinute = Math.Max(1, config.GetValue(PerMinuteKey, DefaultPerMinute));
            o.AddPolicy(Policy, ctx => RateLimitPartition.GetFixedWindowLimiter(PartitionKey(ctx), _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = perMinute,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
            }));
        });
        services.TryAddSingleton(sp =>
        {
            var config = sp.GetRequiredService<IConfiguration>();
            return new PrivateFeedFailureThrottle(config.GetValue(FailuresPerWindowKey, DefaultFailuresPerWindow),
                TimeSpan.FromMinutes(Math.Max(1, config.GetValue(FailureWindowMinutesKey, DefaultFailureWindowMinutes))));
        });
        return services;
    }

    /// <summary>The partition of a request: the client network, never the token or an API key.</summary>
    public static string PartitionKey(HttpContext ctx) => PartitionPrefix + RateLimits.ClientNetwork(ctx.Connection.RemoteIpAddress);

    /// <summary>A Retry-After value in whole seconds, at least 1.</summary>
    public static string RetryAfterSeconds(TimeSpan retryAfter) =>
        Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
}

/// <summary>
/// The failed-lookup budget of the private feed route, per client network (a singleton, disposed with the host). The
/// handler takes a lookup slot (<see cref="TryBeginLookup"/>) before it looks at the token and either marks it failed
/// (<see cref="Lookup.Fail"/>, every 404) or lets it go (a 200, an error). A slot is refused while the failures already
/// recorded plus the lookups still running reach the budget, so concurrent wrong guesses cannot get past it: at most the
/// budget of lookups can fail per window, however many arrive at once. Fixed windows: a network that used its budget up
/// waits for the end of the window.
/// </summary>
public sealed class PrivateFeedFailureThrottle : IDisposable
{
    /// <summary>Retry-After of a refusal while the budget is only held by lookups still running: they may succeed.</summary>
    internal static readonly TimeSpan BusyRetryAfter = TimeSpan.FromSeconds(1);

    private readonly PartitionedRateLimiter<string> _limiter;
    private readonly TimeSpan _window;
    private readonly Lock _gate = new();

    /// <summary>Lookups running per network; an entry is removed when its count reaches zero, so the map holds only the
    /// networks with a request in progress.</summary>
    private readonly Dictionary<string, int> _inFlight = new(StringComparer.Ordinal);

    public PrivateFeedFailureThrottle(int failuresPerWindow, TimeSpan window)
    {
        _window = window <= TimeSpan.Zero ? TimeSpan.FromMinutes(PrivateFeedRateLimiting.DefaultFailureWindowMinutes) : window;
        var permits = Math.Max(1, failuresPerWindow);
        _limiter = PartitionedRateLimiter.Create<string, string>(network => RateLimitPartition.GetFixedWindowLimiter(network,
            _ => new FixedWindowRateLimiterOptions { PermitLimit = permits, Window = _window, QueueLimit = 0 }));
    }

    /// <summary>True when <paramref name="network"/> has no failed lookup left in the current window; then
    /// <paramref name="retryAfter"/> says how long to wait. Takes nothing from the budget and ignores lookups in progress.</summary>
    public bool IsExhausted(string network, out TimeSpan retryAfter)
    {
        using var lease = _limiter.AttemptAcquire(network, 0);
        if (lease.IsAcquired)
        {
            retryAfter = TimeSpan.Zero;
            return false;
        }

        retryAfter = lease.TryGetMetadata(MetadataName.RetryAfter, out var r) && r > TimeSpan.Zero ? r : _window;
        return true;
    }

    /// <summary>
    /// A lookup slot for <paramref name="network"/>, or false (answer 429 with <paramref name="retryAfter"/>) when the failures
    /// recorded in the current window plus the lookups of that network still running reach the budget. The check and the
    /// reservation are one step. The slot must be disposed (it is released) or failed (<see cref="Lookup.Fail"/>).
    /// </summary>
    public bool TryBeginLookup(string network, [NotNullWhen(true)] out Lookup? lookup, out TimeSpan retryAfter)
    {
        lock (_gate)
        {
            var running = _inFlight.GetValueOrDefault(network);
            var available = _limiter.GetStatistics(network)?.CurrentAvailablePermits ?? 0;
            if (available - running <= 0)
            {
                lookup = null;
                retryAfter = available > 0 ? BusyRetryAfter : IsExhausted(network, out var r) ? r : BusyRetryAfter;
                return false;
            }

            _inFlight[network] = running + 1;
        }

        lookup = new Lookup(this, network);
        retryAfter = TimeSpan.Zero;
        return true;
    }

    /// <summary>Takes one failed lookup from <paramref name="network"/>'s budget (nothing when none is left).</summary>
    public void RecordFailure(string network)
    {
        using var lease = _limiter.AttemptAcquire(network, 1);
    }

    private void End(string network, bool failed)
    {
        lock (_gate)
        {
            // The failure is recorded before the slot is let go, so no other request sees neither of them.
            if (failed) RecordFailure(network);
            if (_inFlight.TryGetValue(network, out var running))
            {
                if (running <= 1) _inFlight.Remove(network);
                else _inFlight[network] = running - 1;
            }
        }
    }

    /// <summary>The number of networks with a lookup in progress (tests).</summary>
    internal int NetworksInFlight
    {
        get
        {
            lock (_gate) return _inFlight.Count;
        }
    }

    public void Dispose() => _limiter.Dispose();

    /// <summary>One lookup in progress. <see cref="Fail"/> records a failed lookup and ends it; <see cref="Dispose"/> ends it
    /// without one. Either happens once.</summary>
    public sealed class Lookup : IDisposable
    {
        private readonly PrivateFeedFailureThrottle _owner;
        private readonly string _network;
        private int _ended;

        internal Lookup(PrivateFeedFailureThrottle owner, string network)
        {
            _owner = owner;
            _network = network;
        }

        /// <summary>The lookup failed (a 404): one failed lookup is taken from the budget and the slot is let go.</summary>
        public void Fail() => End(failed: true);

        public void Dispose() => End(failed: false);

        private void End(bool failed)
        {
            if (Interlocked.Exchange(ref _ended, 1) == 0) _owner.End(_network, failed);
        }
    }
}
