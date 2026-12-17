using IPAHub.Contracts;
using IPAHub.Host.Health;
using IPAHub.Host.Shared;
using IPAHub.Infrastructure.ReadModels;

namespace IPAHub.Host.Api;

/// <summary>Query-string values of the application list, bound as raw strings so malformed values give our own 400.</summary>
internal sealed record AppListParameters(
    string? Q,
    string? Category,
    string? Tag,
    string? Source,
    string? Modification,
    string? MinOS,
    string? UpdatedWithin,
    string? MinScore,
    string? Verified,
    string? Sort,
    string? Order,
    string? Cursor,
    string? Limit)
{
    public AppListQuery ToQuery() =>
        AppListQuery.Parse(Q, Category, Tag, Source, Modification, MinOS, UpdatedWithin, MinScore, Verified, Sort, Order, Cursor, Limit);
}

/// <summary>
/// Public REST API under /api/v1 (spec §12, docs/api-contract.md): anonymous, rate-limited, cacheable GETs over
/// published data only, plus throttled source submission and reports. Errors are RFC 9457 problem details.
/// </summary>
public static class PublicApiEndpoints
{
    public const string Prefix = "/api/v1";

    public static IEndpointRouteBuilder MapPublicApi(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup(Prefix);

        // ---------------------------------------------------------------- catalog
        api.MapGet("/apps", (CatalogQueries q, [AsParameters] AppListParameters p, CancellationToken ct) => Ok(q.ListAppsAsync(p.ToQuery(), ct)))
            .Read("PublicListApps", "Catalog", "List published applications with filters, sort and cursor pagination.")
            .WithMetadata(FullTextSearchMetadata.WhenQueried)
            .Produces<Page<AppSummary>>();

        api.MapGet("/apps/{id:long}", async (long id, CatalogQueries q, CancellationToken ct) =>
                await q.GetAppAsync(id, ct) is { } app ? Results.Ok(app) : PublicApiFilters.NotFound("The application"))
            .Read("PublicGetApp", "Catalog", "Canonical details of a published application.")
            .Produces<AppDetail>();

        api.MapGet("/apps/{id:long}/variants", async (long id, CatalogQueries q, CancellationToken ct) =>
                await q.GetVariantsAsync(id, ct) is { } v ? Results.Ok(v) : PublicApiFilters.NotFound("The application"))
            .Read("PublicGetAppVariants", "Catalog", "Published variants of an application.")
            .Produces<IReadOnlyList<VariantDto>>();

        api.MapGet("/apps/{id:long}/versions", async (long id, string? variant, string? cursor, string? limit, CatalogQueries q, CancellationToken ct) =>
                await q.GetVersionsAsync(VersionsQuery.Parse(id, variant, cursor, limit), ct) is { } page
                    ? Results.Ok(page)
                    : PublicApiFilters.NotFound("The application"))
            .Read("PublicGetAppVersions", "Catalog", "Published version history with authorized upstream download links, newest first.")
            .Produces<Page<VersionDto>>();

        api.MapGet("/apps/{id:long}/sources", async (long id, CatalogQueries q, CancellationToken ct) =>
                await q.GetAppSourcesAsync(id, ct) is { } s ? Results.Ok(s) : PublicApiFilters.NotFound("The application"))
            .Read("PublicGetAppSources", "Catalog", "Provenance: which approved sources list the application, and since when.")
            .Produces<IReadOnlyList<AppSourceDto>>();

        api.MapGet("/search", (string? q, string? category, string? cursor, string? limit, CatalogQueries queries, CancellationToken ct) =>
                Ok(queries.ListAppsAsync(AppListQuery.Parse(q: q, category: category, cursor: cursor, limit: limit, searchRequired: true), ct)))
            .Read("PublicSearch", "Catalog", "Full-text search over names, bundle IDs and descriptions; an exact bundle-ID match ranks first.")
            .WithMetadata(FullTextSearchMetadata.Always)
            .Produces<Page<AppSummary>>();

        api.MapGet("/categories", (CatalogQueries q, CancellationToken ct) => Ok(q.CategoriesAsync(ct)))
            .Read("PublicCategories", "Catalog", "Categories with the number of published applications in each.")
            .Produces<IReadOnlyList<CategoryDto>>();

        api.MapGet("/tags", (CatalogQueries q, CancellationToken ct) => Ok(q.TagsAsync(ct)))
            .Read("PublicTags", "Catalog", "The 200 tags with the most published applications.")
            .Produces<IReadOnlyList<TagDto>>();

        api.MapGet("/updates", (string? category, string? days, string? cursor, string? limit, CatalogQueries q, CancellationToken ct) =>
                Ok(q.UpdatesAsync(UpdatesQuery.Parse(category, days, cursor, limit), ct)))
            .Read("PublicUpdates", "Catalog", "Recently released published versions, newest first.")
            .Produces<Page<UpdateDto>>();

        // ---------------------------------------------------------------- sources
        api.MapGet("/sources", (string? status, string? q, string? cursor, string? limit, SourceQueries sources, CancellationToken ct) =>
                Ok(sources.ListAsync(SourcesQuery.Parse(status, q, cursor, limit), ct)))
            .Read("PublicListSources", "Sources", "Approved sources directory.")
            .Produces<Page<SourceSummary>>();

        api.MapGet("/sources/{id:long}", async (long id, SourceQueries q, CancellationToken ct) =>
                await q.GetAsync(id, ct) is { } s ? Results.Ok(s) : PublicApiFilters.NotFound("The source"))
            .Read("PublicGetSource", "Sources", "Details of an approved source.")
            .Produces<SourceDetail>();

        api.MapGet("/sources/{id:long}/health", async (long id, SourceQueries q, TimeProvider clock, CancellationToken ct) =>
                await q.GetHealthAsync(id, clock.GetUtcNow(), ct) is { } h ? Results.Ok(h) : PublicApiFilters.NotFound("The source"))
            .Read("PublicGetSourceHealth", "Sources", "Last 50 fetches and 7-day availability of an approved source.")
            .Produces<SourceHealthDto>();

        api.MapGet("/sources/{id:long}/apps", async (long id, [AsParameters] AppListParameters p, SourceQueries sources, CatalogQueries catalog,
                CancellationToken ct) =>
            {
                var query = p.ToQuery();
                if (query.SourceId is not null)
                    throw new QueryValidationException("source", "'source' cannot be combined with /sources/{id}/apps.");
                if (!await sources.IsPublicAsync(id, ct)) return PublicApiFilters.NotFound("The source");
                return Results.Ok(await catalog.ListAppsAsync(query with { SourceId = id }, ct));
            })
            .Read("PublicGetSourceApps", "Sources", "Published applications listed by an approved source.")
            .WithMetadata(FullTextSearchMetadata.WhenQueried)
            .Produces<Page<AppSummary>>();

        // ---------------------------------------------------------------- status and publications
        api.MapGet("/statistics", (StatusQueries q, CancellationToken ct) => Ok(q.StatisticsAsync(ct)))
            .Read("PublicStatistics", "Status", "Real counts of published applications, variants, versions, links and sources.")
            .Produces<StatisticsDto>();

        api.MapGet("/status", Status)
            .Read("PublicStatus", "Status", "Operational status: database, publication age, catalog revision, queue depth, sources by status.")
            .Produces<StatusDto>()
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        app.MapGet("/status.json", Status)
            .Read("PublicStatusJson", "Status", "Same body as /api/v1/status.")
            .Produces<StatusDto>()
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        api.MapGet("/publications", (StatusQueries q, CancellationToken ct) => Ok(q.PublicationsAsync(ct)))
            .Read("PublicPublications", "Publication", "The last 20 served catalog generations.")
            .Produces<IReadOnlyList<PublicationDto>>();

        api.MapGet("/repositories", (StatusQueries q, CancellationToken ct) => Ok(q.RepositoriesAsync(ct)))
            .Read("PublicRepositories", "Publication", "Every file of the current publication with the URL an installer can add.")
            .Produces<IReadOnlyList<RepositoryLinkDto>>();

        // ---------------------------------------------------------------- submissions
        api.MapPost("/sources/submit", async (SubmitSourceRequest? body, PublicSubmissions submissions, CancellationToken ct) =>
            {
                var result = await submissions.SubmitAsync(PublicSubmissions.Validate(body), ct);
                return result.Outcome switch
                {
                    SubmitOutcome.Created => Results.Json(result.Response, statusCode: StatusCodes.Status202Accepted),
                    SubmitOutcome.ExistingCandidate => Results.Ok(result.Response),
                    _ => Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "Already known",
                        detail: "This repository is already registered with IPAHub."),
                };
            })
            .Write("PublicSubmitSource", "Submissions",
                "Submit a repository URL for review. Creates a discovery candidate only; nothing is listed before review.")
            .Produces<SubmitSourceResponse>(StatusCodes.Status202Accepted)
            .Produces<SubmitSourceResponse>()
            .ProducesProblem(StatusCodes.Status409Conflict);

