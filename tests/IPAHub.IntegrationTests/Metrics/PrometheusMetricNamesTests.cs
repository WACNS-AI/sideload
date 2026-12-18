using System.Diagnostics.Metrics;
using IPAHub.Host.Operations;
using IPAHub.Infrastructure.Operations;
using OpenTelemetry;
using OpenTelemetry.Metrics;

namespace IPAHub.IntegrationTests.Metrics;

/// <summary>
/// The exposition names and values of the real <see cref="OperationsMetrics"/> instruments, through the SDK pipeline and
/// <see cref="PrometheusScraper"/>. The meter factory hands <see cref="OperationsMetrics"/> a meter under a unique name
/// (the SDK selects meters by name process-wide, so other tests' "IPAHub" meters cannot interfere), and the pool gauges
/// read a private <see cref="DbPoolMetrics"/> fed by a test copy of MySqlConnector's instruments.
/// </summary>
public sealed class PrometheusMetricNamesTests
{
    /// <summary>Creates every meter under one test-unique name; records the name it was asked for.</summary>
    private sealed class RenamingMeterFactory(string name) : IMeterFactory
    {
        private readonly List<Meter> _meters = [];

        public List<string> Requested { get; } = [];

        public Meter Create(MeterOptions options)
        {
            Requested.Add(options.Name);
            var meter = new Meter(new MeterOptions(name) { Version = options.Version, Tags = options.Tags, Scope = this });
            _meters.Add(meter);
            return meter;
        }

        public void Dispose()
        {
            foreach (var m in _meters) m.Dispose();
        }
    }

    [Fact]
    public async Task Operations_metrics_get_prometheus_names_with_unit_suffixes_and_their_values()
    {
        var meterName = "IPAHub.Test." + Guid.NewGuid().ToString("N")[..8];
        var poolMeterName = "MySqlConnector.Test." + Guid.NewGuid().ToString("N")[..8];
        using var scraper = new PrometheusScraper();
        using var provider = Sdk.CreateMeterProviderBuilder().AddMeter(meterName).AddReader(scraper.Reader).Build();
        using var poolMeter = new Meter(poolMeterName);
        using var pool = new DbPoolMetrics(poolMeterName);
        using var factory = new RenamingMeterFactory(meterName);
        using var metrics = new OperationsMetrics(factory, pool);
        Assert.Equal([OperationsMetrics.MeterName], factory.Requested);

        var connector = new KeyValuePair<string, object?>("pool.name", "Server=db;User ID=ipahub");
        var usage = poolMeter.CreateUpDownCounter<int>(DbPoolMetrics.UsageInstrument);
        usage.Add(3, connector, new KeyValuePair<string, object?>("state", "idle"));
        usage.Add(2, connector, new KeyValuePair<string, object?>("state", "used"));
        poolMeter.CreateUpDownCounter<int>(DbPoolMetrics.PendingInstrument).Add(5, connector);
        poolMeter.CreateCounter<int>(DbPoolMetrics.TimeoutsInstrument).Add(4, connector);
        poolMeter.CreateObservableUpDownCounter(DbPoolMetrics.MaxInstrument, () => new Measurement<int>(100, connector));

        // A distinct value per field, so a field wired to the wrong gauge shows up as a wrong value.
        metrics.Update(new OperationsSnapshot(
            PublicationAgeSeconds: 61,
            QueueDepth: 2,
            OldestDueJobSeconds: 7,
            DiskUsedPercent: 42.5,
            OpenIncidents: 3,
            DeadJobs: 1,
            PublicationBytes: 3072,
            PublicationFiles: 14,
            BackupAgeSeconds: 7200.5,
            LatestBackupFailed: true,
            LatestRestoreDrillFailed: false));
        metrics.SourceFetchBytes.Add(4096, new KeyValuePair<string, object?>("outcome", "Changed"));

        var text = await scraper.ScrapeAsync(CancellationToken.None);

        Assert.Contains("# TYPE ipahub_source_fetch_bytes_total counter\n", text, StringComparison.Ordinal);
        Assert.Contains("ipahub_source_fetch_bytes_total{outcome=\"Changed\"} 4096\n", text, StringComparison.Ordinal);
        Assert.Contains("# TYPE ipahub_publication_size_bytes gauge\n", text, StringComparison.Ordinal);
        Assert.Contains("ipahub_publication_size_bytes 3072\n", text, StringComparison.Ordinal);
        Assert.Contains("# TYPE ipahub_publication_files gauge\n", text, StringComparison.Ordinal);
        Assert.Contains("ipahub_publication_files 14\n", text, StringComparison.Ordinal);
        Assert.Contains("ipahub_publication_age_seconds 61\n", text, StringComparison.Ordinal);
        Assert.Contains("# TYPE ipahub_backup_age_seconds gauge\n", text, StringComparison.Ordinal);
        Assert.Contains("ipahub_backup_age_seconds 7200.5\n", text, StringComparison.Ordinal);
        Assert.Contains("# HELP ipahub_backup_last_failed 1 when the newest backup attempt failed, else 0.\n", text, StringComparison.Ordinal);
        Assert.Contains("# TYPE ipahub_backup_last_failed gauge\n", text, StringComparison.Ordinal);
        Assert.Contains("ipahub_backup_last_failed 1\n", text, StringComparison.Ordinal);
        Assert.Contains("# TYPE ipahub_backup_restore_drill_last_failed gauge\n", text, StringComparison.Ordinal);
        Assert.Contains("ipahub_backup_restore_drill_last_failed 0\n", text, StringComparison.Ordinal);
        Assert.Contains("# TYPE ipahub_db_pool_connections gauge\n", text, StringComparison.Ordinal);
        Assert.Contains("ipahub_db_pool_connections{state=\"idle\"} 3\n", text, StringComparison.Ordinal);
        Assert.Contains("ipahub_db_pool_connections{state=\"used\"} 2\n", text, StringComparison.Ordinal);
        Assert.Contains("# TYPE ipahub_db_pool_max gauge\n", text, StringComparison.Ordinal);
        Assert.Contains("ipahub_db_pool_max 100\n", text, StringComparison.Ordinal);
        Assert.Contains("# TYPE ipahub_db_pool_pending_requests gauge\n", text, StringComparison.Ordinal);
        Assert.Contains("ipahub_db_pool_pending_requests 5\n", text, StringComparison.Ordinal);
        Assert.Contains("# TYPE ipahub_db_pool_timeouts_total counter\n", text, StringComparison.Ordinal);
        Assert.Contains("ipahub_db_pool_timeouts_total 4\n", text, StringComparison.Ordinal);
        Assert.DoesNotContain("pool_name", text, StringComparison.Ordinal);
        Assert.DoesNotContain("User ID", text, StringComparison.Ordinal);
    }
}
