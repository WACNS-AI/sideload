using Dapper;
using IPAHub.Infrastructure.Persistence;
using IPAHub.IntegrationTests.Infrastructure;
using MySqlConnector;

namespace IPAHub.IntegrationTests.Notifications;

/// <summary>
/// Migration 0140 against the notification tables as they were before it (0001), with rows written by hand: duplicate
/// subscriptions are merged into one per channel and event without losing an alert and without letting a disabled row's
/// filter change what the channel receives, orphans are dropped, existing channels keep their SecretRef, and the new
/// keys hold.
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
                  (2, 'Discord', 'B', 'Notifications:B', NULL, 1, UTC_TIMESTAMP(6)),
                  (3, 'Telegram', 'C', 'Notifications:C', '-3', 1, UTC_TIMESTAMP(6)),
                  (4, 'Telegram', 'D', 'Notifications:D', '-4', 1, UTC_TIMESTAMP(6));
                INSERT INTO Subscriptions (Id, ChannelId, EventType, FilterJson, IsEnabled, CreatedAt) VALUES
                  (10, 1, 'incident.opened', '{"minSeverity":"Critical"}', 0, UTC_TIMESTAMP(6)),
                  (11, 1, 'incident.opened', '{"kinds":["disk_usage"]}', 1, UTC_TIMESTAMP(6)),
                  (12, 2, 'incident.opened', '{"minSeverity":"Major"}', 1, UTC_TIMESTAMP(6)),
                  (13, 2, 'incident.opened', '{"minSeverity":"Major"}', 1, UTC_TIMESTAMP(6)),
                  (14, 2, 'incident.resolved', NULL, 1, UTC_TIMESTAMP(6)),
                  (15, 99, 'incident.opened', NULL, 1, UTC_TIMESTAMP(6)),
                  (16, 3, 'incident.opened', '{"minSeverity":"Warning"}', 0, UTC_TIMESTAMP(6)),
                  (17, 3, 'incident.opened', NULL, 0, UTC_TIMESTAMP(6)),
                  (18, 3, 'incident.resolved', '{"minSeverity":"Major"}', 1, UTC_TIMESTAMP(6)),
                  (19, 3, 'incident.resolved', '{"kinds":["disk_usage"]}', 1, UTC_TIMESTAMP(6)),
                  (20, 4, 'incident.opened', '{"kinds":["disk_usage"]}', 1, UTC_TIMESTAMP(6)),
                  (21, 4, 'incident.opened', NULL, 1, UTC_TIMESTAMP(6)),
                  (22, 4, 'incident.resolved', '{"minSeverity":"Critical"}', 0, UTC_TIMESTAMP(6)),
                  (23, 4, 'incident.resolved', NULL, 1, UTC_TIMESTAMP(6));
                """);

            var (_, sql) = MigrationRunner.LoadEmbedded().Single(m => m.Name == "0140_notification_channels.sql");
            foreach (var statement in MigrationRunner.Split(sql))
                await c.ExecuteAsync(statement);

            var subs = (await c.QueryAsync<(long Id, long ChannelId, string EventType, string? FilterJson, bool IsEnabled)>(
                "SELECT Id, ChannelId, EventType, CAST(FilterJson AS CHAR), IsEnabled FROM Subscriptions ORDER BY Id")).ToList();
            Assert.Equal([10L, 12L, 14L, 16L, 18L, 20L, 22L], subs.Select(r => r.Id));
            // Channel 1: only the enabled duplicate ever delivered, so the kept (oldest) row takes its disk_usage filter
            // and is enabled; the disabled row's filter neither narrows nor widens it.
            Assert.Equal((1L, "incident.opened", true), (subs[0].ChannelId, subs[0].EventType, subs[0].IsEnabled));
            Assert.Contains("disk_usage", subs[0].FilterJson, StringComparison.Ordinal);
            Assert.DoesNotContain("Critical", subs[0].FilterJson, StringComparison.Ordinal);
            // Channel 2: identical enabled duplicates keep their filter; the single row is untouched.
            Assert.True(subs[1].IsEnabled);
            Assert.Contains("Major", subs[1].FilterJson, StringComparison.Ordinal);
            Assert.Equal((14L, "incident.resolved", (string?)null, true), (subs[2].Id, subs[2].EventType, subs[2].FilterJson, subs[2].IsEnabled));
            // Channel 3: no duplicate was enabled, so the oldest is kept as it was (disabled, its own filter); two enabled
            // duplicates that disagree become one enabled row without a filter (a superset of both).
            Assert.Equal((3L, "incident.opened", false), (subs[3].ChannelId, subs[3].EventType, subs[3].IsEnabled));
            Assert.Contains("Warning", subs[3].FilterJson, StringComparison.Ordinal);
            Assert.Equal((3L, "incident.resolved", (string?)null, true), (subs[4].ChannelId, subs[4].EventType, subs[4].FilterJson, subs[4].IsEnabled));
            // Channel 4: an enabled unfiltered duplicate wins over an enabled filtered one, and over a disabled filtered
            // older row (which is the one kept).
            Assert.Equal((4L, "incident.opened", (string?)null, true), (subs[5].ChannelId, subs[5].EventType, subs[5].FilterJson, subs[5].IsEnabled));
            Assert.Equal((4L, "incident.resolved", (string?)null, true), (subs[6].ChannelId, subs[6].EventType, subs[6].FilterJson, subs[6].IsEnabled));

            Assert.Equal(["Notifications:A", "Notifications:B", "Notifications:C", "Notifications:D"], await c.QueryAsync<string>("SELECT SecretRef FROM NotificationChannels ORDER BY Id"));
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
