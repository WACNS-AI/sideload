using Dapper;
using IPAHub.Infrastructure.Persistence;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MySqlConnector;

namespace IPAHub.IntegrationTests.Infrastructure;

/// <summary>
/// A throwaway, migrated database per test class. Needs a server-level connection string in IPAHUB_TEST_MYSQL
/// (CI sets it to its MySQL service). The database name prefix comes from IPAHUB_TEST_DB_PREFIX (default
/// "ipahub_test_"), for servers whose test user may only create databases with a given prefix.
/// </summary>
public sealed class MySqlFixture : IAsyncLifetime
{
    public static string? ServerConnectionString => Environment.GetEnvironmentVariable("IPAHUB_TEST_MYSQL");
    public static bool Available => !string.IsNullOrWhiteSpace(ServerConnectionString);

    public string DatabaseName { get; } =
        (Environment.GetEnvironmentVariable("IPAHUB_TEST_DB_PREFIX") ?? "ipahub_test_") + Guid.NewGuid().ToString("N")[..12];

    public string ConnectionString { get; private set; } = "";
    public Db Db { get; private set; } = null!;

    private Db? _migrator;

    public async Task InitializeAsync()
    {
        if (!Available) return;
        await using (var c = new MySqlConnection(ServerConnectionString))
        {
            await c.OpenAsync();
            await c.ExecuteAsync($"CREATE DATABASE `{DatabaseName}` CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci");
        }

        ConnectionString = new MySqlConnectionStringBuilder(ServerConnectionString!) { Database = DatabaseName }.ConnectionString;
        Db = new Db(Options.Create(new DatabaseOptions { ConnectionString = ConnectionString }));
        // The migration lock is server-wide (GET_LOCK waits up to 300 s), so test databases created at the same time,
        // also by other test runs against the same server, migrate one after another. Wait for the lock instead of
        // failing on the default command timeout.
        _migrator = new Db(Options.Create(new DatabaseOptions { ConnectionString = ConnectionString, CommandTimeoutSeconds = 600 }));
        await new MigrationRunner(_migrator, NullLogger<MigrationRunner>.Instance).MigrateAsync(CancellationToken.None);
    }

    public async Task DisposeAsync()
    {
        if (!Available) return;
        // Idle pooled connections to this database would otherwise stay open for minutes after the class finished
        // (one pool per connection string; hosts built on this fixture share Db's). Many classes, and other test runs
        // against the same server, can then exhaust max_connections.
        foreach (var cs in new[] { Db?.ConnectionString, _migrator?.ConnectionString, ConnectionString })
            if (!string.IsNullOrEmpty(cs))
            {
                await using var pooled = new MySqlConnection(cs);
                await MySqlConnection.ClearPoolAsync(pooled);
            }

        await using var c = new MySqlConnection(ServerConnectionString);
        await c.OpenAsync();
        await c.ExecuteAsync($"DROP DATABASE IF EXISTS `{DatabaseName}`");
    }
}

/// <summary>A fact that is skipped when no test MySQL server is configured.</summary>
public sealed class MySqlFactAttribute : FactAttribute
{
    public MySqlFactAttribute()
    {
        if (!MySqlFixture.Available) Skip = "IPAHUB_TEST_MYSQL is not set.";
    }
}
