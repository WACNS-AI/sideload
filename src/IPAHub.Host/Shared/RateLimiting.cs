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

/// <summary>
/// Endpoint metadata of the application lists (/apps, /sources/{id}/apps): a request whose filters force a walk of the
/// whole sort index when few or no applications match (a <c>minOS</c> filter, or <c>updatedWithin</c> on a sort the
/// projection does not prefilter) counts against the search budget of <see cref="RateLimits.PublicRead"/>, like a
/// full-text search. Browsing without them, or <c>updatedWithin</c> on the default "updated" sort, uses the read budget.
/// </summary>
public sealed class CostlyFilterMetadata
{
    public static readonly CostlyFilterMetadata AppList = new();

    private CostlyFilterMetadata()
    {
    }

    /// <summary>True when the query string asks for a filter that may walk the whole sort index.</summary>
    public static bool Applies(IQueryCollection query)
    {
        if (query["minOS"].Any(v => !string.IsNullOrWhiteSpace(v))) return true;
        if (!query["updatedWithin"].Any(v => !string.IsNullOrWhiteSpace(v))) return false;
        // The default sort (and an explicit "updated") prefilters updatedWithin on the projection's index.
        var sort = query["sort"].LastOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim();
        return sort is not null && !string.Equals(sort, "updated", StringComparison.OrdinalIgnoreCase);
    }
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
    /// <summary>Unauthenticated operational endpoints that cost a database round trip or document generation
    /// (/health/ready; the OpenAPI document is limited by the same budget through the global limiter).</summary>
    public const string Probe = "probe";

    public const int ReadPermits = 300;
    public const int ReadPermitsHigh = 3000;
    public const int SearchPermits = 60;
    public const int SearchPermitsHigh = 600;
    public const int ProbePermits = 60;

    /// <summary>Per client network: submissions and reports together, per hour.</summary>
    public const int SubmitPermits = 5;

    /// <summary>Configuration key of the ceiling on submissions and reports from all clients together, per hour.</summary>
    public const string SubmitCeilingKey = "RateLimits:SubmitCeilingPerHour";

    /// <summary>Default of <see cref="SubmitCeilingKey"/>: per-network buckets alone are unbounded for a client that
    /// rotates networks (an IPv6 /48 holds 65,536 /64s), so the review queue and discovery fetches get a global cap.</summary>
    public const int SubmitCeilingPerHour = 200;

    /// <summary>Path prefix of the OpenAPI document (mapped by the host without an endpoint policy).</summary>
    public const string OpenApiPathPrefix = "/api/openapi";

    /// <summary>Leading bits that identify one IPv6 client. A /64 is the smallest prefix routinely assigned to a single
    /// subscriber, who can rotate through 2^64 addresses inside it.</summary>
    public const int Ipv6PrefixLength = 64;

