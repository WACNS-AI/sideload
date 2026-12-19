using IPAHub.Contracts;
using IPAHub.Host.Health;
using IPAHub.Host.Shared;
using System.Threading.RateLimiting;
using IPAHub.Infrastructure.ReadModels;
using Microsoft.AspNetCore.Http.Metadata;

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

    /// <summary>Largest request body the anonymous POST endpoints accept (16 KiB). Their largest valid body is a 4000
    /// character report message, or a URL with a 1000 character note and a 200 character contact; anything bigger is
    /// refused with 413 while it is read, before it is buffered and bound.</summary>
    public const long MaxWriteBodyBytes = 16 * 1024;

    /// <summary>Seconds a client is asked to wait (Retry-After) when a read hits the database time limit.</summary>
    public const int BusyRetryAfterSeconds = 5;

    public static IEndpointRouteBuilder MapPublicApi(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup(Prefix);

        // ---------------------------------------------------------------- catalog
        api.MapGet("/apps", (CatalogQueries q, [AsParameters] AppListParameters p, CancellationToken ct) => Ok(q.ListAppsAsync(p.ToQuery(), ct)))
            .Read("PublicListApps", "Catalog", "List published applications with filters, sort and cursor pagination.")
            .WithMetadata(FullTextSearchMetadata.WhenQueried, CostlyFilterMetadata.AppList)
            .Produces<Page<AppSummary>>();

        api.MapGet("/apps/{id:long}", async (long id, CatalogQueries q, CancellationToken ct) =>
            {
                if (await q.GetAppAsync(id, ct) is { } app) return Results.Ok(app);
                // An application merged into a published one moved there: a temporary redirect that keeps the method
                // (a merge is reversible), so links to the old id keep working. Sub-resources do not redirect; clients
                // call them with the id of the body they received.
                return await q.GetMergeTargetAsync(id, ct) is { } target
                    ? Results.Redirect(AppPath(target), permanent: false, preserveMethod: true)
                    : PublicApiFilters.NotFound("The application");
            })
            .Read("PublicGetApp", "Catalog",
                "Canonical details of a published application. An application merged into a published one answers 307 to that application.")
            .Produces<AppDetail>()
            .Produces(StatusCodes.Status307TemporaryRedirect);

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
            .WithMetadata(CostlyFilterMetadata.Updates)
            .Produces<Page<UpdateDto>>();

        // ---------------------------------------------------------------- sources
        api.MapGet("/sources", (string? status, string? q, string? cursor, string? limit, string? trust, string? sort, string? category,
                SourceQueries sources, CancellationToken ct) =>
                Ok(sources.ListAsync(SourcesQuery.Parse(status, q, cursor, limit, trust, sort, category), ct)))
            .Read("PublicListSources", "Sources",
                "Approved sources directory, filtered by status, trust, text and category (sources with a published application in it).")
            .Produces<Page<SourceSummary>>();

        api.MapGet("/sources/summary", (string? status, string? q, string? trust, string? category, SourceQueries sources, CancellationToken ct) =>
                Ok(sources.SummaryAsync(SourcesQuery.ParseFilters(status, q, trust, category), ct)))
            .Read("PublicSourcesSummary", "Sources",
                "Counts for the sources directory: all sources, sources matching the filters, and per status, trust and category.")
            .Produces<SourcesSummaryDto>();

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
            .WithMetadata(FullTextSearchMetadata.WhenQueried, CostlyFilterMetadata.AppList)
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
        api.MapPost("/sources/submit", async (SubmitSourceRequest? body, PublicSubmissions submissions, WriteCeilings ceilings, HttpContext http,
                CancellationToken ct) =>
            {
                var submission = PublicSubmissions.Validate(body);
                // A listed source is public information and creates nothing: answered before the shared ceiling is charged.
                if (await submissions.IsListedAsync(submission, ct)) return AlreadyListed();
                // New and repeated submissions are charged and answered alike: whether a URL was submitted before, or
                // belongs to a source that is not public, is not revealed (not even by an exhausted ceiling).
                using var lease = ceilings.Acquire(WriteChannel.SourceSubmission);
                if (!lease.IsAcquired) return CeilingReached(http, lease);
                var result = await submissions.SubmitAsync(submission, ct);
                return result.Outcome == SubmitOutcome.ListedSource
                    ? AlreadyListed()
                    : Results.Json(result.Response, statusCode: StatusCodes.Status202Accepted);
            })
            .Write("PublicSubmitSource", "Submissions",
                "Submit a repository URL for review. Creates a discovery candidate only; nothing is listed before review.")
            .Produces<SubmitSourceResponse>(StatusCodes.Status202Accepted)
            .ProducesProblem(StatusCodes.Status409Conflict);

        api.MapPost("/reports", async (ReportRequest? body, PublicSubmissions submissions, WriteCeilings ceilings, HttpContext http,
                CancellationToken ct) =>
            {
                var report = PublicSubmissions.Validate(body);
                using var lease = ceilings.Acquire(WriteCeilings.ChannelOf(report.Kind));
                if (!lease.IsAcquired) return CeilingReached(http, lease);
                var response = await submissions.ReportAsync(report, http.Connection.RemoteIpAddress, ct);
                return Results.Json(response, statusCode: StatusCodes.Status202Accepted);
            })
            .Write("PublicReport", "Submissions", "Report abuse, a correction, a takedown request or a broken link.")
            .Produces<ReportResponse>(StatusCodes.Status202Accepted);

        return app;
    }

    /// <summary><see cref="StatusDto"/> with <see cref="StatusDto.Commit"/>: the running build's commit from APP_COMMIT
    /// (null when unset).</summary>
    private static async Task<IResult> Status(StatusQueries q, TimeProvider clock, IConfiguration config, CancellationToken ct)
    {
        var commit = HealthEndpoints.RunningCommit(config);
        if (await q.StatusAsync(ct) is not { } s)
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Status unavailable",
                detail: "The database cannot be reached; no figures are reported rather than stale or invented ones.",
                extensions: new Dictionary<string, object?>
                {
                    ["status"] = "down", ["database"] = "down", ["generatedAt"] = clock.GetUtcNow(), ["commit"] = commit,
                });

        return Results.Ok(s with { Commit = commit });
    }

    private static async Task<IResult> Ok<T>(Task<T> work) => Results.Ok(await work);

    /// <summary>The API path of an application's details.</summary>
    internal static string AppPath(long id) => Prefix + "/apps/" + id.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static IResult AlreadyListed() =>
        Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "Already listed",
            detail: "This repository is already listed in the public sources directory.");

    /// <summary>
    /// 429 for a valid write refused by a shared hourly ceiling (<see cref="WriteCeilings"/>), with the same title and
    /// Retry-After (whole seconds to the end of the window) as the rate limiter's own 429.
    /// </summary>
    internal static IResult CeilingReached(HttpContext http, RateLimitLease lease)
    {
        if (lease.TryGetMetadata(MetadataName.RetryAfter, out var retry))
            http.Response.Headers.RetryAfter = Math.Max(1, (int)Math.Ceiling(retry.TotalSeconds)).ToString(System.Globalization.CultureInfo.InvariantCulture);
        return Results.Problem(statusCode: StatusCodes.Status429TooManyRequests, title: "Too many requests",
            detail: "The service accepts a limited number of these requests per hour from all clients together. Try again later.");
    }

    private static RouteHandlerBuilder Read(this RouteHandlerBuilder b, string name, string tag, string summary, string policy = RateLimits.PublicRead) =>
        b.WithName(name)
            .WithTags(tag)
            .WithSummary(summary)
            .RequireRateLimiting(policy)
            .AddEndpointFilter(PublicApiFilters.CacheGet)
            .AddEndpointFilter(PublicApiFilters.Validation)
            .AddEndpointFilter(TimeLimit)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status429TooManyRequests)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

    private static RouteHandlerBuilder Write(this RouteHandlerBuilder b, string name, string tag, string summary)
    {
        b.Add(CapRequestBody);
        return b.WithName(name)
            .WithTags(tag)
            .WithSummary(summary)
            .RequireRateLimiting(RateLimits.Submit)
            .WithMetadata(new WriteBodySizeLimit())
            .AddEndpointFilter(PublicApiFilters.NoStore)
            .AddEndpointFilter(PublicApiFilters.Validation)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status413PayloadTooLarge)
            .ProducesProblem(StatusCodes.Status429TooManyRequests);
    }

    /// <summary>
    /// A read that hit the database time limit of the public read models (<see cref="ReadModelTimeoutException"/>, a
    /// filter that walks the whole catalog) answers 503 with Retry-After instead of holding a pooled connection longer.
    /// </summary>
    internal static async ValueTask<object?> TimeLimit(EndpointFilterInvocationContext ctx, EndpointFilterDelegate next)
    {
        try
        {
            return await next(ctx);
        }
        catch (ReadModelTimeoutException)
        {
            ctx.HttpContext.Response.Headers.RetryAfter = BusyRetryAfterSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Query too expensive",
                detail: "The request took longer than the time limit of the public API. Narrow the filters or try again later.");
        }
    }

    /// <summary>Endpoint metadata capping the request body of the anonymous POST endpoints at <see cref="MaxWriteBodyBytes"/>.
    /// Endpoint routing applies it to the server's request body limit (Kestrel refuses a longer body with 413 while reading
    /// it); <see cref="CapRequestBody"/> enforces the same cap whatever the server.</summary>
    internal sealed class WriteBodySizeLimit : IRequestSizeLimitMetadata
    {
        public long? MaxRequestBodySize => MaxWriteBodyBytes;
    }

    /// <summary>
    /// Wraps the endpoint's request delegate, so it runs before the JSON body is bound: a declared Content-Length over
    /// <see cref="MaxWriteBodyBytes"/> is answered 413 without reading anything, and a body without one (chunked) is read
    /// through <see cref="CappedReadStream"/>, which fails with a 413 <see cref="BadHttpRequestException"/> as soon as it
    /// passes the cap. Nothing larger than the cap is ever buffered for binding.
    /// </summary>
    private static void CapRequestBody(EndpointBuilder endpoint)
    {
        var inner = endpoint.RequestDelegate ?? throw new InvalidOperationException("The endpoint has no request delegate.");
        endpoint.RequestDelegate = async http =>
        {
            if (http.Request.ContentLength > MaxWriteBodyBytes)
            {
                http.Response.Headers.CacheControl = "no-store";
                await Results.Problem(statusCode: StatusCodes.Status413PayloadTooLarge, title: "Request body too large",
                    detail: $"The request body must not exceed {MaxWriteBodyBytes.ToString(System.Globalization.CultureInfo.InvariantCulture)} bytes.")
                    .ExecuteAsync(http);
                return;
            }

            http.Request.Body = new CappedReadStream(http.Request.Body, MaxWriteBodyBytes);
            await inner(http);
        };
    }
}

/// <summary>A read-only view of a request body that fails with a 413 <see cref="BadHttpRequestException"/> once more than
/// <c>max</c> bytes have been read.</summary>
internal sealed class CappedReadStream(Stream inner, long max) : Stream
{
    private long _read;

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => _read;
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count) => Count(inner.Read(buffer, offset, count));

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        Count(await inner.ReadAsync(buffer, cancellationToken));

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    private int Count(int n)
    {
        _read += n;
        if (_read > max)
            throw new BadHttpRequestException("The request body is too large.", StatusCodes.Status413PayloadTooLarge);
        return n;
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
