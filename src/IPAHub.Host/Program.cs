using System.Text.Json;
using Dapper;
using IPAHub.Application;
using IPAHub.Host;
using IPAHub.Host.Shared;
using IPAHub.Infrastructure;
using IPAHub.Infrastructure.Persistence;
using Serilog;
using Serilog.Formatting.Compact;

// CLI modes, handled before the web host starts:
//   --healthcheck            probe http://127.0.0.1:8080/health/live, exit 0 if it answers 200 (Docker HEALTHCHECK)
//   --migrate                apply database migrations and exit
//   --unlock-user <name>     clear the sign-in lockout of one account (out of band, audited) and exit; see docs/runbooks.md
if (args.Contains("--healthcheck")) return await HealthProbe.RunAsync();

// Logging never touches the process-wide Serilog Log.Logger: each host owns its logger (AddSerilog with
// preserveStaticLogger), and start-up failures go to a local console logger. Several hosts can therefore run in one
// process (WebApplicationFactory in the integration tests) without freezing or closing each other's logger.
await using var startupLog = new LoggerConfiguration().WriteTo.Console(new CompactJsonFormatter()).CreateLogger();
try
{
    var unlock = UnlockUserCommand.Parse(args);
    if (unlock.Requested && unlock.UserName is null)
    {
        startupLog.Error("Usage: --unlock-user <name> (the user name is missing)");
        return UnlockUserCommand.UsageError;
    }

    var builder = WebApplication.CreateBuilder(unlock.RemainingArgs.Where(a => a != "--migrate").ToArray());
    builder.Services.AddSerilog((services, cfg) => cfg
            .ReadFrom.Configuration(services.GetRequiredService<IConfiguration>())
            .ReadFrom.Services(services)
            .Enrich.FromLogContext()
            // Last enricher: private feed tokens never reach a sink (the request path, the hosting scope, any property).
            .Enrich.With(new PrivateFeedLogRedactor())
            .WriteTo.Console(new CompactJsonFormatter()),
        preserveStaticLogger: true);

    builder.Services.AddIpaHubApplication(builder.Configuration);
    builder.Services.AddIpaHubInfrastructure(builder.Configuration);
    builder.Services.AddIpaHubHost(builder.Configuration, builder.Environment);

    var app = builder.Build();

    // Out-of-band unlock: no migrations, no start-up tasks, no web server. Works while the app container is down.
    if (unlock.Requested)
        return await UnlockUserCommand.RunAsync(app.Services.GetRequiredService<Db>(), TimeProvider.System, unlock.UserName!,
            app.Logger, CancellationToken.None);

    if (args.Contains("--migrate"))
    {
        var applied = await app.Services.GetRequiredService<MigrationRunner>().MigrateAsync(CancellationToken.None);
        app.Logger.LogInformation("Applied {Count} migrations", applied);
        return 0;
    }

    // Migrations (when Database:MigrateOnStart), the database settings layer and the start-up tasks. When the database
    // cannot be reached the configured channels are alerted (the outage probe loop does not run yet), whether or not
    // migrations run here, and the error is rethrown so the process exits.
    await app.StartUpAsync(CancellationToken.None);

    app.UseIpaHubPipeline();
    await app.RunAsync();
    return 0;
}
catch (Exception ex) when (ex is not HostAbortedException)
{
    startupLog.Fatal(ex, "Sideload stopped unexpectedly");
    return 1;
}

public partial class Program;

namespace IPAHub.Host
{
    /// <summary>
    /// <c>--unlock-user &lt;name&gt;</c>: the out-of-band way back in when every administrator is locked out of the
    /// admin UI (for example the only Owner, whose own network is locked and who has no other network to sign in from).
    /// Clears the account-wide counters (<c>Users.FailedLogins</c>, <c>LockedUntil</c>, <c>LastFailedLoginAt</c>) and
    /// deletes every <c>LoginThrottles</c> row of that user (per-network counters and locks), in one transaction with an
    /// audit entry (action <c>user.unlock</c>, actor <c>cli</c>). It changes nothing else: a disabled account stays
    /// disabled, and the password, MFA and sessions are untouched. Whoever can run it already has shell access to the
    /// server and the database password, so it needs no further authentication.
    /// </summary>
    public static class UnlockUserCommand
    {
        public const string Flag = "--unlock-user";
        public const string AuditAction = "user.unlock";
        public const string AuditActor = "cli";

        public const int Unlocked = 0;
        public const int UserNotFound = 1;
        public const int UsageError = 2;

        /// <summary>The parsed flag. <see cref="RemainingArgs"/> are the arguments without the flag and its value, so the
        /// value is never read as a configuration switch.</summary>
        public sealed record Request(bool Requested, string? UserName, string[] RemainingArgs);

