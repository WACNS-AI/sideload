using System.Globalization;
using System.Text.RegularExpressions;
using IPAHub.Application.Ports;
using IPAHub.Infrastructure.Persistence;
using IPAHub.Infrastructure.Storage;
using Microsoft.Net.Http.Headers;

namespace IPAHub.Host.Publication;

/// <summary>
/// Serves the current publication generation (spec §11): /repo*.json, /sources.json, /manifest.json, and versioned
/// copies under /g/{generation}/…. Pre-compressed .br/.gz files are served when the client accepts them.
/// <para>The ETag is the SHA-256 of the file's content (from the generation's manifest) plus the content coding, so a
/// file that did not change between publications still revalidates with 304.</para>
/// <para>/g/ serves only the current generation and, for a short grace window, the one it replaced, and never one
/// built before the latest takedown (<see cref="VersionedGenerationPolicy"/>). Its max-age never outlives that window,
/// so caches drop a withdrawn generation promptly.</para>
/// <para>Conditional requests are evaluated once, in the order of RFC 9110 §13.2.2 (<see cref="EvaluatePreconditions"/>):
/// If-Match, else If-Unmodified-Since, answer 412 when they fail; then If-None-Match decides when present, otherwise
/// If-Modified-Since answers 304 when the representation is not newer than the given date. A conditional header whose
/// value does not parse is treated as absent. For the unversioned URLs Last-Modified is the later of the file's write
/// time and the moment its generation went live, so a rollback to an older generation still counts as a modification.
/// HTTP dates have one-second precision: two switches within the same second are indistinguishable by date (the ETag
/// still tells them apart).</para>
/// <para>GET and HEAD take the same path and differ only in the body: HEAD answers with the status and exactly the headers
/// GET would send (Content-Type, Content-Length, Content-Encoding, ETag, Last-Modified, caching) and no body. The body is
/// written without a second precondition pass, so nothing else can answer a GET differently.</para>
/// </summary>
public static partial class PublicationEndpoints
{
    [GeneratedRegex(@"^(repo(\.[a-z0-9-]{1,40}){0,2}|sources|manifest)\.json$", RegexOptions.CultureInvariant)]
    private static partial Regex PublicFile();

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex Generation();

    public static IEndpointRouteBuilder MapPublicationFiles(this IEndpointRouteBuilder app)
    {
        // Built once, on first use, from the root provider: these hold per-process caches. Registered services win,
        // which is also the test seam.
        var services = app.ServiceProvider;
        var hashes = new Lazy<GenerationFileHashes>(() => services.GetService<GenerationFileHashes>()
            ?? ActivatorUtilities.CreateInstance<GenerationFileHashes>(services));
        var policy = new Lazy<VersionedGenerationPolicy>(() => services.GetService<VersionedGenerationPolicy>() ?? CreatePolicy(services));
        var clock = new Lazy<TimeProvider>(() => services.GetService<TimeProvider>() ?? TimeProvider.System);

        app.MapMethods("/{file}", ["GET", "HEAD"], (string file, HttpContext ctx, IPublicationStore store) =>
            {
                if (!PublicFile().IsMatch(file)) return Results.NotFound();
                var gen = store.CurrentGeneration();
                if (gen is null) return Results.Problem(statusCode: 503, title: "No publication yet", detail: "The first catalog has not been published.");
                return Serve(ctx, store, hashes.Value, clock.Value, gen, file, "public, max-age=60, stale-while-revalidate=300", live: true);
            })
            .WithName("PublicationFile")
            .ExcludeFromDescription();

        app.MapMethods("/g/{generation}/{file}", ["GET", "HEAD"], async (string generation, string file, HttpContext ctx, IPublicationStore store) =>
            {
                if (!Generation().IsMatch(generation) || !PublicFile().IsMatch(file)) return Results.NotFound();
                var access = await policy.Value.CheckAsync(generation, ctx.RequestAborted);
                if (!access.Allowed) return Results.NotFound();
                var maxAge = Math.Max(1, (int)access.MaxAge.TotalSeconds).ToString(CultureInfo.InvariantCulture);
                return Serve(ctx, store, hashes.Value, clock.Value, generation, file, "public, max-age=" + maxAge + ", immutable", live: false);
            })
            .ExcludeFromDescription();

        // The admin generation compare lives with the publication files; mapping is idempotent per route builder.
        app.MapPublicationCompare();
        return app;
    }

