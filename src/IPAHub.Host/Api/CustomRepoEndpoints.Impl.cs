using IPAHub.Application.Publication.Custom;
using IPAHub.Host.Shared;
using IPAHub.Infrastructure.Storage;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Net.Http.Headers;

namespace IPAHub.Host.Api;

/// <summary>
/// GET /custom/{installer}.json?categories=&amp;limit=&amp;updatedWithin=&amp;minScore=&amp;sources=&amp;verified= (spec §11).
/// The query is validated first (400 problem details with per-parameter errors, 404 for an unknown installer); the
/// output comes from <see cref="CustomExportService"/>. ETag covers generation, canonical query and content, so a
/// matching If-None-Match gets 304. Rate-limited with the <c>custom-repo</c> policy.
/// </summary>
public static partial class CustomRepoEndpoints
{
    /// <summary>Registers the custom repository builder. Safe to call more than once.</summary>
    public static IServiceCollection AddCustomRepos(this IServiceCollection services)
    {
        if (services.Any(d => d.ServiceType == typeof(CustomExportService))) return services;
        services.AddOptions<CustomRepoOptions>().BindConfiguration(CustomRepoOptions.Section);
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IPublishedSnapshotSource, FilePublishedSnapshotSource>();
        services.TryAddSingleton<CatalogSnapshotCache>();
        services.TryAddSingleton<CustomExportService>();
        return services;
    }

    static partial void MapCore(IEndpointRouteBuilder app)
    {
        app.MapMethods("/custom/{installer}.json", [HttpMethods.Get, HttpMethods.Head], HandleAsync)
            .RequireRateLimiting(RateLimits.CustomRepo)
            .WithSummary("Installer-specific repository filtered by category, freshness, score, sources and verification.");
    }

    private static async Task<IResult> HandleAsync(string installer, HttpContext ctx, [FromServices] CustomExportService service,
        CancellationToken ct)
    {
        var parsed = CustomRepoQueryParser.Parse(installer, ctx.Request.Query);
        if (parsed.UnknownInstaller)
            return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Unknown installer",
                detail: parsed.Errors.TryGetValue("installer", out var msg) ? msg[0] : null);
        if (!parsed.IsValid)
            return Results.ValidationProblem(parsed.Errors, title: "Invalid custom repository filter", statusCode: StatusCodes.Status400BadRequest);

        var export = await service.GetAsync(parsed.Query!, ct);
        if (export.Status == CustomExportStatus.NoPublication)
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "No publication yet",
                detail: "The first catalog has not been published.");

        var etag = new EntityTagHeaderValue(export.ETag!);
        var headers = ctx.Response.GetTypedHeaders();
        headers.ETag = etag;
        headers.LastModified = export.BuiltAt;
        ctx.Response.Headers.CacheControl = "public, max-age=" + (int)service.MaxAge.TotalSeconds;
        ctx.Response.Headers.AccessControlAllowOrigin = "*";
        ctx.Response.Headers["X-Generation"] = export.Generation;

        var ifNoneMatch = ctx.Request.GetTypedHeaders().IfNoneMatch;
        if (ifNoneMatch.Any(t => t.Equals(EntityTagHeaderValue.Any) || t.Compare(etag, useStrongComparison: false)))
            return Results.StatusCode(StatusCodes.Status304NotModified);

        if (HttpMethods.IsHead(ctx.Request.Method))
        {
            ctx.Response.ContentType = "application/json; charset=utf-8";
            ctx.Response.ContentLength = export.Body.Length;
            return Results.Empty;
        }

        return Results.Bytes(export.Body, "application/json; charset=utf-8");
    }
}
