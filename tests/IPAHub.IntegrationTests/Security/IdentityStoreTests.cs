using Dapper;
using IPAHub.Domain;
using IPAHub.Host.Security;
using IPAHub.Infrastructure.Identity;
using IPAHub.IntegrationTests.Infrastructure;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace IPAHub.IntegrationTests.Security;

public sealed class IdentityStoreTests(MySqlFixture db) : IClassFixture<MySqlFixture>
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    [MySqlFact]
    public async Task Users_round_trip_with_roles_and_unique_case_insensitive_names()
    {
        var store = new UserStore(db.Db);
        var id = await store.CreateAsync("store-a", "hash", [Role.Operator, Role.Auditor], Now, default);
        Assert.NotNull(id);
        Assert.Null(await store.CreateAsync("STORE-A", "hash", [], Now, default));

        var u = (await store.FindByNameAsync("Store-A", default))!;
        Assert.Equal(id, u.Id);
        Assert.Equal([Role.Operator, Role.Auditor], u.Roles);
        Assert.Equal(32, u.SecurityStamp.Length);
        Assert.False(u.MfaEnabled);
        Assert.Equal(Now, u.CreatedAt);
        Assert.Contains(await store.ListAsync(default), x => x.Id == id);
    }

    [MySqlFact]
    public async Task Security_stamp_rotation_is_compare_and_swap()
    {
        var store = new UserStore(db.Db);
        var id = (await store.CreateAsync("store-stamp-cas", "hash", [Role.Operator], Now, default))!.Value;
        var stamp = (await store.FindByIdAsync(id, default))!.SecurityStamp;

        // A stale stamp (an already-ended session signing out) must not end sessions issued after it.
        Assert.False(await store.RotateSecurityStampAsync(id, "stale-stamp", UserStore.NewSecurityStamp(), default));
        Assert.Equal(stamp, (await store.FindByIdAsync(id, default))!.SecurityStamp);

        var next = UserStore.NewSecurityStamp();
        Assert.True(await store.RotateSecurityStampAsync(id, stamp, next, default));
        Assert.Equal(next, (await store.FindByIdAsync(id, default))!.SecurityStamp);
        Assert.False(await store.RotateSecurityStampAsync(id, stamp, UserStore.NewSecurityStamp(), default));
        Assert.False(await store.RotateSecurityStampAsync(999_999_999, next, UserStore.NewSecurityStamp(), default));
    }

    [MySqlFact]
    public async Task Disabling_totp_clears_every_mfa_column_and_rotates_the_stamp()
    {
        var store = new UserStore(db.Db);
        var id = (await store.CreateAsync("store-mfa-reset", "hash", [Role.Operator], Now, default))!.Value;
        var before = (await store.FindByIdAsync(id, default))!;
        await store.EnableTotpAsync(id, "protected-secret", 42, UserStore.NewSecurityStamp(), default);
        await store.SetPendingTotpAsync(id, "protected-pending", default);

        await store.DisableTotpAsync(id, UserStore.NewSecurityStamp(), default);
        var after = (await store.FindByIdAsync(id, default))!;
        Assert.False(after.MfaEnabled);
        Assert.Null(after.TotpSecret);
        Assert.Null(after.TotpPendingSecret);
        Assert.Null(after.TotpLastStep);
        Assert.NotEqual(before.SecurityStamp, after.SecurityStamp);
        // Whoever re-arms it set Admin:InitialPassword themselves.
        Assert.False(after.MustChangePassword);
    }

    [MySqlFact]
    public async Task Failures_are_counted_per_network_and_account_and_success_clears_only_its_network()
    {
        var store = new UserStore(db.Db);
        var id = (await store.CreateAsync("store-lock", "hash", [], Now, default))!.Value;
        const string a = "198.51.100.0/24", b = "2001:db8::/64";
        Assert.Equal(LoginThrottle.None, await store.GetLoginThrottleAsync(id, a, default));

        Assert.Equal(new LoginFailureCounts(1, 1), await store.RecordLoginFailureAsync(id, a, Now, default));
        Assert.Equal(new LoginFailureCounts(2, 2), await store.RecordLoginFailureAsync(id, a, Now.AddSeconds(1), default));
        Assert.Equal(new LoginFailureCounts(1, 3), await store.RecordLoginFailureAsync(id, b, Now.AddSeconds(2), default));

        await store.LockNetworkAsync(id, a, Now.AddMinutes(15), default);
        await store.LockAsync(id, Now.AddHours(24), default);
        var ta = await store.GetLoginThrottleAsync(id, a, default);
        Assert.Equal(2, ta.FailedLogins);
        Assert.Equal(Now.AddMinutes(15), ta.LockedUntil);
        Assert.Equal(Now.AddSeconds(1), ta.LastFailureAt);
        Assert.True(ta.IsLockedAt(Now));
        var locked = (await store.FindByIdAsync(id, default))!;
        Assert.Equal(3, locked.FailedLogins);
        Assert.True(locked.IsLockedAt(Now));

        await store.RecordSuccessfulLoginAsync(id, b, Now.AddHours(1), "new-hash", default);
        var after = (await store.FindByIdAsync(id, default))!;
        Assert.Equal(0, after.FailedLogins);
        Assert.Null(after.LockedUntil);
        Assert.Equal(Now.AddHours(1), after.LastLoginAt);
        Assert.Equal("new-hash", after.PasswordHash);
        var tb = await store.GetLoginThrottleAsync(id, b, default);
        Assert.Equal(0, tb.FailedLogins);
        Assert.Equal(Now.AddHours(1), tb.LastSuccessAt);
        Assert.True(tb.IsKnownAt(Now.AddHours(2)));
        // The other network keeps its lock.
        Assert.Equal(Now.AddMinutes(15), (await store.GetLoginThrottleAsync(id, a, default)).LockedUntil);

        // A first sign-in from a network creates a known row.
        await store.RecordSuccessfulLoginAsync(id, "192.0.2.0/24", Now.AddHours(2), null, default);
        Assert.Equal(Now.AddHours(2), (await store.GetLoginThrottleAsync(id, "192.0.2.0/24", default)).LastSuccessAt);
        Assert.Equal("new-hash", (await store.FindByIdAsync(id, default))!.PasswordHash);
    }

    [MySqlFact]
    public async Task Failure_counters_restart_after_the_window_and_idle_rows_are_pruned()
    {
        var store = new UserStore(db.Db);
        var id = (await store.CreateAsync("store-decay", "hash", [], Now, default))!.Value;
        const string a = "198.51.100.0/24", old = "203.0.113.0/24";
        await store.RecordLoginFailureAsync(id, old, Now, default);
        for (var i = 0; i < 3; i++) await store.RecordLoginFailureAsync(id, a, Now.AddMinutes(i), default);
        var t = Now.AddMinutes(2) + LockoutPolicy.FailureWindow + TimeSpan.FromSeconds(1);
        Assert.Equal(new LoginFailureCounts(1, 1), await store.RecordLoginFailureAsync(id, a, t, default));

        // 'old' has been idle for longer than the retention period and is not locked: the next write prunes it.
        var later = Now + LockoutPolicy.KnownNetworkRetention + TimeSpan.FromDays(1);
        await store.RecordLoginFailureAsync(id, a, later, default);
        Assert.Equal(LoginThrottle.None, await store.GetLoginThrottleAsync(id, old, default));
        Assert.Equal(1, (await store.GetLoginThrottleAsync(id, a, default)).FailedLogins);
    }

    [MySqlFact]
    public async Task Owner_password_reset_clears_every_sign_in_lock()
    {
        var store = new UserStore(db.Db);
        var id = (await store.CreateAsync("store-reset-locks", "hash", [Role.Operator], Now, default))!.Value;
        const string a = "198.51.100.0/24";
        await store.RecordLoginFailureAsync(id, a, Now, default);
        await store.LockNetworkAsync(id, a, Now.AddHours(24), default);
        await store.LockAsync(id, Now.AddHours(24), default);

        Assert.Equal(UserUpdateStatus.Updated, (await store.UpdateAsync(id, new UserChange(null, null, "reset-hash"), null, Now, default)).Status);
        var u = (await store.FindByIdAsync(id, default))!;
        Assert.Equal(0, u.FailedLogins);
        Assert.Null(u.LockedUntil);
        var t = await store.GetLoginThrottleAsync(id, a, default);
        Assert.Equal(0, t.FailedLogins);
        Assert.Null(t.LockedUntil);
        // The account counter restarts too.
        Assert.Equal(new LoginFailureCounts(1, 1), await store.RecordLoginFailureAsync(id, a, Now.AddMinutes(1), default));
    }

    [MySqlFact]
    public async Task Must_change_password_is_set_by_create_and_other_users_resets_and_cleared_by_the_own_change()
    {
        var store = new UserStore(db.Db);
        var plain = (await store.CreateAsync("store-mcp-plain", "hash", [Role.Operator], Now, default))!.Value;
        Assert.False((await store.FindByIdAsync(plain, default))!.MustChangePassword);
        var id = (await store.CreateAsync("store-mcp", "hash-0", [Role.Operator], Now, default, mustChangePassword: true))!.Value;
        Assert.True((await store.FindByIdAsync(id, default))!.MustChangePassword);

        // Changing roles leaves the flag alone; a reset stores what the caller decided (another user's reset: true).
        await store.UpdateAsync(id, new UserChange([Role.Auditor], null, null, MustChangePassword: false), null, Now, default);
        Assert.True((await store.FindByIdAsync(id, default))!.MustChangePassword);
        await store.UpdateAsync(id, new UserChange(null, null, "hash-1", MustChangePassword: false), id, Now, default);
        Assert.False((await store.FindByIdAsync(id, default))!.MustChangePassword);
        await store.UpdateAsync(id, new UserChange(null, null, "hash-2", MustChangePassword: true), plain, Now, default);
        var reset = (await store.FindByIdAsync(id, default))!;
        Assert.True(reset.MustChangePassword);
        Assert.True(Assert.Single(await store.ListAsync(default), u => u.Id == id).MustChangePassword);

        // The own change is compare-and-swap on the hash, rotates the stamp and clears the flag and every lock.
        const string net = "198.51.100.0/24";
        await store.RecordLoginFailureAsync(id, net, Now, default);
        await store.LockNetworkAsync(id, net, Now.AddHours(1), default);
        await store.LockAsync(id, Now.AddHours(1), default);
        var stamp = UserStore.NewSecurityStamp();
        var sessionStamp = (await store.FindByIdAsync(id, default))!.SecurityStamp;
        Assert.False(await store.ChangeOwnPasswordAsync(id, "stale-hash", sessionStamp, "hash-3", stamp, Now, default));
        // Bound to the calling session's stamp: a session revoked by a rotation cannot change the password.
        Assert.False(await store.ChangeOwnPasswordAsync(id, "hash-2", "revoked-session-stamp", "hash-3", stamp, Now, default));
        // Nor can a disabled user's session.
        await store.UpdateAsync(id, new UserChange(null, true, null), null, Now, default);
        var disabledStamp = (await store.FindByIdAsync(id, default))!.SecurityStamp;
        Assert.False(await store.ChangeOwnPasswordAsync(id, "hash-2", disabledStamp, "hash-3", stamp, Now, default));
        await store.UpdateAsync(id, new UserChange(null, false, null), null, Now, default);
        Assert.Equal("hash-2", (await store.FindByIdAsync(id, default))!.PasswordHash);
        sessionStamp = (await store.FindByIdAsync(id, default))!.SecurityStamp;
        Assert.True(await store.ChangeOwnPasswordAsync(id, "hash-2", sessionStamp, "hash-3", stamp, Now, default));
        var changed = (await store.FindByIdAsync(id, default))!;
        Assert.Equal("hash-3", changed.PasswordHash);
        Assert.Equal(stamp, changed.SecurityStamp);
        Assert.False(changed.MustChangePassword);
        Assert.Equal(0, changed.FailedLogins);
        Assert.Null(changed.LockedUntil);
        var t = await store.GetLoginThrottleAsync(id, net, default);
        Assert.Equal(0, t.FailedLogins);
        Assert.Null(t.LockedUntil);
        Assert.False(await store.ChangeOwnPasswordAsync(id, "hash-2", stamp, "hash-4", UserStore.NewSecurityStamp(), Now, default));
    }

    [MySqlFact]
    public async Task Totp_steps_are_consumed_once_and_only_forward()
    {
        var store = new UserStore(db.Db);
        var id = (await store.CreateAsync("store-totp", "hash", [], Now, default))!.Value;
        await store.SetPendingTotpAsync(id, "cipher", default);
        Assert.Equal("cipher", (await store.FindByIdAsync(id, default))!.TotpPendingSecret);
        await store.EnableTotpAsync(id, "cipher", 100, "a".PadRight(32, 'a'), default);
        var u = (await store.FindByIdAsync(id, default))!;
        Assert.True(u.MfaEnabled);
        Assert.Null(u.TotpPendingSecret);
        Assert.Equal(100, u.TotpLastStep);

        Assert.False(await store.TryConsumeTotpStepAsync(id, 100, default));
        Assert.False(await store.TryConsumeTotpStepAsync(id, 99, default));
        Assert.True(await store.TryConsumeTotpStepAsync(id, 101, default));
        Assert.False(await store.TryConsumeTotpStepAsync(id, 101, default));

        await store.DisableTotpAsync(id, "b".PadRight(32, 'b'), default);
        u = (await store.FindByIdAsync(id, default))!;
        Assert.False(u.MfaEnabled);
        Assert.Null(u.TotpSecret);
        Assert.Null(u.TotpLastStep);
    }

    [MySqlFact]
    public async Task Password_change_and_disable_rotate_the_security_stamp_but_roles_do_not()
    {
        var store = new UserStore(db.Db);
        var id = (await store.CreateAsync("store-stamp", "hash", [Role.Auditor], Now, default))!.Value;
        var s0 = (await store.FindByIdAsync(id, default))!.SecurityStamp;

        var r1 = await store.UpdateAsync(id, new UserChange([Role.Moderator], null, null), null, Now, default);
        Assert.Equal(UserUpdateStatus.Updated, r1.Status);
        Assert.Equal([Role.Moderator], r1.After!.Roles);
        Assert.Equal(s0, r1.After.SecurityStamp);

        var r2 = await store.UpdateAsync(id, new UserChange(null, null, "hash2"), null, Now, default);
        Assert.NotEqual(s0, r2.After!.SecurityStamp);
        Assert.Equal("hash2", r2.After.PasswordHash);

        var r3 = await store.UpdateAsync(id, new UserChange(null, true, null), null, Now, default);
        Assert.True(r3.After!.IsDisabled);
        Assert.NotEqual(r2.After.SecurityStamp, r3.After.SecurityStamp);

        Assert.Equal(UserUpdateStatus.NotFound, (await store.UpdateAsync(long.MaxValue, new UserChange(null, true, null), null, Now, default)).Status);
    }

    [MySqlFact]
    public async Task Api_keys_store_hash_only_and_revoke_and_touch()
    {
        var store = new ApiKeyStore(db.Db);
        var k = ApiKeyFormat.Generate();
        var id = await store.CreateAsync("ci", k.Prefix, k.Hash, ["quota.high", "admin.read"], null, Now.AddDays(30), Now, default);

        await using (var c = await db.Db.OpenAsync(default))
        {
            var stored = await c.QuerySingleAsync<(string KeyHash, string Prefix)>("SELECT KeyHash, Prefix FROM ApiKeys WHERE Id = @id", new { id });
            Assert.Equal(k.Hash, stored.KeyHash);
            Assert.Equal(k.Prefix, stored.Prefix);
            Assert.Equal(0, await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM ApiKeys WHERE KeyHash = @s OR Scopes LIKE @like",
                new { s = k.Secret, like = "%" + k.Secret[^20..] + "%" }));
        }

        var match = (await store.FindByHashAsync(k.Hash, default))!;
        Assert.Equal(["quota.high", "admin.read"], match.Key.Scopes);
        Assert.True(match.Key.IsActiveAt(Now));
        Assert.False(match.Key.IsActiveAt(Now.AddDays(31)));
        Assert.False(match.CreatorDisabledOrDemoted);

        await store.TouchAsync(id, Now, TimeSpan.FromMinutes(5), default);
        await store.TouchAsync(id, Now.AddMinutes(1), TimeSpan.FromMinutes(5), default);
        Assert.Equal(Now, (await store.GetAsync(id, default))!.LastUsedAt);
        await store.TouchAsync(id, Now.AddMinutes(6), TimeSpan.FromMinutes(5), default);
        Assert.Equal(Now.AddMinutes(6), (await store.GetAsync(id, default))!.LastUsedAt);

        Assert.True(await store.RevokeAsync(id, Now, default));
        Assert.False(await store.RevokeAsync(id, Now, default));
        Assert.False((await store.FindByHashAsync(k.Hash, default))!.Key.IsActiveAt(Now));
        Assert.Null(await store.FindByHashAsync(ApiKeyFormat.Hash(k.Secret + "x"), default));
    }

    [MySqlFact]
    public async Task Api_key_of_a_disabled_or_demoted_owner_is_flagged()
    {
        var users = new UserStore(db.Db);
        var uid = (await users.CreateAsync("store-keyowner", "hash", [Role.Owner], Now, default))!.Value;
        var other = (await users.CreateAsync("store-keyowner-2", "hash", [Role.Owner], Now, default))!.Value;
        var store = new ApiKeyStore(db.Db);
        var k = ApiKeyFormat.Generate();
        await store.CreateAsync("owned", k.Prefix, k.Hash, ["admin.operate"], uid, null, Now, default);
        Assert.False((await store.FindByHashAsync(k.Hash, default))!.CreatorDisabledOrDemoted);

        // Demoted (but still enabled): the key stops working.
        await users.UpdateAsync(uid, new UserChange([Role.Auditor], null, null), other, Now, default);
        Assert.True((await store.FindByHashAsync(k.Hash, default))!.CreatorDisabledOrDemoted);
        // Promoted again: the key works again.
        await users.UpdateAsync(uid, new UserChange([Role.Owner], null, null), other, Now, default);
        Assert.False((await store.FindByHashAsync(k.Hash, default))!.CreatorDisabledOrDemoted);

        await users.UpdateAsync(uid, new UserChange(null, true, null), other, Now, default);
        Assert.True((await store.FindByHashAsync(k.Hash, default))!.CreatorDisabledOrDemoted);
    }

    [MySqlFact]
    public async Task Api_key_without_an_owning_user_is_not_flagged()
    {
        var store = new ApiKeyStore(db.Db);
        var k = ApiKeyFormat.Generate();
        await store.CreateAsync("system", k.Prefix, k.Hash, ["admin.read"], null, null, Now, default);
        Assert.False((await store.FindByHashAsync(k.Hash, default))!.CreatorDisabledOrDemoted);
    }
}

