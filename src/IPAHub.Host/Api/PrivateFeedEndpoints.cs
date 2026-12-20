using System.Text;
using IPAHub.Application.Publication.PrivateFeed;
using IPAHub.Host.Shared;
using IPAHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace IPAHub.Host.Api;

/// <summary>
/// GET and HEAD <c>/private/{token}/{installer}.json</c>: the secret feed of one unlisted source (spec §10, design section
/// 6). Anonymous, not in the OpenAPI document, and without route constraints (a constraint would answer a 404 of its own).
/// <list type="bullet">
/// <item>200: the installer's export of the source's own listings (<see cref="PrivateFeedService"/>), possibly with no app.</item>
/// <item>404: one constant answer (<see cref="NotFoundBody"/>) for a malformed, unknown, revoked or rotated token, a source
/// that is not Unlisted or fails the rights rule, and an unknown installer. Each one uses up one failed lookup of the
/// client network (<see cref="PrivateFeedFailureThrottle"/>).</item>
/// <item>429 (<see cref="TooManyRequestsBody"/>, with Retry-After): the network's failed lookups, counting its lookups
/// still in progress, are used up, answered before the token is looked at; the per-minute budget (<see cref="PrivateFeedRateLimiting.Policy"/>) gets the same body
/// from the shared rejection handler.</item>
/// </list>
/// The handler writes its bodies itself, with Content-Type and Content-Length, so neither the status code pages nor the
/// site's HTML 404 page touch them; HEAD gets the same headers without a body. The query string is ignored. The caching and
/// robots headers of every response under /private are set by path in <see cref="Security.SecurityHeaders"/>; nothing
/// here sets ETag, Last-Modified, Link, CORS, X-Generation or X-Entries.
/// </summary>
public static class PrivateFeedEndpoints
{
    public const string JsonContentType = "application/json; charset=utf-8";
    public const string ProblemContentType = "application/problem+json";

    private static readonly byte[] NotFoundBytes = Encoding.UTF8.GetBytes("""{"type":"about:blank","title":"Not found","status":404}""");
    private static readonly byte[] TooManyRequestsBytes = Encoding.UTF8.GetBytes("""{"type":"about:blank","title":"Too many requests","status":429}""");

    /// <summary>The body of every 404 of the route.</summary>
    public static ReadOnlySpan<byte> NotFoundBody => NotFoundBytes;

    /// <summary>The body of every 429 of the route.</summary>
    public static ReadOnlySpan<byte> TooManyRequestsBody => TooManyRequestsBytes;

    /// <summary>Registers the private reader, the feed service and the rate limits. Safe to call more than once.</summary>
    public static IServiceCollection AddPrivateFeed(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IPrivateFeedReader, PrivateFeedReader>();
        services.TryAddSingleton<PrivateFeedService>();
        services.AddPrivateFeedRateLimiting();
        return services;
    }

    public static IEndpointRouteBuilder MapPrivateFeed(this IEndpointRouteBuilder app)
    {
        app.MapMethods(PrivateFeedRoutes.RouteTemplate, [HttpMethods.Get, HttpMethods.Head], HandleAsync)
            .RequireRateLimiting(PrivateFeedRateLimiting.Policy)
            .ExcludeFromDescription();
        return app;
    }

    private static async Task HandleAsync(string token, string installer, HttpContext ctx, [FromServices] PrivateFeedService service,
        [FromServices] PrivateFeedFailureThrottle throttle, CancellationToken ct)
    {
        var network = RateLimits.ClientNetwork(ctx.Connection.RemoteIpAddress);
        // The slot is taken before the token is looked at, and counts against the budget until the lookup ends, so a burst
        // of concurrent wrong guesses cannot all pass the check before the first failure is recorded.
        if (!throttle.TryBeginLookup(network, out var lookup, out var retryAfter))
        {
            ctx.Response.Headers.RetryAfter = PrivateFeedRateLimiting.RetryAfterSeconds(retryAfter);
            await WriteAsync(ctx, StatusCodes.Status429TooManyRequests, ProblemContentType, TooManyRequestsBytes, ct);
            return;
        }

        PrivateFeedResult result;
        using (lookup)
        {
            result = await service.GetAsync(token, installer, ct);
            if (result.Status != PrivateFeedStatus.Ok) lookup.Fail();
        }

        if (result.Status != PrivateFeedStatus.Ok)
        {
            await WriteAsync(ctx, StatusCodes.Status404NotFound, ProblemContentType, NotFoundBytes, ct);
            return;
        }

        await WriteAsync(ctx, StatusCodes.Status200OK, JsonContentType, result.Body, ct);
    }

    private static async Task WriteAsync(HttpContext ctx, int status, string contentType, byte[] body, CancellationToken ct)
    {
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = contentType;
        ctx.Response.ContentLength = body.Length;
        if (HttpMethods.IsHead(ctx.Request.Method)) return;
        await ctx.Response.Body.WriteAsync(body, ct);
    }
}
