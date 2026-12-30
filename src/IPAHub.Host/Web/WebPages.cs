namespace IPAHub.Host.Web;

/// <summary>
/// The public site's clean URLs (spec §13) and the rules for which paths belong to the site. Pages are static HTML
/// files in wwwroot; data comes from /api/v1 at run time.
/// </summary>
public static class WebPages
{
    public const string NotFoundFile = "404.html";
    public const string AdminIndex = "/admin/index.html";

    /// <summary>Clean URL → HTML file in wwwroot. Route templates may carry a numeric id (the page script reads it from the path).</summary>
    public static readonly IReadOnlyList<(string Route, string File)> Routes =
    [
        ("/", "index.html"),
        ("/explore", "explore.html"),
        ("/games", "games.html"),
        ("/apps", "apps.html"),
        ("/emulators", "emulators.html"),
        ("/utilities", "utilities.html"),
        ("/app/{id:long}", "app.html"),
        ("/sources", "sources.html"),
        ("/source/{id:long}", "source.html"),
        ("/updates", "updates.html"),
        ("/builder", "builder.html"),
        ("/install", "install.html"),
        ("/status", "status.html"),
        ("/api-docs", "api-docs.html"),
        ("/submit", "submit.html"),
        ("/about", "about.html"),
        ("/transparency", "transparency.html"),
    ];

    /// <summary>
    /// Paths owned by the API, operations or publication endpoints. The site never answers these with HTML, even when
    /// they 404: machine clients must get their own error shape. <c>/private</c> (the private feeds of unlisted sources)
    /// carries a secret in its path: an unmatched one must not get the site's page either.
    /// </summary>
    private static readonly string[] ReservedPrefixes = ["/api", "/health", "/g", "/custom", "/icons", "/metrics", "/private"];

    public static bool IsReserved(PathString path)
    {
        var value = path.Value ?? "/";
        foreach (var prefix in ReservedPrefixes)
            if (path.StartsWithSegments(prefix, StringComparison.OrdinalIgnoreCase)) return true;
        // /repo*.json, /sources.json, /manifest.json, /status.json and any other JSON document.
        return value.EndsWith(".json", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Cache-Control for a static file under wwwroot. Vendored, versioned libraries and the shared tokens are cached
    /// long. The site's own scripts and stylesheets (<c>/js</c>, <c>/css</c>) are revalidated on every load
    /// (<see cref="OwnAssetCacheControl"/>): a page script calls functions of <c>/js/ui.js</c> and addresses elements of
    /// its page, so a browser or edge that paired a new file with a copy of another one kept from before a deployment
    /// would show a page whose script stops with an error. The files carry ETag and Last-Modified, so an unchanged one
    /// costs a 304. Other own files (images) revalidate within the hour.
    /// <para>A header cannot reach a copy that was stored before the header changed. The pages therefore also name
    /// these files with a release token in the query (<c>/js/ui.js?v=…</c>, checked by the static site tests): a new
    /// token is a new cache key in browsers and at the edge. The static file middleware ignores the query.</para>
    /// </summary>
    public static string CacheControlFor(PathString path)
    {
        if (path.StartsWithSegments("/lib", StringComparison.OrdinalIgnoreCase)) return "public, max-age=2592000";
        if (path.StartsWithSegments("/shared", StringComparison.OrdinalIgnoreCase)) return "public, max-age=604800";
        if (IsHtmlPath(path)) return HtmlCacheControl;
        if (path.StartsWithSegments("/js", StringComparison.OrdinalIgnoreCase) || path.StartsWithSegments("/css", StringComparison.OrdinalIgnoreCase))
            return OwnAssetCacheControl;
        return "public, max-age=3600";
    }

    /// <summary>Cache-Control of the public site's own scripts and stylesheets: stored, and checked with the origin
    /// before every use.</summary>
    public const string OwnAssetCacheControl = "public, max-age=0, must-revalidate";

    public static bool IsHtmlPath(PathString path) =>
        (path.Value ?? "").EndsWith(".html", StringComparison.OrdinalIgnoreCase) || (path.Value ?? "").EndsWith(".htm", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Cache-Control for every HTML document the site sends. <c>no-transform</c> asks intermediaries not to rewrite the
    /// body: Cloudflare otherwise injects its Web Analytics beacon and JavaScript Detections scripts into HTML, and the
    /// site's CSP (script-src 'self', no inline scripts) blocks both, which puts CSP violations in every visitor's
    /// console. If Cloudflare still injects them with this header present, the fix is in the zone settings (turn off Web
    /// Analytics automatic setup and JavaScript Detections for the hostname), not here.
    /// <para>Trade-off: <c>no-transform</c> also stops Cloudflare's own Brotli/gzip compression of a body the origin sent
    /// uncompressed. So the host compresses HTML itself (<see cref="OriginCompressedMimeTypes"/>, Brotli or gzip by
    /// Accept-Encoding) and Cloudflare passes the compressed body through. Removing origin compression without removing
    /// <c>no-transform</c> would send every page to visitors uncompressed.</para>
    /// </summary>
    public const string HtmlCacheControl = "public, max-age=300, must-revalidate, no-transform";

    /// <summary>Cache-Control for the 404 page: never cached, never transformed.</summary>
    public const string NotFoundCacheControl = "no-cache, no-transform";

    public const string NoTransform = "no-transform";

    /// <summary>Content types the host compresses itself: exactly those that carry <c>no-transform</c> (HTML). Everything
    /// else is left for Cloudflare to compress at the edge.</summary>
    public static readonly string[] OriginCompressedMimeTypes = ["text/html"];

    /// <summary>
    /// <paramref name="existing"/> Cache-Control with <c>no-transform</c> added once (case-insensitive). Other directives are
    /// kept in order, so a value set by another component is merged rather than replaced.
    /// </summary>
    public static string WithNoTransform(string? existing)
    {
        if (string.IsNullOrWhiteSpace(existing)) return NoTransform;
        foreach (var part in existing.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            if (string.Equals(part, NoTransform, StringComparison.OrdinalIgnoreCase)) return existing;
        return existing.TrimEnd().TrimEnd(',') + ", " + NoTransform;
    }
}
