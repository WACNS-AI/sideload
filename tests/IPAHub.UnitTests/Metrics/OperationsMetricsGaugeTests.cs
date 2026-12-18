using System.Diagnostics.Metrics;
using IPAHub.Infrastructure.Operations;
using Microsoft.Extensions.DependencyInjection;

namespace IPAHub.UnitTests.Metrics;

/// <summary>The gauges and counters of <see cref="OperationsMetrics"/>, read with a listener scoped to this test's meter factory.</summary>
public sealed class OperationsMetricsGaugeTests : IDisposable
{
    private readonly ServiceProvider _services = new ServiceCollection().AddMetrics().BuildServiceProvider();
    private readonly string _poolMeterName = "MySqlConnector.Test." + Guid.NewGuid().ToString("N")[..8];
    private readonly Meter _poolMeter;
    private readonly DbPoolMetrics _pool;
    private readonly OperationsMetrics _metrics;
    private readonly MeterListener _listener = new();
    private readonly List<(string Name, double Value, KeyValuePair<string, object?>[] Tags)> _seen = [];

    public OperationsMetricsGaugeTests()
    {
        _poolMeter = new Meter(_poolMeterName);
        _pool = new DbPoolMetrics(_poolMeterName);
        var factory = _services.GetRequiredService<IMeterFactory>();
        _metrics = new OperationsMetrics(factory, _pool);
        _listener.InstrumentPublished = (i, l) =>
        {
            if (ReferenceEquals(i.Meter.Scope, factory)) l.EnableMeasurementEvents(i);
        };
        _listener.SetMeasurementEventCallback<long>((i, v, tags, _) => _seen.Add((i.Name, v, tags.ToArray())));
        _listener.SetMeasurementEventCallback<double>((i, v, tags, _) => _seen.Add((i.Name, v, tags.ToArray())));
        _listener.Start();
    }

    public void Dispose()
    {
        _listener.Dispose();
        _metrics.Dispose();
        _pool.Dispose();
        _poolMeter.Dispose();
        _services.Dispose();
    }

    private List<(string Name, double Value, KeyValuePair<string, object?>[] Tags)> Collect()
    {
        _seen.Clear();
        _listener.RecordObservableInstruments();
        return [.. _seen];
    }

    private double? Value(string name) => Collect().Where(m => m.Name == name).Select(m => (double?)m.Value).SingleOrDefault();

    [Fact]
    public void Publication_size_file_count_backup_age_and_failure_flags_are_reported()
    {
        _metrics.Update(new OperationsSnapshot(10, 0, null, 50, 0, 0, PublicationBytes: 123_456, PublicationFiles: 14, BackupAgeSeconds: 7200,
            LatestBackupFailed: true, LatestRestoreDrillFailed: false));

        Assert.Equal(123_456, Value("ipahub.publication.size"));
        Assert.Equal(14, Value("ipahub.publication.files"));
        Assert.Equal(7200, Value("ipahub.backup.age"));
        Assert.Equal(1, Value("ipahub.backup.last_failed"));
        Assert.Equal(0, Value("ipahub.backup.restore_drill.last_failed"));
    }

    [Fact]
    public void Unknown_values_report_no_point_instead_of_zero()
    {
        _metrics.Update(new OperationsSnapshot(null, 0, null, null, 0, 0));
        var names = Collect().Select(m => m.Name).ToHashSet();
        Assert.DoesNotContain("ipahub.publication.size", names);
        Assert.DoesNotContain("ipahub.publication.files", names);
        Assert.DoesNotContain("ipahub.backup.age", names);
        Assert.DoesNotContain("ipahub.backup.last_failed", names);
        Assert.DoesNotContain("ipahub.backup.restore_drill.last_failed", names);
        Assert.DoesNotContain("ipahub.db.pool.max", names); // no pool has reported a maximum
        Assert.Contains("ipahub.db.pool.connections", names); // counts are known (zero) even before the first connection
    }

    [Fact]
    public void Pool_gauges_mirror_the_connector_instruments_without_the_pool_name()
    {
        var usage = _poolMeter.CreateUpDownCounter<int>(DbPoolMetrics.UsageInstrument);
        var timeouts = _poolMeter.CreateCounter<int>(DbPoolMetrics.TimeoutsInstrument);
        var pending = _poolMeter.CreateUpDownCounter<int>(DbPoolMetrics.PendingInstrument);
        _poolMeter.CreateObservableUpDownCounter(DbPoolMetrics.MaxInstrument,
            () => new Measurement<int>(100, new KeyValuePair<string, object?>("pool.name", "Server=db;User ID=ipahub")));
        var pool = new KeyValuePair<string, object?>("pool.name", "Server=db;User ID=ipahub");
        usage.Add(3, pool, new KeyValuePair<string, object?>("state", "idle"));
        usage.Add(2, pool, new KeyValuePair<string, object?>("state", "used"));
        pending.Add(4, pool);
        timeouts.Add(1, pool);

        var all = Collect();
        var connections = all.Where(m => m.Name == "ipahub.db.pool.connections").ToList();
        Assert.Equal(3, connections.Single(m => m.Tags.Single().Value as string == "idle").Value);
        Assert.Equal(2, connections.Single(m => m.Tags.Single().Value as string == "used").Value);
        Assert.Equal(100, all.Single(m => m.Name == "ipahub.db.pool.max").Value);
        Assert.Equal(4, all.Single(m => m.Name == "ipahub.db.pool.pending_requests").Value);
        Assert.Equal(1, all.Single(m => m.Name == "ipahub.db.pool.timeouts").Value);
        Assert.DoesNotContain(all, m => m.Tags.Any(t => t.Key == "pool.name"));
    }

    [Fact]
    public void Fetch_bytes_is_a_counter_by_outcome()
    {
        _metrics.SourceFetchBytes.Add(2048, new KeyValuePair<string, object?>("outcome", "Changed"));
        var m = Assert.Single(_seen, x => x.Name == "ipahub.source.fetch.bytes");
        Assert.Equal(2048, m.Value);
        Assert.Equal("Changed", m.Tags.Single(t => t.Key == "outcome").Value);
        Assert.Equal("By", _metrics.SourceFetchBytes.Unit);
    }
}
