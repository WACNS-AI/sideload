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
}

public sealed class LoginServiceTests
{
    private const string Password = "a-long-test-password";
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 1, 12, 0, 10, TimeSpan.Zero));
    private readonly PasswordService _passwords = new(iterations: 10_000);
    private readonly TotpSecretProtector _protector = new(new EphemeralDataProtectionProvider());
    private readonly FakeUserStore _store = new();
    private readonly LoginService _login;

    public LoginServiceTests()
    {
        _login = new LoginService(_store, _passwords, _protector, _clock, NullLogger<LoginService>.Instance);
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

    [Fact]
    public async Task Correct_password_signs_in_and_resets_failures()
    {
        var u = AddUser();
        Assert.Equal(LoginStatus.InvalidCredentials, (await _login.LoginAsync("alice", "wrong-password!", null, default)).Status);
        Assert.Equal(1, _store.Get(u.Id).FailedLogins);
        var ok = await _login.LoginAsync(" alice ", Password, null, default);
        Assert.Equal(LoginStatus.Success, ok.Status);
        Assert.Equal(0, _store.Get(u.Id).FailedLogins);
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
    }

    [Fact]
    public async Task Lockout_progression_is_exponential_and_refuses_the_right_password_while_locked()
    {
        var u = AddUser();
        for (var i = 0; i < 4; i++) await _login.LoginAsync("alice", "bad-password-x", null, default);
        Assert.Null(_store.Get(u.Id).LockedUntil);
        await _login.LoginAsync("alice", "bad-password-x", null, default);
        Assert.Equal(_clock.GetUtcNow() + TimeSpan.FromMinutes(15), _store.Get(u.Id).LockedUntil);

        // Locked: even the right password fails, and the attempt is not counted.
        Assert.Equal(LoginStatus.InvalidCredentials, (await _login.LoginAsync("alice", Password, null, default)).Status);
        Assert.Equal(5, _store.Get(u.Id).FailedLogins);

        // After the lock expires another failure locks for twice as long.
        _clock.Advance(TimeSpan.FromMinutes(15) + TimeSpan.FromSeconds(1));
        await _login.LoginAsync("alice", "bad-password-x", null, default);
        Assert.Equal(_clock.GetUtcNow() + TimeSpan.FromMinutes(30), _store.Get(u.Id).LockedUntil);

        _clock.Advance(TimeSpan.FromMinutes(31));
        Assert.Equal(LoginStatus.Success, (await _login.LoginAsync("alice", Password, null, default)).Status);
        Assert.Equal(0, _store.Get(u.Id).FailedLogins);
        Assert.Null(_store.Get(u.Id).LockedUntil);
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

    /// <summary>In-memory IUserStore with the same semantics as the MySQL store for the login paths.</summary>
    private sealed class FakeUserStore : IUserStore
    {
        private readonly Dictionary<long, UserRecord> _users = [];
        public long NextId => _users.Count + 1;

        public UserRecord Add(UserRecord u)
        {
            _users[u.Id] = u;
            return u;
        }

        public UserRecord Get(long id) => _users[id];
        public void Replace(UserRecord u) => _users[u.Id] = u;

        public Task<UserRecord?> FindByIdAsync(long id, CancellationToken ct) => Task.FromResult(_users.GetValueOrDefault(id));

        public Task<UserRecord?> FindByNameAsync(string userName, CancellationToken ct) =>
            Task.FromResult(_users.Values.FirstOrDefault(u => string.Equals(u.UserName, userName, StringComparison.OrdinalIgnoreCase)));

        public Task<IReadOnlyList<UserRecord>> ListAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<UserRecord>>(_users.Values.ToList());

        public Task<long?> CreateAsync(string userName, string passwordHash, IReadOnlyCollection<Role> roles, DateTimeOffset now, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<bool> AnyOwnerAsync(CancellationToken ct) => Task.FromResult(_users.Values.Any(u => u.Roles.Contains(Role.Owner)));

        public Task<int> IncrementFailedLoginsAsync(long id, CancellationToken ct)
        {
            var u = _users[id] with { FailedLogins = _users[id].FailedLogins + 1 };
            _users[id] = u;
            return Task.FromResult(u.FailedLogins);
        }

        public Task LockAsync(long id, DateTimeOffset until, CancellationToken ct)
        {
            _users[id] = _users[id] with { LockedUntil = until };
            return Task.CompletedTask;
        }

        public Task RecordSuccessfulLoginAsync(long id, DateTimeOffset now, string? newPasswordHash, CancellationToken ct)
        {
            _users[id] = _users[id] with
            {
                FailedLogins = 0,
                LockedUntil = null,
                LastLoginAt = now,
                PasswordHash = newPasswordHash ?? _users[id].PasswordHash,
            };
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

        public Task<UserUpdateResult> UpdateAsync(long id, UserChange change, long? actingUserId, DateTimeOffset now, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<bool> BootstrapOwnerAsync(string userName, string passwordHash, DateTimeOffset now, CancellationToken ct) =>
            throw new NotSupportedException();
    }
}