    public static IServiceCollection AddIpaHubRateLimiting(this IServiceCollection services)
    {
        services.AddSingleton(sp => new SubmitCeiling(sp.GetRequiredService<IConfiguration>().GetValue(SubmitCeilingKey, SubmitCeilingPerHour)));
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
            // Per network first, then the shared ceiling: a client over its own budget never uses up the ceiling.
            o.AddPolicy(Submit, ctx => RateLimitPartition.Get(Submit + ":" + ClientKey(ctx), _ =>
                new CeilingLimiter(Window(SubmitPermits, 60), ctx.RequestServices.GetRequiredService<SubmitCeiling>().Limiter)));
            Window(o, Probe, ProbePermits, highQuota: ProbePermits);
            // Endpoints mapped by the host without a policy: the OpenAPI document is generated on every request.
            o.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(ctx => IsOpenApiDocument(ctx)
                ? Partition(ctx, "openapi", ProbePermits, ProbePermits, 1)
                : RateLimitPartition.GetNoLimiter("none"));
            Window(o, Login, 10, highQuota: 10, minutes: 15);
        });
        return services;
    }

    /// <summary>True when the request draws from the search budget: it runs a full-text search (see
    /// <see cref="FullTextSearchMetadata"/>) or uses a filter that may walk the whole sort index (see
    /// <see cref="CostlyFilterMetadata"/>).</summary>
    public static bool IsSearch(HttpContext ctx)
    {
        var metadata = ctx.GetEndpoint()?.Metadata;
        if (metadata?.GetMetadata<CostlyFilterMetadata>() is not null && CostlyFilterMetadata.Applies(ctx.Request.Query)) return true;
        var marker = metadata?.GetMetadata<FullTextSearchMetadata>();
        if (marker is null) return false;
        return marker.IsAlways || ctx.Request.Query["q"].Any(v => !string.IsNullOrWhiteSpace(v));
    }

    /// <summary>True for a request of the OpenAPI document, limited by the global limiter.</summary>
    public static bool IsOpenApiDocument(HttpContext ctx) => ctx.Request.Path.StartsWithSegments(OpenApiPathPrefix, StringComparison.OrdinalIgnoreCase);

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
        return RateLimitPartition.GetFixedWindowLimiter(bucket + ":" + ClientKey(ctx), _ => WindowOptions(high ? highQuota : permits, minutes));
    }

    private static FixedWindowRateLimiterOptions WindowOptions(int permits, int minutes) => new()
    {
        PermitLimit = permits,
        Window = TimeSpan.FromMinutes(minutes),
        QueueLimit = 0,
    };

    private static FixedWindowRateLimiter Window(int permits, int minutes) => new(WindowOptions(permits, minutes));

    private static void Window(RateLimiterOptions o, string name, int permits, int highQuota, int minutes = 1) =>
        o.AddPolicy(name, ctx => Partition(ctx, name, permits, highQuota, minutes));
}

/// <summary>The fixed window shared by every client of the <see cref="RateLimits.Submit"/> policy (a singleton, disposed
/// with the host). At most <c>permitsPerHour</c> submissions and reports are admitted per hour from all networks together.</summary>
public sealed class SubmitCeiling(int permitsPerHour) : IDisposable
{
    public RateLimiter Limiter { get; } = new FixedWindowRateLimiter(new FixedWindowRateLimiterOptions
    {
        PermitLimit = Math.Max(1, permitsPerHour),
        Window = TimeSpan.FromHours(1),
        QueueLimit = 0,
    });

    public void Dispose() => Limiter.Dispose();
}

/// <summary>
/// A client's own limiter followed by a shared ceiling: a request is admitted when both admit it. The client's limiter is
/// asked first, so a client already over its own budget is rejected without touching the ceiling; when the ceiling
/// rejects, the client's permit stays used (its window counts attempts). Disposing this limiter disposes only the
/// client's own limiter: the ceiling is shared by every partition.
/// </summary>
public sealed class CeilingLimiter(RateLimiter own, RateLimiter ceiling) : RateLimiter
{
    public override TimeSpan? IdleDuration => own.IdleDuration;

    public override RateLimiterStatistics? GetStatistics() => own.GetStatistics();

    protected override RateLimitLease AttemptAcquireCore(int permitCount)
    {
        var first = own.AttemptAcquire(permitCount);
        return first.IsAcquired ? Combine(first, ceiling.AttemptAcquire(permitCount)) : first;
    }

    protected override async ValueTask<RateLimitLease> AcquireAsyncCore(int permitCount, CancellationToken cancellationToken)
    {
        var first = await own.AcquireAsync(permitCount, cancellationToken);
        return first.IsAcquired ? Combine(first, await ceiling.AcquireAsync(permitCount, cancellationToken)) : first;
    }

    private static RateLimitLease Combine(RateLimitLease first, RateLimitLease second)
    {
        if (second.IsAcquired) return new BothLease(first, second);
        first.Dispose();
        return second;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) own.Dispose();
        base.Dispose(disposing);
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        await own.DisposeAsync();
        await base.DisposeAsyncCore();
    }

    private sealed class BothLease(RateLimitLease first, RateLimitLease second) : RateLimitLease
    {
        public override bool IsAcquired => true;

        public override IEnumerable<string> MetadataNames => [];

        public override bool TryGetMetadata(string metadataName, out object? metadata)
        {
            metadata = null;
            return false;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                first.Dispose();
                second.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
