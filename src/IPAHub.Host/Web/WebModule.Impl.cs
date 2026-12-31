using System.IO.Compression;
using IPAHub.Host.Web;
using IPAHub.Host.Shared;
using IPAHub.Infrastructure.Icons;
using IPAHub.Infrastructure.Telegram;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.FileProviders;
using Microsoft.Net.Http.Headers;

namespace IPAHub.Host.Modules;

/// <summary>
/// Public site (spec §13): static HTML/CSS/JS from wwwroot. Clean URLs are endpoints (so they run after the security
/// middleware and get its headers); everything else under wwwroot (scripts, styles, images, vendored libraries, the
/// admin UI files) is served by the static file middleware. Unknown non-API paths get the 404 page.
/// </summary>
public static partial class WebModule
{
    private const string HtmlContentType = "text/html; charset=utf-8";

    static partial void AddCore(IServiceCollection services, IConfiguration config, IWebHostEnvironment env)
    {
        services.Configure<StaticFileOptions>(o =>
        {
            o.ContentTypeProvider = ContentTypes();
            o.ServeUnknownFileTypes = false;
            o.OnPrepareResponse = ctx => ctx.Context.Response.Headers.CacheControl = WebPages.CacheControlFor(ctx.Context.Request.Path);
        });

        // HTML leaves with "no-transform" (see WebPages.HtmlCacheControl), which also stops Cloudflare compressing it,
        // so the origin compresses HTML itself. Only text/html: scripts, styles and JSON carry no "no-transform" and
        // are still compressed at the edge. Compressing over HTTPS is safe here because every HTML document is a
        // static file: no response mixes request-controlled text with a secret (BREACH needs both).
        services.AddResponseCompression(o =>
        {
            o.EnableForHttps = true;
            o.MimeTypes = WebPages.OriginCompressedMimeTypes;
            o.Providers.Add<BrotliCompressionProvider>();
            o.Providers.Add<GzipCompressionProvider>();
        });
        services.Configure<BrotliCompressionProviderOptions>(o => o.Level = CompressionLevel.Optimal);
        services.Configure<GzipCompressionProviderOptions>(o => o.Level = CompressionLevel.Optimal);
    }

    static partial void UseCore(WebApplication app)
    {
        // Outside the 404 middleware below so the 404 page is compressed too.
        app.UseResponseCompression();
        // Outermost of the site's middleware: turns a bodiless 404 for a site path into the 404 page. Runs after
        // routing, so it also covers single-segment paths that the publication endpoint answers with an empty 404.
        app.Use(async (ctx, next) =>
        {
            // Every HTML document leaves with "no-transform" merged into whatever Cache-Control it already has (pages,
            // static .html such as the admin UI, the 404 page). See WebPages.HtmlCacheControl for why: it stops
            // Cloudflare injecting scripts that the CSP blocks. If Cloudflare still injects them, fix it in the zone.
            ctx.Response.OnStarting(static state =>
            {
                var response = (HttpResponse)state;
                if (IsHtml(response.ContentType))
                    response.Headers.CacheControl = WebPages.WithNoTransform(response.Headers.CacheControl.ToString());
                return Task.CompletedTask;
            }, ctx.Response);
            await next();
            if (ctx.Response.StatusCode == StatusCodes.Status404NotFound && !ctx.Response.HasStarted
                && ctx.Response.ContentLength is null && string.IsNullOrEmpty(ctx.Response.ContentType)
                && (HttpMethods.IsGet(ctx.Request.Method) || HttpMethods.IsHead(ctx.Request.Method))
                && !WebPages.IsReserved(ctx.Request.Path))
                await WriteNotFoundPageAsync(ctx, app.Environment.WebRootFileProvider);
        });
        app.UseDefaultFiles();
        app.UseStaticFiles();
    }

