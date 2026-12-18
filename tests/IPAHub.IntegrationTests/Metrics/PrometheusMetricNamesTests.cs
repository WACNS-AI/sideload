using System.Diagnostics.Metrics;
using IPAHub.Host.Operations;
using OpenTelemetry;
using OpenTelemetry.Metrics;

namespace IPAHub.IntegrationTests.Metrics;

/// <summary>
/// The exposition names of the fetch-bytes, publication, backup and connection-pool instruments, through the real SDK
/// pipeline and <see cref="PrometheusScraper"/>. The instruments are recreated on a test meter with the same names,
/// units and kinds as <c>OperationsMetrics</c>, so other tests' "IPAHub" meters in this process cannot interfere.
/// </summary>
public sealed class PrometheusMetricNamesTests
{
    [Fact]
    public async Task New_instruments_get_prometheus_names_with_unit_suffixes()
    {
        var meterName = "IPAHub.Test." + Guid.NewGuid().ToString("N")[..8];
        using var scraper = new PrometheusScraper();
        using var provider = Sdk.CreateMeterProviderBuilder().AddMeter(meterName).AddReader(scraper.Reader).Build();
        using var meter = new Meter(meterName);

        meter.CreateCounter<long>("ipahub.source.fetch.bytes", "By", "Bytes received by source fetches.")
            .Add(4096, new KeyValuePair<string, object?>("outcome", "Changed"));
        meter.CreateObservableGauge("ipahub.publication.size", () => 3072L, "By");
        meter.CreateObservableGauge("ipahub.publication.files", () => 14L, "{file}");
        meter.CreateObservableGauge("ipahub.backup.age", () => 7200.5, "s");
        meter.CreateObservableGauge("ipahub.backup.last_failed", () => 1L, null, "1 when the newest backup attempt failed.");
        meter.CreateObservableGauge("ipahub.db.pool.connections", () => new[]
        {
            new Measurement<long>(3, new KeyValuePair<string, object?>("state", "idle")),
            new Measurement<long>(2, new KeyValuePair<string, object?>("state", "used")),
        }, "{connection}");
        meter.CreateObservableCounter("ipahub.db.pool.timeouts", () => 4L, "{timeout}");

        var text = await scraper.ScrapeAsync(CancellationToken.None);

        Assert.Contains("# TYPE ipahub_source_fetch_bytes_total counter\n", text, StringComparison.Ordinal);
        Assert.Contains("ipahub_source_fetch_bytes_total{outcome=\"Changed\"} 4096\n", text, StringComparison.Ordinal);
        Assert.Contains("# TYPE ipahub_publication_size_bytes gauge\n", text, StringComparison.Ordinal);
        Assert.Contains("ipahub_publication_size_bytes 3072\n", text, StringComparison.Ordinal);
        Assert.Contains("ipahub_publication_files 14\n", text, StringComparison.Ordinal);
        Assert.Contains("ipahub_backup_age_seconds 7200.5\n", text, StringComparison.Ordinal);
        Assert.Contains("# HELP ipahub_backup_last_failed 1 when the newest backup attempt failed.\n", text, StringComparison.Ordinal);
        Assert.Contains("ipahub_backup_last_failed 1\n", text, StringComparison.Ordinal);
        Assert.Contains("ipahub_db_pool_connections{state=\"idle\"} 3\n", text, StringComparison.Ordinal);
        Assert.Contains("ipahub_db_pool_connections{state=\"used\"} 2\n", text, StringComparison.Ordinal);
        Assert.Contains("# TYPE ipahub_db_pool_timeouts_total counter\n", text, StringComparison.Ordinal);
        Assert.Contains("ipahub_db_pool_timeouts_total 4\n", text, StringComparison.Ordinal);
    }
}
