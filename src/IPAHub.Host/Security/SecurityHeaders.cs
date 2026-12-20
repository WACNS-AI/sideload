using IPAHub.Application.Publication.PrivateFeed;

namespace IPAHub.Host.Security;

/// <summary>
/// Security headers on every response (spec §14). Added as the outermost middleware through an <see cref="IStartupFilter"/>
/// so static files, publication files, health probes and error responses all carry them; values are written when the
/// response starts, which also covers responses rewritten by the exception handler. HSTS only on HTTPS requests (the
/// scheme comes from X-Forwarded-Proto via the forwarded-headers middleware by the time the response starts).
/// <para>Every response under <c>/private</c> (the private feeds of unlisted sources, whose path carries a secret) gets
/// <c>Cache-Control: private, no-store</c>, <c>X-Robots-Tag: noindex, nofollow</c> and <c>Referrer-Policy: no-referrer</c>,
/// whatever its status and method, and never validators, links, CORS or generation headers. This callback is registered
/// by the outermost middleware, so it runs after every other <c>OnStarting</c> callback (they run in reverse order) and
/// covers 404, 405, 429 and the exception handler's 500 too.</para>
/// </summary>
public static class SecurityHeaders
{
    public const string ContentSecurityPolicy =
        "default-src 'self'; img-src 'self' https: data:; style-src 'self'; script-src 'self'; connect-src 'self'; " +
        "frame-ancestors 'none'; base-uri 'none'; form-action 'self'; object-src 'none'";

    public const string StrictTransportSecurity = "max-age=31536000";

    public const string ReferrerPolicy = "strict-origin-when-cross-origin";
    public const string PrivateCacheControl = "private, no-store";
    public const string PrivateRobotsTag = "noindex, nofollow";
    public const string PrivateReferrerPolicy = "no-referrer";

    /// <summary>Headers a response under <c>/private</c> never carries: they would let it be cached, shared across origins
    /// or tied to a publication.</summary>
    public static readonly IReadOnlyList<string> PrivateForbiddenHeaders =
        ["ETag", "Last-Modified", "Link", "Access-Control-Allow-Origin", "Access-Control-Expose-Headers", "X-Generation", "X-Entries", "Expires"];

    public static IApplicationBuilder UseIpaHubSecurityHeaders(this IApplicationBuilder app) => app.Use((ctx, next) =>
    {
        ctx.Response.OnStarting(static state =>
        {
            Apply((HttpContext)state);
            return Task.CompletedTask;
        }, ctx);
        return next(ctx);
    });

    internal static void Apply(HttpContext ctx)
    {
        var h = ctx.Response.Headers;
        h.ContentSecurityPolicy = ContentSecurityPolicy;
        h.XContentTypeOptions = "nosniff";
        h["Permissions-Policy"] = "camera=(), microphone=(), geolocation=()";
        h.XFrameOptions = "DENY";
        h["Cross-Origin-Opener-Policy"] = "same-origin";
        if (ctx.Request.IsHttps) h.StrictTransportSecurity = StrictTransportSecurity;
        if (PrivateFeedRoutes.IsPrivatePath(ctx.Request.Path.Value))
        {
            h.CacheControl = PrivateCacheControl;
            h["X-Robots-Tag"] = PrivateRobotsTag;
            h["Referrer-Policy"] = PrivateReferrerPolicy;
            foreach (var name in PrivateForbiddenHeaders) h.Remove(name);
        }
        else
        {
            h["Referrer-Policy"] = ReferrerPolicy;
        }
    }
}

internal sealed class SecurityHeadersStartupFilter : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.UseIpaHubSecurityHeaders();
        next(app);
    };
}
