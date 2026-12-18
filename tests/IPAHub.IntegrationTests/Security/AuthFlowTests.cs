using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Dapper;
using IPAHub.Contracts.Admin;
using IPAHub.Host.Security;
using IPAHub.Infrastructure.Identity;
using IPAHub.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace IPAHub.IntegrationTests.Security;

/// <summary>Cookie sessions, CSRF, 401/403, lockout, MFA, API keys and headers through the real pipeline. Each test
/// boots its own host (the login rate limit is per host and per client IP).</summary>
public sealed class AuthFlowTests(MySqlFixture db) : IClassFixture<MySqlFixture>
{
    private const string Owner = "owner";
    private const string OwnerPw = SecurityHostFactory.OwnerPassword;
    private const string UserPw = "a-long-user-password";

    /// <summary>Creates a user through the API and clears its must-change-password flag (see <see cref="TestUsers"/>).</summary>
    private async Task<UserDto> CreateUserAsync(HttpClient ownerClient, string name, params string[] roles)
    {
        var resp = await ownerClient.PostAsJsonAsync("/api/v1/admin/users", new CreateUserRequest(name, UserPw, roles, "integration test"));
        Assert.Equal(HttpStatusCode.Created, resp.StatusCode);
        var user = (await resp.Content.ReadFromJsonAsync<UserDto>())!;
        Assert.True(user.MustChangePassword);
        await TestUsers.SkipPasswordChangeAsync(db, name);
        return user;
    }

    /// <summary>The session ticket from the cookie a response sets.</summary>
    private static AuthenticationTicket SessionTicket(SecurityHostFactory f, HttpResponseMessage response)
    {
        var value = response.Headers.GetValues("Set-Cookie").Single(v => v.StartsWith("ipahub=", StringComparison.Ordinal)).Split(';')[0]["ipahub=".Length..];
        var options = f.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(SecuritySchemes.Cookie);
        return options.TicketDataFormat.Unprotect(value)!;
    }

