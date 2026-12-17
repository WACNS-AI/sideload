using System.Security.Claims;
using IPAHub.Application.Ports;
using IPAHub.Contracts.Admin;
using IPAHub.Host.Shared;
using IPAHub.Infrastructure.Identity;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace IPAHub.Host.Security;

/// <summary>/api/v1/auth: CSRF token, cookie sign-in/out, current user and TOTP MFA management (api-contract "Auth").</summary>
public static class AuthEndpoints
{
    public static IEndpointRouteBuilder MapAuthEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/v1/auth").WithTags("Auth").AddEndpointFilter(NoStore);

        g.MapGet("/csrf", (HttpContext ctx) => CsrfProtection.IssueToken(ctx) is { } token
            ? Results.Ok(new CsrfTokenDto(token))
            : Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "HTTPS required",
                detail: "CSRF tokens are only issued over HTTPS.")).AllowAnonymous();

        g.MapPost("/login", LoginAsync).AllowAnonymous().RequireRateLimiting(RateLimits.Login);

        g.MapPost("/logout", async (HttpContext ctx) =>
        {
            await ctx.SignOutAsync(SecuritySchemes.Cookie);
            return Results.NoContent();
        }).AllowAnonymous();

        g.MapGet("/me", MeAsync).RequireAuthorization();
        g.MapPost("/mfa/setup", MfaSetupAsync).RequireAuthorization();
        g.MapPost("/mfa/enable", MfaEnableAsync).RequireAuthorization();
        g.MapPost("/mfa/disable", MfaDisableAsync).RequireAuthorization();
        return app;
    }

    private static async ValueTask<object?> NoStore(EndpointFilterInvocationContext ctx, EndpointFilterDelegate next)
    {
        ctx.HttpContext.Response.Headers.CacheControl = "no-store";
        return await next(ctx);
    }

    private static async Task<IResult> LoginAsync(LoginRequest? req, HttpContext ctx, LoginService login, TimeProvider clock, CancellationToken ct)
    {
        if (req is null || string.IsNullOrWhiteSpace(req.UserName) || string.IsNullOrEmpty(req.Password)
            || req.UserName.Length > 100 || req.Password.Length > PasswordService.MaxLength || req.TotpCode is { Length: > 20 })
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Invalid sign-in request");

        var result = await login.LoginAsync(req.UserName, req.Password, req.TotpCode, ct);
        switch (result.Status)
        {
            case LoginStatus.Success:
                await SignInAsync(ctx, result.User!, clock);
                return Results.Ok(new LoginResponse(true, false, null));
            case LoginStatus.MfaRequired:
                return Results.Json(new LoginResponse(false, true, "mfa_required"), statusCode: StatusCodes.Status401Unauthorized);
            case LoginStatus.InvalidCode:
                return Results.Json(new LoginResponse(false, true, "invalid_code"), statusCode: StatusCodes.Status401Unauthorized);
            default:
                return Results.Json(new LoginResponse(false, false, "invalid_credentials"), statusCode: StatusCodes.Status401Unauthorized);
        }
    }

    private static async Task<IResult> MeAsync(HttpContext ctx, IUserStore users, CancellationToken ct)
    {
        // Only cookie sessions need a CSRF token; API keys and other header schemes get an empty one.
        var token = CsrfProtection.AuthenticatedByCookie(ctx) ? CsrfProtection.IssueToken(ctx) ?? "" : "";
        if (SecurityPrincipals.UserId(ctx.User) is { } id && await users.FindByIdAsync(id, ct) is { } user)
            return Results.Ok(new MeDto(user.Id, user.UserName, SecurityPrincipals.RoleNames(user.Roles), user.MfaEnabled, token));
        // API keys and other non-user principals.
        return Results.Ok(new MeDto(0, ctx.User.Identity?.Name ?? "", SecurityPrincipals.Roles(ctx.User), false, token));
    }

    private static async Task<IResult> MfaSetupAsync(HttpContext ctx, IUserStore users, TotpSecretProtector protector, IOptions<SecurityOptions> options,
        CancellationToken ct)
    {
        var user = await SignedInUserAsync(ctx.User, users, ct);
        if (user is null) return NotAUser();
        if (user.MfaEnabled) return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "MFA is already enabled");

        var secret = Totp.NewSecret();
        await users.SetPendingTotpAsync(user.Id, protector.Protect(secret), ct);
        var base32 = Base32.Encode(secret);
        return Results.Ok(new MfaSetupDto(base32, Totp.OtpAuthUri(options.Value.TotpIssuer, user.UserName, base32)));
    }

    private static async Task<IResult> MfaEnableAsync(MfaEnableRequest? req, HttpContext ctx, IUserStore users, TotpSecretProtector protector,
        IAuditLog audit, TimeProvider clock, CancellationToken ct)
    {
        var user = await SignedInUserAsync(ctx.User, users, ct);
        if (user is null) return NotAUser();
        if (user.MfaEnabled) return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "MFA is already enabled");
        var pending = protector.Unprotect(user.TotpPendingSecret);
        if (pending is null)
            return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "No MFA setup in progress", detail: "Call /api/v1/auth/mfa/setup first.");

        var now = clock.GetUtcNow();
        if (Totp.Match(pending, req?.Code, now, null) is not { } step)
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Invalid code");

        await users.EnableTotpAsync(user.Id, user.TotpPendingSecret!, step, UserStore.NewSecurityStamp(), ct);
        await audit.WriteAsync(new AuditEntry(user.UserName, user.Id, "auth.mfa.enable", "User", user.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
            null, new { mfaEnabled = false }, new { mfaEnabled = true }, ctx.TraceIdentifier), now, ct);
        await RefreshSessionAsync(ctx, users, user.Id, clock, ct);
        return Results.NoContent();
    }

    private static async Task<IResult> MfaDisableAsync(MfaDisableRequest? req, HttpContext ctx, IUserStore users, LoginService login, IAuditLog audit,
        TimeProvider clock, CancellationToken ct)
    {
        var user = await SignedInUserAsync(ctx.User, users, ct);
        if (user is null) return NotAUser();
        if (!user.MfaEnabled) return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "MFA is not enabled");
        if (req is null || string.IsNullOrEmpty(req.Password) || string.IsNullOrWhiteSpace(req.Code))
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Password and code are required");
        if (!await login.ReauthenticateAsync(user, req.Password, req.Code, ct))
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Password or code is incorrect");

        await users.DisableTotpAsync(user.Id, UserStore.NewSecurityStamp(), ct);
        var now = clock.GetUtcNow();
        await audit.WriteAsync(new AuditEntry(user.UserName, user.Id, "auth.mfa.disable", "User", user.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
            null, new { mfaEnabled = true }, new { mfaEnabled = false }, ctx.TraceIdentifier), now, ct);
        await RefreshSessionAsync(ctx, users, user.Id, clock, ct);
        return Results.NoContent();
    }

    internal static async Task SignInAsync(HttpContext ctx, UserRecord user, TimeProvider clock)
    {
        var props = new AuthenticationProperties { IsPersistent = false, AllowRefresh = true };
        SessionCookieEvents.MarkValidated(props, clock.GetUtcNow());
        await ctx.SignInAsync(SecuritySchemes.Cookie, SecurityPrincipals.ForUser(user), props);
    }

    /// <summary>After this user's security stamp rotated, re-issues the current cookie so only other sessions end.</summary>
    private static async Task RefreshSessionAsync(HttpContext ctx, IUserStore users, long userId, TimeProvider clock, CancellationToken ct)
    {
        if (!CsrfProtection.AuthenticatedByCookie(ctx)) return;
        if (await users.FindByIdAsync(userId, ct) is { } fresh) await SignInAsync(ctx, fresh, clock);
    }

    private static async Task<UserRecord?> SignedInUserAsync(ClaimsPrincipal principal, IUserStore users, CancellationToken ct) =>
        SecurityPrincipals.UserId(principal) is { } id ? await users.FindByIdAsync(id, ct) : null;

    private static IResult NotAUser() =>
        Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "MFA is managed by signed-in users only");
}