        api.MapPost("/reports", async (ReportRequest? body, PublicSubmissions submissions, HttpContext http, CancellationToken ct) =>
            {
                var report = PublicSubmissions.Validate(body);
                var response = await submissions.ReportAsync(report, http.Connection.RemoteIpAddress, ct);
                return Results.Json(response, statusCode: StatusCodes.Status202Accepted);
            })
            .Write("PublicReport", "Submissions", "Report abuse, a correction, a takedown request or a broken link.")
            .Produces<ReportResponse>(StatusCodes.Status202Accepted);

        return app;
    }

    /// <summary><see cref="StatusDto"/> plus <c>commit</c>: the running build's commit from APP_COMMIT (null when unset).</summary>
    private static async Task<IResult> Status(StatusQueries q, TimeProvider clock, IConfiguration config,
        Microsoft.Extensions.Options.IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions> json, CancellationToken ct)
    {
        var commit = HealthEndpoints.RunningCommit(config);
        if (await q.StatusAsync(ct) is not { } s)
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Status unavailable",
                detail: "The database cannot be reached; no figures are reported rather than stale or invented ones.",
                extensions: new Dictionary<string, object?>
                {
                    ["status"] = "down", ["database"] = "down", ["generatedAt"] = clock.GetUtcNow(), ["commit"] = commit,
                });

        var body = System.Text.Json.JsonSerializer.SerializeToNode(s, json.Value.SerializerOptions)!.AsObject();
        body["commit"] = commit;
        return Results.Json(body, json.Value.SerializerOptions);
    }

    private static async Task<IResult> Ok<T>(Task<T> work) => Results.Ok(await work);

    private static RouteHandlerBuilder Read(this RouteHandlerBuilder b, string name, string tag, string summary, string policy = RateLimits.PublicRead) =>
        b.WithName(name)
            .WithTags(tag)
            .WithSummary(summary)
            .RequireRateLimiting(policy)
            .AddEndpointFilter(PublicApiFilters.CacheGet)
            .AddEndpointFilter(PublicApiFilters.Validation)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status429TooManyRequests);

    private static RouteHandlerBuilder Write(this RouteHandlerBuilder b, string name, string tag, string summary) =>
        b.WithName(name)
            .WithTags(tag)
            .WithSummary(summary)
            .RequireRateLimiting(RateLimits.Submit)
            .AddEndpointFilter(PublicApiFilters.NoStore)
            .AddEndpointFilter(PublicApiFilters.Validation)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status429TooManyRequests);
}
