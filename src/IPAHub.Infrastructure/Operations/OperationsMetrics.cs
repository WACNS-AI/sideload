using System.Diagnostics.Metrics;
using Dapper;
using IPAHub.Domain;
using IPAHub.Infrastructure.Persistence;

namespace IPAHub.Infrastructure.Operations;

/// <summary>
/// Values the observable gauges report. Refreshed by <see cref="MetricsSampler"/>; null means not measured (no current
/// publication, no Succeeded backup, never restore-drilled, ...), and a null gauge reports no point at all.
/// </summary>
public sealed record OperationsSnapshot(
    double? PublicationAgeSeconds,
    long QueueDepth,
    double? OldestDueJobSeconds,
    double? DiskUsedPercent,
    long OpenIncidents,
    long DeadJobs,
    long? PublicationBytes = null,
    long? PublicationFiles = null,
    double? BackupAgeSeconds = null,
    bool? LatestBackupFailed = null,
    bool? LatestRestoreDrillFailed = null);

/// <summary>
/// The "IPAHub" meter (spec §15). Gauges read a cached snapshot; they never touch the database inside a collection
/// callback, so a scrape is cheap and cannot stall on MySQL. The connection-pool gauges read <see cref="DbPoolMetrics"/>,
/// which mirrors MySqlConnector's in-process pool instruments (no I/O).
/// </summary>
public sealed class OperationsMetrics : IDisposable
{
    public const string MeterName = "IPAHub";

    private readonly Meter _meter;
    private volatile OperationsSnapshot? _snapshot;

    /// <param name="factory">Meter factory (DI).</param>
    /// <param name="pool">Pool listener; the process-wide <see cref="DbPoolMetrics.Shared"/> when null (DI does not register one).</param>
    public OperationsMetrics(IMeterFactory factory, DbPoolMetrics? pool = null)
    {
        pool ??= DbPoolMetrics.Shared;
        _meter = factory.Create(MeterName);
        SourceFetches = _meter.CreateCounter<long>("ipahub.source.fetches", "{fetch}", "Source fetches by outcome.");
        SourceFetchDuration = _meter.CreateHistogram<double>("ipahub.source.fetch.duration", "s", "Duration of source fetches.");
        DownloadChecks = _meter.CreateCounter<long>("ipahub.download.checks", "{check}", "Download link probes by result.");
        SourceFetchBytes = _meter.CreateCounter<long>("ipahub.source.fetch.bytes", "By", "Bytes received by source fetches, by outcome (fetches of unknown size are not counted).");
        NotificationsDelivered = _meter.CreateCounter<long>("ipahub.notifications.deliveries", "{delivery}", "Notification delivery attempts by outcome.");
        _meter.CreateObservableGauge("ipahub.publication.age", () => Measure(_snapshot?.PublicationAgeSeconds), "s",
            "Seconds since the current publication completed.");
        _meter.CreateObservableGauge("ipahub.jobs.queue_depth", () => Measure(_snapshot?.QueueDepth), "{job}", "Pending jobs.");
        _meter.CreateObservableGauge("ipahub.jobs.oldest_due_age", () => Measure(_snapshot?.OldestDueJobSeconds), "s",
            "Age of the oldest pending job that is already due.");
        _meter.CreateObservableGauge("ipahub.jobs.dead", () => Measure(_snapshot?.DeadJobs), "{job}", "Jobs that exhausted their attempts.");
        _meter.CreateObservableGauge("ipahub.disk.used_percent", () => Measure(_snapshot?.DiskUsedPercent), "%",
            "Used share of the filesystem holding Storage:Root.");
        _meter.CreateObservableGauge("ipahub.incidents.open", () => Measure(_snapshot?.OpenIncidents), "{incident}", "Open incidents.");
        _meter.CreateObservableGauge("ipahub.publication.size", () => Measure(_snapshot?.PublicationBytes), "By",
            "Total size of the files in the current publication.");
        _meter.CreateObservableGauge("ipahub.publication.files", () => Measure(_snapshot?.PublicationFiles), "{file}",
            "Number of files in the current publication.");
        _meter.CreateObservableGauge("ipahub.backup.age", () => Measure(_snapshot?.BackupAgeSeconds), "s",
            "Seconds since the newest Succeeded backup finished.");
        _meter.CreateObservableGauge("ipahub.backup.last_failed", () => Measure(Flag(_snapshot?.LatestBackupFailed)), null,
            "1 when the newest backup attempt failed, else 0.");
        _meter.CreateObservableGauge("ipahub.backup.restore_drill.last_failed", () => Measure(Flag(_snapshot?.LatestRestoreDrillFailed)), null,
            "1 when the newest restore drill failed, else 0; absent before the first drill.");
        _meter.CreateObservableGauge("ipahub.db.pool.connections", () => PoolConnections(pool.Sample()), "{connection}",
            "Pooled MySQL connections by state (idle, used).");
        _meter.CreateObservableGauge("ipahub.db.pool.max", () => Measure(pool.Sample().Max), "{connection}",
            "Maximum size of the MySQL connection pools.");
        _meter.CreateObservableGauge("ipahub.db.pool.pending_requests", () => Measure((long?)pool.Sample().Pending), "{request}",
            "Requests waiting for a pooled MySQL connection.");
        _meter.CreateObservableCounter("ipahub.db.pool.timeouts", () => Measure((long?)pool.Sample().Timeouts), "{timeout}",
            "Requests that timed out waiting for a pooled MySQL connection.");
    }

