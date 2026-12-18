using System.Globalization;
using System.Security.Claims;
using IPAHub.Domain;
using IPAHub.Infrastructure.Identity;
using Microsoft.AspNetCore.Authentication.Cookies;

namespace IPAHub.Host.Security;

/// <summary>Authentication scheme names. <see cref="Default"/> is a policy scheme that forwards to <see cref="ApiKey"/>
/// when the request carries an API key header and to <see cref="Cookie"/> otherwise.</summary>
public static class SecuritySchemes
{
    public const string Default = "IPAHub";
    public const string Cookie = CookieAuthenticationDefaults.AuthenticationScheme;
    public const string ApiKey = "ApiKey";
}

public static class SecurityClaims
{
    /// <summary>Users.SecurityStamp at sign-in; a mismatch signs the session out.</summary>
    public const string Stamp = "ipahub:stamp";
    /// <summary>Present ("true") while the user must change their password (Users.MustChangePassword); read by
    /// <see cref="PasswordChangeGate"/>. Set at sign-in and refreshed at every re-validation.</summary>
    public const string MustChangePassword = "ipahub:must_change_password";
    public const string Scope = "scope";
    public const string ApiKeyId = "api_key_id";
}

/// <summary>Builds and reads the principals the security module issues.</summary>
public static class SecurityPrincipals
{
    public static ClaimsPrincipal ForUser(UserRecord user)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, user.Id.ToString(CultureInfo.InvariantCulture)),
            new(ClaimTypes.Name, user.UserName),
            new(SecurityClaims.Stamp, user.SecurityStamp),
        };
        claims.AddRange(user.Roles.Select(r => new Claim(ClaimTypes.Role, r.ToString())));
        if (user.MfaEnabled) claims.Add(new Claim("amr", "mfa"));
        if (user.MustChangePassword) claims.Add(new Claim(SecurityClaims.MustChangePassword, "true"));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, SecuritySchemes.Cookie, ClaimTypes.Name, ClaimTypes.Role));
    }

    /// <summary>An API key principal: its scopes as "scope" claims and no role claims (keys are authorized by scope only,
    /// see <see cref="ApiKeyScopes.Grants"/>).</summary>
    public static ClaimsPrincipal ForApiKey(ApiKeyRecord key)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.Name, "apikey:" + key.Prefix),
            new(SecurityClaims.ApiKeyId, key.Id.ToString(CultureInfo.InvariantCulture)),
        };
        claims.AddRange(key.Scopes.Select(s => new Claim(SecurityClaims.Scope, s)));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, SecuritySchemes.ApiKey, ClaimTypes.Name, ClaimTypes.Role));
    }

    /// <summary>The signed-in user's id, or null for API keys, anonymous and synthetic principals.</summary>
    public static long? UserId(ClaimsPrincipal principal) =>
        long.TryParse(principal.FindFirstValue(ClaimTypes.NameIdentifier), NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0
            ? id
            : null;

    /// <summary>Actor name and user id for audit entries.</summary>
    public static (string Name, long? UserId) Actor(ClaimsPrincipal principal) =>
        (principal.Identity?.Name is { Length: > 0 } n ? n : "anonymous", UserId(principal));

    public static IReadOnlyList<string> Roles(ClaimsPrincipal principal) =>
        principal.FindAll(ClaimTypes.Role).Select(c => c.Value).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();

    /// <summary>The "scope" claims of an API key principal, in <see cref="ApiKeyScopes.All"/> order; empty for users.</summary>
    public static IReadOnlyList<string> Scopes(ClaimsPrincipal principal)
    {
        var held = principal.FindAll(SecurityClaims.Scope).Select(c => c.Value).ToHashSet(StringComparer.Ordinal);
        return ApiKeyScopes.All.Where(held.Contains).ToList();
    }

    /// <summary>True when the principal's session must change its password before anything else.</summary>
    public static bool MustChangePassword(ClaimsPrincipal principal) => principal.HasClaim(SecurityClaims.MustChangePassword, "true");

    public static IReadOnlyList<string> RoleNames(IEnumerable<Role> roles) => roles.Select(r => r.ToString()).ToList();
}
