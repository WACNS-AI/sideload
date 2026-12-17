using System.Diagnostics.Metrics;
using Dapper;
using IPAHub.Domain;
using IPAHub.Infrastructure.Persistence;

namespace IPAHub.Infrastructure.Operations;

/// <summary>Values the observable gauges report. Refreshed by <see cref="MetricsSampler"/>; null means not measured.</summary>
public sealed record OperationsSnapshot(
    double? PublicationAgeSeconds,
    long QueueDepth,
    double? OldestDueJobSeconds,
    double? DiskUsedPercent,
    long OpenIncidents,
    long DeadJobs);

/// <summary>
/// The "IPAHub" meter (spec §15). Gauges read a cached snapshot; they never touch the database inside a collection
/// callback, so a scrape is cheap and cannot stall on MySQL.
/// </summary>
public sealed class OperationsMetrics : IDisposable
{
    public const string MeterName = "IPAHub";

    private readonly Meter _meter;
    private volatile OperationsSnapshot? _snapshot;

    public OperationsMetrics(IMeterFactory factory)
    {
        _meter = factory.Create(MeterName);
        SourceFetches = _meter.CreateCounter<long>("ipahub.source.fetches", "{fetch}", "Source fetches by outcome.");
        SourceFetchDuration = _meter.CreateHistogram<double>("ipahub.source.fetch.duration", "s", "Duration of source fetches.");
        DownloadChecks = _meter.CreateCounter<long>("ipahub.download.checks", "{check}", "Download link probes by result.");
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
    }

    public Counter<long> SourceFetches { get; }
    public Histogram<double> SourceFetchDuration { get; }
    public Counter<long> DownloadChecks { get; }
    public Counter<long> NotificationsDelivered { get; }

    public OperationsSnapshot? Snapshot => _snapshot;

    public void Update(OperationsSnapshot snapshot) => _snapshot = snapshot;

    private static IEnumerable<Measurement<double>> Measure(double? v) => v is { } x ? [new Measurement<double>(x)] : [];

    private static IEnumerable<Measurement<long>> Measure(long? v) => v is { } x ? [new Measurement<long>(x)] : [];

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
                    var rows = (await c.QueryAsync<(long Id, string Result, int DurationMs)>(new CommandDefinition(
                        "SELECT Id, Result, DurationMs FROM SourceFetchHistory WHERE Id > @w ORDER BY Id LIMIT 5000",
                        new { w = _watermark.Value }, cancellationToken: ct))).ToList();
                    foreach (var r in rows)
                    {
                        var tag = new KeyValuePair<string, object?>("outcome", EnumText.Parse<FetchOutcome>(r.Result).ToString());
                        metrics.SourceFetches.Add(1, tag);
                        metrics.SourceFetchDuration.Record(Math.Max(0, r.DurationMs) / 1000.0, tag);
                    }

                    if (rows.Count > 0) _watermark = rows[^1].Id;
                    if (rows.Count < 5000) break;
                }
            }

            var completed = await c.ExecuteScalarAsync<DateTime?>(new CommandDefinition(
                "SELECT MAX(CompletedAt) FROM Publications WHERE State = 'Current'", cancellationToken: ct));
            var (depth, oldestDue) = await c.QuerySingleAsync<(long, DateTime?)>(new CommandDefinition(
                "SELECT COUNT(*), MIN(CASE WHEN DueAt <= @now THEN DueAt END) FROM ScheduledJobs WHERE State = 'Pending'",
                new { now = now.UtcDateTime }, cancellationToken: ct));
            var dead = await c.ExecuteScalarAsync<long>(new CommandDefinition(
                "SELECT COUNT(*) FROM ScheduledJobs WHERE State = 'Dead'", cancellationToken: ct));
            var open = await c.ExecuteScalarAsync<long>(new CommandDefinition(
                "SELECT COUNT(*) FROM Incidents WHERE State = 'Open'", cancellationToken: ct));

            metrics.Update(new OperationsSnapshot(
                completed is { } done ? Math.Max(0, (now - SourceRepository.Utc(done)!.Value).TotalSeconds) : null,
                depth,
                oldestDue is { } due ? Math.Max(0, (now - SourceRepository.Utc(due)!.Value).TotalSeconds) : null,
                disk.Sample()?.UsedPercent,
                open,
                dead));
            SampledAt = now;
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose() => _gate.Dispose();
}
