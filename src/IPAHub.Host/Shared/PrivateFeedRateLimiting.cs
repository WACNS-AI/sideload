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
/// <see cref="FailureWindowMinutesKey"/> minutes (default <see cref="DefaultFailureWindowMinutes"/>); once they are used up,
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
/// handler asks <see cref="IsExhausted"/> before it looks at the token and calls <see cref="RecordFailure"/> for every 404
/// it answers. Fixed windows: a network that used its budget up waits for the end of the window.
/// </summary>
public sealed class PrivateFeedFailureThrottle : IDisposable
{
    private readonly PartitionedRateLimiter<string> _limiter;
    private readonly TimeSpan _window;

    public PrivateFeedFailureThrottle(int failuresPerWindow, TimeSpan window)
    {
        _window = window <= TimeSpan.Zero ? TimeSpan.FromMinutes(PrivateFeedRateLimiting.DefaultFailureWindowMinutes) : window;
        var permits = Math.Max(1, failuresPerWindow);
        _limiter = PartitionedRateLimiter.Create<string, string>(network => RateLimitPartition.GetFixedWindowLimiter(network,
            _ => new FixedWindowRateLimiterOptions { PermitLimit = permits, Window = _window, QueueLimit = 0 }));
    }

    /// <summary>True when <paramref name="network"/> has no failed lookup left in the current window; then
    /// <paramref name="retryAfter"/> says how long to wait. Takes nothing from the budget.</summary>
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

    /// <summary>Takes one failed lookup from <paramref name="network"/>'s budget (nothing when none is left).</summary>
    public void RecordFailure(string network)
    {
        using var lease = _limiter.AttemptAcquire(network, 1);
    }

    public void Dispose() => _limiter.Dispose();
}
