using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Dapper;
using IPAHub.Contracts.Admin;
using IPAHub.Domain;
using IPAHub.Host.Security;
using IPAHub.Infrastructure.Identity;
using IPAHub.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Http;

namespace IPAHub.IntegrationTests.Security;

/// <summary>
/// Self-service password change (POST /api/v1/auth/password) and "must change password at next sign-in" after an owner
/// creates a user or resets their password, through the real cookie pipeline. The login rate limit (10 per 15 minutes
/// per client network) covers both sign-in and the password route, so each test spreads its clients over addresses.
/// </summary>
public sealed class PasswordChangeTests(MySqlFixture db) : IClassFixture<MySqlFixture>
{
    private const string OwnerPw = SecurityHostFactory.OwnerPassword;
    private const string InitialPw = "initial-password-from-owner";
    private const string NewPw = "my-own-new-password-42";
    private static readonly Dictionary<string, string> Revalidate = new() { ["Security:RevalidateSeconds"] = "0" };

    private static async Task<UserDto> CreateUserAsync(HttpClient owner, string name, params string[] roles)
    {
        var resp = await owner.PostAsJsonAsync("/api/v1/admin/users", new CreateUserRequest(name, InitialPw, roles, "integration test"));
        Assert.Equal(HttpStatusCode.Created, resp.StatusCode);
        return (await resp.Content.ReadFromJsonAsync<UserDto>())!;
    }

    private static Task<HttpResponseMessage> ChangeAsync(HttpClient c, string current, string next, string? code = null) =>
        c.PostAsJsonAsync("/api/v1/auth/password", new ChangePasswordRequest(current, next, code));

