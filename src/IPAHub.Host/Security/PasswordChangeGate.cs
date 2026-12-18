using IPAHub.Contracts.Admin;

namespace IPAHub.Host.Security;

/// <summary>
/// Server-side enforcement of "must change password at next sign-in": while a cookie session carries
/// <see cref="SecurityClaims.MustChangePassword"/> (issued from Users.MustChangePassword at sign-in, refreshed at every
/// re-validation and cleared when the cookie is re-issued after the change), every /api/v1/admin and /api/v1/auth call
/// except those in <see cref="Allowed"/> answers 403 problem details with code
/// <see cref="AuthErrors.PasswordChangeRequired"/>. MFA setup is blocked too: the account's password is one an owner
/// chose, so nothing may be bound to the account until the user has replaced it. API keys are never affected.
/// </summary>
public static class PasswordChangeGate
{
    private static readonly PathString Admin = "/api/v1/admin";
    private static readonly PathString Auth = "/api/v1/auth";

    /// <summary>The only calls a session that must change its password may make.</summary>
    public static readonly IReadOnlyList<(string Method, PathString Path)> Allowed =
    [
        (HttpMethods.Get, "/api/v1/auth/me"),
        (HttpMethods.Get, "/api/v1/auth/csrf"),
        (HttpMethods.Post, "/api/v1/auth/password"),
        (HttpMethods.Post, "/api/v1/auth/logout"),
    ];

    public static IApplicationBuilder UseIpaHubPasswordChangeGate(this IApplicationBuilder app) => app.Use(async (ctx, next) =>
    {
        if (Blocks(ctx))
        {
            await Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Choose a new password to continue",
                detail: "Your password was set by an owner. Change it with POST /api/v1/auth/password before using the admin API.",
                extensions: new Dictionary<string, object?> { ["code"] = AuthErrors.PasswordChangeRequired }).ExecuteAsync(ctx);
            return;
        }

        await next(ctx);
    });

    public static bool Blocks(HttpContext ctx)
    {
        var path = ctx.Request.Path;
        if (!path.StartsWithSegments(Admin, StringComparison.OrdinalIgnoreCase) && !path.StartsWithSegments(Auth, StringComparison.OrdinalIgnoreCase))
            return false;
        if (!CsrfProtection.AuthenticatedByCookie(ctx) || !SecurityPrincipals.MustChangePassword(ctx.User)) return false;
        return !Allowed.Any(a => HttpMethods.Equals(ctx.Request.Method, a.Method) && IsExactly(path, a.Path));
    }

    private static bool IsExactly(PathString path, PathString allowed) =>
        path.StartsWithSegments(allowed, StringComparison.OrdinalIgnoreCase, out var rest) && (!rest.HasValue || rest.Value == "/");
}
