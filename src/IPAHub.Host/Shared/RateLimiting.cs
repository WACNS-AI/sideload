using System.Net;
using System.Net.Sockets;
using System.Threading.RateLimiting;
using IPAHub.Infrastructure.ReadModels;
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
/// Endpoint metadata of reads whose filters can force a walk of a whole index when few or no rows match: such a request
/// counts against the search budget of <see cref="RateLimits.PublicRead"/>, like a full-text search, instead of the read
/// budget. <see cref="AppList"/> (/apps, /sources/{id}/apps) and <see cref="Updates"/> (/updates) each have their rule.
/// </summary>
public sealed class CostlyFilterMetadata
{
    /// <summary>
    /// The application lists. Costly: a <c>minOS</c> filter (tested per published listing, never prefiltered); and
    /// <c>updatedWithin</c> or <c>minScore</c> on the name or created sort, which walk their index running the published
    /// EXISTS (and, for <c>minScore</c>, a correlated score lookup) on every application. On the "updated" (default) and
    /// "score" sorts both filters are tested on columns of the projection index being walked
    /// (<c>PublicAppStats.Score</c>, <c>PublishedUpdatedAt</c>), so rejected rows never reach the published EXISTS.
    /// </summary>
    public static readonly CostlyFilterMetadata AppList = new(AppListIsCostly);

    /// <summary>
    /// /updates. Costly: a category with anything that bypasses the cached first page (a cursor, <c>days</c>, or a page
    /// larger than <see cref="CatalogQueries.CachedUpdatesMaxLimit"/>). The walk of <c>IX_Versions_UpdateKey</c> stops after
    /// one page of the category's published versions, so a category with few or none walks the whole index. Without a
    /// category nearly every version is a match; the cached first page costs one query per catalog revision.
    /// </summary>
    public static readonly CostlyFilterMetadata Updates = new(UpdatesIsCostly);

    private readonly Func<IQueryCollection, bool> _rule;

    private CostlyFilterMetadata(Func<IQueryCollection, bool> rule) => _rule = rule;

    /// <summary>True when the query string asks for a filter that may walk a whole index.</summary>
    public bool Applies(IQueryCollection query) => _rule(query);

    private static bool AppListIsCostly(IQueryCollection query)
    {
        if (Given(query, "minOS")) return true;
        if (!Given(query, "updatedWithin") && !Given(query, "minScore")) return false;
        // The default sort is "updated"; "updated" and "score" prefilter on the projection index they walk.
        var sort = query["sort"].LastOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim();
        return sort is not null
               && !string.Equals(sort, "updated", StringComparison.OrdinalIgnoreCase)
               && !string.Equals(sort, "score", StringComparison.OrdinalIgnoreCase);
    }

    private static bool UpdatesIsCostly(IQueryCollection query)
    {
        if (!Given(query, "category")) return false;
        if (Given(query, "cursor") || Given(query, "days")) return true;
        var limit = query["limit"].LastOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim();
        return int.TryParse(limit, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var n)
               && n > CatalogQueries.CachedUpdatesMaxLimit;
    }

    private static bool Given(IQueryCollection query, string name) => query[name].Any(v => !string.IsNullOrWhiteSpace(v));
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

    /// <summary>Per client network: submissions and reports together, per hour (every attempt counts).</summary>
    public const int SubmitPermits = 5;

    /// <summary>Configuration key of the ceiling on accepted source submissions from all clients together, per hour
    /// (<see cref="WriteCeilings"/>).</summary>
    public const string SubmitCeilingKey = "RateLimits:SubmitCeilingPerHour";

    /// <summary>Default of <see cref="SubmitCeilingKey"/>: per-network buckets alone are unbounded for a client that
    /// rotates networks (an IPv6 /48 holds 65,536 /64s), so the review queue and discovery fetches get a global cap.</summary>
    public const int SubmitCeilingPerHour = 200;

    /// <summary>Configuration key of the ceiling on accepted reports from all clients together, per hour, applied to each
    /// report channel separately (<see cref="WriteChannel.UrgentReport"/>, <see cref="WriteChannel.Report"/>).</summary>
    public const string ReportCeilingKey = "RateLimits:ReportCeilingPerHour";