    /// <summary>The problem details' "code" extension.</summary>
    private static async Task<string?> CodeAsync(HttpResponseMessage r)
    {
        using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync());
        return doc.RootElement.TryGetProperty("code", out var code) ? code.GetString() : null;
    }

    private static async Task AssertProblemAsync(HttpResponseMessage r, HttpStatusCode status, string code)
    {
        Assert.Equal(status, r.StatusCode);
        Assert.Equal(code, await CodeAsync(r));
    }

    private static void UseCsrf(HttpClient c, string token)
    {
        c.DefaultRequestHeaders.Remove("X-CSRF-Token");
        c.DefaultRequestHeaders.Add("X-CSRF-Token", token);
    }

    [MySqlFact]
    public async Task Changing_the_password_keeps_the_caller_signed_in_and_ends_every_other_session()
    {
        using var f = new SecurityHostFactory(db, Revalidate);
        using (var owner = f.NewClientFrom("192.0.2.1"))
        {
            await owner.SignInAsync("owner", OwnerPw);
            Assert.True((await CreateUserAsync(owner, "pc-change", "Operator")).MustChangePassword);
        }

        using var a = f.NewClientFrom("192.0.2.10");
        var login = await a.LoginAsync("pc-change", InitialPw);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        Assert.True((await login.Content.ReadFromJsonAsync<LoginResponse>())!.MustChangePassword);
        var meA = (await a.GetFromJsonAsync<MeDto>("/api/v1/auth/me"))!;
        Assert.True(meA.MustChangePassword);
        UseCsrf(a, meA.CsrfToken);
        using var b = f.NewClientFrom("192.0.2.11");
        await b.SignInAsync("pc-change", InitialPw);

        var changed = await ChangeAsync(a, InitialPw, NewPw);
        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        Assert.True(changed.Headers.CacheControl?.NoStore);
        var me = (await changed.Content.ReadFromJsonAsync<MeDto>())!;
        Assert.Equal("pc-change", me.UserName);
        Assert.False(me.MustChangePassword);
        Assert.False(string.IsNullOrEmpty(me.CsrfToken));

        // The caller's re-issued cookie carries the new stamp (re-validated on every request here) and the returned token
        // works for the next mutation; the gate no longer applies.
        UseCsrf(a, me.CsrfToken);
        Assert.False((await a.GetFromJsonAsync<MeDto>("/api/v1/auth/me"))!.MustChangePassword);
        Assert.Equal(HttpStatusCode.OK, (await a.GetAsync("/api/v1/admin/overview")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await a.PostAsJsonAsync("/api/v1/auth/mfa/setup", new MfaSetupRequest(NewPw))).StatusCode);
        // The other session ended at its next re-validation.
        Assert.Equal(HttpStatusCode.Unauthorized, (await b.GetAsync("/api/v1/auth/me")).StatusCode);

        using (var c = f.NewClientFrom("192.0.2.12"))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await c.LoginAsync("pc-change", InitialPw)).StatusCode);
            var again = await c.LoginAsync("pc-change", NewPw);
            Assert.Equal(HttpStatusCode.OK, again.StatusCode);
            Assert.False((await again.Content.ReadFromJsonAsync<LoginResponse>())!.MustChangePassword);
        }

        await using var conn = await db.Db.OpenAsync(default);
        Assert.False(await conn.ExecuteScalarAsync<bool>("SELECT MustChangePassword FROM Users WHERE UserName = 'pc-change'"));
        var audit = await conn.QuerySingleAsync<(string ActorName, long? ActorUserId, string TargetId, string? BeforeJson, string AfterJson)>("""
            SELECT ActorName, ActorUserId, TargetId, CAST(BeforeJson AS CHAR), CAST(AfterJson AS CHAR) FROM AuditLogs
            WHERE Action = 'user.password_changed' AND ActorName = 'pc-change'
            """);
        Assert.Equal(me.Id, audit.ActorUserId);
        Assert.Equal(me.Id.ToString(CultureInfo.InvariantCulture), audit.TargetId);
        var json = audit.BeforeJson + audit.AfterJson;
        Assert.Contains("\"passwordChanged\":true", json.Replace(" ", "", StringComparison.Ordinal), StringComparison.Ordinal);
        foreach (var secret in new[] { InitialPw, NewPw, "AQAAAA" })
            Assert.DoesNotContain(secret, json, StringComparison.Ordinal);
    }

    [MySqlFact]
    public async Task Owner_reset_forces_a_change_and_blocks_everything_else_until_then()
    {
        using var f = new SecurityHostFactory(db, Revalidate);
        using var owner = f.NewClientFrom("198.51.100.1");
        var ownerMe = await owner.SignInAsync("owner", OwnerPw);
        var target = await CreateUserAsync(owner, "pc-reset-target-user", "Operator");
        await TestUsers.SkipPasswordChangeAsync(db, "pc-reset-target-user");

        using var before = f.NewClientFrom("198.51.100.10");
        await before.SignInAsync("pc-reset-target-user", InitialPw);
        Assert.Equal(HttpStatusCode.OK, (await before.GetAsync("/api/v1/admin/overview")).StatusCode);

        const string temp = "temporary-password-from-owner";
        var reset = await owner.PatchAsJsonAsync($"/api/v1/admin/users/{target.Id}", new UpdateUserRequest(null, null, temp, "forgot password, ticket 7"));
        Assert.Equal(HttpStatusCode.OK, reset.StatusCode);
        Assert.True((await reset.Content.ReadFromJsonAsync<UserDto>())!.MustChangePassword);
        Assert.True((await owner.GetFromJsonAsync<List<UserDto>>("/api/v1/admin/users"))!.Single(u => u.Id == target.Id).MustChangePassword);
        // The reset rotated their stamp: the existing session ended.
        Assert.Equal(HttpStatusCode.Unauthorized, (await before.GetAsync("/api/v1/auth/me")).StatusCode);

        // A session signed in with the owner's password may only read me/csrf, change the password and sign out.
        using (var other = f.NewClientFrom("198.51.100.11"))
        {
            var login = await other.LoginAsync("pc-reset-target-user", temp);
            Assert.Equal(HttpStatusCode.OK, login.StatusCode);
            Assert.True((await login.Content.ReadFromJsonAsync<LoginResponse>())!.MustChangePassword);
            var me = (await other.GetFromJsonAsync<MeDto>("/api/v1/auth/me"))!;
            Assert.True(me.MustChangePassword);
            Assert.Equal(HttpStatusCode.OK, (await other.GetAsync("/api/v1/auth/csrf")).StatusCode);
            UseCsrf(other, me.CsrfToken);
            Assert.Equal(HttpStatusCode.NoContent, (await other.PostAsync("/api/v1/auth/logout", null)).StatusCode);
        }

        using var u = f.NewClientFrom("198.51.100.12");
        var signedIn = await u.SignInAsync("pc-reset-target-user", temp);
        Assert.True(signedIn.MustChangePassword);
        await AssertProblemAsync(await u.GetAsync("/api/v1/admin/overview"), HttpStatusCode.Forbidden, AuthErrors.PasswordChangeRequired);
        await AssertProblemAsync(await u.GetAsync("/api/v1/admin/sources"), HttpStatusCode.Forbidden, AuthErrors.PasswordChangeRequired);
        await AssertProblemAsync(await u.GetAsync("/api/v1/admin/users"), HttpStatusCode.Forbidden, AuthErrors.PasswordChangeRequired);
        await AssertProblemAsync(await u.PostAsJsonAsync("/api/v1/admin/publications/generate", new ReasonRequest("try")), HttpStatusCode.Forbidden,
            AuthErrors.PasswordChangeRequired);
        await AssertProblemAsync(await u.PostAsJsonAsync("/api/v1/auth/mfa/setup", new MfaSetupRequest(temp)), HttpStatusCode.Forbidden,
            AuthErrors.PasswordChangeRequired);
        await AssertProblemAsync(await u.PostAsJsonAsync("/api/v1/auth/mfa/enable", new MfaEnableRequest(temp, "123456")), HttpStatusCode.Forbidden,
            AuthErrors.PasswordChangeRequired);
        Assert.Equal(HttpStatusCode.OK, (await u.GetAsync("/api/v1/auth/me")).StatusCode);
        // Public routes are not part of the admin area.
        Assert.Equal(HttpStatusCode.OK, (await u.GetAsync("/health/live")).StatusCode);

        // The policy, then the current password.
        await AssertProblemAsync(await ChangeAsync(u, temp, temp), HttpStatusCode.BadRequest, AuthErrors.WeakPassword);
        await AssertProblemAsync(await ChangeAsync(u, temp, "short"), HttpStatusCode.BadRequest, AuthErrors.WeakPassword);
        var asName = await ChangeAsync(u, temp, "PC-RESET-TARGET-USER");
        await AssertProblemAsync(asName, HttpStatusCode.BadRequest, AuthErrors.WeakPassword);
        await AssertProblemAsync(await ChangeAsync(u, temp, new string('x', PasswordRules.MaxLength + 1)), HttpStatusCode.BadRequest, AuthErrors.WeakPassword);
        await AssertProblemAsync(await ChangeAsync(u, "not-the-password-1", NewPw), HttpStatusCode.BadRequest, AuthErrors.InvalidCurrentPassword);
        Assert.Equal(HttpStatusCode.BadRequest, (await u.PostAsJsonAsync("/api/v1/auth/password", new { newPassword = NewPw })).StatusCode);

        var changed = await ChangeAsync(u, temp, NewPw);
        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        UseCsrf(u, (await changed.Content.ReadFromJsonAsync<MeDto>())!.CsrfToken);
        Assert.Equal(HttpStatusCode.OK, (await u.GetAsync("/api/v1/admin/overview")).StatusCode);
        Assert.False((await owner.GetFromJsonAsync<UserDto>($"/api/v1/admin/users/{target.Id}"))!.MustChangePassword);

        await using var conn = await db.Db.OpenAsync(default);
        var after = await conn.QuerySingleAsync<string>("""
            SELECT CAST(AfterJson AS CHAR) FROM AuditLogs WHERE Action = 'user.update' AND TargetId = @id ORDER BY Id DESC LIMIT 1
            """, new { id = target.Id.ToString(CultureInfo.InvariantCulture) });
        Assert.Contains("\"mustChangePassword\":true", after.Replace(" ", "", StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.DoesNotContain(temp, after, StringComparison.Ordinal);
        Assert.NotEqual(ownerMe.Id, target.Id);
    }

    [MySqlFact]
    public async Task An_owner_resetting_their_own_password_is_not_asked_to_change_it()
    {
        // A second owner resets their own password, so the shared bootstrap owner keeps its password for the other tests.
        using var f = new SecurityHostFactory(db);
        using (var setup = f.NewClientFrom("203.0.113.1"))
        {
            Assert.False((await setup.SignInAsync("owner", OwnerPw)).MustChangePassword);
            await CreateUserAsync(setup, "pc-self-owner", "Owner");
        }

        await TestUsers.SkipPasswordChangeAsync(db, "pc-self-owner");
        using var owner = f.NewClientFrom("203.0.113.2");
        var me = await owner.SignInAsync("pc-self-owner", InitialPw);
        var weak = await owner.PatchAsJsonAsync($"/api/v1/admin/users/{me.Id}", new UpdateUserRequest(null, null, "short", "rotate"));
        await AssertProblemAsync(weak, HttpStatusCode.BadRequest, AuthErrors.WeakPassword);
        Assert.Equal(HttpStatusCode.NotFound,
            (await owner.PatchAsJsonAsync("/api/v1/admin/users/999999999", new UpdateUserRequest(null, null, NewPw, "rotate"))).StatusCode);
        var own = await owner.PatchAsJsonAsync($"/api/v1/admin/users/{me.Id}", new UpdateUserRequest(null, null, "owner-chose-this-one-1", "rotate"));
        Assert.Equal(HttpStatusCode.OK, own.StatusCode);
        Assert.False((await own.Content.ReadFromJsonAsync<UserDto>())!.MustChangePassword);

        using var again = f.NewClientFrom("203.0.113.3");
        Assert.False((await again.SignInAsync("pc-self-owner", "owner-chose-this-one-1")).MustChangePassword);
        Assert.Equal(HttpStatusCode.OK, (await again.GetAsync("/api/v1/admin/users")).StatusCode);
    }

    [MySqlFact]
    public async Task Revalidation_applies_a_changed_flag_to_a_live_session()
    {
        using var f = new SecurityHostFactory(db, Revalidate);
        using (var owner = f.NewClientFrom("192.0.2.1"))
        {
            await owner.SignInAsync("owner", OwnerPw);
            await CreateUserAsync(owner, "pc-revalidate", "Auditor");
        }

        await TestUsers.SkipPasswordChangeAsync(db, "pc-revalidate");
        using var c = f.NewClientFrom("192.0.2.90");
        await c.SignInAsync("pc-revalidate", InitialPw);
        Assert.Equal(HttpStatusCode.OK, (await c.GetAsync("/api/v1/admin/overview")).StatusCode);

        // The flag set without rotating the stamp (the session stays valid) reaches the session's claims at re-validation.
        await using (var conn = await db.Db.OpenAsync(default))
            await conn.ExecuteAsync("UPDATE Users SET MustChangePassword = 1 WHERE UserName = 'pc-revalidate'");
        await AssertProblemAsync(await c.GetAsync("/api/v1/admin/overview"), HttpStatusCode.Forbidden, AuthErrors.PasswordChangeRequired);
        Assert.True((await c.GetFromJsonAsync<MeDto>("/api/v1/auth/me"))!.MustChangePassword);

        await TestUsers.SkipPasswordChangeAsync(db, "pc-revalidate");
        Assert.Equal(HttpStatusCode.OK, (await c.GetAsync("/api/v1/admin/overview")).StatusCode);
    }

    [MySqlFact]
    public async Task A_wrong_current_password_counts_toward_the_sign_in_lockout()
    {
        using var f = new SecurityHostFactory(db);
        using (var owner = f.NewClientFrom("192.0.2.1"))
        {
            await owner.SignInAsync("owner", OwnerPw);
            await CreateUserAsync(owner, "pc-guess", "Auditor");
        }

        using var c = f.NewClientFrom("192.0.2.66");
        await c.SignInAsync("pc-guess", InitialPw);
        // A weak new password does not hide a wrong current one: it is still a counted failure.
        await AssertProblemAsync(await ChangeAsync(c, "guess-number-0", "short"), HttpStatusCode.BadRequest, AuthErrors.InvalidCurrentPassword);
        for (var i = 1; i < 5; i++)
            await AssertProblemAsync(await ChangeAsync(c, "guess-number-" + i, NewPw), HttpStatusCode.BadRequest, AuthErrors.InvalidCurrentPassword);
        // The network is locked now: even the right current password is refused, and so is signing in from there.
        await AssertProblemAsync(await ChangeAsync(c, InitialPw, NewPw), HttpStatusCode.BadRequest, AuthErrors.InvalidCurrentPassword);
        using (var same = f.NewClientFrom("192.0.2.67"))
            Assert.Equal(HttpStatusCode.Unauthorized, (await same.LoginAsync("pc-guess", InitialPw)).StatusCode);

        await using var conn = await db.Db.OpenAsync(default);
        var (failed, locked) = await conn.QuerySingleAsync<(int, DateTime?)>("""
            SELECT t.FailedLogins, t.LockedUntil FROM LoginThrottles t JOIN Users u ON u.Id = t.UserId
            WHERE u.UserName = 'pc-guess' AND t.Network = '192.0.2.0/24'
            """);
        Assert.Equal(5, failed);
        Assert.NotNull(locked);
        Assert.True(await conn.ExecuteScalarAsync<bool>("SELECT MustChangePassword FROM Users WHERE UserName = 'pc-guess'"));
    }

    [MySqlFact]
    public async Task With_mfa_on_a_fresh_code_is_required_and_cannot_be_replayed()
    {
        using var f = new SecurityHostFactory(db);
        using (var owner = f.NewClientFrom("192.0.2.1"))
        {
            await owner.SignInAsync("owner", OwnerPw);
            await CreateUserAsync(owner, "pc-mfa", "Operator");
        }

        await TestUsers.SkipPasswordChangeAsync(db, "pc-mfa");
        using var c = f.NewClientFrom("192.0.2.70");
        await c.SignInAsync("pc-mfa", InitialPw);
        var setup = (await (await c.PostAsJsonAsync("/api/v1/auth/mfa/setup", new MfaSetupRequest(InitialPw))).Content.ReadFromJsonAsync<MfaSetupDto>())!;
        Assert.True(Base32.TryDecode(setup.Secret, out var key));
        var step = Totp.StepAt(DateTimeOffset.UtcNow);
        Assert.Equal(HttpStatusCode.NoContent,
            (await c.PostAsJsonAsync("/api/v1/auth/mfa/enable", new MfaEnableRequest(InitialPw, Totp.Compute(key, step)))).StatusCode);

        await AssertProblemAsync(await ChangeAsync(c, InitialPw, NewPw), HttpStatusCode.BadRequest, AuthErrors.InvalidCode);
        // The code that turned MFA on was used already.
        await AssertProblemAsync(await ChangeAsync(c, InitialPw, NewPw, Totp.Compute(key, step)), HttpStatusCode.BadRequest, AuthErrors.InvalidCode);
        // A refused new password does not use up the code: the corrected request with the same code goes through.
        await AssertProblemAsync(await ChangeAsync(c, InitialPw, "short", Totp.Compute(key, step + 1)), HttpStatusCode.BadRequest, AuthErrors.WeakPassword);
        await AssertProblemAsync(await ChangeAsync(c, InitialPw, InitialPw, Totp.Compute(key, step + 1)), HttpStatusCode.BadRequest, AuthErrors.WeakPassword);
        var changed = await ChangeAsync(c, InitialPw, NewPw, Totp.Compute(key, step + 1));
        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        Assert.True((await changed.Content.ReadFromJsonAsync<MeDto>())!.MfaEnabled);
        // MFA stays on: signing in with the new password still asks for a code.
        using var next = f.NewClientFrom("192.0.2.71");
        Assert.Equal("mfa_required", (await (await next.LoginAsync("pc-mfa", NewPw)).Content.ReadFromJsonAsync<LoginResponse>())!.Error);
    }

    [MySqlFact]
    public async Task A_session_revoked_but_not_yet_revalidated_cannot_change_the_password_or_survive()
    {
        // Default re-validation (60 s): a copied cookie keeps authenticating for a while after its stamp was rotated.
        using var f = new SecurityHostFactory(db);
        using (var owner = f.NewClientFrom("192.0.2.1"))
        {
            await owner.SignInAsync("owner", OwnerPw);
            await CreateUserAsync(owner, "pc-stale", "Operator");
        }

        await TestUsers.SkipPasswordChangeAsync(db, "pc-stale");
        using var stale = f.NewClientFrom("192.0.2.100");
        UseCsrf(stale, (await stale.SignInAsync("pc-stale", InitialPw)).CsrfToken);
        await using var conn = await db.Db.OpenAsync(default);
        var hashBefore = await conn.ExecuteScalarAsync<string>("SELECT PasswordHash FROM Users WHERE UserName = 'pc-stale'");

        // Signing out from another device ends every session of the user (the stamp rotates).
        using (var other = f.NewClientFrom("192.0.2.101"))
        {
            UseCsrf(other, (await other.SignInAsync("pc-stale", InitialPw)).CsrfToken);
            Assert.Equal(HttpStatusCode.NoContent, (await other.PostAsync("/api/v1/auth/logout", null)).StatusCode);
        }

        var stampAfterLogout = await conn.ExecuteScalarAsync<string>("SELECT SecurityStamp FROM Users WHERE UserName = 'pc-stale'");
        // Not re-validated yet: the revoked session still authenticates...
        Assert.Equal(HttpStatusCode.OK, (await stale.GetAsync("/api/v1/auth/me")).StatusCode);
        // ...but cannot change the password, does not get a fresh cookie, and is signed out.
        var refused = await ChangeAsync(stale, InitialPw, NewPw);
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await stale.GetAsync("/api/v1/auth/me")).StatusCode);
        Assert.Equal(hashBefore, await conn.ExecuteScalarAsync<string>("SELECT PasswordHash FROM Users WHERE UserName = 'pc-stale'"));
        Assert.Equal(stampAfterLogout, await conn.ExecuteScalarAsync<string>("SELECT SecurityStamp FROM Users WHERE UserName = 'pc-stale'"));
        Assert.Equal(0, await conn.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM AuditLogs WHERE Action = 'user.password_changed' AND ActorName = 'pc-stale'"));
        // Not counted as a failed sign-in either: nothing was evaluated.
        Assert.Equal(0, await conn.ExecuteScalarAsync<int>("SELECT FailedLogins FROM Users WHERE UserName = 'pc-stale'"));
    }

    [MySqlFact]
    public async Task A_stolen_cookie_gets_no_more_guesses_than_sign_in_while_the_account_is_restricted()
    {
        using var f = new SecurityHostFactory(db);
        using (var owner = f.NewClientFrom("192.0.2.1"))
        {
            await owner.SignInAsync("owner", OwnerPw);
            await CreateUserAsync(owner, "pc-restricted", "Operator");
        }

        await TestUsers.SkipPasswordChangeAsync(db, "pc-restricted");
        using var victim = f.NewClientFrom("203.0.113.40");
        UseCsrf(victim, (await victim.SignInAsync("pc-restricted", InitialPw)).CsrfToken);

        // A distributed guessing attack: four wrong passwords from each of five networks restricts the account.
        for (var n = 0; n < LockoutPolicy.AccountSoftLimit / 4; n++)
        {
            using var guesser = f.NewClientFrom($"100.64.{n}.9");
            for (var i = 0; i < 4; i++)
                Assert.Equal(HttpStatusCode.Unauthorized, (await guesser.LoginAsync("pc-restricted", "wrong-guess-" + i)).StatusCode);
        }

        await using var conn = await db.Db.OpenAsync(default);
        Assert.NotNull(await conn.ExecuteScalarAsync<DateTime?>("SELECT LockedUntil FROM Users WHERE UserName = 'pc-restricted'"));

        // The session cookie, used from one of the attacking networks: even the right password is refused unevaluated.
        void MoveTo(string ip)
        {
            victim.DefaultRequestHeaders.Remove(SecurityHostFactory.ClientIpHeader);
            victim.DefaultRequestHeaders.Add(SecurityHostFactory.ClientIpHeader, ip);
        }

        MoveTo("100.64.0.10");
        await AssertProblemAsync(await ChangeAsync(victim, InitialPw, NewPw), HttpStatusCode.BadRequest, AuthErrors.InvalidCurrentPassword);
        await AssertProblemAsync(await ChangeAsync(victim, "wrong-guess-9", NewPw), HttpStatusCode.BadRequest, AuthErrors.InvalidCurrentPassword);
        Assert.Equal(4, await ThrottleFailuresAsync(conn, "pc-restricted", "100.64.0.0/24"));

        // From a fresh network: one evaluated guess, then refused like the attackers whatever is sent.
        MoveTo("100.65.0.10");
        await AssertProblemAsync(await ChangeAsync(victim, "wrong-guess-10", NewPw), HttpStatusCode.BadRequest, AuthErrors.InvalidCurrentPassword);
        await AssertProblemAsync(await ChangeAsync(victim, "wrong-guess-11", NewPw), HttpStatusCode.BadRequest, AuthErrors.InvalidCurrentPassword);
        await AssertProblemAsync(await ChangeAsync(victim, InitialPw, NewPw), HttpStatusCode.BadRequest, AuthErrors.InvalidCurrentPassword);
        Assert.Equal(1, await ThrottleFailuresAsync(conn, "pc-restricted", "100.65.0.0/24"));

        // The user's own network, where they signed in, is still evaluated.
        MoveTo("203.0.113.40");
        Assert.Equal(HttpStatusCode.OK, (await ChangeAsync(victim, InitialPw, NewPw)).StatusCode);
    }

    private static Task<int> ThrottleFailuresAsync(System.Data.Common.DbConnection conn, string user, string network) =>
        conn.ExecuteScalarAsync<int>("""
            SELECT t.FailedLogins FROM LoginThrottles t JOIN Users u ON u.Id = t.UserId WHERE u.UserName = @user AND t.Network = @network
            """, new { user, network });

    [MySqlFact]
    public async Task Api_keys_are_refused_and_cookie_sessions_need_the_csrf_token()
    {
        using var f = new SecurityHostFactory(db);
        using var owner = f.NewClientFrom("192.0.2.1");
        await owner.SignInAsync("owner", OwnerPw);
        var created = await owner.PostAsJsonAsync("/api/v1/admin/apikeys", new CreateApiKeyRequest("pc-key", ["admin.read"], 1, "integration test"));
        var secret = (await created.Content.ReadFromJsonAsync<CreatedApiKeyDto>())!.Secret;

        using var key = f.NewClientFrom("192.0.2.80");
        key.DefaultRequestHeaders.Add("X-Api-Key", secret);
        Assert.Equal(HttpStatusCode.Forbidden, (await ChangeAsync(key, OwnerPw, NewPw)).StatusCode);

        using var anon = f.NewClientFrom("192.0.2.81");
        Assert.Equal(HttpStatusCode.Unauthorized, (await ChangeAsync(anon, OwnerPw, NewPw)).StatusCode);

        using var noToken = f.NewClientFrom("192.0.2.82");
        Assert.Equal(HttpStatusCode.OK, (await noToken.LoginAsync("owner", OwnerPw)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await ChangeAsync(noToken, OwnerPw, NewPw)).StatusCode);

        // Nothing changed.
        using var check = f.NewClientFrom("192.0.2.83");
        Assert.Equal(HttpStatusCode.OK, (await check.LoginAsync("owner", OwnerPw)).StatusCode);
    }
}

