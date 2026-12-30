using System.Globalization;
using System.Text.RegularExpressions;
using IPAHub.Application.Ports;
using IPAHub.Contracts.Admin;
using IPAHub.Host.Shared;
using IPAHub.Infrastructure.Identity;

namespace IPAHub.Host.Security;

/// <summary>
/// /api/v1/admin/users and /api/v1/admin/apikeys (policy admin.owner). Every mutation needs a reason and is audited
/// without secrets: no password, hash, TOTP secret or API key ever enters the audit trail or the logs. A created user, and
/// a user whose password another owner resets, must choose a new password at their next sign-in (PasswordChangeGate).
/// </summary>
public static partial class IdentityAdminEndpoints
{
    public const int MaxReasonLength = 1000;

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]{2,99}$", RegexOptions.CultureInvariant)]
    private static partial Regex UserNameShape();

    public static IEndpointRouteBuilder MapIdentityAdminEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/v1/admin").WithTags(ApiDocs.AdminIdentityTag).RequireAuthorization(Policies.Owner)
            .ProducesProblem(StatusCodes.Status401Unauthorized).ProducesProblem(StatusCodes.Status403Forbidden);

        g.MapGet("/users", async (IUserStore users, CancellationToken ct) => Results.Ok((await users.ListAsync(ct)).Select(ToDto).ToList()))
            .Doc<IReadOnlyList<UserDto>>("List user accounts.");
        g.MapGet("/users/{id:long}", async (long id, IUserStore users, CancellationToken ct) =>
            await users.FindByIdAsync(id, ct) is { } u ? Results.Ok(ToDto(u)) : NotFound("User"))
            .Doc<UserDto>("One user account.", problems: [404]);
        g.MapPost("/users", CreateUserAsync)
            .Doc<UserDto>("Create a user, who must choose a new password at first sign-in.", StatusCodes.Status201Created, [400, 409]);
        g.MapPatch("/users/{id:long}", UpdateUserAsync)
            .Doc<UserDto>("Change a user's roles, disable them or reset their password.", problems: [400, 404, 409]);
        g.MapPost("/users/{id:long}/mfa/reset", ResetUserMfaAsync)
            .DocNoContent("Turn off another user's two-factor sign-in and end their sessions.", 400, 404, 409);

        g.MapGet("/apikeys", async (IApiKeyStore keys, CancellationToken ct) => Results.Ok((await keys.ListAsync(ct)).Select(ToDto).ToList()))
            .Doc<IReadOnlyList<ApiKeyDto>>("List API keys with their scopes, expiry and last use. The keys are never returned.");
        g.MapPost("/apikeys", CreateApiKeyAsync)
            .Doc<CreatedApiKeyDto>("Create an API key. The secret is shown only in this answer.", StatusCodes.Status201Created, 400);
        g.MapPost("/apikeys/{id:long}/revoke", RevokeApiKeyAsync)
            .Doc<ApiKeyDto>("Revoke an API key at once.", problems: [400, 404]);
        return app;
    }

    private static async Task<IResult> CreateUserAsync(CreateUserRequest? req, HttpContext ctx, IUserStore users, PasswordService passwords,
        IAuditLog audit, TimeProvider clock, CancellationToken ct)
    {
        if (req is null) return Invalid("Request body is required.");
        if (ReasonProblem(req.Reason) is { } bad) return bad;
        var name = req.UserName?.Trim() ?? "";
        if (!UserNameShape().IsMatch(name))
            return Invalid("User name must be 3–100 characters: letters, digits, '.', '_' or '-', starting with a letter or digit.");
        if (PasswordService.Validate(req.Password, name) is { } pw) return WeakPassword(pw);
        if (!UserAdminRules.TryParseRoles(req.Roles, out var roles, out var invalidRole))
            return Invalid($"Unknown role '{invalidRole}'. Roles: Owner, Operator, Moderator, Auditor.");

        // The owner chose this password, so the new user must replace it at their first sign-in.
        var now = clock.GetUtcNow();
        var id = await users.CreateAsync(name, passwords.Hash(req.Password), roles, now, ct, mustChangePassword: true);
        if (id is null) return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "User name is taken");

        var created = (await users.FindByIdAsync(id.Value, ct))!;
        var (actor, actorId) = SecurityPrincipals.Actor(ctx.User);
        await audit.WriteAsync(new AuditEntry(actor, actorId, "user.create", "User", Id(created.Id), req.Reason.Trim(), null, AuditView(created),
            ctx.TraceIdentifier), now, ct);
        return Results.Created($"/api/v1/admin/users/{created.Id}", ToDto(created));
    }

    private static async Task<IResult> UpdateUserAsync(long id, UpdateUserRequest? req, HttpContext ctx, IUserStore users, PasswordService passwords,
        IAuditLog audit, TimeProvider clock, CancellationToken ct)
    {
        if (req is null) return Invalid("Request body is required.");
        if (ReasonProblem(req.Reason) is { } bad) return bad;
        IReadOnlyList<IPAHub.Domain.Role>? roles = null;
        if (req.Roles is not null)
        {
            if (!UserAdminRules.TryParseRoles(req.Roles, out var parsed, out var invalidRole))
                return Invalid($"Unknown role '{invalidRole}'. Roles: Owner, Operator, Moderator, Auditor.");
            roles = parsed;
        }

        var (actor, actorId) = SecurityPrincipals.Actor(ctx.User);
        string? hash = null;
        if (req.NewPassword is not null)
        {
            if (await users.FindByIdAsync(id, ct) is not { } target) return NotFound("User");
            if (PasswordService.Validate(req.NewPassword, target.UserName) is { } pw) return WeakPassword(pw);
            hash = passwords.Hash(req.NewPassword);
        }

        if (roles is null && req.Disabled is null && hash is null) return Invalid("Nothing to change.");

        // A password an owner set for someone else is known to that owner: the user must replace it at their next sign-in.
        // An owner resetting their own password here chose it for themselves.
        var mustChange = hash is not null && actorId != id;
        var now = clock.GetUtcNow();
        var result = await users.UpdateAsync(id, new UserChange(roles, req.Disabled, hash, mustChange), actorId, now, ct);
        switch (result.Status)
        {
            case UserUpdateStatus.NotFound:
                return NotFound("User");
            case UserUpdateStatus.LastOwner:
                return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "At least one enabled Owner must remain",
                    detail: "Grant Owner to another enabled user first.");
            case UserUpdateStatus.SelfDisable:
                return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "You cannot disable your own account");
        }

        var after = result.After!;
        await audit.WriteAsync(new AuditEntry(actor, actorId, "user.update", "User", Id(after.Id), req.Reason.Trim(), AuditView(result.Before!),
            new
            {
                after.UserName, Roles = SecurityPrincipals.RoleNames(after.Roles), Disabled = after.IsDisabled, PasswordChanged = hash is not null,
                after.MustChangePassword,
            },
            ctx.TraceIdentifier), now, ct);
        return Results.Ok(ToDto(after));
    }

    /// <summary>
    /// Recovery for a user who lost their authenticator, or whose TOTP secret can no longer be decrypted (Data Protection
    /// key ring lost): turns MFA off, clears the active and pending secrets and rotates the security stamp, ending every
    /// session of that user. They sign in with their password and set MFA up again. Owners cannot reset their own MFA
    /// here (that would skip the password and code that /auth/mfa/disable asks for).
    /// </summary>
    private static async Task<IResult> ResetUserMfaAsync(long id, ReasonRequest? req, HttpContext ctx, IUserStore users, IAuditLog audit,
        TimeProvider clock, ILogger<MfaResetLog> log, CancellationToken ct)
    {
        if (ReasonProblem(req?.Reason) is { } bad) return bad;
        var user = await users.FindByIdAsync(id, ct);
        if (user is null) return NotFound("User");
        var (actor, actorId) = SecurityPrincipals.Actor(ctx.User);
        if (actorId == id)
            return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "You cannot reset your own MFA here",
                detail: "Use POST /api/v1/auth/mfa/disable with your password and a current code.");

        var now = clock.GetUtcNow();
        await users.DisableTotpAsync(id, UserStore.NewSecurityStamp(), ct);
        await audit.WriteAsync(new AuditEntry(actor, actorId, "user.mfa.reset", "User", Id(id), req!.Reason.Trim(),
            new { user.UserName, MfaEnabled = user.MfaEnabled, SetupPending = user.TotpPendingSecret is not null },
            new { user.UserName, MfaEnabled = false, SetupPending = false }, ctx.TraceIdentifier), now, ct);
        log.LogInformation("MFA of user {UserId} was reset by user {ActorId}; their sessions were ended", id, actorId);
        return Results.NoContent();
    }

    private static async Task<IResult> CreateApiKeyAsync(CreateApiKeyRequest? req, HttpContext ctx, IApiKeyStore keys, IAuditLog audit,
        TimeProvider clock, CancellationToken ct)
    {
        if (req is null) return Invalid("Request body is required.");
        if (ReasonProblem(req.Reason) is { } bad) return bad;
        var name = req.Name?.Trim() ?? "";
        if (name.Length is 0 or > 100) return Invalid("Name must be 1–100 characters.");
        if (!ApiKeyScopes.TryNormalize(req.Scopes, out var scopes, out var invalidScope))
            return Invalid(invalidScope is null
                ? "At least one scope is required."
                : $"Unknown scope '{invalidScope}'. Scopes: {string.Join(", ", ApiKeyScopes.All)}.");
        if (req.ExpiresInDays is < 1 or > 3650) return Invalid("ExpiresInDays must be between 1 and 3650, or omitted for no expiry.");

        var now = clock.GetUtcNow();
        var generated = ApiKeyFormat.Generate();
        var (actor, actorId) = SecurityPrincipals.Actor(ctx.User);
        DateTimeOffset? expires = req.ExpiresInDays is { } days ? now.AddDays(days) : null;
        var id = await keys.CreateAsync(name, generated.Prefix, generated.Hash, scopes, actorId, expires, now, ct);
        var key = (await keys.GetAsync(id, ct))!;
        await audit.WriteAsync(new AuditEntry(actor, actorId, "apikey.create", "ApiKey", Id(id), req.Reason.Trim(), null,
            new { key.Name, key.Prefix, key.Scopes, key.ExpiresAt }, ctx.TraceIdentifier), now, ct);
        return Results.Created($"/api/v1/admin/apikeys/{id}", new CreatedApiKeyDto(ToDto(key), generated.Secret));
    }

    private static async Task<IResult> RevokeApiKeyAsync(long id, ReasonRequest? req, HttpContext ctx, IApiKeyStore keys, IAuditLog audit,
        TimeProvider clock, CancellationToken ct)
    {
        if (ReasonProblem(req?.Reason) is { } bad) return bad;
        if (await keys.GetAsync(id, ct) is null) return NotFound("API key");
        var now = clock.GetUtcNow();
        if (await keys.RevokeAsync(id, now, ct))
        {
            var (actor, actorId) = SecurityPrincipals.Actor(ctx.User);
            await audit.WriteAsync(new AuditEntry(actor, actorId, "apikey.revoke", "ApiKey", Id(id), req!.Reason.Trim(), new { revoked = false },
                new { revoked = true }, ctx.TraceIdentifier), now, ct);
        }

        return Results.Ok(ToDto((await keys.GetAsync(id, ct))!));
    }

    internal static UserDto ToDto(UserRecord u) =>
        new(u.Id, u.UserName, SecurityPrincipals.RoleNames(u.Roles), u.IsDisabled, u.MfaEnabled, u.LastLoginAt, u.CreatedAt, u.MustChangePassword);

    internal static ApiKeyDto ToDto(ApiKeyRecord k) => new(k.Id, k.Name, k.Prefix, k.Scopes, k.ExpiresAt, k.RevokedAt, k.LastUsedAt, k.CreatedAt);

    private static object AuditView(UserRecord u) =>
        new { u.UserName, Roles = SecurityPrincipals.RoleNames(u.Roles), Disabled = u.IsDisabled, u.MustChangePassword };

    private static string Id(long id) => id.ToString(CultureInfo.InvariantCulture);

    private static IResult? ReasonProblem(string? reason) =>
        string.IsNullOrWhiteSpace(reason) ? Invalid("A reason is required.")
        : reason.Trim().Length > MaxReasonLength ? Invalid($"Reason must be at most {MaxReasonLength} characters.")
        : null;

    private static IResult Invalid(string detail) =>
        Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Invalid request", detail: detail);

    private static IResult WeakPassword(string detail) =>
        Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Weak password", detail: detail,
            extensions: new Dictionary<string, object?> { ["code"] = AuthErrors.WeakPassword });

    private static IResult NotFound(string what) => Results.Problem(statusCode: StatusCodes.Status404NotFound, title: what + " not found");

    /// <summary>Logger category for owner-initiated MFA resets.</summary>
    internal sealed class MfaResetLog;
}
