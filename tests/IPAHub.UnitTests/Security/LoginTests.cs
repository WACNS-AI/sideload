using System.Net;
using IPAHub.Domain;
using IPAHub.Infrastructure.Identity;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace IPAHub.UnitTests.Security;

public sealed class PasswordServiceTests
{
    // Low iteration count keeps the suite fast; the algorithm is the same.
    private readonly PasswordService _passwords = new(iterations: 10_000);

    [Fact]
    public void Hash_verifies_and_wrong_password_fails()
    {
        var hash = _passwords.Hash("correct horse battery staple");
        Assert.NotEqual("correct horse battery staple", hash);
        Assert.Equal(PasswordCheck.Ok, _passwords.Verify(hash, "correct horse battery staple"));
        Assert.Equal(PasswordCheck.Failed, _passwords.Verify(hash, "Correct horse battery staple"));
        Assert.Equal(PasswordCheck.Failed, _passwords.Verify(hash, ""));
        Assert.Equal(PasswordCheck.Failed, _passwords.Verify("not-a-hash", "x"));
        Assert.NotEqual(hash, _passwords.Hash("correct horse battery staple")); // salted
    }

    [Fact]
    public void Weaker_hashes_ask_for_a_rehash()
    {
        var weak = new PasswordService(iterations: 1_000).Hash("correct horse battery staple");
        Assert.Equal(PasswordCheck.OkRehash, _passwords.Verify(weak, "correct horse battery staple"));

        var v2 = new PasswordHasher<object>(Options.Create(new PasswordHasherOptions { CompatibilityMode = PasswordHasherCompatibilityMode.IdentityV2 }))
            .HashPassword(new object(), "correct horse battery staple");
        Assert.Equal(PasswordCheck.OkRehash, _passwords.Verify(v2, "correct horse battery staple"));
    }

    [Fact]
    public void Default_iteration_count_follows_owasp_guidance()
    {
        Assert.True(PasswordService.DefaultIterations >= 210_000);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("short-pass1", false)]
    [InlineData("long-enough-pass", true)]
    [InlineData("            ", false)]
    public void Password_policy(string? password, bool ok)
    {
        Assert.Equal(ok, PasswordService.Validate(password) is null);
    }

    [Fact]
    public void Password_policy_bounds_name_and_current_password()
    {
        Assert.Null(PasswordService.Validate(new string('a', PasswordService.MinLength)));
        Assert.NotNull(PasswordService.Validate(new string('a', PasswordService.MinLength - 1)));
        Assert.Null(PasswordService.Validate(new string('a', PasswordService.MaxLength)));
        Assert.Equal("Password must be at most 256 characters.", PasswordService.Validate(new string('a', PasswordService.MaxLength + 1)));
        Assert.Equal("Password must not be the user name.", PasswordService.Validate("Long-User-Name-01", "long-user-name-01"));
        Assert.Null(PasswordService.Validate("Long-User-Name-01", "someone-else"));
        Assert.Equal("The new password must be different from the current password.",
            PasswordService.Validate("same-password-123", "user", "same-password-123"));
        Assert.Null(PasswordService.Validate("Same-password-123", "user", "same-password-123"));
    }
}

public sealed class LockoutPolicyTests
{
    [Fact]
    public void Five_failures_lock_for_15_minutes_then_double_up_to_24_hours()
    {
        for (var i = 0; i < 5; i++) Assert.Null(LockoutPolicy.LockoutFor(i));
        Assert.Equal(TimeSpan.FromMinutes(15), LockoutPolicy.LockoutFor(5));
        Assert.Equal(TimeSpan.FromMinutes(30), LockoutPolicy.LockoutFor(6));
        Assert.Equal(TimeSpan.FromMinutes(60), LockoutPolicy.LockoutFor(7));
        Assert.Equal(TimeSpan.FromMinutes(960), LockoutPolicy.LockoutFor(11));
        Assert.Equal(TimeSpan.FromHours(24), LockoutPolicy.LockoutFor(12));
        Assert.Equal(TimeSpan.FromHours(24), LockoutPolicy.LockoutFor(int.MaxValue));
    }

    [Fact]
    public void Account_wide_restriction_starts_at_the_soft_limit()
    {
        Assert.Null(LockoutPolicy.AccountRestrictionFor(LockoutPolicy.AccountSoftLimit - 1));
        Assert.Equal(LockoutPolicy.FailureWindow, LockoutPolicy.AccountRestrictionFor(LockoutPolicy.AccountSoftLimit));
        Assert.Equal(LockoutPolicy.FailureWindow, LockoutPolicy.AccountRestrictionFor(int.MaxValue));
    }
}