    private static VersionedGenerationPolicy CreatePolicy(IServiceProvider services)
    {
        var config = services.GetRequiredService<IConfiguration>();
        var seconds = config.GetValue<int?>(VersionedGenerationPolicy.GraceSecondsSetting) ?? VersionedGenerationPolicy.DefaultGraceSeconds;
        var lookup = services.GetService<IGenerationRevocationLookup>();
        if (lookup is null && services.GetService<Db>() is { } db) lookup = new MySqlGenerationRevocationLookup(db);
        return new VersionedGenerationPolicy(services.GetRequiredService<IPublicationStore>(), lookup,
            services.GetService<TimeProvider>() ?? TimeProvider.System, TimeSpan.FromSeconds(seconds),
            services.GetRequiredService<ILoggerFactory>().CreateLogger<VersionedGenerationPolicy>());
    }

    private const string JsonContentType = "application/json; charset=utf-8";

    /// <param name="live">True for the unversioned URLs, which follow the live pointer: Last-Modified then also covers the
    /// moment the generation went live.</param>
    private static IResult Serve(HttpContext ctx, IPublicationStore store, GenerationFileHashes hashes, TimeProvider clock, string generation,
        string file, string cacheControl, bool live)
    {
        var path = store.Resolve(generation, file);
        if (path is null) return Results.NotFound();

        // The representation is chosen first: each content coding has its own ETag (same bytes, different encoding).
        var accept = ctx.Request.Headers.AcceptEncoding.ToString();
        var servePath = path;
        string? coding = null;
        if (accept.Contains("br", StringComparison.OrdinalIgnoreCase) && File.Exists(path + ".br"))
        {
            servePath = path + ".br";
            coding = "br";
        }
        else if (accept.Contains("gzip", StringComparison.OrdinalIgnoreCase) && File.Exists(path + ".gz"))
        {
            servePath = path + ".gz";
            coding = "gzip";
        }

        var etag = new EntityTagHeaderValue("\"" + hashes.Sha256(generation, file, path) + coding switch
        {
            "br" => "-br",
            "gzip" => "-gz",
            _ => "",
        } + "\"");
        var headers = ctx.Response.GetTypedHeaders();
        headers.ETag = etag;
        var lastModified = LastModified(File.GetLastWriteTimeUtc(path), live ? ActivatedAt(store, generation) : null);
        headers.LastModified = lastModified;
        ctx.Response.Headers.CacheControl = cacheControl;
        ctx.Response.Headers.Vary = "Accept-Encoding";
        ctx.Response.Headers["X-Generation"] = generation;
        ctx.Response.Headers.AccessControlAllowOrigin = "*";

        switch (EvaluatePreconditions(ctx.Request, etag, lastModified, clock.GetUtcNow()))
        {
            case Precondition.NotModified:
                return Results.StatusCode(StatusCodes.Status304NotModified);
            case Precondition.Failed:
                return Results.StatusCode(StatusCodes.Status412PreconditionFailed);
        }

        if (coding is not null) ctx.Response.Headers.ContentEncoding = coding;
        return new JsonFileResult(servePath, new FileInfo(servePath).Length);
    }

    /// <summary>The outcome of a request's preconditions for a GET or HEAD.</summary>
    internal enum Precondition
    {
        /// <summary>Serve the representation (200).</summary>
        Proceed,
        /// <summary>304: the client's cached copy is current.</summary>
        NotModified,
        /// <summary>412: If-Match or If-Unmodified-Since failed.</summary>
        Failed,
    }

