using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using IPAHub.Contracts.Admin;
using IPAHub.Domain;
using IPAHub.Host.Security;
using IPAHub.Host.Shared;
using IPAHub.Infrastructure.Identity;
using IPAHub.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection;

namespace IPAHub.IntegrationTests.Security;

/// <summary>
/// Regression: API key scopes used to be mapped onto roles (admin.publish and admin.operate both became Operator), so
/// a publish-only key could approve sources and moderate, and an operate-only key could publish. Each scope now grants
/// only the policy of the same name (plus read access).
/// </summary>
public sealed class ApiKeyScopePolicyTests
{
    private static readonly string[] AllPolicies = [Policies.AdminRead, Policies.Operate, Policies.Moderate, Policies.Publish, Policies.Settings,
        Policies.Owner];

    private static async Task<HashSet<string>> GrantedAsync(ClaimsPrincipal principal)
    {
        var services = new ServiceCollection().AddLogging().AddAuthorization(Policies.Configure).BuildServiceProvider();
        var auth = services.GetRequiredService<IAuthorizationService>();
        var granted = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in AllPolicies)
            if ((await auth.AuthorizeAsync(principal, null, p)).Succeeded) granted.Add(p);
        return granted;
    }

    private static void AssertGranted(IEnumerable<string> expected, IEnumerable<string> actual) =>
        Assert.Equal(expected.Order(StringComparer.Ordinal).ToList(), actual.Order(StringComparer.Ordinal).ToList());

    private static ClaimsPrincipal Key(params string[] scopes) =>
        SecurityPrincipals.ForApiKey(new ApiKeyRecord(1, "k", "abcdefgh", scopes, 1, null, null, null, DateTimeOffset.UnixEpoch));

    private static ClaimsPrincipal User(params Role[] roles) => SecurityPrincipals.ForUser(new UserRecord
    {
        Id = 1,
        UserName = "u",
        PasswordHash = "x",
        SecurityStamp = "s",
        Roles = roles,
    });

    [Theory]
    [InlineData("admin.read", "admin.read")]
    [InlineData("admin.operate", "admin.read admin.operate")]
    [InlineData("admin.moderate", "admin.read admin.moderate")]
    [InlineData("admin.publish", "admin.read admin.publish")]
    [InlineData("admin.settings", "admin.read admin.settings")]
    [InlineData("quota.high", "")]
    [InlineData("admin.operate admin.publish", "admin.read admin.operate admin.publish")]
    [InlineData("quota.high admin.read admin.operate admin.moderate admin.publish", "admin.read admin.operate admin.moderate admin.publish")]
    public async Task Api_key_scopes_grant_exactly_their_own_policy(string scopes, string expected)
    {
        AssertGranted(expected.Split(' ', StringSplitOptions.RemoveEmptyEntries), await GrantedAsync(Key(scopes.Split(' ', StringSplitOptions.RemoveEmptyEntries))));
    }

    [Fact]
    public void Api_key_principals_carry_scopes_and_no_role_claims()
    {
        // Roles overlap (Operator also moderates and publishes), so a narrow key must not be widened through a role.
        var key = Key("admin.publish", "quota.high", "admin.read");
        Assert.Empty(key.FindAll(ClaimTypes.Role));
        Assert.Empty(SecurityPrincipals.Roles(key));
        Assert.Equal(["quota.high", "admin.read", "admin.publish"], SecurityPrincipals.Scopes(key));
        Assert.Empty(SecurityPrincipals.Scopes(User(Role.Owner)));
    }

    [Fact]
    public async Task Role_claims_on_an_api_key_identity_are_ignored()
    {
        var identity = new ClaimsIdentity(
            [new Claim(ClaimTypes.Name, "apikey:x"), new Claim(SecurityClaims.Scope, "admin.publish"), new Claim(ClaimTypes.Role, "Owner")],
            SecuritySchemes.ApiKey, ClaimTypes.Name, ClaimTypes.Role);
        AssertGranted([Policies.AdminRead, Policies.Publish], await GrantedAsync(new ClaimsPrincipal(identity)));
    }

    [Fact]
    public async Task User_roles_keep_their_policies()
    {
        AssertGranted(AllPolicies, await GrantedAsync(User(Role.Owner)));
        AssertGranted([Policies.AdminRead, Policies.Moderate, Policies.Operate, Policies.Publish], await GrantedAsync(User(Role.Operator)));
        AssertGranted([Policies.AdminRead, Policies.Moderate], await GrantedAsync(User(Role.Moderator)));
        AssertGranted([Policies.AdminRead], await GrantedAsync(User(Role.Auditor)));
        Assert.Empty(await GrantedAsync(User()));
        // A user identity's "scope" claims (there are none in practice) grant nothing.
        var scoped = new ClaimsIdentity([new Claim(ClaimTypes.Name, "u"), new Claim(SecurityClaims.Scope, "admin.publish")], SecuritySchemes.Cookie);
        Assert.Empty(await GrantedAsync(new ClaimsPrincipal(scoped)));
    }
}

