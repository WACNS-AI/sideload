using System.Text.Json;
using Dapper;
using IPAHub.Host;
using IPAHub.Infrastructure.Identity;
using IPAHub.IntegrationTests.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace IPAHub.IntegrationTests.Host;

/// <summary>The out-of-band <c>--unlock-user &lt;name&gt;</c> CLI mode of Program.cs.</summary>
public sealed class UnlockUserCommandTests(MySqlFixture db) : IClassFixture<MySqlFixture>
{
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Parse_takes_the_flag_and_its_value_out_of_the_host_arguments()
    {
        var r = UnlockUserCommand.Parse(["--urls", "http://+:8080", "--unlock-user", " owner ", "--environment", "Production"]);
        Assert.True(r.Requested);
        Assert.Equal("owner", r.UserName);
        Assert.Equal(["--urls", "http://+:8080", "--environment", "Production"], r.RemainingArgs);

        var eq = UnlockUserCommand.Parse(["--unlock-user=alice"]);
        Assert.True(eq.Requested);
        Assert.Equal("alice", eq.UserName);
        Assert.Empty(eq.RemainingArgs);
    }

    [Fact]
    public void Parse_reports_a_missing_name_and_ignores_runs_without_the_flag()
    {
        foreach (var args in new[] { new[] { "--unlock-user" }, ["--unlock-user", "--migrate"], ["--unlock-user", "   "], ["--unlock-user="] })
        {
            var r = UnlockUserCommand.Parse(args);
            Assert.True(r.Requested, string.Join(' ', args));
            Assert.Null(r.UserName);
        }

        Assert.Equal(["--migrate"], UnlockUserCommand.Parse(["--unlock-user", "--migrate"]).RemainingArgs);

        var none = UnlockUserCommand.Parse(["--migrate"]);
        Assert.False(none.Requested);
        Assert.Null(none.UserName);
        Assert.Equal(["--migrate"], none.RemainingArgs);
    }

