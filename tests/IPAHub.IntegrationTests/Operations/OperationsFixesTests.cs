using Dapper;
using IPAHub.Infrastructure.Operations;
using IPAHub.IntegrationTests.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace IPAHub.IntegrationTests.Operations;

/// <summary>Incident hysteresis, database outage records and the absent-sweep index, against real MySQL. Health is
/// evaluated over the whole database, so this class has its own.</summary>
public sealed class OperationsFixesTests(MySqlFixture db) : IClassFixture<MySqlFixture>
{
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 17, 9, 0, 0, TimeSpan.Zero));
    private readonly FakeDisk _disk = new(40);

    private IncidentStore Store() => new(db.Db, NullLogger<IncidentStore>.Instance);

    /// <summary>A fresh monitor per evaluation, as after a restart: the streaks must come from the database.</summary>
    private HealthMonitor Monitor() => new(db.Db, _disk, Store(), new FakeEnvironment("Testing"),
        Options.Create(new HealthOptions { OpenAfterEvaluations = 2, ResolveAfterEvaluations = 3 }), _clock, NullLogger<HealthMonitor>.Instance);

    private async Task<T> Scalar<T>(string sql, object? p = null)
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        return (await c.ExecuteScalarAsync<T>(sql, p))!;
    }

    private async Task<IncidentApplyResult> Step(double diskPercent)
    {
        _disk.UsedPercent = diskPercent;
        _clock.Advance(TimeSpan.FromMinutes(1));
        return await Monitor().RunAsync(CancellationToken.None);
    }

    /// <summary>Regression: disk usage moving between 74.9% and 75.1% opened and resolved an incident (and queued
    /// notifications) every minute.</summary>
    [MySqlFact]
    public async Task Disk_oscillating_at_a_threshold_opens_and_resolves_once()
    {
        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
        {
            var channel = await c.ExecuteScalarAsync<long>("""
                INSERT INTO NotificationChannels (Kind, Name, SecretRef, Target, IsEnabled, CreatedAt) VALUES ('Discord', 'ops', 'Notifications:Discord:Ops', NULL, 1, @t);
                SELECT LAST_INSERT_ID();
                """, new { t = _clock.GetUtcNow().UtcDateTime });
            await c.ExecuteAsync("INSERT INTO Subscriptions (ChannelId, EventType, FilterJson, IsEnabled, CreatedAt) VALUES (@channel, '*', NULL, 1, @t)",
                new { channel, t = _clock.GetUtcNow().UtcDateTime });
        }

        // Flapping every evaluation: never two bad in a row, so nothing opens.
        for (var i = 0; i < 6; i++) Assert.Empty((await Step(i % 2 == 0 ? 75.1 : 74.9)).Opened);
        Assert.Equal(0, await Scalar<int>("SELECT COUNT(*) FROM Incidents WHERE Kind = 'disk_usage'"));

        // Two in a row: opens once (the streak was stored by the previous, separate monitor instance).
        Assert.Empty((await Step(75.1)).Opened);
        Assert.Equal(1, await Scalar<int>("SELECT BadCount FROM IncidentStreaks WHERE DedupKey = 'disk_usage'"));
        var opened = Assert.Single((await Step(75.1)).Opened);
        Assert.Equal(0, await Scalar<int>("SELECT COUNT(*) FROM IncidentStreaks WHERE DedupKey = 'disk_usage'"));

        // Flapping again: the incident stays open, no new incident, no new notification.
        for (var i = 0; i < 6; i++) // ends on a bad evaluation
        {
            var r = await Step(i % 3 == 2 ? 75.1 : 74.9);
            Assert.Empty(r.Opened);
            Assert.Empty(r.Resolved);
        }

        Assert.Equal(1, await Scalar<int>("SELECT COUNT(*) FROM Incidents WHERE Kind = 'disk_usage'"));
        Assert.Equal(1, await Scalar<int>("SELECT COUNT(*) FROM NotificationOutbox WHERE DedupKey LIKE 'incident:%'"));

        // Three good evaluations in a row resolve it, once.
        Assert.Empty((await Step(70)).Resolved);
        Assert.Empty((await Step(70)).Resolved);
        Assert.Equal(opened, Assert.Single((await Step(70)).Resolved));
        Assert.Equal(0, await Scalar<int>("SELECT COUNT(*) FROM IncidentStreaks"));
        Assert.Equal(2, await Scalar<int>("SELECT COUNT(*) FROM NotificationOutbox WHERE DedupKey LIKE 'incident:%'"));

        // An unmeasurable disk neither opens nor resolves anything, and keeps no streak for it.
        _disk.UsedPercent = null;
        Assert.Empty((await Monitor().RunAsync(CancellationToken.None)).Opened);

        // Database outage alerting reads the same subscriptions; the outage is recorded as already resolved.
        var channels = await Store().ListAlertChannelsAsync(CancellationToken.None);
        Assert.Contains(channels, ch => ch is { Kind: "Discord", SecretRef: "Notifications:Discord:Ops", Target: null });
        var since = _clock.GetUtcNow().AddMinutes(-20);
        await Store().RecordOutageAsync(new DatabaseOutage(since, since.AddMinutes(15), since.AddMinutes(16), "timeout"), CancellationToken.None);
        Assert.Equal("Resolved", await Scalar<string>("SELECT State FROM Incidents WHERE Kind = 'database_unavailable'"));
        Assert.Equal("Critical", await Scalar<string>("SELECT Severity FROM Incidents WHERE Kind = 'database_unavailable'"));
        Assert.Equal("Database unreachable for 16 minutes", await Scalar<string>("SELECT Title FROM Incidents WHERE Kind = 'database_unavailable'"));
        Assert.Equal(2, await Scalar<int>("SELECT COUNT(*) FROM NotificationOutbox")); // notified directly, not through the outbox
        Assert.Empty(await Store().ListOpenAsync(CancellationToken.None));
    }

    [MySqlFact]
    public async Task Absent_listing_sweep_has_an_index_led_by_eligibility()
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        var columns = (await c.QueryAsync<string>("""
            SELECT COLUMN_NAME FROM information_schema.STATISTICS
            WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'VersionSources' AND INDEX_NAME = 'IX_VersionSources_Eligibility_Absent'
            ORDER BY SEQ_IN_INDEX
            """)).ToArray();
        Assert.Equal(["Eligibility", "AbsentSince"], columns);
    }

    [MySqlFact]
    public async Task Alert_channels_respect_subscription_filters_and_enabled_flags()
    {
        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
        {
            var t = _clock.GetUtcNow().UtcDateTime;
            async Task Add(string secretRef, bool enabled, string ev, string? filter)
            {
                var id = await c.ExecuteScalarAsync<long>("""
                    INSERT INTO NotificationChannels (Kind, Name, SecretRef, Target, IsEnabled, CreatedAt) VALUES ('Telegram', 'x', @secretRef, '-1', @enabled, @t);
                    SELECT LAST_INSERT_ID();
                    """, new { secretRef, enabled, t });
                await c.ExecuteAsync("INSERT INTO Subscriptions (ChannelId, EventType, FilterJson, IsEnabled, CreatedAt) VALUES (@id, @ev, @filter, 1, @t)",
                    new { id, ev, filter, t });
            }

            await Add("Notifications:F:Opened", true, NotificationEvents.IncidentOpened, null);
            await Add("Notifications:F:Critical", true, NotificationEvents.AnyIncident, "{\"minSeverity\":\"Critical\"}");
            await Add("Notifications:F:DiskOnly", true, "*", "{\"kinds\":[\"disk_usage\"]}");
            await Add("Notifications:F:ResolvedOnly", true, NotificationEvents.IncidentResolved, null);
            await Add("Notifications:F:Disabled", false, NotificationEvents.IncidentOpened, null);
        }

        var refs = (await Store().ListAlertChannelsAsync(CancellationToken.None)).Select(x => x.SecretRef).Where(r => r.StartsWith("Notifications:F:", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(["Notifications:F:Critical", "Notifications:F:Opened"], refs);
    }
}
