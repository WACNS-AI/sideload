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
    /// they 404: machine clients must get their own error shape.
    /// </summary>
    private static readonly string[] ReservedPrefixes = ["/api", "/health", "/g", "/custom", "/metrics"];

    public static bool IsReserved(PathString path)
    {
        var value = path.Value ?? "/";
        foreach (var prefix in ReservedPrefixes)
            if (path.StartsWithSegments(prefix, StringComparison.OrdinalIgnoreCase)) return true;
        // /repo*.json, /sources.json, /manifest.json, /status.json and any other JSON document.
        return value.EndsWith(".json", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Cache-Control for a static file under wwwroot. Vendored, versioned libraries and the shared tokens are
    /// cached long; the site's own unfingerprinted assets revalidate quickly so a deployment shows up within minutes.</summary>
    public static string CacheControlFor(PathString path)
    {
        if (path.StartsWithSegments("/lib", StringComparison.OrdinalIgnoreCase)) return "public, max-age=2592000";
        if (path.StartsWithSegments("/shared", StringComparison.OrdinalIgnoreCase)) return "public, max-age=604800";
        if ((path.Value ?? "").EndsWith(".html", StringComparison.OrdinalIgnoreCase)) return HtmlCacheControl;
        return "public, max-age=3600";
    }

    public const string HtmlCacheControl = "public, max-age=300, must-revalidate";
}