/// <summary><see cref="PasswordChangeGate"/> without a database: which requests a flagged session may make.</summary>
public sealed class PasswordChangeGateTests
{
    private static HttpContext Request(string method, string path, ClaimsPrincipal user) =>
        new DefaultHttpContext { User = user, Request = { Method = method, Path = path } };

    private static ClaimsPrincipal User(bool mustChange) => SecurityPrincipals.ForUser(new UserRecord
    {
        Id = 3,
        UserName = "gate-user",
        PasswordHash = "x",
        SecurityStamp = "s",
        MustChangePassword = mustChange,
        Roles = [Role.Owner],
    });

    [Theory]
    [InlineData("GET", "/api/v1/auth/me", false)]
    [InlineData("GET", "/api/v1/auth/csrf", false)]
    [InlineData("POST", "/api/v1/auth/password", false)]
    [InlineData("POST", "/api/v1/auth/logout", false)]
    [InlineData("post", "/API/v1/auth/password/", false)]
    [InlineData("GET", "/api/v1/auth/password", true)]
    [InlineData("POST", "/api/v1/auth/me", true)]
    [InlineData("POST", "/api/v1/auth/mfa/setup", true)]
    [InlineData("POST", "/api/v1/auth/mfa/enable", true)]
    [InlineData("POST", "/api/v1/auth/mfa/disable", true)]
    [InlineData("POST", "/api/v1/auth/login", true)]
    [InlineData("GET", "/api/v1/auth/me/extra", true)]
    [InlineData("GET", "/api/v1/admin/overview", true)]
    [InlineData("PATCH", "/api/v1/admin/users/3", true)]
    [InlineData("GET", "/api/v1/apps", false)]
    [InlineData("GET", "/admin/index.html", false)]
    public void A_flagged_cookie_session_reaches_only_the_allowed_routes(string method, string path, bool blocked)
    {
        Assert.Equal(blocked, PasswordChangeGate.Blocks(Request(method, path, User(mustChange: true))));
        Assert.False(PasswordChangeGate.Blocks(Request(method, path, User(mustChange: false))));
    }

    [Fact]
    public void Api_keys_and_anonymous_requests_are_never_gated()
    {
        var key = SecurityPrincipals.ForApiKey(new ApiKeyRecord(1, "k", "abcdefgh", ["admin.read"], 1, null, null, null, DateTimeOffset.UnixEpoch));
        key.Identities.First().AddClaim(new Claim(SecurityClaims.MustChangePassword, "true"));
        Assert.False(PasswordChangeGate.Blocks(Request("GET", "/api/v1/admin/overview", key)));
        Assert.False(PasswordChangeGate.Blocks(Request("GET", "/api/v1/admin/overview", new ClaimsPrincipal(new ClaimsIdentity()))));
    }

    [Fact]
    public void The_claim_follows_the_user_record()
    {
        Assert.True(SecurityPrincipals.MustChangePassword(User(mustChange: true)));
        Assert.False(SecurityPrincipals.MustChangePassword(User(mustChange: false)));
        Assert.Null(User(mustChange: false).FindFirst(SecurityClaims.MustChangePassword));
    }
}
