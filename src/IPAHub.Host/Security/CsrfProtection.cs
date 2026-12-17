using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace IPAHub.Host.Security;

/// <summary>
/// CSRF for cookie-authenticated mutations (spec §14): every unsafe request under /api/v1/admin and /api/v1/auth
/// (except /auth/login and /auth/csrf) that was authenticated by the cookie scheme must carry the antiforgery token
/// from GET /api/v1/auth/csrf (or /auth/me) in the X-CSRF-Token header. API keys and other header-based schemes are
/// exempt because a browser never attaches them automatically.
/// </summary>
public static class CsrfProtection
{
    public const string HeaderName = "X-CSRF-Token";

    private static readonly PathString Admin = "/api/v1/admin";
    private static readonly PathString Auth = "/api/v1/auth";
    private static readonly PathString Login = "/api/v1/auth/login";
    private static readonly PathString Csrf = "/api/v1/auth/csrf";

    public static IApplicationBuilder UseIpaHubCsrf(this IApplicationBuilder app) => app.Use(async (ctx, next) =>
    {
        if (RequiresToken(ctx))
        {
            var antiforgery = ctx.RequestServices.GetRequiredService<IAntiforgery>();
            if (!SchemeAllowsTokens(ctx) || !await antiforgery.IsRequestValidAsync(ctx))
            {
                await Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Missing or invalid CSRF token",
                    detail: $"Send the token from GET /api/v1/auth/csrf in the {HeaderName} header.").ExecuteAsync(ctx);
                return;
            }
        }

        await next(ctx);
    });

    public static bool RequiresToken(HttpContext ctx)
    {
        var method = ctx.Request.Method;
        if (HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method) || HttpMethods.IsTrace(method)) return false;
        var path = ctx.Request.Path;
        var guarded = path.StartsWithSegments(Admin, StringComparison.OrdinalIgnoreCase)
                      || (path.StartsWithSegments(Auth, StringComparison.OrdinalIgnoreCase)
                          && !path.StartsWithSegments(Login, StringComparison.OrdinalIgnoreCase)
                          && !path.StartsWithSegments(Csrf, StringComparison.OrdinalIgnoreCase));
        return guarded && AuthenticatedByCookie(ctx);
    }

    /// <summary>
    /// False when the antiforgery cookie must be Secure but the request is plain HTTP (antiforgery would throw). In
    /// production that means X-Forwarded-Proto from the proxy is not trusted: set ForwardedHeaders:KnownNetworks.
    /// </summary>
    public static bool SchemeAllowsTokens(HttpContext ctx) =>
        ctx.Request.IsHttps
        || ctx.RequestServices.GetRequiredService<IOptions<AntiforgeryOptions>>().Value.Cookie.SecurePolicy != CookieSecurePolicy.Always;

    /// <summary>A request token for this user, or null when one cannot be issued over this connection.</summary>
    public static string? IssueToken(HttpContext ctx) =>
        SchemeAllowsTokens(ctx) ? ctx.RequestServices.GetRequiredService<IAntiforgery>().GetAndStoreTokens(ctx).RequestToken : null;

    internal static bool AuthenticatedByCookie(HttpContext ctx)
    {
        if (ctx.User.Identity?.IsAuthenticated != true) return false;
        var ticketScheme = ctx.Features.Get<IAuthenticateResultFeature>()?.AuthenticateResult?.Ticket?.AuthenticationScheme;
        return string.Equals(ticketScheme, SecuritySchemes.Cookie, StringComparison.Ordinal)
               || ctx.User.Identities.Any(i => i.IsAuthenticated && string.Equals(i.AuthenticationType, SecuritySchemes.Cookie, StringComparison.Ordinal));
    }
}
