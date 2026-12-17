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

        app.MapMethods("/{file}", ["GET", "HEAD"], (string file, HttpContext ctx, IPublicationStore store) =>
            {
                if (!PublicFile().IsMatch(file)) return Results.NotFound();
                var gen = store.CurrentGeneration();
                if (gen is null) return Results.Problem(statusCode: 503, title: "No publication yet", detail: "The first catalog has not been published.");
                return Serve(ctx, store, hashes.Value, gen, file, "public, max-age=60, stale-while-revalidate=300");
            })
            .WithName("PublicationFile")
            .ExcludeFromDescription();

        app.MapMethods("/g/{generation}/{file}", ["GET", "HEAD"], async (string generation, string file, HttpContext ctx, IPublicationStore store) =>
            {
                if (!Generation().IsMatch(generation) || !PublicFile().IsMatch(file)) return Results.NotFound();
                var access = await policy.Value.CheckAsync(generation, ctx.RequestAborted);
                if (!access.Allowed) return Results.NotFound();
                var maxAge = Math.Max(1, (int)access.MaxAge.TotalSeconds).ToString(CultureInfo.InvariantCulture);
                return Serve(ctx, store, hashes.Value, generation, file, "public, max-age=" + maxAge + ", immutable");
            })
            .ExcludeFromDescription();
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

    private static IResult Serve(HttpContext ctx, IPublicationStore store, GenerationFileHashes hashes, string generation, string file, string cacheControl)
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
        headers.LastModified = File.GetLastWriteTimeUtc(path);
        ctx.Response.Headers.CacheControl = cacheControl;
        ctx.Response.Headers.Vary = "Accept-Encoding";
        ctx.Response.Headers["X-Generation"] = generation;
        ctx.Response.Headers.AccessControlAllowOrigin = "*";

        var ifNoneMatch = ctx.Request.GetTypedHeaders().IfNoneMatch;
        if (ifNoneMatch.Any(t => t.Compare(etag, useStrongComparison: false) || t.Equals(EntityTagHeaderValue.Any)))
            return Results.StatusCode(StatusCodes.Status304NotModified);

        if (coding is not null) ctx.Response.Headers.ContentEncoding = coding;
        return Results.File(servePath, "application/json; charset=utf-8", enableRangeProcessing: false);
    }
}
