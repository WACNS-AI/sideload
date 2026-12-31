using IPAHub.Application.Publication.Custom;
using IPAHub.Host.Shared;
using IPAHub.Infrastructure.Storage;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Net.Http.Headers;

namespace IPAHub.Host.Api;

/// <summary>
/// GET /custom/{installer}.json?categories=&amp;limit=&amp;updatedWithin=&amp;minScore=&amp;sort=&amp;sources=&amp;verified= and the
/// same filters in the path, GET /custom/{installer}/categories=games_limit=100.json (spec §11). The path form is the
/// canonical URL (written as sourceURL and sent in a Link rel="canonical" header): AltStore and SideStore identify a
/// source by its URL without the query string, so only the path form keeps two custom repositories apart there.
/// The filters are validated first (400 problem details with per-parameter errors, 404 for an unknown installer); the
/// output comes from <see cref="CustomExportService"/>; 503 before the first publication, and 503 with Retry-After when
/// the published snapshot cannot be read just now (never other content under the published X-Generation). ETag covers generation, canonical query and content, so a
/// matching If-None-Match gets 304. Every 200 and 304 (GET and HEAD) carries <c>X-Entries</c>, the number of app entries in
/// the output, exposed to cross-origin readers together with <c>X-Generation</c>. Rate-limited with the
/// <c>custom-repo</c> policy.
/// </summary>
public static partial class CustomRepoEndpoints
{
    /// <summary>Retry-After of a 503 answered while the stored snapshot cannot be read.</summary>
    public const int RetryAfterSeconds = 5;

    /// <summary>Response header: the number of app entries written to this output (<see cref="CustomExport.Entries"/>),
    /// which equals the length of the entry array(s) in the body.</summary>
    public const string EntriesHeader = "X-Entries";

    /// <summary>Response header: the publication generation the output was built from.</summary>
    public const string GenerationHeader = "X-Generation";

    /// <summary>Registers the custom repository builder. Safe to call more than once.</summary>
    public static IServiceCollection AddCustomRepos(this IServiceCollection services)
    {
        if (services.Any(d => d.ServiceType == typeof(CustomExportService))) return services;
        services.AddOptions<CustomRepoOptions>().BindConfiguration(CustomRepoOptions.Section);
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IPublishedSnapshotSource, FilePublishedSnapshotSource>();
        services.TryAddSingleton<IPublishedSnapshotFiles, PublishedSnapshotFiles>();
        services.TryAddSingleton<CatalogSnapshotCache>();
        services.TryAddSingleton<CustomExportService>();
        return services;
    }

    static partial void MapCore(IEndpointRouteBuilder app)
    {
        app.MapMethods("/custom/{installer}.json", [HttpMethods.Get, HttpMethods.Head], HandleQueryAsync)
            .RequireRateLimiting(RateLimits.CustomRepo)
            .WithSummary("Installer-specific repository filtered by category, freshness, score, sources and verification.")
            .WithTags(ApiDocs.CustomTag)
            .Produces(StatusCodes.Status200OK, contentType: "application/json")
            .Produces(StatusCodes.Status304NotModified)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status429TooManyRequests)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
        app.MapMethods("/custom/{installer}/{filters}.json", [HttpMethods.Get, HttpMethods.Head], HandlePathAsync)
            .RequireRateLimiting(RateLimits.CustomRepo)
            .WithSummary("The same repository with its filters in the path (name=value pairs separated by '_'), the canonical URL.")
            .WithTags(ApiDocs.CustomTag)
            .Produces(StatusCodes.Status200OK, contentType: "application/json")
            .Produces(StatusCodes.Status304NotModified)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status429TooManyRequests)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);
    }

    private static Task<IResult> HandleQueryAsync(string installer, HttpContext ctx, [FromServices] CustomExportService service,
        CancellationToken ct) =>
        HandleAsync(CustomRepoQueryParser.Parse(installer, ctx.Request.Query), ctx, service, ct);

    private static Task<IResult> HandlePathAsync(string installer, string filters, HttpContext ctx, [FromServices] CustomExportService service,
        CancellationToken ct)
    {
        // The path names every filter; a query string on top would make two URLs with one identity serve different output.
        if (ctx.Request.Query.Count > 0)
            return Task.FromResult(Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["query"] = ["This URL has its filters in the path; remove the query string."],
            }, title: "Invalid custom repository filter", statusCode: StatusCodes.Status400BadRequest));
        return HandleAsync(CustomRepoQueryParser.ParsePath(installer, filters), ctx, service, ct);
    }

    private static async Task<IResult> HandleAsync(CustomRepoParseResult parsed, HttpContext ctx, CustomExportService service, CancellationToken ct)
    {
        if (parsed.UnknownInstaller)
            return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Unknown installer",
                detail: parsed.Errors.TryGetValue("installer", out var msg) ? msg[0] : null);
        if (!parsed.IsValid)
            return Results.ValidationProblem(parsed.Errors, title: "Invalid custom repository filter", statusCode: StatusCodes.Status400BadRequest);

        var export = await service.GetAsync(parsed.Query!, ct);
        if (export.Status == CustomExportStatus.NoPublication)
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "No publication yet",
                detail: "The first catalog has not been published.");
        if (export.Status == CustomExportStatus.Unavailable)
        {
            // A transient read error of the stored snapshot: say when to try again rather than serve other content.
            ctx.Response.Headers.RetryAfter = RetryAfterSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
            ctx.Response.Headers.CacheControl = "no-store";
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Temporarily unavailable",
                detail: "The published catalog could not be read just now. Try again shortly.");
        }

        var etag = new EntityTagHeaderValue(export.ETag!);
        var headers = ctx.Response.GetTypedHeaders();
        headers.ETag = etag;
        headers.LastModified = export.BuiltAt;
        ctx.Response.Headers.CacheControl = "public, max-age=" + (int)service.MaxAge.TotalSeconds;
        ctx.Response.Headers.AccessControlAllowOrigin = "*";
        ctx.Response.Headers[GenerationHeader] = export.Generation;
        // How many app entries this output holds (after the exporter's own rules), readable by a page on another origin
        // (and by this site's builder) from a HEAD: set before the conditional check so 200, 304 and HEAD all carry it.
        ctx.Response.Headers[EntriesHeader] = export.Entries.ToString(System.Globalization.CultureInfo.InvariantCulture);
        ctx.Response.Headers.AccessControlExposeHeaders = EntriesHeader + ", " + GenerationHeader;
        ctx.Response.Headers.Link = "<" + service.SourceUrl(parsed.Query!) + ">; rel=\"canonical\"";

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
