using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using Dapper;
using IPAHub.Infrastructure.Persistence;

namespace IPAHub.Infrastructure.Operations;

/// <summary>The newest backup attempt (any state) or the newest restore drill, as recorded in BackupHistory.</summary>
public sealed record BackupAttempt(long Id, string Status, DateTimeOffset At);

/// <summary>
/// What BackupHistory says right now (rows are written by deploy/backup.sh and deploy/restore-drill.sh).
/// <see cref="LastSucceededAt"/>: when the newest Succeeded backup finished (null: none recorded);
/// <see cref="LatestBackup"/>: the newest backup attempt by start time, with its State;
/// <see cref="LatestDrill"/>: the newest restore drill by test time, with its RestoreStatus (null: never drilled).
/// </summary>
public sealed record BackupStatus(DateTimeOffset? LastSucceededAt, BackupAttempt? LatestBackup, BackupAttempt? LatestDrill)
{
    public bool LatestBackupFailed => LatestBackup is { } b && string.Equals(b.Status, BackupMetrics.FailedState, StringComparison.OrdinalIgnoreCase);

    public bool LatestDrillFailed => LatestDrill is { } d && string.Equals(d.Status, BackupMetrics.FailedState, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Backup observations shared by the metrics sampler (backup age and failure gauges) and the health monitor. A failed
/// backup or a failed restore drill is an incident as soon as it is the newest of its kind, instead of only once the
/// last success grows old (<c>backup_stale</c>); it clears when a newer backup succeeds or a newer drill passes.
/// </summary>
public static class BackupMetrics
{
    /// <summary>Incident kind for a failed backup or restore drill (dedup keys <see cref="BackupKey"/>, <see cref="DrillKey"/>).</summary>
    public const string FailedIncidentKind = "backup_failed";
    public const string BackupKey = FailedIncidentKind + ":backup";
    public const string DrillKey = FailedIncidentKind + ":restore_drill";

    /// <summary>The BackupHistory State and RestoreStatus value both scripts write for a failure.</summary>
    internal const string FailedState = "Failed";

    public static async Task<BackupStatus> ReadAsync(DbConnection c, CancellationToken ct)
    {
        var succeeded = await c.ExecuteScalarAsync<DateTime?>(new CommandDefinition(
            "SELECT MAX(COALESCE(FinishedAt, StartedAt)) FROM BackupHistory WHERE State = @succeeded",
            new { succeeded = "Succeeded" }, cancellationToken: ct));
        var latest = (await c.QueryAsync<(long Id, string State, DateTime StartedAt)>(new CommandDefinition(
            "SELECT Id, State, StartedAt FROM BackupHistory ORDER BY StartedAt DESC, Id DESC LIMIT 1", cancellationToken: ct))).ToList();
        var drill = (await c.QueryAsync<(long Id, string Status, DateTime TestedAt)>(new CommandDefinition("""
            SELECT Id, RestoreStatus, RestoreTestedAt FROM BackupHistory
            WHERE RestoreTestedAt IS NOT NULL AND RestoreStatus IS NOT NULL
            ORDER BY RestoreTestedAt DESC, Id DESC LIMIT 1
            """, cancellationToken: ct))).ToList();
        return new BackupStatus(
            SourceRepository.Utc(succeeded),
            latest is [var l] ? new BackupAttempt(l.Id, l.State, SourceRepository.Utc(l.StartedAt)!.Value) : null,
            drill is [var d] ? new BackupAttempt(d.Id, d.Status, SourceRepository.Utc(d.TestedAt)!.Value) : null);
    }

    /// <summary>
    /// The health check for failed backups and restore drills, for <c>HealthMonitor.EvaluateAsync</c>:
    /// <c>await Check(BackupMetrics.FailedIncidentKind, async () => active.AddRange(await BackupMetrics.FailureConditionsAsync(db, ct)));</c>
    /// </summary>
    public static async Task<IReadOnlyList<IncidentCondition>> FailureConditionsAsync(Db db, CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        return FailureConditions(await ReadAsync(c, ct));
    }

    /// <summary>Only ids, states and times: the Note column may carry script error output and stays out of incidents.</summary>
    public static IReadOnlyList<IncidentCondition> FailureConditions(BackupStatus status)
    {
        var list = new List<IncidentCondition>(2);
        if (status.LatestBackupFailed && status.LatestBackup is { } b)
            list.Add(new IncidentCondition(FailedIncidentKind, BackupKey, IncidentSeverity.Major,
                Inv($"Latest backup failed (#{b.Id}, started {b.At:yyyy-MM-dd HH:mm} UTC)"),
                JsonSerializer.Serialize(new
                {
                    backupId = b.Id,
                    startedAt = b.At.ToString("O", CultureInfo.InvariantCulture),
                    lastSuccessAt = status.LastSucceededAt?.ToString("O", CultureInfo.InvariantCulture),
                })));
        if (status.LatestDrillFailed && status.LatestDrill is { } d)
            list.Add(new IncidentCondition(FailedIncidentKind, DrillKey, IncidentSeverity.Major,
                Inv($"Latest restore drill failed (backup #{d.Id}, tested {d.At:yyyy-MM-dd HH:mm} UTC)"),
                JsonSerializer.Serialize(new { backupId = d.Id, testedAt = d.At.ToString("O", CultureInfo.InvariantCulture) })));
        return list;
    }

    private static string Inv(FormattableString s) => s.ToString(CultureInfo.InvariantCulture);
}