    [MySqlFact]
    public async Task Anonymous_api_requests_get_401_not_redirects()
    {
        using var f = new SecurityHostFactory(db);
        using var c = f.NewClient();
        var me = await c.GetAsync("/api/v1/auth/me");
        Assert.Equal(HttpStatusCode.Unauthorized, me.StatusCode);
        Assert.Null(me.Headers.Location);
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.GetAsync("/api/v1/admin/users")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.PostAsJsonAsync("/api/v1/admin/users",
            new CreateUserRequest("x-anon", UserPw, ["Owner"], "r"))).StatusCode);
    }

    [MySqlFact]
    public async Task Login_sets_a_strict_httponly_cookie_and_me_reports_the_user()
    {
        using var f = new SecurityHostFactory(db);
        using var c = f.NewClient();
        var bad = await c.LoginAsync(Owner, "wrong-password-123");
        Assert.Equal(HttpStatusCode.Unauthorized, bad.StatusCode);
        Assert.Equal("invalid_credentials", (await bad.Content.ReadFromJsonAsync<LoginResponse>())!.Error);

        var ok = await c.LoginAsync(Owner, OwnerPw);
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        var cookie = ok.Headers.GetValues("Set-Cookie").Single(v => v.StartsWith("ipahub=", StringComparison.Ordinal));
        Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=lax", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("path=/", cookie, StringComparison.OrdinalIgnoreCase);
        // Persistent: an expiry date, so phone browsers keep the session when they unload the tab in the background.
        Assert.Contains("expires=", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.True(ok.Headers.CacheControl?.NoStore);

        var me = (await c.GetFromJsonAsync<MeDto>("/api/v1/auth/me"))!;
        Assert.Equal(Owner, me.UserName);
        Assert.Contains("Owner", me.Roles);
        Assert.False(string.IsNullOrEmpty(me.CsrfToken));
    }

    [MySqlFact]
    public async Task Csrf_is_enforced_for_cookie_mutations_and_logout()
    {
        using var f = new SecurityHostFactory(db);
        using var c = f.NewClient();
        Assert.Equal(HttpStatusCode.OK, (await c.LoginAsync(Owner, OwnerPw)).StatusCode);
        var me = (await c.GetFromJsonAsync<MeDto>("/api/v1/auth/me"))!;

        var body = new CreateUserRequest("csrf-user", UserPw, ["Auditor"], "integration test");
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostAsJsonAsync("/api/v1/admin/users", body)).StatusCode);

        using (var forged = new HttpRequestMessage(HttpMethod.Post, "/api/v1/admin/users") { Content = JsonContent.Create(body) })
        {
            forged.Headers.Add("X-CSRF-Token", "forged-token");
            Assert.Equal(HttpStatusCode.BadRequest, (await c.SendAsync(forged)).StatusCode);
        }

        // The token from /auth/csrf is equivalent to the one in /auth/me.
        var csrf = (await c.GetFromJsonAsync<CsrfTokenDto>("/api/v1/auth/csrf"))!;
        using (var good = new HttpRequestMessage(HttpMethod.Post, "/api/v1/admin/users") { Content = JsonContent.Create(body) })
        {
            good.Headers.Add("X-CSRF-Token", csrf.Token);
            Assert.Equal(HttpStatusCode.Created, (await c.SendAsync(good)).StatusCode);
        }

        // Safe methods need no token; logout does.
        Assert.Equal(HttpStatusCode.OK, (await c.GetAsync("/api/v1/admin/users")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostAsync("/api/v1/auth/logout", null)).StatusCode);
        c.DefaultRequestHeaders.Add("X-CSRF-Token", me.CsrfToken);
        Assert.Equal(HttpStatusCode.NoContent, (await c.PostAsync("/api/v1/auth/logout", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.GetAsync("/api/v1/auth/me")).StatusCode);
    }

    [MySqlFact]
    public async Task Signed_in_non_owner_gets_403_and_session_ends_when_disabled()
    {
        using var f = new SecurityHostFactory(db, new Dictionary<string, string> { ["Security:RevalidateSeconds"] = "0" });
        using var owner = f.NewClient();
        await owner.SignInAsync(Owner, OwnerPw);
        var auditor = await CreateUserAsync(owner, "flow-auditor", "Auditor");

        using var c = f.NewClient();
        var me = await c.SignInAsync("flow-auditor", UserPw);
        Assert.Equal(["Auditor"], me.Roles);
        Assert.Equal(HttpStatusCode.Forbidden, (await c.GetAsync("/api/v1/admin/users")).StatusCode);

        // Role change applies to the live session; disabling ends it.
        var promote = await owner.PatchAsJsonAsync($"/api/v1/admin/users/{auditor.Id}", new UpdateUserRequest(["Owner"], null, null, "promote"));
        Assert.Equal(HttpStatusCode.OK, promote.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await c.GetAsync("/api/v1/admin/users")).StatusCode);
        var disable = await owner.PatchAsJsonAsync($"/api/v1/admin/users/{auditor.Id}", new UpdateUserRequest(["Auditor"], true, null, "leaver"));
        Assert.Equal(HttpStatusCode.OK, disable.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.GetAsync("/api/v1/auth/me")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.LoginAsync("flow-auditor", UserPw)).StatusCode);

        // Audited without secrets.
        await using var conn = await db.Db.OpenAsync(default);
        var audit = (await conn.QueryAsync<(string Action, string? AfterJson)>(
            "SELECT Action, CAST(AfterJson AS CHAR) FROM AuditLogs WHERE TargetType = 'User' AND TargetId = @id", new { id = auditor.Id.ToString() })).ToList();
        Assert.Contains(audit, a => a.Action == "user.create");
        Assert.Equal(2, audit.Count(a => a.Action == "user.update"));
        Assert.DoesNotContain(audit, a => a.AfterJson?.Contains(UserPw, StringComparison.Ordinal) == true || a.AfterJson?.Contains("AQAAAA", StringComparison.Ordinal) == true);
    }

    [MySqlFact]
    public async Task Owner_cannot_disable_self_and_validation_errors_are_400()
    {
        using var f = new SecurityHostFactory(db);
        using var c = f.NewClient();
        var me = await c.SignInAsync(Owner, OwnerPw);
        await CreateUserAsync(c, "second-owner", "Owner");

        var self = await c.PatchAsJsonAsync($"/api/v1/admin/users/{me.Id}", new UpdateUserRequest(null, true, null, "oops"));
        Assert.Equal(HttpStatusCode.Conflict, self.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PatchAsJsonAsync($"/api/v1/admin/users/{me.Id}", new UpdateUserRequest(null, true, null, " "))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostAsJsonAsync("/api/v1/admin/users", new CreateUserRequest("weak-pw", "short", [], "r"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostAsJsonAsync("/api/v1/admin/users", new CreateUserRequest("bad-role", UserPw, ["Admin"], "r"))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await c.PostAsJsonAsync("/api/v1/admin/users", new CreateUserRequest("OWNER", UserPw, [], "r"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await c.PatchAsJsonAsync("/api/v1/admin/users/999999999", new UpdateUserRequest(null, true, null, "r"))).StatusCode);
    }

    [MySqlFact]
    public async Task Repeated_failures_lock_the_account_even_for_the_right_password()
    {
        using var f = new SecurityHostFactory(db);
        using var owner = f.NewClient();
        await owner.SignInAsync(Owner, OwnerPw);
        await CreateUserAsync(owner, "flow-locked", "Operator");

        using var c = f.NewClient();
        for (var i = 0; i < 5; i++) Assert.Equal(HttpStatusCode.Unauthorized, (await c.LoginAsync("flow-locked", "wrong-password-xyz")).StatusCode);
        var refused = await c.LoginAsync("flow-locked", UserPw);
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        Assert.Equal("invalid_credentials", (await refused.Content.ReadFromJsonAsync<LoginResponse>())!.Error);

        // The lock is on this client's network (TestServer has no address: the "unknown" network), not the account.
        await using var conn = await db.Db.OpenAsync(default);
        var (network, failed, lockedUntil) = await conn.QuerySingleAsync<(string, int, DateTime?)>("""
            SELECT t.Network, t.FailedLogins, t.LockedUntil FROM LoginThrottles t JOIN Users u ON u.Id = t.UserId
            WHERE u.UserName = 'flow-locked'
            """);
        Assert.Equal(LoginNetwork.Unknown, network);
        Assert.Equal(5, failed);
        Assert.NotNull(lockedUntil);
        Assert.InRange(lockedUntil!.Value - DateTime.UtcNow, TimeSpan.FromMinutes(13), TimeSpan.FromMinutes(16));
        Assert.Null(await conn.ExecuteScalarAsync<DateTime?>("SELECT LockedUntil FROM Users WHERE UserName = 'flow-locked'"));
    }

    [MySqlFact]
    public async Task An_attacker_locking_the_owner_from_one_network_does_not_lock_out_the_owner_elsewhere()
    {
        using var f = new SecurityHostFactory(db);
        using (var setup = f.NewClient())
        {
            await setup.SignInAsync(Owner, OwnerPw);
            await CreateUserAsync(setup, "flow-target", "Owner");
        }

        using var attacker = f.NewClientFrom("198.51.100.23");
        for (var i = 0; i < 6; i++) Assert.Equal(HttpStatusCode.Unauthorized, (await attacker.LoginAsync("flow-target", "wrong-password-xyz")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await attacker.LoginAsync("flow-target", UserPw)).StatusCode);
        // Another address in the attacker's /24 shares the lock.
        using var neighbour = f.NewClientFrom("198.51.100.99");
        Assert.Equal(HttpStatusCode.Unauthorized, (await neighbour.LoginAsync("flow-target", UserPw)).StatusCode);

        using var real = f.NewClientFrom("203.0.113.7");
        var me = await real.SignInAsync("flow-target", UserPw);
        Assert.Contains("Owner", me.Roles);
        using var real6 = f.NewClientFrom("2001:db8:1:2::5");
        Assert.Equal(HttpStatusCode.OK, (await real6.LoginAsync("flow-target", UserPw)).StatusCode);

        await using var conn = await db.Db.OpenAsync(default);
        var networks = (await conn.QueryAsync<string>("""
            SELECT t.Network FROM LoginThrottles t JOIN Users u ON u.Id = t.UserId WHERE u.UserName = 'flow-target' ORDER BY t.Network
            """)).ToList();
        Assert.Equal(["198.51.100.0/24", "2001:db8:1:2::/64", "203.0.113.0/24"], networks);
    }

    [MySqlFact]
    public async Task Totp_mfa_setup_enable_login_replay_and_disable()
    {
        using var f = new SecurityHostFactory(db);
        using var owner = f.NewClient();
        await owner.SignInAsync(Owner, OwnerPw);
        await CreateUserAsync(owner, "flow-mfa", "Operator");

        using var c = f.NewClient();
        await c.SignInAsync("flow-mfa", UserPw);
        Assert.Equal(HttpStatusCode.Conflict,
            (await c.PostAsJsonAsync("/api/v1/auth/mfa/enable", new MfaEnableRequest(UserPw, "123456"))).StatusCode);
        var setupResp = await c.PostAsJsonAsync("/api/v1/auth/mfa/setup", new MfaSetupRequest(UserPw));
        Assert.Equal(HttpStatusCode.OK, setupResp.StatusCode);
        var setup = (await setupResp.Content.ReadFromJsonAsync<MfaSetupDto>())!;
        var issuer = Uri.EscapeDataString(f.Services.GetRequiredService<IOptions<SecurityOptions>>().Value.TotpIssuer);
        Assert.StartsWith($"otpauth://totp/{issuer}:flow-mfa?secret=" + setup.Secret, setup.OtpAuthUri, StringComparison.Ordinal);
        Assert.Contains("&issuer=" + issuer + "&", setup.OtpAuthUri, StringComparison.Ordinal);
        Assert.True(Base32.TryDecode(setup.Secret, out var key));

        // Stored encrypted, never in plaintext.
        await using (var conn = await db.Db.OpenAsync(default))
        {
            var pending = await conn.ExecuteScalarAsync<string>("SELECT TotpPendingSecret FROM Users WHERE UserName = 'flow-mfa'");
            Assert.False(string.IsNullOrEmpty(pending));
            Assert.DoesNotContain(setup.Secret, pending!, StringComparison.OrdinalIgnoreCase);
        }

        Assert.Equal(HttpStatusCode.BadRequest,
            (await c.PostAsJsonAsync("/api/v1/auth/mfa/enable", new MfaEnableRequest(UserPw, "000000x"))).StatusCode);
        var step = Totp.StepAt(DateTimeOffset.UtcNow);
        Assert.Equal(HttpStatusCode.NoContent,
            (await c.PostAsJsonAsync("/api/v1/auth/mfa/enable", new MfaEnableRequest(UserPw, Totp.Compute(key, step)))).StatusCode);
        // The current session was re-issued with the new stamp and still works.
        Assert.True((await c.GetFromJsonAsync<MeDto>("/api/v1/auth/me"))!.MfaEnabled);

        using var c2 = f.NewClient();
        var noCode = await c2.LoginAsync("flow-mfa", UserPw);
        Assert.Equal(HttpStatusCode.Unauthorized, noCode.StatusCode);
        Assert.True((await noCode.Content.ReadFromJsonAsync<LoginResponse>())!.MfaRequired);
        // The code used to enable MFA cannot be replayed.
        var replay = await c2.LoginAsync("flow-mfa", UserPw, Totp.Compute(key, step));
        Assert.Equal("invalid_code", (await replay.Content.ReadFromJsonAsync<LoginResponse>())!.Error);
        var next = Totp.Compute(key, step + 1);
        Assert.Equal(HttpStatusCode.OK, (await c2.LoginAsync("flow-mfa", UserPw, next)).StatusCode);
        using (var c3 = f.NewClient())
            Assert.Equal(HttpStatusCode.Unauthorized, (await c3.LoginAsync("flow-mfa", UserPw, next)).StatusCode);
    }

    [MySqlFact]
    public async Task Totp_mfa_disable_requires_password_and_a_fresh_code()
    {
        using var f = new SecurityHostFactory(db);
        using var owner = f.NewClient();
        await owner.SignInAsync(Owner, OwnerPw);
        await CreateUserAsync(owner, "flow-mfa-off", "Operator");

        using var c = f.NewClient();
        await c.SignInAsync("flow-mfa-off", UserPw);
        var setup = (await (await c.PostAsJsonAsync("/api/v1/auth/mfa/setup", new MfaSetupRequest(UserPw))).Content.ReadFromJsonAsync<MfaSetupDto>())!;
        Assert.True(Base32.TryDecode(setup.Secret, out var key));
        var step = Totp.StepAt(DateTimeOffset.UtcNow);
        Assert.Equal(HttpStatusCode.NoContent,
            (await c.PostAsJsonAsync("/api/v1/auth/mfa/enable", new MfaEnableRequest(UserPw, Totp.Compute(key, step)))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await c.PostAsJsonAsync("/api/v1/auth/mfa/setup", new MfaSetupRequest(UserPw))).StatusCode);

        var fresh = Totp.Compute(key, step + 1);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await c.PostAsJsonAsync("/api/v1/auth/mfa/disable", new MfaDisableRequest("wrong-password-xyz", fresh))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await c.PostAsJsonAsync("/api/v1/auth/mfa/disable", new MfaDisableRequest(UserPw, Totp.Compute(key, step)))).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent,
            (await c.PostAsJsonAsync("/api/v1/auth/mfa/disable", new MfaDisableRequest(UserPw, fresh))).StatusCode);
        Assert.False((await c.GetFromJsonAsync<MeDto>("/api/v1/auth/me"))!.MfaEnabled);

        await using var conn = await db.Db.OpenAsync(default);
        Assert.Equal(1, await conn.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM AuditLogs WHERE Action = 'auth.mfa.disable' AND ActorName = 'flow-mfa-off'"));
    }

    [MySqlFact]
    public async Task Mfa_setup_and_enable_require_the_current_password()
    {
        using var f = new SecurityHostFactory(db);
        using var owner = f.NewClient();
        await owner.SignInAsync(Owner, OwnerPw);
        await CreateUserAsync(owner, "flow-mfa-reauth", "Operator");

        using var c = f.NewClient();
        var login = await c.LoginAsync("flow-mfa-reauth", UserPw);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var firstTicket = SessionTicket(f, login);
        c.DefaultRequestHeaders.Add("X-CSRF-Token", (await c.GetFromJsonAsync<MeDto>("/api/v1/auth/me"))!.CsrfToken);
        // A hijacked session without the password can neither obtain a secret nor bind an authenticator.
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostAsync("/api/v1/auth/mfa/setup", null)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostAsJsonAsync("/api/v1/auth/mfa/setup", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostAsJsonAsync("/api/v1/auth/mfa/setup", new MfaSetupRequest("wrong-password-xyz"))).StatusCode);
        await using (var conn = await db.Db.OpenAsync(default))
        {
            Assert.Null(await conn.ExecuteScalarAsync<string?>("SELECT TotpPendingSecret FROM Users WHERE UserName = 'flow-mfa-reauth'"));
            // The wrong password counted toward the sign-in lockout.
            Assert.Equal(1, await conn.ExecuteScalarAsync<int>("""
                SELECT t.FailedLogins FROM LoginThrottles t JOIN Users u ON u.Id = t.UserId WHERE u.UserName = 'flow-mfa-reauth'
                """));
        }

        var setup = (await (await c.PostAsJsonAsync("/api/v1/auth/mfa/setup", new MfaSetupRequest(UserPw))).Content.ReadFromJsonAsync<MfaSetupDto>())!;
        Assert.True(Base32.TryDecode(setup.Secret, out var key));
        var code = Totp.Compute(key, Totp.StepAt(DateTimeOffset.UtcNow));
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostAsJsonAsync("/api/v1/auth/mfa/enable", new { code })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await c.PostAsJsonAsync("/api/v1/auth/mfa/enable", new MfaEnableRequest("wrong-password-xyz", code))).StatusCode);
        Assert.False((await c.GetFromJsonAsync<MeDto>("/api/v1/auth/me"))!.MfaEnabled);
        var enabled = await c.PostAsJsonAsync("/api/v1/auth/mfa/enable", new MfaEnableRequest(UserPw, code));
        Assert.Equal(HttpStatusCode.NoContent, enabled.StatusCode);
        Assert.True((await c.GetFromJsonAsync<MeDto>("/api/v1/auth/me"))!.MfaEnabled);
        // The re-issued cookie carries the new stamp but keeps the original sign-in time (absolute lifetime not extended).
        var reissued = SessionTicket(f, enabled);
        Assert.NotEqual(firstTicket.Principal.FindFirst(SecurityClaims.Stamp)!.Value, reissued.Principal.FindFirst(SecurityClaims.Stamp)!.Value);
        Assert.Equal(firstTicket.Properties.Items[SessionCookieEvents.SignedInAtKey], reissued.Properties.Items[SessionCookieEvents.SignedInAtKey]);

        await using var audit = await db.Db.OpenAsync(default);
        var actions = (await audit.QueryAsync<(string Action, string? AfterJson)>(
            "SELECT Action, CAST(AfterJson AS CHAR) FROM AuditLogs WHERE ActorName = 'flow-mfa-reauth'")).ToList();
        Assert.Equal(1, actions.Count(a => a.Action == "auth.mfa.setup"));
        Assert.Equal(1, actions.Count(a => a.Action == "auth.mfa.enable"));
        Assert.DoesNotContain(actions, a => a.AfterJson?.Contains(setup.Secret, StringComparison.Ordinal) == true);
    }

    [MySqlFact]
    public async Task Logout_ends_the_session_server_side_so_a_copied_cookie_stops_working()
    {
        using var f = new SecurityHostFactory(db, new Dictionary<string, string> { ["Security:RevalidateSeconds"] = "0" });
        using (var setup = f.NewClient())
        {
            await setup.SignInAsync(Owner, OwnerPw);
            await CreateUserAsync(setup, "flow-logout", "Operator");
        }

        using var c = f.NewClient();
        var login = await c.LoginAsync("flow-logout", UserPw);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var cookie = login.Headers.GetValues("Set-Cookie").Single(v => v.StartsWith("ipahub=", StringComparison.Ordinal)).Split(';')[0];
        using var copy = f.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false, AllowAutoRedirect = false });
        copy.DefaultRequestHeaders.Add("Cookie", cookie);
        Assert.Equal(HttpStatusCode.OK, (await copy.GetAsync("/api/v1/auth/me")).StatusCode);
        using var other = f.NewClient();
        await other.SignInAsync("flow-logout", UserPw);

        var me = (await c.GetFromJsonAsync<MeDto>("/api/v1/auth/me"))!;
        c.DefaultRequestHeaders.Add("X-CSRF-Token", me.CsrfToken);
        Assert.Equal(HttpStatusCode.NoContent, (await c.PostAsync("/api/v1/auth/logout", null)).StatusCode);

        // The copied cookie and the user's other sessions are refused; signing in again works.
        Assert.Equal(HttpStatusCode.Unauthorized, (await copy.GetAsync("/api/v1/auth/me")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await other.GetAsync("/api/v1/auth/me")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.GetAsync("/api/v1/auth/me")).StatusCode);
        using var again = f.NewClient();
        Assert.Equal("flow-logout", (await again.SignInAsync("flow-logout", UserPw)).UserName);
        // Logging out with no session is harmless and ends nobody else's.
        using var anon = f.NewClient();
        Assert.Equal(HttpStatusCode.NoContent, (await anon.PostAsync("/api/v1/auth/logout", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await again.GetAsync("/api/v1/auth/me")).StatusCode);
    }

    [MySqlFact]
    public async Task Owner_can_reset_another_users_mfa_which_ends_their_sessions()
    {
        using var f = new SecurityHostFactory(db, new Dictionary<string, string> { ["Security:RevalidateSeconds"] = "0" });
        using var owner = f.NewClient();
        var ownerMe = await owner.SignInAsync(Owner, OwnerPw);
        var target = await CreateUserAsync(owner, "flow-mfa-lost", "Operator");
        await CreateUserAsync(owner, "flow-mfa-op", "Operator");

        using var c = f.NewClient();
        await c.SignInAsync("flow-mfa-lost", UserPw);
        var setup = (await (await c.PostAsJsonAsync("/api/v1/auth/mfa/setup", new MfaSetupRequest(UserPw))).Content.ReadFromJsonAsync<MfaSetupDto>())!;
        Assert.True(Base32.TryDecode(setup.Secret, out var key));
        Assert.Equal(HttpStatusCode.NoContent, (await c.PostAsJsonAsync("/api/v1/auth/mfa/enable",
            new MfaEnableRequest(UserPw, Totp.Compute(key, Totp.StepAt(DateTimeOffset.UtcNow))))).StatusCode);
        Assert.Equal("mfa_required", (await (await f.NewClient().LoginAsync("flow-mfa-lost", UserPw)).Content.ReadFromJsonAsync<LoginResponse>())!.Error);

        var url = $"/api/v1/admin/users/{target.Id}/mfa/reset";
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.PostAsJsonAsync(url, new ReasonRequest(" "))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await owner.PostAsJsonAsync("/api/v1/admin/users/999999999/mfa/reset", new ReasonRequest("lost phone"))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await owner.PostAsJsonAsync($"/api/v1/admin/users/{ownerMe.Id}/mfa/reset", new ReasonRequest("self"))).StatusCode);
        using (var op = f.NewClient())
        {
            await op.SignInAsync("flow-mfa-op", UserPw);
            Assert.Equal(HttpStatusCode.Forbidden, (await op.PostAsJsonAsync(url, new ReasonRequest("not an owner"))).StatusCode);
        }

        Assert.Equal(HttpStatusCode.NoContent, (await owner.PostAsJsonAsync(url, new ReasonRequest("lost phone, ticket 42"))).StatusCode);
        var after = (await owner.GetFromJsonAsync<UserDto>($"/api/v1/admin/users/{target.Id}"))!;
        Assert.False(after.MfaEnabled);
        // The user's sessions ended; they sign in with the password alone and can set MFA up again.
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.GetAsync("/api/v1/auth/me")).StatusCode);
        using var back = f.NewClient();
        Assert.False((await back.SignInAsync("flow-mfa-lost", UserPw)).MfaEnabled);
        Assert.Equal(HttpStatusCode.OK, (await back.PostAsJsonAsync("/api/v1/auth/mfa/setup", new MfaSetupRequest(UserPw))).StatusCode);

        await using var conn = await db.Db.OpenAsync(default);
        var audit = await conn.QuerySingleAsync<(string ActorName, string Reason, string BeforeJson, string AfterJson)>("""
            SELECT ActorName, Reason, CAST(BeforeJson AS CHAR), CAST(AfterJson AS CHAR) FROM AuditLogs
            WHERE Action = 'user.mfa.reset' AND TargetType = 'User' AND TargetId = @id
            """, new { id = target.Id.ToString(System.Globalization.CultureInfo.InvariantCulture) });
        Assert.Equal(Owner, audit.ActorName);
        Assert.Equal("lost phone, ticket 42", audit.Reason);
        Assert.Contains("true", audit.BeforeJson, StringComparison.Ordinal);
        Assert.DoesNotContain(setup.Secret, audit.BeforeJson + audit.AfterJson, StringComparison.Ordinal);
    }

    [MySqlFact]
    public async Task Api_keys_authenticate_by_header_and_are_exempt_from_csrf()
    {
        using var f = new SecurityHostFactory(db);
        using var owner = f.NewClient();
        await owner.SignInAsync(Owner, OwnerPw);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await owner.PostAsJsonAsync("/api/v1/admin/apikeys", new CreateApiKeyRequest("bad", ["admin.owner"], null, "r"))).StatusCode);
        var resp = await owner.PostAsJsonAsync("/api/v1/admin/apikeys", new CreateApiKeyRequest("ci", ["admin.read", "quota.high"], 30, "integration test"));
        Assert.Equal(HttpStatusCode.Created, resp.StatusCode);
        var created = (await resp.Content.ReadFromJsonAsync<CreatedApiKeyDto>())!;
        Assert.True(ApiKeyFormat.TryParse(created.Secret, out var prefix));
        Assert.Equal(prefix, created.Key.Prefix);
        Assert.Equal(["quota.high", "admin.read"], created.Key.Scopes);
        Assert.NotNull(created.Key.ExpiresAt);

        using var bearer = f.NewClient();
        bearer.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", created.Secret);
        var me = (await bearer.GetFromJsonAsync<MeDto>("/api/v1/auth/me"))!;
        // Keys are authorized by scope, not by role claims, and /auth/me reports those scopes.
        Assert.Empty(me.Roles);
        Assert.Equal(["quota.high", "admin.read"], me.Scopes);
        var ownerScopes = (await owner.GetFromJsonAsync<MeDto>("/api/v1/auth/me"))!.Scopes;
        Assert.NotNull(ownerScopes); // signed-in users get an empty list, not null
        Assert.Empty(ownerScopes);
        Assert.Equal("", me.CsrfToken);
        Assert.Equal("apikey:" + prefix, me.UserName);
        // admin.read is not Owner.
        Assert.Equal(HttpStatusCode.Forbidden, (await bearer.GetAsync("/api/v1/admin/users")).StatusCode);
        // Unsafe auth request without a CSRF token is fine for an API key.
        Assert.Equal(HttpStatusCode.NoContent, (await bearer.PostAsync("/api/v1/auth/logout", null)).StatusCode);

        using var header = f.NewClient();
        header.DefaultRequestHeaders.Add("X-Api-Key", created.Secret);
        Assert.Equal(HttpStatusCode.OK, (await header.GetAsync("/api/v1/auth/me")).StatusCode);

        // A cookie session plus an API key header: the key wins, the cookie is ignored.
        owner.DefaultRequestHeaders.Add("X-Api-Key", created.Secret);
        Assert.Equal(HttpStatusCode.Forbidden, (await owner.GetAsync("/api/v1/admin/users")).StatusCode);
        owner.DefaultRequestHeaders.Remove("X-Api-Key");

        // Secret never listed; LastUsedAt recorded.
        var listJson = await owner.GetStringAsync("/api/v1/admin/apikeys");
        Assert.DoesNotContain(created.Secret, listJson, StringComparison.Ordinal);
        var listed = (await owner.GetFromJsonAsync<List<ApiKeyDto>>("/api/v1/admin/apikeys"))!.Single(k => k.Id == created.Key.Id);
        Assert.NotNull(listed.LastUsedAt);

        // Revoked and malformed keys are rejected with 401.
        var revoke = await owner.PostAsJsonAsync($"/api/v1/admin/apikeys/{created.Key.Id}/revoke", new ReasonRequest("rotated"));
        Assert.Equal(HttpStatusCode.OK, revoke.StatusCode);
        Assert.NotNull((await revoke.Content.ReadFromJsonAsync<ApiKeyDto>())!.RevokedAt);
        Assert.Equal(HttpStatusCode.Unauthorized, (await bearer.GetAsync("/api/v1/auth/me")).StatusCode);
        using var malformed = f.NewClient();
        malformed.DefaultRequestHeaders.Add("X-Api-Key", "ihk_nope");
        Assert.Equal(HttpStatusCode.Unauthorized, (await malformed.GetAsync("/api/v1/auth/me")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await owner.PostAsJsonAsync("/api/v1/admin/apikeys/999999999/revoke", new ReasonRequest("x"))).StatusCode);
    }

    [MySqlFact]
    public async Task Production_uses_a_secure_host_prefixed_cookie_and_csrf_over_https()
    {
        using var f = new SecurityHostFactory(db, environment: "Production");
        using var c = f.NewClient("https://localhost");
        var ok = await c.LoginAsync(Owner, OwnerPw);
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        var cookie = ok.Headers.GetValues("Set-Cookie").Single(v => v.StartsWith("__Host-ipahub=", StringComparison.Ordinal));
        Assert.Contains("secure", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=lax", cookie, StringComparison.OrdinalIgnoreCase);

        var me = (await c.GetFromJsonAsync<MeDto>("/api/v1/auth/me"))!;
        Assert.False(string.IsNullOrEmpty(me.CsrfToken));
        Assert.Equal(HttpStatusCode.BadRequest,
            (await c.PostAsJsonAsync("/api/v1/admin/users", new CreateUserRequest("prod-user", UserPw, ["Auditor"], "integration test"))).StatusCode);
        c.DefaultRequestHeaders.Add("X-CSRF-Token", me.CsrfToken);
        Assert.Equal(HttpStatusCode.Created,
            (await c.PostAsJsonAsync("/api/v1/admin/users", new CreateUserRequest("prod-user", UserPw, ["Auditor"], "integration test"))).StatusCode);
        var hsts = await c.GetAsync("/health/live");
        Assert.True(hsts.Headers.Contains("Strict-Transport-Security"));

        // Over plain HTTP (e.g. untrusted X-Forwarded-Proto) the CSRF endpoint must not crash.
        using var plain = f.NewClient();
        Assert.Equal(HttpStatusCode.BadRequest, (await plain.GetAsync("/api/v1/auth/csrf")).StatusCode);
        // A browser never sends the Secure cookie over HTTP; replay it by hand to reach the CSRF guard.
        using var replayed = f.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false, AllowAutoRedirect = false });
        replayed.DefaultRequestHeaders.Add("Cookie", cookie.Split(';')[0]);
        Assert.Equal("", (await replayed.GetFromJsonAsync<MeDto>("/api/v1/auth/me"))!.CsrfToken);
        replayed.DefaultRequestHeaders.Add("X-CSRF-Token", me.CsrfToken);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await replayed.PostAsJsonAsync("/api/v1/admin/users", new CreateUserRequest("prod-user-2", UserPw, [], "integration test"))).StatusCode);
    }

    [MySqlFact]
    public async Task Security_headers_are_on_every_response_and_hsts_only_over_https()
    {
        using var f = new SecurityHostFactory(db);
        using var c = f.NewClient();
        foreach (var path in new[] { "/health/live", "/api/v1/auth/me", "/repo.json", "/does-not-exist/x" })
        {
            var r = await c.GetAsync(path);
            Assert.Equal(SecurityHeaders.ContentSecurityPolicy, string.Join(",", r.Headers.GetValues("Content-Security-Policy")));
            Assert.Equal("nosniff", r.Headers.GetValues("X-Content-Type-Options").Single());
            Assert.Equal("strict-origin-when-cross-origin", r.Headers.GetValues("Referrer-Policy").Single());
            Assert.Equal("camera=(), microphone=(), geolocation=()", r.Headers.GetValues("Permissions-Policy").Single());
            Assert.Equal("DENY", r.Headers.GetValues("X-Frame-Options").Single());
            Assert.Equal("same-origin", r.Headers.GetValues("Cross-Origin-Opener-Policy").Single());
            Assert.False(r.Headers.Contains("Strict-Transport-Security"), path);
        }

        using var https = f.NewClient("https://localhost");
        var secure = await https.GetAsync("/health/live");
        Assert.Equal(SecurityHeaders.StrictTransportSecurity, secure.Headers.GetValues("Strict-Transport-Security").Single());
    }
}

