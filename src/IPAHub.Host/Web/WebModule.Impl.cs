using IPAHub.Host.Web;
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
    }

    static partial void UseCore(WebApplication app)
    {
        // Outermost of the site's middleware: turns a bodiless 404 for a site path into the 404 page. Runs after
        // routing, so it also covers single-segment paths that the publication endpoint answers with an empty 404.
        app.Use(async (ctx, next) =>
        {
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

        // The admin UI is static files under /admin; redirect so its relative asset paths resolve.
        app.MapMethods("/admin", [HttpMethods.Get, HttpMethods.Head], () => Results.Redirect(WebPages.AdminIndex))
            .ExcludeFromDescription();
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
        ctx.Response.Headers.CacheControl = "no-cache";
        ctx.Response.ContentLength = info.Length;
        if (HttpMethods.IsHead(ctx.Request.Method)) return;
        await using var stream = info.CreateReadStream();
        await stream.CopyToAsync(ctx.Response.Body, ctx.RequestAborted);
    }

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