    /// <summary>Default of <see cref="ReportCeilingKey"/>.</summary>
    public const int ReportCeilingPerHour = 200;

    /// <summary>Path prefix of the OpenAPI document (mapped by the host without an endpoint policy).</summary>
    public const string OpenApiPathPrefix = "/api/openapi";

    /// <summary>Leading bits that identify one IPv6 client. A /64 is the smallest prefix routinely assigned to a single
    /// subscriber, who can rotate through 2^64 addresses inside it.</summary>
    public const int Ipv6PrefixLength = 64;

    public static IServiceCollection AddIpaHubRateLimiting(this IServiceCollection services)
    {
        services.AddSingleton(sp =>
        {
            var config = sp.GetRequiredService<IConfiguration>();
            return new WriteCeilings(config.GetValue(SubmitCeilingKey, SubmitCeilingPerHour), config.GetValue(ReportCeilingKey, ReportCeilingPerHour));
        });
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
            // Per network only. The shared ceilings (WriteCeilings) are charged by the handlers once a request is valid
            // and about to create something, so refused requests (413, 400, 409) never use them up.
            Window(o, Submit, SubmitPermits, highQuota: SubmitPermits, minutes: 60);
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
        if (metadata?.GetMetadata<CostlyFilterMetadata>() is { } costly && costly.Applies(ctx.Request.Query)) return true;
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

    private static void Window(RateLimiterOptions o, string name, int permits, int highQuota, int minutes = 1) =>
        o.AddPolicy(name, ctx => Partition(ctx, name, permits, highQuota, minutes));
}

/// <summary>The shared ceilings of the anonymous writes: what they would add to a review queue, kept apart so that a flood
/// on one channel cannot silence another.</summary>
public enum WriteChannel
{
    /// <summary>Source submissions (discovery candidates and their validation fetches).</summary>
    SourceSubmission,
    /// <summary>Takedown and abuse reports.</summary>
    UrgentReport,
    /// <summary>Every other report (correction, broken link, other).</summary>
    Report,
}

/// <summary>
/// Hourly ceilings on the anonymous writes from all client networks together (a singleton, disposed with the host). A
/// handler takes a permit only for a valid request that is about to create something, after the per-network
/// <see cref="RateLimits.Submit"/> policy admitted it: bodies refused with 413, invalid requests (400) and submissions of
/// a listed source (409) never use a ceiling up. Each <see cref="WriteChannel"/> has its own window, so flooding the
/// discovery queue (or the routine report kinds) leaves takedown and abuse reports open.
/// </summary>
public sealed class WriteCeilings : IDisposable
{
    private readonly FixedWindowRateLimiter _submissions;
    private readonly FixedWindowRateLimiter _urgentReports;
    private readonly FixedWindowRateLimiter _reports;

    public WriteCeilings(int submissionsPerHour, int reportsPerHour)
    {
        _submissions = Hourly(submissionsPerHour);
        _urgentReports = Hourly(reportsPerHour);
        _reports = Hourly(reportsPerHour);
    }

    /// <summary>The channel of a validated report kind (<see cref="PublicSubmissions.ReportKinds"/>).</summary>
    public static WriteChannel ChannelOf(string reportKind) =>
        reportKind is "takedown" or "abuse" ? WriteChannel.UrgentReport : WriteChannel.Report;

    /// <summary>Takes one permit of <paramref name="channel"/>'s ceiling. A refused lease carries
    /// <see cref="MetadataName.RetryAfter"/> (the end of the current hour window).</summary>
    public RateLimitLease Acquire(WriteChannel channel) => (channel switch
    {
        WriteChannel.SourceSubmission => _submissions,
        WriteChannel.UrgentReport => _urgentReports,
        _ => _reports,
    }).AttemptAcquire();

    public void Dispose()
    {
        _submissions.Dispose();
        _urgentReports.Dispose();
        _reports.Dispose();
    }

    private static FixedWindowRateLimiter Hourly(int permits) => new(new FixedWindowRateLimiterOptions
    {
        PermitLimit = Math.Max(1, permits),
        Window = TimeSpan.FromHours(1),
        QueueLimit = 0,
    });
}