/// <summary>Owner bootstrap and last-owner protection need a database with no Owner yet, so they get their own.</summary>
public sealed class OwnerBootstrapTests(MySqlFixture db) : IClassFixture<MySqlFixture>
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    private OwnerBootstrap Bootstrap(string environment, string? password) => new(new UserStore(db.Db), new PasswordService(10_000),
        Options.Create(new AdminBootstrapOptions { InitialPassword = password }), new HostingEnvironment { EnvironmentName = environment },
        TimeProvider.System, NullLogger<OwnerBootstrap>.Instance);

    [MySqlFact]
    public async Task Bootstrap_refuses_weak_config_in_production_is_idempotent_and_the_last_owner_is_protected()
    {
        var store = new UserStore(db.Db);
        Assert.False(await store.AnyOwnerAsync(default));

        await Assert.ThrowsAsync<InvalidOperationException>(() => Bootstrap("Production", null).RunAsync(default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Bootstrap("Production", "short-pw").RunAsync(default));
        await Bootstrap("Development", null).RunAsync(default); // relaxed: skipped with a warning
        Assert.False(await store.AnyOwnerAsync(default));

        await Bootstrap("Production", "a-strong-initial-pass").RunAsync(default);
        await Bootstrap("Production", "a-different-password").RunAsync(default);
        var owners = (await store.ListAsync(default)).Where(u => u.Roles.Contains(Role.Owner)).ToList();
        var owner = Assert.Single(owners);
        Assert.Equal("owner", owner.UserName);
        // The bootstrap owner already holds Admin:InitialPassword, so it is not asked to change it.
        Assert.False(owner.MustChangePassword);
        Assert.Equal(PasswordCheck.Ok, new PasswordService(10_000).Verify(owner.PasswordHash, "a-strong-initial-pass"));

        // The only enabled owner can be neither demoted nor disabled, and cannot disable themselves.
        Assert.Equal(UserUpdateStatus.LastOwner, (await store.UpdateAsync(owner.Id, new UserChange([Role.Operator], null, null), null, Now, default)).Status);
        Assert.Equal(UserUpdateStatus.LastOwner, (await store.UpdateAsync(owner.Id, new UserChange(null, true, null), null, Now, default)).Status);
        Assert.Equal(UserUpdateStatus.SelfDisable, (await store.UpdateAsync(owner.Id, new UserChange(null, true, null), owner.Id, Now, default)).Status);
        Assert.Equal([Role.Owner], (await store.FindByIdAsync(owner.Id, default))!.Roles);

        // With a second owner the first may be demoted.
        var second = (await store.CreateAsync("owner-two", "hash", [Role.Owner], Now, default))!.Value;
        var demoted = await store.UpdateAsync(owner.Id, new UserChange([Role.Operator], null, null), second, Now, default);
        Assert.Equal(UserUpdateStatus.Updated, demoted.Status);
        Assert.Equal(UserUpdateStatus.LastOwner, (await store.UpdateAsync(second, new UserChange([], null, null), null, Now, default)).Status);

        // An Owner still exists, so bootstrap leaves the demoted "owner" account alone.
        await Bootstrap("Production", "a-strong-initial-pass").RunAsync(default);
        Assert.Equal([Role.Operator], (await store.FindByIdAsync(owner.Id, default))!.Roles);
    }
}

