using System.Text.RegularExpressions;
using IPAHub.Application.Ports;
using Microsoft.Net.Http.Headers;

namespace IPAHub.Host.Publication;

/// <summary>
/// Serves the current publication generation (spec §11): /repo*.json, /sources.json, /manifest.json, and the
/// immutable versioned copies under /g/{generation}/…. Pre-compressed .br/.gz files are served when the client
/// accepts them. ETag is the generation plus path, so a 304 is answered without reading the file.
/// </summary>
public static partial class PublicationEndpoints
{
    [GeneratedRegex(@"^(repo(\.[a-z0-9-]{1,40}){0,2}|sources|manifest)\.json$", RegexOptions.CultureInvariant)]
    private static partial Regex PublicFile();

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex Generation();

    public static IEndpointRouteBuilder MapPublicationFiles(this IEndpointRouteBuilder app)
    {
        app.MapMethods("/{file}", ["GET", "HEAD"], (string file, HttpContext ctx, IPublicationStore store) =>
            {
                if (!PublicFile().IsMatch(file)) return Results.NotFound();
                var gen = store.CurrentGeneration();
                if (gen is null) return Results.Problem(statusCode: 503, title: "No publication yet", detail: "The first catalog has not been published.");
                return Serve(ctx, store, gen, file, immutable: false);
            })
            .WithName("PublicationFile")
            .ExcludeFromDescription();

        app.MapMethods("/g/{generation}/{file}", ["GET", "HEAD"], (string generation, string file, HttpContext ctx, IPublicationStore store) =>
            {
                if (!Generation().IsMatch(generation) || !PublicFile().IsMatch(file) || !store.Exists(generation)) return Results.NotFound();
                return Serve(ctx, store, generation, file, immutable: true);
            })
            .ExcludeFromDescription();
        return app;
    }

    private static IResult Serve(HttpContext ctx, IPublicationStore store, string generation, string file, bool immutable)
    {
        var path = store.Resolve(generation, file);
        if (path is null) return Results.NotFound();

        var etag = new EntityTagHeaderValue($"\"{generation}:{file}\"");
        var headers = ctx.Response.GetTypedHeaders();
        headers.ETag = etag;
        headers.LastModified = File.GetLastWriteTimeUtc(path);
        ctx.Response.Headers.CacheControl = immutable ? "public, max-age=31536000, immutable" : "public, max-age=60, stale-while-revalidate=300";
        ctx.Response.Headers.Vary = "Accept-Encoding";
        ctx.Response.Headers["X-Generation"] = generation;
        ctx.Response.Headers.AccessControlAllowOrigin = "*";

        var ifNoneMatch = ctx.Request.GetTypedHeaders().IfNoneMatch;
        if (ifNoneMatch.Any(t => t.Compare(etag, useStrongComparison: false) || t.Equals(EntityTagHeaderValue.Any)))
            return Results.StatusCode(StatusCodes.Status304NotModified);

        var accept = ctx.Request.Headers.AcceptEncoding.ToString();
        var servePath = path;
        if (accept.Contains("br", StringComparison.OrdinalIgnoreCase) && File.Exists(path + ".br"))
        {
            servePath = path + ".br";
            ctx.Response.Headers.ContentEncoding = "br";
        }
        else if (accept.Contains("gzip", StringComparison.OrdinalIgnoreCase) && File.Exists(path + ".gz"))
        {
            servePath = path + ".gz";
            ctx.Response.Headers.ContentEncoding = "gzip";
        }

        return Results.File(servePath, "application/json; charset=utf-8", enableRangeProcessing: false);
    }
}