public sealed class ApiKeyScopeHttpTests(MySqlFixture db) : IClassFixture<MySqlFixture>
{
    private static async Task<HttpClient> KeyClientAsync(SecurityHostFactory f, HttpClient owner, string name, params string[] scopes)
    {
        var resp = await owner.PostAsJsonAsync("/api/v1/admin/apikeys", new CreateApiKeyRequest(name, scopes, 1, "integration test"));
        Assert.Equal(HttpStatusCode.Created, resp.StatusCode);
        var secret = (await resp.Content.ReadFromJsonAsync<CreatedApiKeyDto>())!.Secret;
        var c = f.NewClient();
        c.DefaultRequestHeaders.Add("X-Api-Key", secret);
        return c;
    }

    [MySqlFact]
    public async Task Publish_only_and_operate_only_keys_cannot_cross_into_each_others_endpoints()
    {
        using var f = new SecurityHostFactory(db);
        using var owner = f.NewClient();
        await owner.SignInAsync("owner", SecurityHostFactory.OwnerPassword);
        using var publish = await KeyClientAsync(f, owner, "publish-only", "admin.publish");
        using var operate = await KeyClientAsync(f, owner, "operate-only", "admin.operate");
        using var moderate = await KeyClientAsync(f, owner, "moderate-only", "admin.moderate");

        var approve = new ApproveCandidateRequest("integration test", "Permitted", null, null, null);
        var reason = new ReasonRequest("integration test");
        var resolve = new ResolveReportRequest("checked", "Resolved", "integration test");
        const string approveUrl = "/api/v1/admin/candidates/999999999/approve";
        const string rollbackUrl = "/api/v1/admin/publications/999999999/rollback";
        const string resolveUrl = "/api/v1/admin/reports/999999999/resolve";

        // Publish-only: no operate, no moderate.
        Assert.Equal(HttpStatusCode.Forbidden, (await publish.PostAsJsonAsync(approveUrl, approve)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await publish.PostAsJsonAsync("/api/v1/admin/jobs/999999999/retry", reason)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await publish.PostAsJsonAsync(resolveUrl, resolve)).StatusCode);
        Assert.NotEqual(HttpStatusCode.Forbidden, (await publish.PostAsJsonAsync(rollbackUrl, reason)).StatusCode);

        // Operate-only: no publish, no moderate.
        Assert.Equal(HttpStatusCode.Forbidden, (await operate.PostAsJsonAsync("/api/v1/admin/publications/generate", reason)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await operate.PostAsJsonAsync(rollbackUrl, reason)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await operate.PostAsJsonAsync(resolveUrl, resolve)).StatusCode);
        Assert.NotEqual(HttpStatusCode.Forbidden, (await operate.PostAsJsonAsync(approveUrl, approve)).StatusCode);

        // Moderate-only: neither operate nor publish.
        Assert.Equal(HttpStatusCode.Forbidden, (await moderate.PostAsJsonAsync(approveUrl, approve)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await moderate.PostAsJsonAsync(rollbackUrl, reason)).StatusCode);
        Assert.NotEqual(HttpStatusCode.Forbidden, (await moderate.PostAsJsonAsync(resolveUrl, resolve)).StatusCode);

        // Every admin scope can read; none reaches owner endpoints.
        foreach (var c in new[] { publish, operate, moderate })
        {
            Assert.Equal(HttpStatusCode.OK, (await c.GetAsync("/api/v1/admin/overview")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await c.GetAsync("/api/v1/admin/users")).StatusCode);
        }
    }

    [MySqlFact]
    public async Task Keys_of_a_demoted_owner_stop_authenticating()
    {
        using var f = new SecurityHostFactory(db);
        using var owner = f.NewClient();
        await owner.SignInAsync("owner", SecurityHostFactory.OwnerPassword);
        var created = await owner.PostAsJsonAsync("/api/v1/admin/users",
            new CreateUserRequest("scope-co-owner", "a-long-user-password", ["Owner"], "integration test"));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var coOwner = (await created.Content.ReadFromJsonAsync<UserDto>())!;
        await TestUsers.SkipPasswordChangeAsync(db, "scope-co-owner");

        using var co = f.NewClient();
        await co.SignInAsync("scope-co-owner", "a-long-user-password");
        using var key = await KeyClientAsync(f, co, "co-owner-key", "admin.operate");
        Assert.Equal(HttpStatusCode.OK, (await key.GetAsync("/api/v1/admin/overview")).StatusCode);

        var demote = await owner.PatchAsJsonAsync($"/api/v1/admin/users/{coOwner.Id}",
            new UpdateUserRequest(["Auditor"], null, null, "integration test"));
        Assert.Equal(HttpStatusCode.OK, demote.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await key.GetAsync("/api/v1/admin/overview")).StatusCode);
    }
}
