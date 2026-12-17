using System.Security.Claims;
using IPAHub.Domain;

namespace IPAHub.Host.Shared;

/// <summary>
/// Authorization policy names (spec §12 roles: owner, operator, moderator, read-only auditor). Roles are carried as
/// <see cref="ClaimTypes.Role"/> claims with the <see cref="Role"/> enum names. Owner satisfies every policy.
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
    /// <summary>Users, roles, API keys, settings, backup restore.</summary>
    public const string Owner = "admin.owner";

    public static void Configure(Microsoft.AspNetCore.Authorization.AuthorizationOptions o)
    {
        static void Roles(Microsoft.AspNetCore.Authorization.AuthorizationOptions o, string name, params Role[] roles) =>
            o.AddPolicy(name, p => p.RequireAuthenticatedUser().RequireRole(roles.Append(Role.Owner).Select(r => r.ToString()).Distinct()));

        Roles(o, AdminRead, Role.Operator, Role.Moderator, Role.Auditor);
        Roles(o, Operate, Role.Operator);
        Roles(o, Moderate, Role.Moderator, Role.Operator);
        Roles(o, Publish, Role.Operator);
        Roles(o, Owner);
    }
}