    /// <summary>RFC 9110 §13.2.2 for GET/HEAD, the only precondition evaluation the publication files get:
    /// <list type="number">
    /// <item>If-Match present: 412 unless a listed tag matches by strong comparison (or it is "*").</item>
    /// <item>Otherwise If-Unmodified-Since (a valid date): 412 when the representation was modified after it.</item>
    /// <item>If-None-Match present: 304 when a listed tag matches by weak comparison (or it is "*"); If-Modified-Since is
    /// then ignored.</item>
    /// <item>Otherwise If-Modified-Since (a valid date, not in the future): 304 when the representation was last
    /// modified at or before it.</item>
    /// </list>
    /// A conditional header whose value does not parse (an entity tag without quotes, a date that is not an HTTP-date)
    /// is treated as absent, as ASP.NET Core's typed headers read it.</summary>
    internal static Precondition EvaluatePreconditions(HttpRequest request, EntityTagHeaderValue etag, DateTimeOffset lastModified,
        DateTimeOffset now)
    {
        var typed = request.GetTypedHeaders();
        var ifMatch = typed.IfMatch;
        if (ifMatch.Count > 0)
        {
            if (!ifMatch.Any(t => t.Equals(EntityTagHeaderValue.Any) || t.Compare(etag, useStrongComparison: true)))
                return Precondition.Failed;
        }
        else if (typed.IfUnmodifiedSince is { } unmodifiedSince && lastModified > unmodifiedSince)
        {
            return Precondition.Failed;
        }

        var ifNoneMatch = typed.IfNoneMatch;
        if (ifNoneMatch.Count > 0)
            return ifNoneMatch.Any(t => t.Equals(EntityTagHeaderValue.Any) || t.Compare(etag, useStrongComparison: false))
                ? Precondition.NotModified
                : Precondition.Proceed;

        return typed.IfModifiedSince is { } since && since <= now && lastModified <= since ? Precondition.NotModified : Precondition.Proceed;
    }

    /// <summary>Sends one publication file after the preconditions passed: Content-Type and Content-Length for both
    /// methods, the bytes only for GET. Unlike the framework's file results it does not evaluate the request's
    /// preconditions a second time (with its own rules and clock) or replace the Last-Modified and ETag already set.</summary>
    private sealed class JsonFileResult(string path, long length) : IResult
    {
        public Task ExecuteAsync(HttpContext httpContext)
        {
            httpContext.Response.ContentType = JsonContentType;
            httpContext.Response.ContentLength = length;
            return HttpMethods.IsHead(httpContext.Request.Method)
                ? Task.CompletedTask
                : httpContext.Response.SendFileAsync(path, httpContext.RequestAborted);
        }
    }

    /// <summary>Last-Modified at HTTP-date precision (whole seconds, UTC): the later of the file's write time and, for the
    /// live URLs, the moment its generation became current.</summary>
    internal static DateTimeOffset LastModified(DateTime fileWrittenUtc, DateTimeOffset? activatedAt)
    {
        var written = new DateTimeOffset(DateTime.SpecifyKind(fileWrittenUtc, DateTimeKind.Utc));
        var latest = activatedAt is { } at && at > written ? at.ToUniversalTime() : written;
        return new DateTimeOffset(latest.UtcTicks - latest.UtcTicks % TimeSpan.TicksPerSecond, TimeSpan.Zero);
    }

    /// <summary>When <paramref name="generation"/> became the live one, if the store records switches and the last switch
    /// was to it (the first activation ever has no record; its files' write time is used).</summary>
    private static DateTimeOffset? ActivatedAt(IPublicationStore store, string generation) =>
        (store as IGenerationSwitchLog)?.LastSwitch() is { } sw && string.Equals(sw.Current, generation, StringComparison.Ordinal) ? sw.At : null;
}
