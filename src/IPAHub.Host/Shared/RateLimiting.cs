using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;

namespace IPAHub.Host.Shared;

/// <summary>Rate-limit policy names and their registration (spec §12: 429 on rate limit). Partitioned by client IP
/// (the real IP comes from cloudflared via forwarded headers); API keys with the "quota.high" scope get more.</summary>
public static class RateLimits
{
    public const string PublicRead = "public-read";
    public const string Search = "search";
    public const string Submit = "submit";
    public const string Login = "login";
    public const string CustomRepo = "custom-repo";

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
            Window(o, PublicRead, 300, highQuota: 3000);
            Window(o, Search, 60, highQuota: 600);
            Window(o, CustomRepo, 30, highQuota: 300);
            Window(o, Submit, 5, highQuota: 5, minutes: 60);
            Window(o, Login, 10, highQuota: 10, minutes: 15);
        });
        return services;
    }

    private static void Window(RateLimiterOptions o, string name, int permits, int highQuota, int minutes = 1) =>
        o.AddPolicy(name, ctx =>
        {
            var high = ctx.User.HasClaim("scope", "quota.high");
            var key = high ? "key:" + ctx.User.FindFirst("api_key_id")?.Value : "ip:" + ctx.Connection.RemoteIpAddress;
            return RateLimitPartition.GetFixedWindowLimiter(key, _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = high ? highQuota : permits,
                Window = TimeSpan.FromMinutes(minutes),
                QueueLimit = 0,
            });
        });
}