/// <summary>With the shared <see cref="HostFactory"/> (default scheme "Test"): header-authenticated requests skip CSRF,
/// and the owner endpoints enforce roles and the last-owner rule.</summary>
public sealed class IdentityAdminWithTestSchemeTests(MySqlFixture db) : IClassFixture<MySqlFixture>
{
    [MySqlFact]
    public async Task Test_scheme_is_exempt_from_csrf_and_last_owner_is_protected()
    {
        using var f = new HostFactory(db);
        using var owner = f.ClientAs("alice", "Owner");
        var created = await owner.PostAsJsonAsync("/api/v1/admin/users",
            new CreateUserRequest("test-scheme-op", "a-long-user-password", ["Operator"], "integration test"));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);

        var users = (await owner.GetFromJsonAsync<List<UserDto>>("/api/v1/admin/users"))!;
        var bootstrapOwner = users.Single(u => u.UserName == "owner");
        Assert.Equal(["Owner"], bootstrapOwner.Roles);

        Assert.Equal(HttpStatusCode.Conflict, (await owner.PatchAsJsonAsync($"/api/v1/admin/users/{bootstrapOwner.Id}",
            new UpdateUserRequest(["Operator"], null, null, "demote"))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await owner.PatchAsJsonAsync($"/api/v1/admin/users/{bootstrapOwner.Id}",
            new UpdateUserRequest(null, true, null, "disable"))).StatusCode);

        using var op = f.ClientAs("bob", "Operator");
        Assert.Equal(HttpStatusCode.Forbidden, (await op.GetAsync("/api/v1/admin/users")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await op.GetAsync("/api/v1/admin/apikeys")).StatusCode);
        using var anon = f.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("/api/v1/admin/users")).StatusCode);
    }
}
