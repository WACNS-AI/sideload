using System.Diagnostics.Metrics;
using IPAHub.Host.Operations;
using OpenTelemetry;
using OpenTelemetry.Metrics;

namespace IPAHub.IntegrationTests.Operations;

/// <summary>The Prometheus text writer against a real OpenTelemetry SDK pipeline (no database needed).</summary>
public sealed class PrometheusTextTests
{
    [Fact]
    public async Task Counters_gauges_and_histograms_are_exposed_in_text_format()
    {
        var meterName = "IPAHub.Test." + Guid.NewGuid().ToString("N")[..8];
        using var scraper = new PrometheusScraper();
        using var provider = Sdk.CreateMeterProviderBuilder().AddMeter(meterName).AddReader(scraper.Reader).Build();
        using var meter = new Meter(meterName);

        var fetches = meter.CreateCounter<long>("ipahub.source.fetches", "{fetch}", "Source fetches by outcome.");
        fetches.Add(3, new KeyValuePair<string, object?>("outcome", "Changed"));
        fetches.Add(1, new KeyValuePair<string, object?>("outcome", "Rejected \"bad\"\nline"));
        var duration = meter.CreateHistogram<double>("ipahub.source.fetch.duration", "s");
        duration.Record(0.2);
        duration.Record(3);
        meter.CreateObservableGauge("ipahub.disk.used_percent", () => 81.5, "%");

        var text = await scraper.ScrapeAsync(CancellationToken.None);

        Assert.Contains("# HELP ipahub_source_fetches_total Source fetches by outcome.\n", text, StringComparison.Ordinal);
        Assert.Contains("# TYPE ipahub_source_fetches_total counter\n", text, StringComparison.Ordinal);
        Assert.Contains("ipahub_source_fetches_total{outcome=\"Changed\"} 3\n", text, StringComparison.Ordinal);
        Assert.Contains("ipahub_source_fetches_total{outcome=\"Rejected \\\"bad\\\"\\nline\"} 1\n", text, StringComparison.Ordinal);
        Assert.Contains("# TYPE ipahub_source_fetch_duration_seconds histogram\n", text, StringComparison.Ordinal);
        Assert.Contains("ipahub_source_fetch_duration_seconds_bucket{le=\"+Inf\"} 2\n", text, StringComparison.Ordinal);
        Assert.Contains("ipahub_source_fetch_duration_seconds_count 2\n", text, StringComparison.Ordinal);
        Assert.Contains("ipahub_source_fetch_duration_seconds_sum 3.2\n", text, StringComparison.Ordinal);
        Assert.Contains("ipahub_disk_used_percent 81.5\n", text, StringComparison.Ordinal);

        // Cumulative: a second scrape keeps totals.
        fetches.Add(2, new KeyValuePair<string, object?>("outcome", "Changed"));
        Assert.Contains("ipahub_source_fetches_total{outcome=\"Changed\"} 5\n", await scraper.ScrapeAsync(CancellationToken.None), StringComparison.Ordinal);
    }
}
