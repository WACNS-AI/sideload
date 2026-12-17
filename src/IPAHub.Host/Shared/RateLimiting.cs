using System.Net;
using System.Net.Sockets;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;

namespace IPAHub.Host.Shared;

/// <summary>
/// Endpoint metadata: the endpoint runs a full-text search when the query string has a non-empty <c>q</c>
/// (<see cref="Always"/>: on every request). Such requests count against the search budget of the
/// <see cref="RateLimits.PublicRead"/> policy instead of the read budget, so /apps?q= cannot bypass the search limit.
/// </summary>
public sealed class FullTextSearchMetadata(bool always)
{
    public static readonly FullTextSearchMetadata WhenQueried = new(false);
    public static readonly FullTextSearchMetadata Always = new(true);

    public bool IsAlways { get; } = always;
}

/// <summary>Rate-limit policy names and their registration (spec §12: 429 on rate limit). Partitioned by client network
/// (the real IP comes from cloudflared via forwarded headers; IPv6 clients by their /64, see <see cref="ClientNetwork"/>);
/// API keys with the "quota.high" scope get more.</summary>
public static class RateLimits
{
    public const string PublicRead = "public-read";
    /// <summary>Kept for callers outside the public API. Public endpoints that search use <see cref="PublicRead"/> with
    /// <see cref="FullTextSearchMetadata"/>, which draws from one shared search budget per client.</summary>
    public const string Search = "search";
    public const string Submit = "submit";
    public const string Login = "login";
    public const string CustomRepo = "custom-repo";

    public const int ReadPermits = 300;
    public const int ReadPermitsHigh = 3000;
    public const int SearchPermits = 60;
    public const int SearchPermitsHigh = 600;

    /// <summary>Leading bits that identify one IPv6 client. A /64 is the smallest prefix routinely assigned to a single
    /// subscriber, who can rotate through 2^64 addresses inside it.</summary>
    public const int Ipv6PrefixLength = 64;

    public static IServiceCollection AddIpaHubRateLimiting(this IServiceCollection services)
    {
        services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            o.OnRejected = async (ctx, ct) =>
            {
                if (ctx.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retry))
                    ctx.HttpContext.Response.Headers.RetryAfter = ((int)retry.TotalSeconds).ToString(System.Globalization.CultureInfo.InvariantCulture);
                ctx.HttpContext.Response.ContentType = "application/problem+json";
                await ctx.HttpContext.Response.WriteAsync("{\"type\":\"about:blank\",\"title\":\"Too many requests\",\"status\":429}", ct);
            };
            o.AddPolicy(PublicRead, ctx => IsSearch(ctx)
                ? Partition(ctx, "search", SearchPermits, SearchPermitsHigh, 1)
                : Partition(ctx, "read", ReadPermits, ReadPermitsHigh, 1));
            Window(o, Search, SearchPermits, highQuota: SearchPermitsHigh);
            Window(o, CustomRepo, 30, highQuota: 300);
            Window(o, Submit, 5, highQuota: 5, minutes: 60);
            Window(o, Login, 10, highQuota: 10, minutes: 15);
        });
        return services;
    }

    /// <summary>True when the request runs a full-text search (see <see cref="FullTextSearchMetadata"/>).</summary>
    public static bool IsSearch(HttpContext ctx)
    {
        var marker = ctx.GetEndpoint()?.Metadata.GetMetadata<FullTextSearchMetadata>();
        if (marker is null) return false;
        return marker.IsAlways || ctx.Request.Query["q"].Any(v => !string.IsNullOrWhiteSpace(v));
    }

    /// <summary>The partition key of a request: the API key for high-quota keys, otherwise the client network.</summary>
    public static string ClientKey(HttpContext ctx) =>
        IsHighQuota(ctx) ? "key:" + ctx.User.FindFirst("api_key_id")?.Value : "ip:" + ClientNetwork(ctx.Connection.RemoteIpAddress);

    /// <summary>
    /// The network a client address is limited as: IPv4 addresses (and IPv4-mapped IPv6 addresses) as themselves, IPv6
    /// addresses by their /<see cref="Ipv6PrefixLength"/> prefix, so rotating addresses inside one assignment does not
    /// buy fresh buckets. An unknown address is "unknown" (one shared bucket).
    /// </summary>
    public static string ClientNetwork(IPAddress? address)
    {
        if (address is null) return "unknown";
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (address.AddressFamily != AddressFamily.InterNetworkV6) return address.ToString();
        var bytes = address.GetAddressBytes();
        var keep = Ipv6PrefixLength / 8;
        for (var i = keep; i < bytes.Length; i++) bytes[i] = 0;
        return new IPAddress(bytes).ToString() + "/" + Ipv6PrefixLength.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    private static bool IsHighQuota(HttpContext ctx) => ctx.User.HasClaim("scope", "quota.high");

    private static RateLimitPartition<string> Partition(HttpContext ctx, string bucket, int permits, int highQuota, int minutes)
    {
        var high = IsHighQuota(ctx);
        return RateLimitPartition.GetFixedWindowLimiter(bucket + ":" + ClientKey(ctx), _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = high ? highQuota : permits,
            Window = TimeSpan.FromMinutes(minutes),
            QueueLimit = 0,
        });
    }

    private static void Window(RateLimiterOptions o, string name, int permits, int highQuota, int minutes = 1) =>
        o.AddPolicy(name, ctx => Partition(ctx, name, permits, highQuota, minutes));
}
