using System.Security.Cryptography;
using System.Text;
using IPAHub.Domain;
using IPAHub.Infrastructure.Identity;

namespace IPAHub.UnitTests.Security;

public sealed class ApiKeyFormatTests
{
    [Fact]
    public void Generated_key_has_the_documented_shape_and_hash()
    {
        var k = ApiKeyFormat.Generate();
        Assert.StartsWith("ihk_" + k.Prefix + "_", k.Secret, StringComparison.Ordinal);
        Assert.Equal(8, k.Prefix.Length);
        // 32 random bytes in base64url without padding = 43 characters.
        Assert.Equal(4 + 8 + 1 + 43, k.Secret.Length);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(k.Secret))), k.Hash);
        Assert.Equal(64, k.Hash.Length);
        Assert.True(ApiKeyFormat.TryParse(k.Secret, out var prefix));
        Assert.Equal(k.Prefix, prefix);
        Assert.NotEqual(k.Secret, ApiKeyFormat.Generate().Secret);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("ihk_abc_def")]
    [InlineData("ihk_ABCDEFGH_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("xyz_abcdefgh_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("ihk_abcdefgh_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("ihk_abcdefgh_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA+")]
    public void Malformed_keys_are_rejected(string? key)
    {
        Assert.False(ApiKeyFormat.TryParse(key, out _));
    }

    [Fact]
    public void A_one_character_change_changes_the_hash()
    {
        var k = ApiKeyFormat.Generate();
        var tampered = k.Secret[..^1] + (k.Secret[^1] == 'A' ? 'B' : 'A');
        Assert.NotEqual(k.Hash, ApiKeyFormat.Hash(tampered));
    }

    [Fact]
    public void Keys_carry_no_role_claims()
    {
        // Roles overlap (Operator also moderates and publishes), so a narrow key must not be widened through a role.
        Assert.Empty(ApiKeyScopes.RolesFor(ApiKeyScopes.All));
        Assert.Empty(ApiKeyScopes.RolesFor(["admin.publish"]));
    }

    [Theory]
    // policy, scopes held (space-separated), granted
    [InlineData("admin.read", "admin.read", true)]
    [InlineData("admin.read", "admin.operate", true)]
    [InlineData("admin.read", "admin.moderate", true)]
    [InlineData("admin.read", "admin.publish", true)]
    [InlineData("admin.read", "quota.high", false)]
    [InlineData("admin.read", "", false)]
    [InlineData("admin.operate", "admin.operate", true)]
    [InlineData("admin.operate", "admin.publish", false)]
    [InlineData("admin.operate", "admin.moderate admin.read", false)]
    [InlineData("admin.moderate", "admin.moderate", true)]
    [InlineData("admin.moderate", "admin.operate", false)]
    [InlineData("admin.moderate", "admin.publish", false)]
    [InlineData("admin.publish", "admin.publish", true)]
    [InlineData("admin.publish", "admin.operate", false)]
    [InlineData("admin.publish", "admin.moderate", false)]
    [InlineData("admin.owner", "quota.high admin.read admin.operate admin.moderate admin.publish", false)]
    [InlineData("admin.owner", "admin.owner", false)]
    [InlineData("something.else", "admin.publish", false)]
    public void Each_scope_grants_only_its_own_capability(string policy, string scopes, bool granted)
    {
        Assert.Equal(granted, ApiKeyScopes.Grants(scopes.Split(' ', StringSplitOptions.RemoveEmptyEntries), policy));
    }

    [Fact]
    public void Scope_allowlist_is_enforced_and_normalized()
    {
        Assert.True(ApiKeyScopes.TryNormalize(["admin.publish", "quota.high", "admin.publish"], out var scopes, out _));
        Assert.Equal(["quota.high", "admin.publish"], scopes);
        Assert.False(ApiKeyScopes.TryNormalize(["admin.owner"], out _, out var invalid));
        Assert.Equal("admin.owner", invalid);
        Assert.False(ApiKeyScopes.TryNormalize(["Admin.Read"], out _, out _));
        Assert.False(ApiKeyScopes.TryNormalize([], out _, out invalid));
        Assert.Null(invalid);
        Assert.Equal(["quota.high", "admin.read"], ApiKeyScopes.Split("quota.high  admin.read bogus"));
    }
}

public sealed class UserAdminRulesTests
{
    private static UserRecord User(long id, bool disabled = false, params Role[] roles) => new()
    {
        Id = id,
        UserName = "u" + id,
        PasswordHash = "x",
        SecurityStamp = "s",
        IsDisabled = disabled,
        Roles = roles,
    };

    [Fact]
    public void Last_enabled_owner_cannot_lose_owner_or_be_disabled()
    {
        var owner = User(1, false, Role.Owner);
        Assert.Equal(UserUpdateStatus.LastOwner, UserAdminRules.Check(owner, [1], new UserChange([Role.Operator], null, null), actingUserId: 9));
        Assert.Equal(UserUpdateStatus.LastOwner, UserAdminRules.Check(owner, [1], new UserChange(null, true, null), actingUserId: 9));
        Assert.Equal(UserUpdateStatus.LastOwner, UserAdminRules.Check(owner, [1], new UserChange([], null, null), actingUserId: 9));
        Assert.Equal(UserUpdateStatus.Updated, UserAdminRules.Check(owner, [1], new UserChange([Role.Owner, Role.Operator], false, "h"), 9));
    }

    [Fact]
    public void Owner_can_be_demoted_when_another_enabled_owner_exists()
    {
        var owner = User(1, false, Role.Owner);
        Assert.Equal(UserUpdateStatus.Updated, UserAdminRules.Check(owner, [1, 2], new UserChange([Role.Auditor], null, null), 2));
        Assert.Equal(UserUpdateStatus.Updated, UserAdminRules.Check(owner, [1, 2], new UserChange(null, true, null), 2));
    }

    [Fact]
    public void Owner_cannot_disable_themselves_even_when_not_last()
    {
        var owner = User(1, false, Role.Owner);
        Assert.Equal(UserUpdateStatus.SelfDisable, UserAdminRules.Check(owner, [1, 2], new UserChange(null, true, null), actingUserId: 1));
        // Re-enabling or other changes to oneself are fine.
        Assert.Equal(UserUpdateStatus.Updated, UserAdminRules.Check(owner, [1, 2], new UserChange(null, false, "h"), actingUserId: 1));
    }

    [Fact]
    public void Non_owners_and_disabled_owners_are_unrestricted()
    {
        Assert.Equal(UserUpdateStatus.Updated, UserAdminRules.Check(User(3, false, Role.Operator), [1], new UserChange([], true, null), 1));
        Assert.Equal(UserUpdateStatus.Updated, UserAdminRules.Check(User(4, true, Role.Owner), [1], new UserChange([Role.Auditor], null, null), 1));
    }

    [Fact]
    public void Role_names_parse_case_insensitively_and_reject_unknown_or_numeric()
    {
        Assert.True(UserAdminRules.TryParseRoles(["owner", "Operator", "OWNER"], out var roles, out _));
        Assert.Equal([Role.Owner, Role.Operator], roles);
        Assert.False(UserAdminRules.TryParseRoles(["Admin"], out _, out var invalid));
        Assert.Equal("Admin", invalid);
        Assert.False(UserAdminRules.TryParseRoles(["0"], out _, out _));
    }

    [Theory]
    [InlineData("Operator,Moderator")]
    [InlineData("Owner, Auditor")]
    [InlineData("Operator,Owner")]
    [InlineData("Owner|Operator")]
    [InlineData(" 3 ")]
    [InlineData("")]
    public void Comma_joined_or_numeric_role_names_are_rejected_not_ored(string name)
    {
        // Enum.TryParse would OR "Operator,Moderator" into Auditor (1|2 = 3) and accept it.
        Assert.False(UserAdminRules.TryParseRoles(["Operator", name], out var roles, out var invalid));
        Assert.Empty(roles);
        Assert.Equal(name.Trim(), invalid);
    }
}
