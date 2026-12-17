using System.Globalization;
using System.Text;
using OpenTelemetry;
using OpenTelemetry.Metrics;

namespace IPAHub.Host.Operations;

/// <summary>
/// Prometheus text exposition (format 0.0.4) of everything the OpenTelemetry SDK collects, pulled on demand by
/// <see cref="PrometheusScraper"/>. Written against the SDK's public metric API because the pinned
/// OpenTelemetry.Exporter.Prometheus.AspNetCore 1.12.0-beta.1 returns empty scrapes with SDK 1.20.1. A plain
/// <see cref="BaseExportingMetricReader"/> has no timer, so it exports only when a scrape calls Collect.
/// </summary>
public sealed class PrometheusTextExporter : BaseExporter<Metric>
{
    private StringBuilder? _target;

    internal void Begin(StringBuilder target) => _target = target;

    internal void End() => _target = null;

    public override ExportResult Export(in Batch<Metric> batch)
    {
        var sb = _target;
        if (sb is null) return ExportResult.Success;
        var sections = new SortedDictionary<string, (string Type, string? Help, StringBuilder Lines)>(StringComparer.Ordinal);
        foreach (var metric in batch) PrometheusText.Append(metric, sections);
        foreach (var (name, (type, help, lines)) in sections)
        {
            if (!string.IsNullOrEmpty(help)) sb.Append("# HELP ").Append(name).Append(' ').Append(PrometheusText.EscapeHelp(help)).Append('\n');
            sb.Append("# TYPE ").Append(name).Append(' ').Append(type).Append('\n');
            sb.Append(lines);
        }

        return ExportResult.Success;
    }
}

/// <summary>Owns the pull reader registered with the meter provider and serializes scrapes.</summary>
public sealed class PrometheusScraper : IDisposable
{
    public const string ContentType = "text/plain; version=0.0.4; charset=utf-8";

    private readonly PrometheusTextExporter _exporter = new();
    private readonly SemaphoreSlim _gate = new(1, 1);

    public PrometheusScraper()
    {
        Reader = new BaseExportingMetricReader(_exporter) { TemporalityPreference = MetricReaderTemporalityPreference.Cumulative };
    }

    public MetricReader Reader { get; }

    public async Task<string> ScrapeAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var sb = new StringBuilder(16 * 1024);
            _exporter.Begin(sb);
            try
            {
                Reader.Collect(5000);
            }
            finally
            {
                _exporter.End();
            }

            return sb.ToString();
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose()
    {
        _gate.Dispose();
        // The reader belongs to the meter provider, which disposes it on shutdown.
    }
}

internal static class PrometheusText
{
    public static void Append(Metric metric, SortedDictionary<string, (string Type, string? Help, StringBuilder Lines)> sections)
    {
        string type;
        switch (metric.MetricType)
        {
            case MetricType.LongSum:
            case MetricType.DoubleSum:
                type = "counter";
                break;
            case MetricType.LongGauge:
            case MetricType.DoubleGauge:
            case MetricType.LongSumNonMonotonic:
            case MetricType.DoubleSumNonMonotonic:
                type = "gauge";
                break;
            case MetricType.Histogram:
                type = "histogram";
                break;
            default:
                return; // exponential histograms are not configured and have no 0.0.4 text form
        }

        var name = MetricName(metric.Name, metric.Unit, type == "counter");
        if (!sections.TryGetValue(name, out var section))
            sections[name] = section = (type, metric.Description, new StringBuilder());
        else if (section.Type != type)
            return; // same name with a different type would make the exposition invalid
        var sb = section.Lines;

        foreach (ref readonly var point in metric.GetMetricPoints())
        {
            var labels = Labels(point.Tags);
            switch (metric.MetricType)
            {
                case MetricType.LongSum:
                case MetricType.LongSumNonMonotonic:
                    Line(sb, name, labels, null, Long(point.GetSumLong()));
                    break;
                case MetricType.DoubleSum:
                case MetricType.DoubleSumNonMonotonic:
                    Line(sb, name, labels, null, Double(point.GetSumDouble()));
                    break;
                case MetricType.LongGauge:
                    Line(sb, name, labels, null, Long(point.GetGaugeLastValueLong()));
                    break;
                case MetricType.DoubleGauge:
                    Line(sb, name, labels, null, Double(point.GetGaugeLastValueDouble()));
                    break;
                case MetricType.Histogram:
                    long cumulative = 0;
                    foreach (var bucket in point.GetHistogramBuckets())
                    {
                        cumulative += bucket.BucketCount;
                        var le = double.IsPositiveInfinity(bucket.ExplicitBound) ? "+Inf" : Double(bucket.ExplicitBound);
                        Line(sb, name + "_bucket", labels, le, Long(cumulative));
                    }

                    Line(sb, name + "_sum", labels, null, Double(point.GetHistogramSum()));
                    Line(sb, name + "_count", labels, null, Long(point.GetHistogramCount()));
                    break;
            }
        }
    }

    private static void Line(StringBuilder sb, string name, string labels, string? le, string value)
    {
        sb.Append(name);
        if (labels.Length > 0 || le is not null)
        {
            sb.Append('{').Append(labels);
            if (le is not null)
            {
                if (labels.Length > 0) sb.Append(',');
                sb.Append("le=\"").Append(le).Append('"');
            }

            sb.Append('}');
        }

        sb.Append(' ').Append(value).Append('\n');
    }

    private static string Labels(ReadOnlyTagCollection tags)
    {
        var sb = new StringBuilder();
        foreach (var tag in tags)
        {
            if (sb.Length > 0) sb.Append(',');
            sb.Append(Sanitize(tag.Key)).Append("=\"").Append(EscapeLabel(Convert.ToString(tag.Value, CultureInfo.InvariantCulture) ?? "")).Append('"');
        }

        return sb.ToString();
    }

    internal static string MetricName(string name, string? unit, bool counter)
    {
        var n = Sanitize(name);
        var suffix = UnitSuffix(unit);
        if (suffix.Length > 0 && !n.EndsWith("_" + suffix, StringComparison.Ordinal)) n += "_" + suffix;
        if (counter && !n.EndsWith("_total", StringComparison.Ordinal)) n += "_total";
        return n;
    }

    private static string UnitSuffix(string? unit) => unit switch
    {
        null or "" => "",
        _ when unit.StartsWith('{') => "", // annotations such as {job} are not units
        "s" => "seconds",
        "ms" => "milliseconds",
        "By" => "bytes",
        "%" => "percent",
        "1" => "ratio",
        _ => Sanitize(unit),
    };

    internal static string Sanitize(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s)
            sb.Append(ch is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '_' or ':' ? ch : '_');
        if (sb.Length == 0 || char.IsAsciiDigit(sb[0])) sb.Insert(0, '_');
        return sb.ToString();
    }

    internal static string EscapeLabel(string v) => v.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal)
        .Replace("\n", "\\n", StringComparison.Ordinal);

    internal static string EscapeHelp(string v) => v.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal);

    private static string Long(long v) => v.ToString(CultureInfo.InvariantCulture);

    private static string Double(double v) => v switch
    {
        double.PositiveInfinity => "+Inf",
        double.NegativeInfinity => "-Inf",
        _ when double.IsNaN(v) => "NaN",
        _ => v.ToString("R", CultureInfo.InvariantCulture),
    };
}