    static partial void MapCore(WebApplication app)
    {
        var files = app.Environment.WebRootFileProvider;
        foreach (var (route, file) in WebPages.Routes)
            app.MapMethods(route, [HttpMethods.Get, HttpMethods.Head], (HttpContext ctx) => ServePage(ctx, files, file))
                .ExcludeFromDescription();

        // Icons read from app files (ADR 0015). The name is the hash of the content, so a copy never goes stale.
        app.MapMethods("/icons/{hash}.png", [HttpMethods.Get, HttpMethods.Head], (string hash, HttpContext ctx, AppIconFiles icons) =>
            {
                if (icons.Find(hash) is not { } path) return Results.NotFound();
                ctx.Response.Headers.CacheControl = "public, max-age=31536000, immutable";
                ctx.Response.Headers.AccessControlAllowOrigin = "*";
                return Results.File(path, "image/png", entityTag: new EntityTagHeaderValue($"\"{hash}\""));
            })
            .ExcludeFromDescription();

        // Files of approved Telegram channels: a redirect to Cloudflare, or streamed from the private storage channel (ADR 0016).
        app.MapMethods("/files/{token}/{name}", [HttpMethods.Get, HttpMethods.Head], DownloadAsync)
            .RequireRateLimiting(RateLimits.PublicRead)
            .ExcludeFromDescription();

        // The admin UI is static files under /admin; redirect so its relative asset paths resolve.
        app.MapMethods("/admin", [HttpMethods.Get, HttpMethods.Head], () => Results.Redirect(WebPages.AdminIndex))
            .ExcludeFromDescription();
    }

    private static async Task<IResult> DownloadAsync(string token, string name, HttpContext ctx, TelegramDownloads downloads, CancellationToken ct)
    {
        // Asked again for every request: a takedown must not live on in a cache.
        ctx.Response.Headers.CacheControl = "no-store";
        if (await downloads.FindAsync($"{token}/{name}", ct) is not { } file) return Results.NotFound();
        if (await downloads.CloudUrlAsync(file, ct) is { } cloud) return Results.Redirect(cloud);
        Stream? stream;
        try
        {
            // A HEAD request (link checks, installers asking for the size) is answered without Telegram.
            stream = HttpMethods.IsHead(ctx.Request.Method)
                ? new TelegramFileStream(file.Size, (_, _, _) => throw new InvalidOperationException("HEAD has no body."), () => ValueTask.CompletedTask)
                : await downloads.OpenAsync(file, RateLimits.ClientNetwork(ctx.Connection.RemoteIpAddress), ct);
        }
        catch (TelegramException ex)
        {
            if (ex.Code == "file_missing") return Results.NotFound();
            stream = null;
        }

        if (stream is null)
        {
            ctx.Response.Headers.RetryAfter = "60";
            return Results.Text("Too many downloads right now, or Telegram cannot be reached. Try again in a minute.", statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        return Results.Stream(stream, "application/octet-stream", file.FileName, entityTag: new EntityTagHeaderValue($"\"{file.TelegramFileId}\""), enableRangeProcessing: true);
    }

    private static IResult ServePage(HttpContext ctx, IFileProvider files, string file)
    {
        var info = files.GetFileInfo(file);
        if (!info.Exists) return Results.NotFound();
        ctx.Response.Headers.CacheControl = WebPages.HtmlCacheControl;
        var etag = new EntityTagHeaderValue($"\"{info.LastModified.UtcTicks:x}-{info.Length:x}\"");
        return info.PhysicalPath is { } path
            ? Results.File(path, HtmlContentType, lastModified: info.LastModified, entityTag: etag)
            : Results.Stream(info.CreateReadStream(), HtmlContentType, lastModified: info.LastModified, entityTag: etag);
    }

    private static async Task WriteNotFoundPageAsync(HttpContext ctx, IFileProvider files)
    {
        var info = files.GetFileInfo(WebPages.NotFoundFile);
        if (!info.Exists) return;
        ctx.Response.ContentType = HtmlContentType;
        ctx.Response.Headers.CacheControl = WebPages.NotFoundCacheControl;
        ctx.Response.ContentLength = info.Length;
        if (HttpMethods.IsHead(ctx.Request.Method)) return;
        await using var stream = info.CreateReadStream();
        await stream.CopyToAsync(ctx.Response.Body, ctx.RequestAborted);
    }

    private static bool IsHtml(string? contentType) =>
        contentType is not null && contentType.StartsWith("text/html", StringComparison.OrdinalIgnoreCase);

    private static FileExtensionContentTypeProvider ContentTypes()
    {
        var p = new FileExtensionContentTypeProvider();
        p.Mappings[".js"] = "text/javascript; charset=utf-8";
        p.Mappings[".css"] = "text/css; charset=utf-8";
        p.Mappings[".html"] = HtmlContentType;
        p.Mappings[".svg"] = "image/svg+xml";
        p.Mappings[".webmanifest"] = "application/manifest+json";
        p.Mappings[".woff2"] = "font/woff2";
        return p;
    }
}
