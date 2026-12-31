using System.Security.Claims;
using IPAHub.Application.Ports;
using IPAHub.Contracts.Admin;
using IPAHub.Host.Shared;
using IPAHub.Infrastructure.Identity;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace IPAHub.Host.Security;

/// <summary>/api/v1/auth: CSRF token, cookie sign-in/out, current user, self-service password change and TOTP MFA
/// management (api-contract "Auth").</summary>
public static class AuthEndpoints
{
    public static IEndpointRouteBuilder MapAuthEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/v1/auth").WithTags("Auth").AddEndpointFilter(NoStore);

        g.MapGet("/csrf", (HttpContext ctx) => CsrfProtection.IssueToken(ctx) is { } token
            ? Results.Ok(new CsrfTokenDto(token))
            : Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "HTTPS required",
                detail: "CSRF tokens are only issued over HTTPS.")).AllowAnonymous()
            .Doc<CsrfTokenDto>("Get the CSRF token that a signed-in session sends with every change.", problems: [400]);

        g.MapPost("/login", LoginAsync).AllowAnonymous().RequireRateLimiting(RateLimits.Login)
            .Doc<LoginResponse>("Sign in with a user name, password and, when two-factor is on, a code. Sets the session cookie.", problems: [400, 429])
            .Produces<LoginResponse>(StatusCodes.Status401Unauthorized);

        g.MapPost("/logout", LogoutAsync).AllowAnonymous()
            .DocNoContent("Sign out everywhere: ends every session of this user.", 400);

        g.MapGet("/me", MeAsync).RequireAuthorization()
            .Doc<MeDto>("Who you are signed in as, with your roles or the scopes of your API key.", problems: [401]);
        g.MapPost("/password", ChangePasswordAsync).RequireAuthorization().RequireRateLimiting(RateLimits.Login)
            .Doc<MeDto>("Change your own password. Your other sessions end.", problems: [400, 401, 403, 429])
            .WithMetadata(new ApiDocs.SessionOnlyMetadata());
        g.MapPost("/mfa/setup", MfaSetupAsync).RequireAuthorization()
            .Doc<MfaSetupDto>("Start two-factor sign-in: returns the secret for an authenticator app, once.", problems: [400, 401, 403, 409])
            .WithMetadata(new ApiDocs.SessionOnlyMetadata());
        g.MapPost("/mfa/enable", MfaEnableAsync).RequireAuthorization()
            .DocNoContent("Turn on two-factor sign-in with a code from the authenticator app.", 400, 401, 403, 409)
            .WithMetadata(new ApiDocs.SessionOnlyMetadata());
        g.MapPost("/mfa/disable", MfaDisableAsync).RequireAuthorization()
            .DocNoContent("Turn off two-factor sign-in.", 400, 401, 403, 409)
            .WithMetadata(new ApiDocs.SessionOnlyMetadata());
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
                return Results.Ok(new LoginResponse(true, false, null, result.User!.MustChangePassword));
            case LoginStatus.MfaRequired:
                return Results.Json(new LoginResponse(false, true, "mfa_required"), statusCode: StatusCodes.Status401Unauthorized);
            case LoginStatus.InvalidCode:
                return Results.Json(new LoginResponse(false, true, "invalid_code"), statusCode: StatusCodes.Status401Unauthorized);
            default:
                return Results.Json(new LoginResponse(false, false, "invalid_credentials"), statusCode: StatusCodes.Status401Unauthorized);
        }
    }

    /// <summary>
    /// Ends the session server-side, not just in this browser: the user's security stamp is rotated (only while it still
    /// matches this session's), so every cookie issued with it, including copies, is refused at its next re-validation
    /// (within <see cref="SecurityOptions.RevalidateSeconds"/>). This signs the user out of all their sessions. API keys
    /// and anonymous callers just get 204.
    /// </summary>
    private static async Task<IResult> LogoutAsync(HttpContext ctx, IUserStore users, ILogger<LogoutLog> log, CancellationToken ct)
    {
        if (CsrfProtection.AuthenticatedByCookie(ctx) && SecurityPrincipals.UserId(ctx.User) is { } id
            && ctx.User.FindFirstValue(SecurityClaims.Stamp) is { Length: > 0 } stamp)
        {
            if (await users.RotateSecurityStampAsync(id, stamp, UserStore.NewSecurityStamp(), ct))
                log.LogInformation("User {UserId} signed out; all of their sessions were ended", id);
        }

        await ctx.SignOutAsync(SecuritySchemes.Cookie);
        return Results.NoContent();
    }

    private static async Task<IResult> MeAsync(HttpContext ctx, IUserStore users, CancellationToken ct)
    {
        // Only cookie sessions need a CSRF token; API keys and other header schemes get an empty one.
        var token = CsrfProtection.AuthenticatedByCookie(ctx) ? CsrfProtection.IssueToken(ctx) ?? "" : "";
        if (SecurityPrincipals.UserId(ctx.User) is { } id && await users.FindByIdAsync(id, ct) is { } user)
            return Results.Ok(ToMe(user, token));
        // API keys (authorized by their scopes) and other non-user principals.
        return Results.Ok(new MeDto(0, ctx.User.Identity?.Name ?? "", SecurityPrincipals.Roles(ctx.User), false, token,
            SecurityPrincipals.Scopes(ctx.User)));
    }

    private static MeDto ToMe(UserRecord user, string csrfToken) =>
        new(user.Id, user.UserName, SecurityPrincipals.RoleNames(user.Roles), user.MfaEnabled, csrfToken, [], user.MustChangePassword);

    /// <summary>
    /// A signed-in user changes their own password (cookie sessions only; API keys get 403). The current password is
    /// checked like a sign-in (<see cref="LoginService.VerifyForPasswordChangeAsync"/>: a wrong one counts toward the
    /// lockout and the account-wide soft limit applies; with MFA on a fresh code is required and cannot be replayed). The
    /// change is bound to this session's security stamp: a session whose stamp was already rotated (signed out everywhere,
    /// MFA reset, owner reset, another password change), but that has not been re-validated yet, is ended with 401 before
    /// anything is evaluated, and a rotation that races the update makes it fail the same way. On success the hash is
    /// replaced, the security stamp rotated (every other session ends at its next re-validation), MustChangePassword and the
    /// sign-in counters cleared, and this session's cookie re-issued with the stamp this request wrote, so the caller stays
    /// signed in. Audited <c>user.password_changed</c> without any password.
    /// </summary>
    private static async Task<IResult> ChangePasswordAsync(ChangePasswordRequest? req, HttpContext ctx, IUserStore users, LoginService login,
        PasswordService passwords, IAuditLog audit, TimeProvider clock, ILogger<PasswordChangeLog> log, CancellationToken ct)
    {
        if (!CsrfProtection.AuthenticatedByCookie(ctx))
            return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Only signed-in users can change their password",
                detail: "API keys have no password.");
        var user = await SignedInUserAsync(ctx.User, users, ct);
        if (user is null)
            return Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Only signed-in users can change their password");
        if (req is null || string.IsNullOrEmpty(req.CurrentPassword) || req.CurrentPassword.Length > PasswordService.MaxLength
            || req.NewPassword is null || req.TotpCode is { Length: > 20 })
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Invalid request",
                detail: "Send the current password and the new password.");

        // A session whose stamp was rotated but that has not been re-validated yet is already revoked: end it now rather
        // than let it evaluate a password or adopt the new stamp.
        var sessionStamp = ctx.User.FindFirstValue(SecurityClaims.Stamp) ?? "";
        if (!StampEquals(user.SecurityStamp, sessionStamp))
            return await SessionEndedAsync(ctx);

        switch (await login.VerifyForPasswordChangeAsync(user, req.CurrentPassword, req.NewPassword, req.TotpCode, ct))
        {
            case PasswordChangeCheck.InvalidPassword:
                return Coded(StatusCodes.Status400BadRequest, "Current password is incorrect", null, AuthErrors.InvalidCurrentPassword);
            case PasswordChangeCheck.InvalidCode:
                return Coded(StatusCodes.Status400BadRequest, "Code not accepted",
                    "Enter a current code from your authenticator app. Each code works once.", AuthErrors.InvalidCode);
            case PasswordChangeCheck.WeakPassword:
                return Coded(StatusCodes.Status400BadRequest, "Weak password",
                    PasswordService.Validate(req.NewPassword, user.UserName, req.CurrentPassword), AuthErrors.WeakPassword);
        }

        var now = clock.GetUtcNow();
        var newStamp = UserStore.NewSecurityStamp();
        if (!await users.ChangeOwnPasswordAsync(user.Id, user.PasswordHash, sessionStamp, passwords.Hash(req.NewPassword), newStamp, now, ct))
            return await SessionEndedAsync(ctx);

        await audit.WriteAsync(new AuditEntry(user.UserName, user.Id, "user.password_changed", "User", user.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
            null, new { MustChangePassword = user.MustChangePassword }, new { PasswordChanged = true, MustChangePassword = false }, ctx.TraceIdentifier), now, ct);
        log.LogInformation("User {UserId} changed their password; their other sessions were ended", user.Id);

        var fresh = await RefreshSessionAsync(ctx, users, user.Id, newStamp, clock, ct);
        if (fresh is null) return await SessionEndedAsync(ctx);
        return Results.Ok(ToMe(fresh, CsrfProtection.IssueToken(ctx) ?? ""));
    }

    /// <summary>Signs this browser out and answers 401: the session was revoked (its stamp rotated) or the user disabled.</summary>
    private static async Task<IResult> SessionEndedAsync(HttpContext ctx)
    {
        await ctx.SignOutAsync(SecuritySchemes.Cookie);
        return Results.Problem(statusCode: StatusCodes.Status401Unauthorized, title: "Your session has ended",
            detail: "Sign in again to continue.");
    }

    private static bool StampEquals(string a, string b) =>
        a.Length > 0 && System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
            System.Text.Encoding.UTF8.GetBytes(a), System.Text.Encoding.UTF8.GetBytes(b));

    private static IResult Coded(int status, string title, string? detail, string code) =>
        Results.Problem(statusCode: status, title: title, detail: detail, extensions: new Dictionary<string, object?> { ["code"] = code });

    private static async Task<IResult> MfaSetupAsync(MfaSetupRequest? req, HttpContext ctx, IUserStore users, LoginService login,
        TotpSecretProtector protector, IOptions<SecurityOptions> options, IAuditLog audit, TimeProvider clock, CancellationToken ct)
    {
        var user = await SignedInUserAsync(ctx.User, users, ct);
        if (user is null) return NotAUser();
        if (user.MfaEnabled) return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "MFA is already enabled");
        if (req is null || string.IsNullOrEmpty(req.Password) || req.Password.Length > PasswordService.MaxLength)
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Password is required");
        if (!await login.ReauthenticateAsync(user, req.Password, null, ct))
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Password is incorrect");

        var secret = Totp.NewSecret();
        await users.SetPendingTotpAsync(user.Id, protector.Protect(secret), ct);
        await audit.WriteAsync(new AuditEntry(user.UserName, user.Id, "auth.mfa.setup", "User", user.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
            null, null, new { setupPending = true }, ctx.TraceIdentifier), clock.GetUtcNow(), ct);
        var base32 = Base32.Encode(secret);
        return Results.Ok(new MfaSetupDto(base32, Totp.OtpAuthUri(options.Value.TotpIssuer, user.UserName, base32)));
    }

    private static async Task<IResult> MfaEnableAsync(MfaEnableRequest? req, HttpContext ctx, IUserStore users, LoginService login,
        TotpSecretProtector protector, IAuditLog audit, TimeProvider clock, CancellationToken ct)
    {
        var user = await SignedInUserAsync(ctx.User, users, ct);
        if (user is null) return NotAUser();
        if (user.MfaEnabled) return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "MFA is already enabled");
        var pending = protector.Unprotect(user.TotpPendingSecret);
        if (pending is null)
            return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "No MFA setup in progress", detail: "Call /api/v1/auth/mfa/setup first.");
        if (req is null || string.IsNullOrEmpty(req.Password) || req.Password.Length > PasswordService.MaxLength
            || string.IsNullOrWhiteSpace(req.Code) || req.Code.Length > 20)
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Password and code are required");
        // MFA is still off, so this checks the password only; the code is checked against the pending secret below.
        if (!await login.ReauthenticateAsync(user, req.Password, null, ct))
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Password is incorrect");

        var now = clock.GetUtcNow();
        if (Totp.Match(pending, req.Code, now, null) is not { } step)
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Invalid code");

        var newStamp = UserStore.NewSecurityStamp();
        await users.EnableTotpAsync(user.Id, user.TotpPendingSecret!, step, newStamp, ct);
        await audit.WriteAsync(new AuditEntry(user.UserName, user.Id, "auth.mfa.enable", "User", user.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
            null, new { mfaEnabled = false }, new { mfaEnabled = true }, ctx.TraceIdentifier), now, ct);
        if (await RefreshSessionAsync(ctx, users, user.Id, newStamp, clock, ct) is null) await ctx.SignOutAsync(SecuritySchemes.Cookie);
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

        var newStamp = UserStore.NewSecurityStamp();
        await users.DisableTotpAsync(user.Id, newStamp, ct);
        var now = clock.GetUtcNow();
        await audit.WriteAsync(new AuditEntry(user.UserName, user.Id, "auth.mfa.disable", "User", user.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
            null, new { mfaEnabled = true }, new { mfaEnabled = false }, ctx.TraceIdentifier), now, ct);
        if (await RefreshSessionAsync(ctx, users, user.Id, newStamp, clock, ct) is null) await ctx.SignOutAsync(SecuritySchemes.Cookie);
        return Results.NoContent();
    }

    /// <summary>Issues the session cookie. <paramref name="signedInAt"/> keeps the absolute lifetime of a re-issued session;
    /// null starts a new one.</summary>
    internal static async Task SignInAsync(HttpContext ctx, UserRecord user, TimeProvider clock, DateTimeOffset? signedInAt = null)
    {
        var now = clock.GetUtcNow();
        // Persistent (the cookie carries an expiry, renewed by the 8-hour sliding window and capped by MaxSessionHours):
        // a browser-session cookie is thrown away whenever a phone browser unloads the tab or app in the background, which
        // signed admins out many times a day although the server-side session was still valid.
        var props = new AuthenticationProperties { IsPersistent = true, AllowRefresh = true };
        SessionCookieEvents.MarkValidated(props, now);
        SessionCookieEvents.MarkSignedIn(props, signedInAt ?? now);
        await ctx.SignInAsync(SecuritySchemes.Cookie, SecurityPrincipals.ForUser(user), props);
    }

    /// <summary>After this request rotated the user's security stamp to <paramref name="writtenStamp"/>, re-issues the
    /// current cookie so only other sessions end. The re-issued cookie keeps the original sign-in time, so it does not extend
    /// the session's absolute lifetime. The request continues as the re-issued principal (so a CSRF token issued afterwards
    /// belongs to it). Returns the fresh user, or null (nothing issued) when the stored stamp is no longer the one this
    /// request wrote (a concurrent owner reset, MFA reset or sign-out everywhere won) or the user was disabled meanwhile:
    /// the session must not survive that by adopting the newer stamp.</summary>
    private static async Task<UserRecord?> RefreshSessionAsync(HttpContext ctx, IUserStore users, long userId, string writtenStamp, TimeProvider clock,
        CancellationToken ct)
    {
        if (!CsrfProtection.AuthenticatedByCookie(ctx)) return null;
        var props = ctx.Features.Get<IAuthenticateResultFeature>()?.AuthenticateResult?.Properties;
        DateTimeOffset? signedInAt = props is not null && props.Items.TryGetValue(SessionCookieEvents.SignedInAtKey, out var raw)
            && DateTimeOffset.TryParse(raw, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var at)
                ? at
                : null;
        if (await users.FindByIdAsync(userId, ct) is not { } fresh || fresh.IsDisabled || !StampEquals(fresh.SecurityStamp, writtenStamp)) return null;
        await SignInAsync(ctx, fresh, clock, signedInAt);
        ctx.User = SecurityPrincipals.ForUser(fresh);
        return fresh;
    }

    private static async Task<UserRecord?> SignedInUserAsync(ClaimsPrincipal principal, IUserStore users, CancellationToken ct) =>
        SecurityPrincipals.UserId(principal) is { } id ? await users.FindByIdAsync(id, ct) : null;

    private static IResult NotAUser() =>
        Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "MFA is managed by signed-in users only");

    /// <summary>Logger category for sign-out.</summary>
    internal sealed class LogoutLog;

    /// <summary>Logger category for self-service password changes.</summary>
    internal sealed class PasswordChangeLog;
}