        /// <summary>Finds <c>--unlock-user &lt;name&gt;</c> or <c>--unlock-user=&lt;name&gt;</c>. A missing or blank name, or a
        /// name that is another switch (starts with <c>--</c>), gives <see cref="Request.UserName"/> null.</summary>
        public static Request Parse(IReadOnlyList<string> args)
        {
            var rest = new List<string>(args.Count);
            var requested = false;
            string? name = null;
            for (var i = 0; i < args.Count; i++)
            {
                var a = args[i];
                if (a == Flag)
                {
                    requested = true;
                    if (i + 1 < args.Count && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                        name = args[++i];
                    continue;
                }

                if (a.StartsWith(Flag + "=", StringComparison.Ordinal))
                {
                    requested = true;
                    name = a[(Flag.Length + 1)..];
                    continue;
                }

                rest.Add(a);
            }

            name = name?.Trim();
            return new Request(requested, string.IsNullOrEmpty(name) ? null : name, [.. rest]);
        }

        public static async Task<int> RunAsync(Db db, TimeProvider clock, string userName, Microsoft.Extensions.Logging.ILogger log,
            CancellationToken ct)
        {
            var name = userName.Trim();
            var now = clock.GetUtcNow().UtcDateTime;
            await using var c = await db.OpenAsync(ct);
            await using var tx = await c.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, ct);

            // Users first, then LoginThrottles: the lock order of UserStore, so this never deadlocks with a sign-in.
            var user = await c.QuerySingleOrDefaultAsync<UserLockRow>(new CommandDefinition(
                "SELECT Id, FailedLogins, LockedUntil FROM Users WHERE UserName = @name FOR UPDATE", new { name }, tx, cancellationToken: ct));
            if (user is null)
            {
                await tx.RollbackAsync(ct);
                log.LogError("--unlock-user: no user has that name; nothing changed");
                return UserNotFound;
            }

            // LoginThrottles and Users.LastFailedLoginAt arrive with migration 0080; a database not yet migrated lacks them.
            var schema = await c.QuerySingleAsync<SchemaRow>(new CommandDefinition("""
                SELECT
                  (SELECT COUNT(*) FROM information_schema.TABLES WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'LoginThrottles') AS Throttles,
                  (SELECT COUNT(*) FROM information_schema.COLUMNS
                   WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'Users' AND COLUMN_NAME = 'LastFailedLoginAt') AS LastFailedColumn
                """, transaction: tx, cancellationToken: ct));

            await c.ExecuteAsync(new CommandDefinition(schema.LastFailedColumn > 0
                    ? "UPDATE Users SET FailedLogins = 0, LockedUntil = NULL, LastFailedLoginAt = NULL WHERE Id = @id"
                    : "UPDATE Users SET FailedLogins = 0, LockedUntil = NULL WHERE Id = @id",
                new { id = user.Id }, tx, cancellationToken: ct));

            var throttleRows = 0;
            var lockedNetworks = 0;
            if (schema.Throttles > 0)
            {
                lockedNetworks = await c.ExecuteScalarAsync<int>(new CommandDefinition(
                    "SELECT COUNT(*) FROM LoginThrottles WHERE UserId = @id AND LockedUntil > @now",
                    new { id = user.Id, now }, tx, cancellationToken: ct));
                throttleRows = await c.ExecuteAsync(new CommandDefinition(
                    "DELETE FROM LoginThrottles WHERE UserId = @id", new { id = user.Id }, tx, cancellationToken: ct));
            }

            var id = user.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
            await c.ExecuteAsync(new CommandDefinition("""
                INSERT INTO AuditLogs (At, ActorUserId, ActorName, Action, TargetType, TargetId, Reason, BeforeJson, AfterJson, CorrelationId)
                VALUES (@now, NULL, @actor, @action, 'User', @id, @reason, @before, @after, NULL)
                """, new
            {
                now,
                actor = AuditActor,
                action = AuditAction,
                id,
                reason = "Out-of-band sign-in unlock from the server command line (" + Flag + ")",
                before = JsonSerializer.Serialize(new
                {
                    failedLogins = user.FailedLogins,
                    lockedUntil = user.LockedUntil is { } until ? DateTime.SpecifyKind(until, DateTimeKind.Utc) : (DateTime?)null,
                    throttleRows,
                    lockedNetworks,
                }),
                after = JsonSerializer.Serialize(new { failedLogins = 0, lockedUntil = (DateTime?)null, throttleRows = 0, lockedNetworks = 0 }),
            }, tx, cancellationToken: ct));

            await tx.CommitAsync(ct);
            log.LogInformation("--unlock-user: unlocked user {UserId}; cleared {ThrottleRows} sign-in throttle rows ({LockedNetworks} locked networks)",
                user.Id, throttleRows, lockedNetworks);
            return Unlocked;
        }

        private sealed class UserLockRow
        {
            public long Id { get; set; }
            public int FailedLogins { get; set; }
            public DateTime? LockedUntil { get; set; }
        }

        private sealed class SchemaRow
        {
            public long Throttles { get; set; }
            public long LastFailedColumn { get; set; }
        }
    }
}
