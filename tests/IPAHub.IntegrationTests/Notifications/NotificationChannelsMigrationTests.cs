using Dapper;
using IPAHub.Infrastructure.Persistence;
using IPAHub.IntegrationTests.Infrastructure;
using MySqlConnector;

namespace IPAHub.IntegrationTests.Notifications;

/// <summary>
/// Migration 0140 against the notification tables as they were before it (0001), with rows written by hand: duplicate
/// subscriptions are merged into one per channel and event without losing an alert, orphans are dropped, existing
/// channels keep their SecretRef, and the new keys hold.
/// </summary>
public sealed class NotificationChannelsMigrationTests
{
    private const string OldTables = """
        CREATE TABLE Subscriptions (
          Id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
          ChannelId BIGINT NOT NULL,
          EventType VARCHAR(64) NOT NULL,
          FilterJson JSON NULL,
          IsEnabled TINYINT(1) NOT NULL DEFAULT 1,
          CreatedAt DATETIME(6) NOT NULL,
          KEY IX_Subscriptions_Event (EventType, IsEnabled)
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
        CREATE TABLE NotificationChannels (
          Id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
          Kind VARCHAR(32) NOT NULL,
          Name VARCHAR(100) NOT NULL,
          SecretRef VARCHAR(200) NOT NULL,
          Target VARCHAR(200) NULL,
          IsEnabled TINYINT(1) NOT NULL DEFAULT 1,
          CreatedAt DATETIME(6) NOT NULL
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
        """;

    [MySqlFact]
    public async Task Migration_0140_merges_duplicate_subscriptions_drops_orphans_and_adds_the_keys()
    {
        var name = (Environment.GetEnvironmentVariable("IPAHUB_TEST_DB_PREFIX") ?? "ipahub_test_") + "m0140_" + Guid.NewGuid().ToString("N")[..8];
        await using (var server = new MySqlConnection(MySqlFixture.ServerConnectionString))
        {
            await server.OpenAsync();
            await server.ExecuteAsync($"CREATE DATABASE `{name}` CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci");
        }

        var cs = new MySqlConnectionStringBuilder(MySqlFixture.ServerConnectionString!) { Database = name, AllowUserVariables = true }.ConnectionString;
        try
        {
            await using var c = new MySqlConnection(cs);
            await c.OpenAsync();
            await c.ExecuteAsync(OldTables);
            await c.ExecuteAsync("""
                INSERT INTO NotificationChannels (Id, Kind, Name, SecretRef, Target, IsEnabled, CreatedAt) VALUES
                  (1, 'Telegram', 'A', 'Notifications:A', '-1', 1, UTC_TIMESTAMP(6)),
                  (2, 'Discord', 'B', 'Notifications:B', NULL, 1, UTC_TIMESTAMP(6));
                INSERT INTO Subscriptions (Id, ChannelId, EventType, FilterJson, IsEnabled, CreatedAt) VALUES
                  (10, 1, 'incident.opened', '{"minSeverity":"Critical"}', 0, UTC_TIMESTAMP(6)),
                  (11, 1, 'incident.opened', '{"kinds":["disk_usage"]}', 1, UTC_TIMESTAMP(6)),
                  (12, 2, 'incident.opened', '{"minSeverity":"Major"}', 1, UTC_TIMESTAMP(6)),
                  (13, 2, 'incident.opened', '{"minSeverity":"Major"}', 1, UTC_TIMESTAMP(6)),
                  (14, 2, 'incident.resolved', NULL, 1, UTC_TIMESTAMP(6)),
                  (15, 99, 'incident.opened', NULL, 1, UTC_TIMESTAMP(6));
                """);

            var (_, sql) = MigrationRunner.LoadEmbedded().Single(m => m.Name == "0140_notification_channels.sql");
            foreach (var statement in MigrationRunner.Split(sql))
                await c.ExecuteAsync(statement);

            var subs = (await c.QueryAsync<(long Id, long ChannelId, string EventType, string? FilterJson, bool IsEnabled)>(
                "SELECT Id, ChannelId, EventType, CAST(FilterJson AS CHAR), IsEnabled FROM Subscriptions ORDER BY Id")).ToList();
            // Channel 1: the duplicates disagreed, so the kept row has no filter and is enabled because one of them was.
            // Channel 2: identical duplicates keep their filter. The orphan of channel 99 is gone.
            Assert.Equal(3, subs.Count);
            Assert.Equal((10L, 1L, "incident.opened", (string?)null, true), subs[0]);
            Assert.Equal(12, subs[1].Id);
            Assert.Contains("Major", subs[1].FilterJson, StringComparison.Ordinal);
            Assert.Equal((14L, "incident.resolved"), (subs[2].Id, subs[2].EventType));

            Assert.Equal(["Notifications:A", "Notifications:B"], await c.QueryAsync<string>("SELECT SecretRef FROM NotificationChannels ORDER BY Id"));
            await c.ExecuteAsync("""
                INSERT INTO NotificationChannels (Kind, Name, SecretRef, SecretCiphertext, SecretHint, SecretUpdatedAt, Target, IsEnabled, CreatedAt)
                VALUES ('Telegram', 'Stored', NULL, 0x0102, '…abcd', UTC_TIMESTAMP(6), '-2', 1, UTC_TIMESTAMP(6))
                """);
            await Assert.ThrowsAsync<MySqlException>(() =>
                c.ExecuteAsync("INSERT INTO NotificationChannels (Kind, Name, Target, IsEnabled, CreatedAt) VALUES ('Telegram', 'None', '-3', 1, UTC_TIMESTAMP(6))"));
            await Assert.ThrowsAsync<MySqlException>(() =>
                c.ExecuteAsync("INSERT INTO Subscriptions (ChannelId, EventType, IsEnabled, CreatedAt) VALUES (2, 'incident.resolved', 1, UTC_TIMESTAMP(6))"));
            await c.ExecuteAsync("DELETE FROM NotificationChannels WHERE Id = 2");
            Assert.Equal(0, await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM Subscriptions WHERE ChannelId = 2"));
        }
        finally
        {
            await using (var pooled = new MySqlConnection(cs)) await MySqlConnection.ClearPoolAsync(pooled);
            await using var server = new MySqlConnection(MySqlFixture.ServerConnectionString);
            await server.OpenAsync();
            await server.ExecuteAsync($"DROP DATABASE IF EXISTS `{name}`");
        }
    }
}
