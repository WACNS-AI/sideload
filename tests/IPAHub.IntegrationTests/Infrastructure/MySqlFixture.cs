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

    public async Task InitializeAsync()
    {
        if (!Available) return;
        await using (var c = new MySqlConnection(ServerConnectionString))
        {
            await c.OpenAsync();
            await c.ExecuteAsync($"CREATE DATABASE `{DatabaseName}` CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci");
        }

        ConnectionString = new MySqlConnectionStringBuilder(ServerConnectionString) { Database = DatabaseName }.ConnectionString;
        Db = new Db(Options.Create(new DatabaseOptions { ConnectionString = ConnectionString }));
        await new MigrationRunner(Db, NullLogger<MigrationRunner>.Instance).MigrateAsync(CancellationToken.None);
    }

    public async Task DisposeAsync()
    {
        if (!Available) return;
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
