using System.Text.RegularExpressions;
using IPAHub.Contracts.Admin;
using IPAHub.Infrastructure.Identity;

namespace IPAHub.UnitTests.AdminUi;

/// <summary>
/// The API key scope help and the role help in contract.js must describe what the server allows
/// (ApiKeyScopes.Grants for keys, Policies.cs and the page policies for roles), not a role mapping the server never applies.
/// </summary>
public partial class AdminContractParityTests
{
    private static readonly string[] AdminScopes =
        [ApiKeyScopeNames.AdminRead, ApiKeyScopeNames.AdminOperate, ApiKeyScopeNames.AdminModerate, ApiKeyScopeNames.AdminPublish,
            ApiKeyScopeNames.AdminSettings];

    private static readonly string[] AdminPolicyNames = ["admin.read", "admin.operate", "admin.moderate", "admin.publish", "admin.settings", "admin.owner"];

    [Fact]
    public void Every_admin_scope_grants_exactly_itself_and_read_and_never_owner()
    {
        Assert.Equal(AdminScopes, ApiKeyScopes.Admin);
        foreach (var scope in AdminScopes)
        {
            var granted = AdminPolicyNames.Where(p => ApiKeyScopes.Grants([scope], p)).ToArray();
            var expected = scope == ApiKeyScopeNames.AdminRead ? new[] { "admin.read" } : new[] { "admin.read", scope };
            Assert.Equal(expected, granted);
        }

        Assert.DoesNotContain(AdminPolicyNames, p => ApiKeyScopes.Grants([ApiKeyScopeNames.QuotaHigh], p));
        Assert.False(ApiKeyScopes.Grants(ApiKeyScopeNames.All, "admin.owner"));
    }

    [Fact]
    public void Scope_help_states_no_role_mapping_and_no_scope_includes_another()
    {
        var help = JsFrozenTexts("apiKeyScopeHelp: freezeMap({");
        Assert.Equal(ApiKeyScopeNames.All.Order(), help.Keys.Order());
        foreach (var (scope, text) in help)
        {
            Assert.DoesNotContain("role", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Carries", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("everything", text, StringComparison.OrdinalIgnoreCase);
            foreach (var other in ApiKeyScopeNames.All.Where(s => s != scope))
                Assert.DoesNotContain(other, text, StringComparison.Ordinal);
        }

        Assert.DoesNotContain("operat", help[ApiKeyScopeNames.AdminPublish], StringComparison.OrdinalIgnoreCase);
        Assert.Contains("No admin access", help[ApiKeyScopeNames.QuotaHigh], StringComparison.Ordinal);
        Assert.Contains("Read-only admin access", help[ApiKeyScopeNames.AdminRead], StringComparison.Ordinal);
        foreach (var scope in new[] { ApiKeyScopeNames.AdminOperate, ApiKeyScopeNames.AdminModerate, ApiKeyScopeNames.AdminPublish, ApiKeyScopeNames.AdminSettings })
            Assert.EndsWith("plus read-only admin access.", help[scope], StringComparison.Ordinal);
    }

    [Fact]
    public void Scope_field_help_says_keys_have_no_roles_and_no_owner_actions()
    {
        var users = AdminUiFiles.Read("js/pages/users.js");
        Assert.DoesNotContain("never carries the Owner role", users, StringComparison.Ordinal);
        Assert.Contains("A key has no roles and can never do Owner-only actions", users, StringComparison.Ordinal);
        Assert.Contains("Scopes do not include one another.", users, StringComparison.Ordinal);
    }

    [Fact]
    public void Role_help_matches_the_page_policies()
    {
        var help = JsFrozenTexts("roleHelp: Object.freeze({");
        Assert.Equal(["Owner", "Operator", "Moderator", "Auditor"], help.Keys.ToArray());
        Assert.Equal(JsList("roles"), help.Keys.ToArray());

        // An Auditor holds only "read": the Catalog page needs moderate and Users and API keys needs owner.
        Assert.DoesNotContain("every admin view", help["Auditor"], StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Read-only", help["Auditor"], StringComparison.Ordinal);
        Assert.Contains("except Catalog and Users and API keys", help["Auditor"], StringComparison.Ordinal);
        Assert.Matches("id: 'catalog'[^\\n]*policy: 'moderate'", Contract);
        Assert.Matches("id: 'users'[^\\n]*policy: 'owner'", Contract);

        // Moderate is Moderator and Operator; Operate and Publish are Operator only.
        Assert.Contains("reports", help["Moderator"], StringComparison.Ordinal);
        Assert.Contains("except Users and API keys", help["Moderator"], StringComparison.Ordinal);
        foreach (var area in new[] { "Sources", "discovery", "jobs", "incidents", "publications", "moderation", "reports" })
            Assert.Contains(area, help["Operator"], StringComparison.Ordinal);

        // Owner-only server actions: users, API keys, settings writes, notification channel writes, restart.
        foreach (var area in new[] { "users", "API keys", "settings", "notification channels", "restarts" })
            Assert.Contains(area, help["Owner"], StringComparison.Ordinal);
        Assert.DoesNotContain("backups", help["Owner"], StringComparison.Ordinal);
    }

    /// <summary>The <c>key: 'text'</c> pairs of the single-line-per-entry object literal that starts with <paramref name="marker"/>.</summary>
    private static Dictionary<string, string> JsFrozenTexts(string marker)
    {
        var start = Contract.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(start >= 0, "contract.js has no " + marker);
        var end = Contract.IndexOf("})", start, StringComparison.Ordinal);
        var block = Contract[(start + marker.Length)..end];
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match m in Regex.Matches(block, "^\\s*'?([A-Za-z_.]+)'?: '([^']*)',?\\s*$", RegexOptions.Multiline))
            result.Add(m.Groups[1].Value, m.Groups[2].Value);
        return result;
    }
}
