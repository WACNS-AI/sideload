namespace IPAHub.Host.Security;

/// <summary>
/// Security headers on every response (spec §14). Added as the outermost middleware through an <see cref="IStartupFilter"/>
/// so static files, publication files, health probes and error responses all carry them; values are written when the
/// response starts, which also covers responses rewritten by the exception handler. HSTS only on HTTPS requests (the
/// scheme comes from X-Forwarded-Proto via the forwarded-headers middleware by the time the response starts).
/// </summary>
public static class SecurityHeaders
{
    public const string ContentSecurityPolicy =
        "default-src 'self'; img-src 'self' https: data:; style-src 'self'; script-src 'self'; connect-src 'self'; " +
        "frame-ancestors 'none'; base-uri 'none'; form-action 'self'; object-src 'none'";

    public const string StrictTransportSecurity = "max-age=31536000";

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
        h["Referrer-Policy"] = "strict-origin-when-cross-origin";
        h["Permissions-Policy"] = "camera=(), microphone=(), geolocation=()";
        h.XFrameOptions = "DENY";
        h["Cross-Origin-Opener-Policy"] = "same-origin";
        if (ctx.Request.IsHttps) h.StrictTransportSecurity = StrictTransportSecurity;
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
