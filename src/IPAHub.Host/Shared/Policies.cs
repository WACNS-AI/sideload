using System.Security.Claims;
using IPAHub.Domain;
using IPAHub.Host.Security;
using IPAHub.Infrastructure.Identity;
using Microsoft.AspNetCore.Authorization;

namespace IPAHub.Host.Shared;

/// <summary>
/// Authorization policy names (spec §12 roles: owner, operator, moderator, read-only auditor). Users carry their roles
/// as <see cref="ClaimTypes.Role"/> claims with the <see cref="Role"/> enum names, and Owner satisfies every policy.
/// API keys are authorized by their scopes alone (<see cref="ApiKeyScopes.Grants"/>): a key's scope names the one
/// capability it grants, so <c>admin.publish</c> never implies <c>admin.operate</c> or the reverse, and no key ever
/// satisfies <see cref="Owner"/>. Role claims on an API key identity are ignored.
/// </summary>
public static class Policies
{
    /// <summary>Any admin role, read-only access to admin views.</summary>
    public const string AdminRead = "admin.read";
    /// <summary>Source approval, polling, refresh, jobs.</summary>
    public const string Operate = "admin.operate";
    /// <summary>Catalog moderation, reports, takedowns.</summary>
    public const string Moderate = "admin.moderate";
    /// <summary>Publication generate/rollback (deployment-like actions).</summary>
    public const string Publish = "admin.publish";
    /// <summary>Saving and resetting settings: an Owner, or an API key with the scope of this name. A key cannot change a
    /// setting marked <c>OwnerOnly</c> (<see cref="IsOwner"/>, ADR 0018).</summary>
    public const string Settings = "admin.settings";
    /// <summary>Users, roles, API keys, owner-only settings, restart, stored secrets.</summary>
    public const string Owner = "admin.owner";

    public static void Configure(AuthorizationOptions o)
    {
        Add(o, AdminRead, Role.Operator, Role.Moderator, Role.Auditor);
        Add(o, Operate, Role.Operator);
        Add(o, Moderate, Role.Moderator, Role.Operator);
        Add(o, Publish, Role.Operator);
        Add(o, Settings);
        Add(o, Owner);
    }

    private static void Add(AuthorizationOptions o, string name, params Role[] roles)
    {
        var allowed = roles.Append(Role.Owner).Select(r => r.ToString()).Distinct(StringComparer.Ordinal).ToArray();
        o.AddPolicy(name, p => p.RequireAuthenticatedUser().RequireAssertion(ctx => Allows(ctx.User, name, allowed)));
    }

    /// <summary>True for a signed-in Owner, never for an API key.</summary>
    public static bool IsOwner(ClaimsPrincipal user) => Allows(user, Owner, [nameof(Role.Owner)]);

    /// <summary>True when some authenticated identity of <paramref name="user"/> satisfies the policy: an API key
    /// identity by scope, any other identity by holding one of <paramref name="allowedRoles"/>.</summary>
    internal static bool Allows(ClaimsPrincipal user, string policy, IReadOnlyCollection<string> allowedRoles) =>
        user.Identities.Any(i => i.IsAuthenticated && (IsApiKey(i)
            ? ApiKeyScopes.Grants(i.FindAll(SecurityClaims.Scope).Select(c => c.Value), policy)
            : allowedRoles.Any(r => i.HasClaim(i.RoleClaimType, r))));

    private static bool IsApiKey(ClaimsIdentity identity) =>
        string.Equals(identity.AuthenticationType, SecuritySchemes.ApiKey, StringComparison.Ordinal);
}