    public Counter<long> SourceFetches { get; }
    public Histogram<double> SourceFetchDuration { get; }
    public Counter<long> SourceFetchBytes { get; }
    public Counter<long> DownloadChecks { get; }
    public Counter<long> NotificationsDelivered { get; }

    public OperationsSnapshot? Snapshot => _snapshot;

    public void Update(OperationsSnapshot snapshot) => _snapshot = snapshot;

    private static IEnumerable<Measurement<double>> Measure(double? v) => v is { } x ? [new Measurement<double>(x)] : [];

    private static IEnumerable<Measurement<long>> Measure(long? v) => v is { } x ? [new Measurement<long>(x)] : [];

    private static long? Flag(bool? v) => v is { } b ? (b ? 1 : 0) : null;

    private static IEnumerable<Measurement<long>> PoolConnections(DbPoolSample s) =>
    [
        new(s.Idle, new KeyValuePair<string, object?>("state", "idle")),
        new(s.Used, new KeyValuePair<string, object?>("state", "used")),
    ];

    public void Dispose() => _meter.Dispose();
}

/// <summary>
/// Refreshes <see cref="OperationsMetrics"/> from the database. Fetch counters are derived from new
/// SourceFetchHistory rows (an id watermark), because ingestion records every fetch there; the first sample only sets
/// the watermark so history from before this process started is not counted.
/// </summary>
public sealed class MetricsSampler(Db db, OperationsMetrics metrics, IDiskUsageProbe disk) : IDisposable
{
    private long? _watermark;
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>When the snapshot was last refreshed, or null before the first sample.</summary>
    public DateTimeOffset? SampledAt { get; private set; }

    public async Task SampleAsync(DateTimeOffset now, CancellationToken ct)
    {
        if (!await _gate.WaitAsync(0, ct)) return;
        try
        {
            await using var c = await db.OpenAsync(ct);
            if (_watermark is null)
            {
                _watermark = await c.ExecuteScalarAsync<long?>(new CommandDefinition("SELECT MAX(Id) FROM SourceFetchHistory", cancellationToken: ct)) ?? 0;
            }
            else
            {
                for (var page = 0; page < 20; page++)
                {
                    var rows = (await c.QueryAsync<(long Id, string Result, int DurationMs, long? Bytes)>(new CommandDefinition(
                        "SELECT Id, Result, DurationMs, Bytes FROM SourceFetchHistory WHERE Id > @w ORDER BY Id LIMIT 5000",
                        new { w = _watermark.Value }, cancellationToken: ct))).ToList();
                    foreach (var r in rows)
                    {
                        var tag = new KeyValuePair<string, object?>("outcome", EnumText.Parse<FetchOutcome>(r.Result).ToString());
                        metrics.SourceFetches.Add(1, tag);
                        metrics.SourceFetchDuration.Record(Math.Max(0, r.DurationMs) / 1000.0, tag);
                        if (r.Bytes is > 0 and var bytes) metrics.SourceFetchBytes.Add(bytes, tag);
                    }

                    if (rows.Count > 0) _watermark = rows[^1].Id;
                    if (rows.Count < 5000) break;
                }
            }

            // The current publication: completion time, total bytes (the sum of its file sizes) and file count.
            var current = (await c.QueryAsync<(DateTime? CompletedAt, long TotalBytes, long Files)>(new CommandDefinition("""
                SELECT p.CompletedAt, p.TotalBytes, (SELECT COUNT(*) FROM PublicationFiles f WHERE f.PublicationId = p.Id)
                FROM Publications p WHERE p.State = 'Current' ORDER BY p.CompletedAt DESC, p.Id DESC LIMIT 1
                """, cancellationToken: ct))).ToList();
            var completed = current is [var pub] ? pub.CompletedAt : null;
            var (depth, oldestDue) = await c.QuerySingleAsync<(long, DateTime?)>(new CommandDefinition(
                "SELECT COUNT(*), MIN(CASE WHEN DueAt <= @now THEN DueAt END) FROM ScheduledJobs WHERE State = 'Pending'",
                new { now = now.UtcDateTime }, cancellationToken: ct));
            var dead = await c.ExecuteScalarAsync<long>(new CommandDefinition(
                "SELECT COUNT(*) FROM ScheduledJobs WHERE State = 'Dead'", cancellationToken: ct));
            var open = await c.ExecuteScalarAsync<long>(new CommandDefinition(
                "SELECT COUNT(*) FROM Incidents WHERE State = 'Open'", cancellationToken: ct));
            var backup = await BackupMetrics.ReadAsync(c, ct);

            metrics.Update(new OperationsSnapshot(
                completed is { } done ? Math.Max(0, (now - SourceRepository.Utc(done)!.Value).TotalSeconds) : null,
                depth,
                oldestDue is { } due ? Math.Max(0, (now - SourceRepository.Utc(due)!.Value).TotalSeconds) : null,
                disk.Sample()?.UsedPercent,
                open,
                dead,
                current is [var p] ? p.TotalBytes : null,
                current is [var f] ? f.Files : null,
                backup.LastSucceededAt is { } ok ? Math.Max(0, (now - ok).TotalSeconds) : null,
                backup.LatestBackup is null ? null : backup.LatestBackupFailed,
                backup.LatestDrill is null ? null : backup.LatestDrillFailed));
            SampledAt = now;
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose() => _gate.Dispose();
}
