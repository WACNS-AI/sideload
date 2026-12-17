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
    public async Task Failures_lock_and_success_resets()
    {
        var store = new UserStore(db.Db);
        var id = (await store.CreateAsync("store-lock", "hash", [], Now, default))!.Value;
        Assert.Equal(1, await store.IncrementFailedLoginsAsync(id, default));
        Assert.Equal(2, await store.IncrementFailedLoginsAsync(id, default));
        await store.LockAsync(id, Now.AddMinutes(15), default);
        var locked = (await store.FindByIdAsync(id, default))!;
        Assert.Equal(Now.AddMinutes(15), locked.LockedUntil);
        Assert.True(locked.IsLockedAt(Now));

        await store.RecordSuccessfulLoginAsync(id, Now.AddHours(1), "new-hash", default);
        var after = (await store.FindByIdAsync(id, default))!;
        Assert.Equal(0, after.FailedLogins);
        Assert.Null(after.LockedUntil);
        Assert.Equal(Now.AddHours(1), after.LastLoginAt);
        Assert.Equal("new-hash", after.PasswordHash);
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
        Assert.False(match.OwnerDisabled);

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
    public async Task Api_key_of_a_disabled_owner_is_flagged()
    {
        var users = new UserStore(db.Db);
        var uid = (await users.CreateAsync("store-keyowner", "hash", [Role.Operator], Now, default))!.Value;
        var store = new ApiKeyStore(db.Db);
        var k = ApiKeyFormat.Generate();
        await store.CreateAsync("owned", k.Prefix, k.Hash, ["admin.operate"], uid, null, Now, default);
        Assert.False((await store.FindByHashAsync(k.Hash, default))!.OwnerDisabled);
        await users.UpdateAsync(uid, new UserChange(null, true, null), null, Now, default);
        Assert.True((await store.FindByHashAsync(k.Hash, default))!.OwnerDisabled);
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