    [MySqlFact]
    public async Task Unlock_clears_the_account_and_every_network_of_that_user_only_and_audits_it()
    {
        var store = new UserStore(db.Db);
        var target = (await store.CreateAsync("unlock-target", "hash", [], Now, default))!.Value;
        var other = (await store.CreateAsync("unlock-other", "hash", [], Now, default))!.Value;
        const string a = "198.51.100.0/24", b = "2001:db8::/64";
        foreach (var id in new[] { target, other })
        {
            for (var i = 0; i < 6; i++) await store.RecordLoginFailureAsync(id, a, Now.AddSeconds(i), default);
            await store.RecordLoginFailureAsync(id, b, Now.AddSeconds(10), default);
            await store.LockNetworkAsync(id, a, Now.AddHours(2), default);
            await store.LockAsync(id, Now.AddHours(24), default);
        }

        var clock = new FakeTimeProvider(Now.AddMinutes(5));
        Assert.Equal(UnlockUserCommand.Unlocked,
            await UnlockUserCommand.RunAsync(db.Db, clock, " UNLOCK-TARGET ", NullLogger.Instance, default));

        var unlocked = (await store.FindByIdAsync(target, default))!;
        Assert.Equal(0, unlocked.FailedLogins);
        Assert.Null(unlocked.LockedUntil);
        Assert.False(unlocked.IsLockedAt(clock.GetUtcNow()));
        Assert.Equal(LoginThrottle.None, await store.GetLoginThrottleAsync(target, a, default));
        Assert.Equal(LoginThrottle.None, await store.GetLoginThrottleAsync(target, b, default));

        await using var c = await db.Db.OpenAsync(default);
        Assert.Null(await c.ExecuteScalarAsync<DateTime?>("SELECT LastFailedLoginAt FROM Users WHERE Id = @target", new { target }));
        Assert.Equal(0, await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM LoginThrottles WHERE UserId = @target", new { target }));

        // The other account keeps its lock and its counters.
        var untouched = (await store.FindByIdAsync(other, default))!;
        Assert.Equal(7, untouched.FailedLogins);
        Assert.True(untouched.IsLockedAt(clock.GetUtcNow()));
        Assert.True((await store.GetLoginThrottleAsync(other, a, default)).IsLockedAt(clock.GetUtcNow()));
        Assert.Equal(2, await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM LoginThrottles WHERE UserId = @other", new { other }));

        var audit = await c.QuerySingleAsync<(string ActorName, long? ActorUserId, string TargetType, string Before, string After, DateTime At)>(
            "SELECT ActorName, ActorUserId, TargetType, CAST(BeforeJson AS CHAR) AS BeforeJson, CAST(AfterJson AS CHAR) AS AfterJson, At " +
            "FROM AuditLogs WHERE Action = @action AND TargetId = @id",
            new { action = UnlockUserCommand.AuditAction, id = target.ToString(System.Globalization.CultureInfo.InvariantCulture) });
        Assert.Equal(UnlockUserCommand.AuditActor, audit.ActorName);
        Assert.Null(audit.ActorUserId);
        Assert.Equal("User", audit.TargetType);
        Assert.Equal(clock.GetUtcNow().UtcDateTime, audit.At);
        using var before = JsonDocument.Parse(audit.Before);
        Assert.Equal(7, before.RootElement.GetProperty("failedLogins").GetInt32());
        Assert.Equal(2, before.RootElement.GetProperty("throttleRows").GetInt32());
        Assert.Equal(1, before.RootElement.GetProperty("lockedNetworks").GetInt32());
        using var after = JsonDocument.Parse(audit.After);
        Assert.Equal(0, after.RootElement.GetProperty("throttleRows").GetInt32());
    }

    [MySqlFact]
    public async Task Unknown_user_changes_nothing_and_exits_non_zero()
    {
        var store = new UserStore(db.Db);
        var id = (await store.CreateAsync("unlock-bystander", "hash", [], Now, default))!.Value;
        await store.RecordLoginFailureAsync(id, "203.0.113.0/24", Now, default);
        await store.LockAsync(id, Now.AddHours(24), default);

        Assert.Equal(UnlockUserCommand.UserNotFound,
            await UnlockUserCommand.RunAsync(db.Db, new FakeTimeProvider(Now), "no-such-user", NullLogger.Instance, default));

        Assert.True((await store.FindByIdAsync(id, default))!.IsLockedAt(Now));
        await using var c = await db.Db.OpenAsync(default);
        Assert.Equal(0, await c.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM AuditLogs WHERE Action = @action AND TargetId = @id",
            new { action = UnlockUserCommand.AuditAction, id = id.ToString(System.Globalization.CultureInfo.InvariantCulture) }));
    }

    [MySqlFact]
    public async Task Program_runs_the_unlock_and_exits_without_starting_the_web_host()
    {
        var store = new UserStore(db.Db);
        var id = (await store.CreateAsync("unlock-cli", "hash", [], Now, default))!.Value;
        await store.LockAsync(id, DateTimeOffset.UtcNow.AddHours(24), default);

        // The real entry point, as "docker compose run ... --unlock-user <name>" calls it. Configuration comes in as
        // command-line switches (no process-wide environment changes); off the test's synchronization context, because
        // the synthesized Main blocks on the async one.
        var storage = Path.Combine(Path.GetTempPath(), "ipahub-unlock-" + Guid.NewGuid().ToString("N")[..8]);
        var entry = typeof(Program).Assembly.EntryPoint!;
        string[] args =
        [
            "--Database:ConnectionString=" + db.ConnectionString, "--Storage:Root=" + storage, "--Worker:Enabled=false",
            "--unlock-user", "unlock-cli",
        ];
        var code = await Task.Run(() => entry.Invoke(null, [args]) switch
        {
            int i => i,
            Task<int> t => t.GetAwaiter().GetResult(),
            var other => throw new InvalidOperationException("Unexpected entry point result " + other),
        });
        Assert.Equal(UnlockUserCommand.Unlocked, code);

        Assert.Null((await store.FindByIdAsync(id, default))!.LockedUntil);
    }
}
