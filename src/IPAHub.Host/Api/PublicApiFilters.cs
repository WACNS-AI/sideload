using IPAHub.Infrastructure.ReadModels;

namespace IPAHub.Host.Api;

/// <summary>Cross-cutting behaviour of the public API: 400 problem details for invalid input and cache headers.</summary>
internal static class PublicApiFilters
{
    public const string PublicCache = "public, max-age=60";

    /// <summary>Turns <see cref="QueryValidationException"/> into an RFC 9457 400 naming the offending parameter.</summary>
    public static async ValueTask<object?> Validation(EndpointFilterInvocationContext ctx, EndpointFilterDelegate next)
    {
        try
        {
            return await next(ctx);
        }
        catch (QueryValidationException e)
        {
            return BadRequest(e);
        }
    }

    public static IResult BadRequest(QueryValidationException e) =>
        Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Invalid request", detail: e.Message,
            extensions: new Dictionary<string, object?> { ["parameter"] = e.Parameter });

    /// <summary>Successful public GETs may be cached for a minute by browsers and the CDN; errors are not cached.</summary>
    public static async ValueTask<object?> CacheGet(EndpointFilterInvocationContext ctx, EndpointFilterDelegate next)
    {
        var response = ctx.HttpContext.Response;
        response.OnStarting(() =>
        {
            response.Headers.CacheControl = response.StatusCode == StatusCodes.Status200OK ? PublicCache : "no-store";
            return Task.CompletedTask;
        });
        return await next(ctx);
    }

    public static async ValueTask<object?> NoStore(EndpointFilterInvocationContext ctx, EndpointFilterDelegate next)
    {
        var response = ctx.HttpContext.Response;
        response.OnStarting(() =>
        {
            response.Headers.CacheControl = "no-store";
            return Task.CompletedTask;
        });
        return await next(ctx);
    }

    public static IResult NotFound(string what) =>
        Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Not found", detail: $"{what} does not exist or is not published.");
}
