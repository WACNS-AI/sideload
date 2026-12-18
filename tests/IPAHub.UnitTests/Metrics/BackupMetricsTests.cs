using System.Text.Json;
using IPAHub.Infrastructure.Operations;

namespace IPAHub.UnitTests.Metrics;

public sealed class BackupMetricsTests
{
    private static readonly DateTimeOffset T = new(2026, 12, 18, 3, 30, 0, TimeSpan.Zero);

    [Fact]
    public void No_rows_and_healthy_rows_raise_nothing()
    {
        Assert.Empty(BackupMetrics.FailureConditions(new BackupStatus(null, null, null)));
        Assert.Empty(BackupMetrics.FailureConditions(new BackupStatus(T, new BackupAttempt(7, "Succeeded", T), new BackupAttempt(7, "Passed", T))));
    }

    [Fact]
    public void A_failed_newest_backup_is_an_incident_even_while_the_last_success_is_recent()
    {
        var status = new BackupStatus(T.AddHours(-1), new BackupAttempt(8, "Failed", T), null);
        Assert.True(status.LatestBackupFailed);
        Assert.False(status.LatestDrillFailed);

        var c = Assert.Single(BackupMetrics.FailureConditions(status));
        Assert.Equal(BackupMetrics.FailedIncidentKind, c.Kind);
        Assert.Equal(BackupMetrics.BackupKey, c.DedupKey);
        Assert.Equal(IncidentSeverity.Major, c.Severity);
        Assert.Equal("Latest backup failed (#8, started 2026-12-18 03:30 UTC)", c.Title);
        using var evidence = JsonDocument.Parse(c.Evidence!);
        Assert.Equal(8, evidence.RootElement.GetProperty("backupId").GetInt64());
        Assert.Equal("2026-12-18T02:30:00.0000000+00:00", evidence.RootElement.GetProperty("lastSuccessAt").GetString());
    }

    [Fact]
    public void A_failed_newest_restore_drill_is_its_own_incident()
    {
        var status = new BackupStatus(T, new BackupAttempt(9, "Succeeded", T), new BackupAttempt(5, "failed", T.AddMinutes(10)));
        Assert.True(status.LatestDrillFailed); // the stored value is compared case-insensitively

        var c = Assert.Single(BackupMetrics.FailureConditions(status));
        Assert.Equal(BackupMetrics.FailedIncidentKind, c.Kind);
        Assert.Equal(BackupMetrics.DrillKey, c.DedupKey);
        Assert.Equal("Latest restore drill failed (backup #5, tested 2026-12-18 03:40 UTC)", c.Title);
    }

    [Fact]
    public void Both_failures_give_two_conditions_with_distinct_keys()
    {
        var conditions = BackupMetrics.FailureConditions(new BackupStatus(null, new BackupAttempt(2, "Failed", T), new BackupAttempt(1, "Failed", T)));
        Assert.Equal([BackupMetrics.BackupKey, BackupMetrics.DrillKey], conditions.Select(c => c.DedupKey));
        Assert.All(conditions, c => Assert.Equal(BackupMetrics.FailedIncidentKind, c.Kind));
        Assert.NotEqual(IncidentKinds.BackupStale, BackupMetrics.FailedIncidentKind); // separate from the stale-age alert
    }
}