public sealed class LoginNetworkTests
{
    [Theory]
    [InlineData("203.0.113.77", "203.0.113.0/24")]
    [InlineData("::ffff:203.0.113.77", "203.0.113.0/24")]
    [InlineData("2001:db8:aaaa:bbbb:1:2:3:4", "2001:db8:aaaa:bbbb::/64")]
    [InlineData("2001:db8:aaaa:bbbb:ffff:ffff:ffff:ffff", "2001:db8:aaaa:bbbb::/64")]
    [InlineData("::1", "::/64")]
    public void Addresses_are_reduced_to_their_network(string address, string expected)
    {
        Assert.Equal(expected, LoginNetwork.Of(IPAddress.Parse(address)));
    }

    [Fact]
    public void Missing_address_is_the_unknown_network()
    {
        Assert.Equal(LoginNetwork.Unknown, LoginNetwork.Of(null));
    }
}

public sealed partial class LoginServiceTests
{
    private const string Password = "a-long-test-password";
    private const string NewPassword = "a-brand-new-test-password";
    private static readonly IPAddress Attacker = IPAddress.Parse("198.51.100.10");
    private static readonly IPAddress Home = IPAddress.Parse("203.0.113.5");
    private static readonly IPAddress Travel = IPAddress.Parse("192.0.2.44");
    private static readonly string AttackerNet = LoginNetwork.Of(Attacker);

    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 1, 12, 0, 10, TimeSpan.Zero));
    private readonly PasswordService _passwords = new(iterations: 10_000);
    private readonly TotpSecretProtector _protector = new(new EphemeralDataProtectionProvider());
    private readonly FakeUserStore _store = new();
    private readonly FakeClient _client = new();
    private readonly LoginService _login;

    public LoginServiceTests()
    {
        _login = new LoginService(_store, _passwords, _protector, _client, _clock, NullLogger<LoginService>.Instance);
    }

    private UserRecord AddUser(string name = "alice", byte[]? totp = null) => _store.Add(new UserRecord
    {
        Id = _store.NextId,
        UserName = name,
        PasswordHash = _passwords.Hash(Password),
        SecurityStamp = "stamp",
        MfaEnabled = totp is not null,
        TotpSecret = totp is null ? null : _protector.Protect(totp),
        Roles = [Role.Operator],
    });

    private async Task<LoginStatus> LoginFromAsync(IPAddress? from, string password, string? code = null, string user = "alice")
    {
        _client.RemoteAddress = from;
        return (await _login.LoginAsync(user, password, code, default)).Status;
    }

    /// <summary>Spreads <paramref name="count"/> wrong passwords over fresh networks, four per network (below the
    /// per-network threshold), with time advancing between them.</summary>
    private async Task FailFromManyNetworksAsync(int count, string user = "alice")
    {
        for (var i = 0; i < count; i++)
        {
            Assert.Equal(LoginStatus.InvalidCredentials, await LoginFromAsync(IPAddress.Parse($"100.64.{i / 4}.9"), "bad-password-x", user: user));
            _clock.Advance(TimeSpan.FromSeconds(10));
        }
    }

    [Fact]
    public async Task Correct_password_signs_in_and_resets_failures()
    {
        var u = AddUser();
        Assert.Equal(LoginStatus.InvalidCredentials, await LoginFromAsync(Home, "wrong-password!"));
        Assert.Equal(1, _store.Get(u.Id).FailedLogins);
        Assert.Equal(1, _store.Throttle(u.Id, LoginNetwork.Of(Home)).FailedLogins);
        _client.RemoteAddress = Home;
        var ok = await _login.LoginAsync(" alice ", Password, null, default);
        Assert.Equal(LoginStatus.Success, ok.Status);
        Assert.Equal(0, _store.Get(u.Id).FailedLogins);
        Assert.Equal(0, _store.Throttle(u.Id, LoginNetwork.Of(Home)).FailedLogins);
        Assert.Equal(_clock.GetUtcNow(), _store.Throttle(u.Id, LoginNetwork.Of(Home)).LastSuccessAt);
        Assert.Equal(_clock.GetUtcNow(), _store.Get(u.Id).LastLoginAt);
    }

    [Fact]
    public async Task Unknown_user_is_indistinguishable_from_wrong_password()
    {
        AddUser();
        var unknown = await _login.LoginAsync("mallory", Password, null, default);
        var wrong = await _login.LoginAsync("alice", "nope-nope-nope", null, default);
        Assert.Equal(wrong.Status, unknown.Status);
        Assert.Null(unknown.User);
        // Only alice's wrong password left throttle state; the unknown name created none.
        Assert.Single(_store.ThrottleKeys);
    }

    [Fact]
    public async Task Lockout_progression_is_exponential_per_network_and_refuses_the_right_password_there()
    {
        var u = AddUser();
        for (var i = 0; i < 4; i++) await LoginFromAsync(Attacker, "bad-password-x");
        Assert.Null(_store.Throttle(u.Id, AttackerNet).LockedUntil);
        await LoginFromAsync(Attacker, "bad-password-x");
        Assert.Equal(_clock.GetUtcNow() + TimeSpan.FromMinutes(15), _store.Throttle(u.Id, AttackerNet).LockedUntil);
        Assert.Null(_store.Get(u.Id).LockedUntil);

        // Locked network: even the right password fails, and the attempt is not counted.
        Assert.Equal(LoginStatus.InvalidCredentials, await LoginFromAsync(Attacker, Password));
        Assert.Equal(5, _store.Throttle(u.Id, AttackerNet).FailedLogins);

        // After the lock expires another failure locks for twice as long.
        _clock.Advance(TimeSpan.FromMinutes(15) + TimeSpan.FromSeconds(1));
        await LoginFromAsync(Attacker, "bad-password-x");
        Assert.Equal(_clock.GetUtcNow() + TimeSpan.FromMinutes(30), _store.Throttle(u.Id, AttackerNet).LockedUntil);

        _clock.Advance(TimeSpan.FromMinutes(31));
        Assert.Equal(LoginStatus.Success, await LoginFromAsync(Attacker, Password));
        Assert.Equal(0, _store.Throttle(u.Id, AttackerNet).FailedLogins);
        Assert.Null(_store.Throttle(u.Id, AttackerNet).LockedUntil);
    }

    [Fact]
    public async Task Addresses_in_the_same_slash_24_share_one_lock()
    {
        var u = AddUser();
        for (var i = 0; i < 5; i++) await LoginFromAsync(IPAddress.Parse($"198.51.100.{20 + i}"), "bad-password-x");
        Assert.True(_store.Throttle(u.Id, AttackerNet).IsLockedAt(_clock.GetUtcNow()));
        Assert.Equal(LoginStatus.InvalidCredentials, await LoginFromAsync(IPAddress.Parse("198.51.100.200"), Password));
    }

    [Fact]
    public async Task Failures_from_one_network_never_lock_the_user_out_of_another()
    {
        // Regression: the fixed "owner" name let anyone lock the real owner out for 24 h at a time, indefinitely.
        var u = AddUser("owner");
        for (var day = 0; day < 3; day++)
        {
            for (var i = 0; i < 12; i++)
            {
                var lockedUntil = _store.Throttle(u.Id, AttackerNet).LockedUntil;
                if (lockedUntil is { } t && t > _clock.GetUtcNow()) _clock.SetUtcNow(t + TimeSpan.FromSeconds(1));
                Assert.Equal(LoginStatus.InvalidCredentials, await LoginFromAsync(Attacker, "bad-password-x", user: "owner"));
            }

            Assert.True(_store.Throttle(u.Id, AttackerNet).IsLockedAt(_clock.GetUtcNow()));
            Assert.Equal(LoginStatus.Success, await LoginFromAsync(Home, Password, user: "owner"));
        }

        // The owner's success does not lift the attacker's lock.
        Assert.True(_store.Throttle(u.Id, AttackerNet).IsLockedAt(_clock.GetUtcNow()));
        Assert.Equal(LoginStatus.InvalidCredentials, await LoginFromAsync(Attacker, Password, user: "owner"));
    }

    [Fact]
    public async Task Failure_counters_decay_after_a_quiet_window()
    {
        var u = AddUser();
        for (var i = 0; i < 4; i++) await LoginFromAsync(Attacker, "bad-password-x");
        _clock.Advance(LockoutPolicy.FailureWindow + TimeSpan.FromSeconds(1));
        await LoginFromAsync(Attacker, "bad-password-x");
        Assert.Equal(1, _store.Throttle(u.Id, AttackerNet).FailedLogins);
        Assert.Equal(1, _store.Get(u.Id).FailedLogins);
        Assert.Null(_store.Throttle(u.Id, AttackerNet).LockedUntil);

        // One attempt a day cannot hold a 24 h lock: the counter restarts and no lock follows.
        _store.SetThrottle(u.Id, AttackerNet, new LoginThrottle(12, _clock.GetUtcNow() + TimeSpan.FromHours(24), _clock.GetUtcNow(), null));
        _clock.Advance(TimeSpan.FromHours(24) + TimeSpan.FromSeconds(1));
        await LoginFromAsync(Attacker, "bad-password-x");
        Assert.Equal(1, _store.Throttle(u.Id, AttackerNet).FailedLogins);
        Assert.False(_store.Throttle(u.Id, AttackerNet).IsLockedAt(_clock.GetUtcNow()));
    }

    [Fact]
    public async Task Distributed_failures_restrict_fresh_networks_but_not_known_ones()
    {
        var u = AddUser();
        Assert.Equal(LoginStatus.Success, await LoginFromAsync(Home, Password));

        await FailFromManyNetworksAsync(LockoutPolicy.AccountSoftLimit);
        Assert.Equal(LockoutPolicy.AccountSoftLimit, _store.Get(u.Id).FailedLogins);
        Assert.True(_store.Get(u.Id).IsLockedAt(_clock.GetUtcNow()));

        // An attacking network that already failed: refused unevaluated (right password too) and not counted.
        var attacking = IPAddress.Parse("100.64.0.9");
        Assert.Equal(LoginStatus.InvalidCredentials, await LoginFromAsync(attacking, Password));
        Assert.Equal(4, _store.Throttle(u.Id, LoginNetwork.Of(attacking)).FailedLogins);

        // A fresh network gets its password evaluated: one wrong guess, then it is refused like the attackers.
        Assert.Equal(LoginStatus.InvalidCredentials, await LoginFromAsync(Travel, "bad-password-x"));
        Assert.Equal(1, _store.Throttle(u.Id, LoginNetwork.Of(Travel)).FailedLogins);
        Assert.Equal(LoginStatus.InvalidCredentials, await LoginFromAsync(Travel, Password));
        Assert.Equal(1, _store.Throttle(u.Id, LoginNetwork.Of(Travel)).FailedLogins);

        // Known network: signs in and lifts the restriction.
        Assert.Equal(LoginStatus.Success, await LoginFromAsync(Home, Password));
        Assert.False(_store.Get(u.Id).IsLockedAt(_clock.GetUtcNow()));
        Assert.Equal(LoginStatus.Success, await LoginFromAsync(Travel, Password));
    }

    [Fact]
    public async Task Never_signed_in_owner_without_mfa_gets_in_from_a_clean_network_during_a_distributed_attack()
    {
        // The bootstrap owner has no known network yet (and none exist right after the migration).
        AddUser("owner");
        await FailFromManyNetworksAsync(LockoutPolicy.AccountSoftLimit * 2, user: "owner");
        Assert.True(_store.Get(1).IsLockedAt(_clock.GetUtcNow()));
        Assert.Equal(LoginStatus.Success, await LoginFromAsync(Home, Password, user: "owner"));
    }

    [Fact]
    public async Task Restriction_expires_one_window_after_the_last_failure()
    {
        var u = AddUser();
        await FailFromManyNetworksAsync(LockoutPolicy.AccountSoftLimit);
        Assert.Equal(LoginStatus.InvalidCredentials, await LoginFromAsync(Travel, "bad-password-x"));
        Assert.Equal(LoginStatus.InvalidCredentials, await LoginFromAsync(Travel, Password));
        _clock.Advance(LockoutPolicy.FailureWindow + TimeSpan.FromSeconds(1));
        Assert.False(_store.Get(u.Id).IsLockedAt(_clock.GetUtcNow()));
        Assert.Equal(LoginStatus.Success, await LoginFromAsync(Travel, Password));
        Assert.Equal(0, _store.Get(u.Id).FailedLogins);
    }

    [Fact]
    public async Task Mfa_users_sign_in_from_a_failed_network_while_restricted_without_leaking_the_password_check()
    {
        var secret = Totp.NewSecret();
        var u = AddUser(totp: secret);
        await FailFromManyNetworksAsync(LockoutPolicy.AccountSoftLimit);
        Assert.True(_store.Get(u.Id).IsLockedAt(_clock.GetUtcNow()));
        Assert.Equal(LoginStatus.InvalidCredentials, await LoginFromAsync(Travel, "bad-password-x"));

        // No code: no MfaRequired hint (it would confirm the password).
        Assert.Equal(LoginStatus.InvalidCredentials, await LoginFromAsync(Travel, Password));
        // Right password, wrong code: same answer as a wrong password, and counted.
        var step = Totp.StepAt(_clock.GetUtcNow());
        Assert.Equal(LoginStatus.InvalidCredentials, await LoginFromAsync(Travel, Password, Totp.Compute(secret, step + 5)));
        Assert.Equal(2, _store.Throttle(u.Id, LoginNetwork.Of(Travel)).FailedLogins);
        Assert.Equal(LoginStatus.InvalidCredentials, await LoginFromAsync(Travel, "bad-password-x", Totp.Compute(secret, step)));

        Assert.Equal(LoginStatus.Success, await LoginFromAsync(Travel, Password, Totp.Compute(secret, step)));
        Assert.False(_store.Get(u.Id).IsLockedAt(_clock.GetUtcNow()));
    }

    [Fact]
    public async Task Disabled_user_cannot_sign_in()
    {
        var u = AddUser();
        _store.Replace(_store.Get(u.Id) with { IsDisabled = true });
        Assert.Equal(LoginStatus.InvalidCredentials, (await _login.LoginAsync("alice", Password, null, default)).Status);
    }

    [Fact]
    public async Task Weak_hash_is_upgraded_on_successful_login()
    {
        var u = AddUser();
        var weak = new PasswordService(iterations: 1_000).Hash(Password);
        _store.Replace(_store.Get(u.Id) with { PasswordHash = weak });
        Assert.Equal(LoginStatus.Success, (await _login.LoginAsync("alice", Password, null, default)).Status);
        var stored = _store.Get(u.Id).PasswordHash;
        Assert.NotEqual(weak, stored);
        Assert.Equal(PasswordCheck.Ok, _passwords.Verify(stored, Password));
    }

    [Fact]
    public async Task Mfa_requires_a_code_and_rejects_replay()
    {
        var secret = Totp.NewSecret();
        var u = AddUser(totp: secret);
        var required = await _login.LoginAsync("alice", Password, null, default);
        Assert.Equal(LoginStatus.MfaRequired, required.Status);
        Assert.Equal(0, _store.Get(u.Id).FailedLogins);

        var step = Totp.StepAt(_clock.GetUtcNow());
        var code = Totp.Compute(secret, step);
        Assert.Equal(LoginStatus.Success, (await _login.LoginAsync("alice", Password, code, default)).Status);
        Assert.Equal(step, _store.Get(u.Id).TotpLastStep);

        // Same code again (replay) is refused and counted.
        Assert.Equal(LoginStatus.InvalidCode, (await _login.LoginAsync("alice", Password, code, default)).Status);
        Assert.Equal(1, _store.Get(u.Id).FailedLogins);

        // The next step's code works.
        _clock.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(LoginStatus.Success, (await _login.LoginAsync("alice", Password, Totp.Compute(secret, step + 1), default)).Status);
    }

    [Fact]
    public async Task Wrong_password_with_mfa_does_not_reveal_mfa()
    {
        AddUser(totp: Totp.NewSecret());
        Assert.Equal(LoginStatus.InvalidCredentials, (await _login.LoginAsync("alice", "bad-password-x", null, default)).Status);
    }

    [Fact]
    public async Task Reauthentication_needs_password_and_fresh_code()
    {
        var secret = Totp.NewSecret();
        var u = AddUser(totp: secret);
        var code = Totp.Compute(secret, Totp.StepAt(_clock.GetUtcNow()));
        Assert.False(await _login.ReauthenticateAsync(_store.Get(u.Id), "bad-password-x", code, default));
        Assert.True(await _login.ReauthenticateAsync(_store.Get(u.Id), Password, code, default));
        Assert.False(await _login.ReauthenticateAsync(_store.Get(u.Id), Password, code, default));
        Assert.Equal(2, _store.Get(u.Id).FailedLogins);
    }

    [Fact]
    public async Task Reauthentication_ignores_the_account_restriction_but_not_a_network_lock()
    {
        var u = AddUser();
        await FailFromManyNetworksAsync(LockoutPolicy.AccountSoftLimit);
        _client.RemoteAddress = Travel;
        Assert.True(await _login.ReauthenticateAsync(_store.Get(u.Id), Password, null, default));

        _store.SetThrottle(u.Id, AttackerNet, new LoginThrottle(5, _clock.GetUtcNow().AddMinutes(15), _clock.GetUtcNow(), null));
        _client.RemoteAddress = Attacker;
        Assert.False(await _login.ReauthenticateAsync(_store.Get(u.Id), Password, null, default));
    }

    [Fact]
    public async Task Password_change_check_counts_wrong_passwords_toward_the_network_lock()
    {
        var u = AddUser();
        _client.RemoteAddress = Attacker;
        for (var i = 0; i < 5; i++)
            Assert.Equal(PasswordChangeCheck.InvalidPassword, await _login.VerifyForPasswordChangeAsync(_store.Get(u.Id), "bad-password-x", NewPassword, null, default));
        Assert.Equal(5, _store.Throttle(u.Id, AttackerNet).FailedLogins);
        Assert.NotNull(_store.Throttle(u.Id, AttackerNet).LockedUntil);
        // Locked: even the right password is refused, and sign-in from that network is refused too.
        Assert.Equal(PasswordChangeCheck.InvalidPassword, await _login.VerifyForPasswordChangeAsync(_store.Get(u.Id), Password, NewPassword, null, default));
        Assert.Equal(LoginStatus.InvalidCredentials, await LoginFromAsync(Attacker, Password));
        _client.RemoteAddress = Home;
        Assert.Equal(PasswordChangeCheck.Ok, await _login.VerifyForPasswordChangeAsync(_store.Get(u.Id), Password, NewPassword, null, default));
    }

    [Fact]
    public async Task Password_change_check_needs_a_fresh_code_when_mfa_is_on()
    {
        var secret = Totp.NewSecret();
        var u = AddUser(totp: secret);
        _client.RemoteAddress = Home;
        var code = Totp.Compute(secret, Totp.StepAt(_clock.GetUtcNow()));
        // A missing code is not a failure (like MfaRequired at sign-in); a wrong or replayed code is.
        Assert.Equal(PasswordChangeCheck.InvalidCode, await _login.VerifyForPasswordChangeAsync(_store.Get(u.Id), Password, NewPassword, null, default));
        Assert.Equal(0, _store.Get(u.Id).FailedLogins);
        Assert.Equal(PasswordChangeCheck.InvalidPassword, await _login.VerifyForPasswordChangeAsync(_store.Get(u.Id), "bad-password-x", NewPassword, code, default));
        Assert.Equal(PasswordChangeCheck.InvalidCode, await _login.VerifyForPasswordChangeAsync(_store.Get(u.Id), Password, NewPassword, "000000", default));
        Assert.Equal(PasswordChangeCheck.Ok, await _login.VerifyForPasswordChangeAsync(_store.Get(u.Id), Password, NewPassword, code, default));
        Assert.Equal(PasswordChangeCheck.InvalidCode, await _login.VerifyForPasswordChangeAsync(_store.Get(u.Id), Password, NewPassword, code, default));
        Assert.Equal(3, _store.Get(u.Id).FailedLogins);
    }

    private Task<PasswordChangeCheck> CheckChangeAsync(UserRecord user, IPAddress from, string current, string? next = NewPassword, string? code = null)
    {
        _client.RemoteAddress = from;
        return _login.VerifyForPasswordChangeAsync(_store.Get(user.Id), current, next, code, default);
    }

    [Fact]
    public async Task Password_change_check_applies_the_account_soft_limit_like_sign_in()
    {
        var u = AddUser();
        Assert.Equal(LoginStatus.Success, await LoginFromAsync(Home, Password));
        await FailFromManyNetworksAsync(LockoutPolicy.AccountSoftLimit);
        Assert.True(_store.Get(u.Id).IsLockedAt(_clock.GetUtcNow()));

        // A network that already failed and is not known (a stolen cookie used from it): refused unevaluated, even with the
        // right password, and not counted.
        var attacking = IPAddress.Parse("100.64.0.9");
        Assert.Equal(PasswordChangeCheck.InvalidPassword, await CheckChangeAsync(u, attacking, Password));
        Assert.Equal(PasswordChangeCheck.InvalidPassword, await CheckChangeAsync(u, attacking, "bad-password-x"));
        Assert.Equal(4, _store.Throttle(u.Id, LoginNetwork.Of(attacking)).FailedLogins);
        Assert.Null(_store.Throttle(u.Id, LoginNetwork.Of(attacking)).LockedUntil);

        // A fresh network gets one evaluated guess per window, as at sign-in; then it is refused like the attackers.
        Assert.Equal(PasswordChangeCheck.InvalidPassword, await CheckChangeAsync(u, Travel, "bad-password-x"));
        Assert.Equal(1, _store.Throttle(u.Id, LoginNetwork.Of(Travel)).FailedLogins);
        for (var i = 0; i < 10; i++)
        {
            Assert.Equal(PasswordChangeCheck.InvalidPassword, await CheckChangeAsync(u, Travel, i == 9 ? Password : "bad-password-" + i));
            _clock.Advance(TimeSpan.FromMinutes(30));
        }

        Assert.Equal(1, _store.Throttle(u.Id, LoginNetwork.Of(Travel)).FailedLogins);
        // The user's own known network is evaluated.
        Assert.Equal(PasswordChangeCheck.Ok, await CheckChangeAsync(u, Home, Password));
    }

    [Fact]
    public async Task Password_change_check_while_restricted_needs_the_code_before_saying_anything_about_the_password()
    {
        var secret = Totp.NewSecret();
        var u = AddUser(totp: secret);
        await FailFromManyNetworksAsync(LockoutPolicy.AccountSoftLimit);
        Assert.Equal(PasswordChangeCheck.InvalidPassword, await CheckChangeAsync(u, Travel, "bad-password-x"));

        var step = Totp.StepAt(_clock.GetUtcNow());
        // No code: refused unevaluated. Right password, wrong code: the wrong-password answer, counted.
        Assert.Equal(PasswordChangeCheck.InvalidPassword, await CheckChangeAsync(u, Travel, Password));
        Assert.Equal(PasswordChangeCheck.InvalidPassword, await CheckChangeAsync(u, Travel, Password, code: Totp.Compute(secret, step + 5)));
        Assert.Equal(2, _store.Throttle(u.Id, LoginNetwork.Of(Travel)).FailedLogins);
        // A weak new password is only reported once both factors checked out.
        Assert.Equal(PasswordChangeCheck.InvalidPassword, await CheckChangeAsync(u, Travel, Password, "short", Totp.Compute(secret, step + 5)));
        Assert.Equal(PasswordChangeCheck.WeakPassword, await CheckChangeAsync(u, Travel, Password, "short", Totp.Compute(secret, step)));
        Assert.Equal(PasswordChangeCheck.Ok, await CheckChangeAsync(u, Travel, Password, code: Totp.Compute(secret, step + 1)));
    }

    [Fact]
    public async Task Password_change_check_reports_a_weak_new_password_without_using_up_the_code()
    {
        var secret = Totp.NewSecret();
        var u = AddUser(totp: secret);
        var code = Totp.Compute(secret, Totp.StepAt(_clock.GetUtcNow()));

        // A wrong current password is still a counted failure whatever the new password is.
        Assert.Equal(PasswordChangeCheck.InvalidPassword, await CheckChangeAsync(u, Home, "bad-password-x", "short", code));
        Assert.Equal(1, _store.Get(u.Id).FailedLogins);

        foreach (var weak in new[] { "short", Password, new string('x', PasswordService.MaxLength + 1) })
            Assert.Equal(PasswordChangeCheck.WeakPassword, await CheckChangeAsync(u, Home, Password, weak, code));
        Assert.Null(_store.Get(u.Id).TotpLastStep);
        Assert.Equal(1, _store.Get(u.Id).FailedLogins);
        // The same code still works for the corrected request.
        Assert.Equal(PasswordChangeCheck.Ok, await CheckChangeAsync(u, Home, Password, code: code));
    }

    private sealed class FakeClient : ILoginClientAddress
    {
        public IPAddress? RemoteAddress { get; set; }
    }

    /// <summary>In-memory IUserStore with the same semantics as the MySQL store for the login paths.</summary>
    private sealed class FakeUserStore : IUserStore
    {
        private readonly Dictionary<long, UserRecord> _users = [];
        private readonly Dictionary<long, DateTimeOffset> _lastFailure = [];
        private readonly Dictionary<(long UserId, string Network), LoginThrottle> _throttles = [];
        public long NextId => _users.Count + 1;

        public UserRecord Add(UserRecord u)
        {
            _users[u.Id] = u;
            return u;
        }

        public UserRecord Get(long id) => _users[id];
        public void Replace(UserRecord u) => _users[u.Id] = u;
        public LoginThrottle Throttle(long id, string network) => _throttles.GetValueOrDefault((id, network)) ?? LoginThrottle.None;
        public void SetThrottle(long id, string network, LoginThrottle t) => _throttles[(id, network)] = t;
        public IEnumerable<(long UserId, string Network)> ThrottleKeys => _throttles.Keys;

        public Task<UserRecord?> FindByIdAsync(long id, CancellationToken ct) => Task.FromResult(_users.GetValueOrDefault(id));

        public Task<UserRecord?> FindByNameAsync(string userName, CancellationToken ct) =>
            Task.FromResult(_users.Values.FirstOrDefault(u => string.Equals(u.UserName, userName, StringComparison.OrdinalIgnoreCase)));

        public Task<IReadOnlyList<UserRecord>> ListAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<UserRecord>>(_users.Values.ToList());

        public Task<long?> CreateAsync(string userName, string passwordHash, IReadOnlyCollection<Role> roles, DateTimeOffset now, CancellationToken ct,
            bool mustChangePassword = false) =>
            throw new NotSupportedException();

        public Task<bool> AnyOwnerAsync(CancellationToken ct) => Task.FromResult(_users.Values.Any(u => u.Roles.Contains(Role.Owner)));

        public Task<LoginThrottle> GetLoginThrottleAsync(long id, string network, CancellationToken ct) => Task.FromResult(Throttle(id, network));

        public Task<LoginFailureCounts> RecordLoginFailureAsync(long id, string network, DateTimeOffset now, CancellationToken ct)
        {
            var windowStart = now - LockoutPolicy.FailureWindow;
            var accountStale = !_lastFailure.TryGetValue(id, out var last) || last < windowStart;
            _users[id] = _users[id] with { FailedLogins = accountStale ? 1 : _users[id].FailedLogins + 1 };
            _lastFailure[id] = now;

            var t = Throttle(id, network);
            var networkStale = t.LastFailureAt is not { } lf || lf < windowStart;
            t = t with { FailedLogins = networkStale ? 1 : t.FailedLogins + 1, LastFailureAt = now };
            _throttles[(id, network)] = t;
            return Task.FromResult(new LoginFailureCounts(t.FailedLogins, _users[id].FailedLogins));
        }

        public Task LockNetworkAsync(long id, string network, DateTimeOffset until, CancellationToken ct)
        {
            _throttles[(id, network)] = Throttle(id, network) with { LockedUntil = until };
            return Task.CompletedTask;
        }

        public Task LockAsync(long id, DateTimeOffset until, CancellationToken ct)
        {
            _users[id] = _users[id] with { LockedUntil = until };
            return Task.CompletedTask;
        }

        public Task RecordSuccessfulLoginAsync(long id, string network, DateTimeOffset now, string? newPasswordHash, CancellationToken ct)
        {
            _users[id] = _users[id] with
            {
                FailedLogins = 0,
                LockedUntil = null,
                LastLoginAt = now,
                PasswordHash = newPasswordHash ?? _users[id].PasswordHash,
            };
            _throttles[(id, network)] = Throttle(id, network) with { FailedLogins = 0, LockedUntil = null, LastSuccessAt = now };
            return Task.CompletedTask;
        }

        public Task<bool> TryConsumeTotpStepAsync(long id, long step, CancellationToken ct)
        {
            if (_users[id].TotpLastStep is { } last && last >= step) return Task.FromResult(false);
            _users[id] = _users[id] with { TotpLastStep = step };
            return Task.FromResult(true);
        }

        public Task SetPendingTotpAsync(long id, string protectedSecret, CancellationToken ct) => throw new NotSupportedException();
        public Task EnableTotpAsync(long id, string protectedSecret, long usedStep, string newSecurityStamp, CancellationToken ct) => throw new NotSupportedException();
        public Task DisableTotpAsync(long id, string newSecurityStamp, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> RotateSecurityStampAsync(long id, string expectedStamp, string newSecurityStamp, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<bool> ChangeOwnPasswordAsync(long id, string expectedPasswordHash, string expectedSecurityStamp, string newPasswordHash,
            string newSecurityStamp, DateTimeOffset now, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<UserUpdateResult> UpdateAsync(long id, UserChange change, long? actingUserId, DateTimeOffset now, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<bool> BootstrapOwnerAsync(string userName, string passwordHash, DateTimeOffset now, CancellationToken ct) =>
            throw new NotSupportedException();
    }
}