/// <summary>The bootstrap re-arm of an existing "owner" account (no Owner left) also turns its MFA off, so a lost
/// authenticator or Data Protection key ring cannot keep the recovered account locked. Own database: needs no Owner.</summary>
public sealed class OwnerBootstrapMfaTests(MySqlFixture db) : IClassFixture<MySqlFixture>
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    [MySqlFact]
    public async Task Re_arming_the_owner_account_turns_its_mfa_off()
    {
        var store = new UserStore(db.Db);
        Assert.False(await store.AnyOwnerAsync(default));
        var id = (await store.CreateAsync("owner", "old-hash", [Role.Operator], Now, default, mustChangePassword: true))!.Value;
        await store.EnableTotpAsync(id, "undecryptable-secret", 7, UserStore.NewSecurityStamp(), default);
        await store.SetPendingTotpAsync(id, "undecryptable-pending", default);
        var before = (await store.FindByIdAsync(id, default))!;
        Assert.True(before.MfaEnabled);

        Assert.True(await store.BootstrapOwnerAsync("owner", "new-hash", Now, default));
        var after = (await store.FindByIdAsync(id, default))!;
        Assert.Equal([Role.Owner, Role.Operator], after.Roles);
        Assert.Equal("new-hash", after.PasswordHash);
        Assert.False(after.MfaEnabled);
        Assert.Null(after.TotpSecret);
        Assert.Null(after.TotpPendingSecret);
        Assert.Null(after.TotpLastStep);
        Assert.NotEqual(before.SecurityStamp, after.SecurityStamp);
        // Whoever re-arms it set Admin:InitialPassword themselves.
        Assert.False(after.MustChangePassword);
    }
}
