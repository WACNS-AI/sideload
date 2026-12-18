using System.Diagnostics.Metrics;
using IPAHub.Infrastructure.Operations;

namespace IPAHub.UnitTests.Metrics;

/// <summary>The MySqlConnector pool mirror, fed by a test meter that publishes the same instrument names and tags.</summary>
public sealed class DbPoolMetricsTests : IDisposable
{
    private readonly string _meterName = "MySqlConnector.Test." + Guid.NewGuid().ToString("N")[..8];
    private readonly Meter _meter;
    private readonly DbPoolMetrics _pool;
    private readonly UpDownCounter<int> _usage;
    private readonly UpDownCounter<int> _pending;
    private readonly Counter<int> _timeouts;
    private readonly Dictionary<string, int> _max = new(StringComparer.Ordinal);

    public DbPoolMetricsTests()
    {
        _meter = new Meter(_meterName);
        _pool = new DbPoolMetrics(_meterName);
        _usage = _meter.CreateUpDownCounter<int>(DbPoolMetrics.UsageInstrument);
        _pending = _meter.CreateUpDownCounter<int>(DbPoolMetrics.PendingInstrument);
        _timeouts = _meter.CreateCounter<int>(DbPoolMetrics.TimeoutsInstrument);
        _meter.CreateObservableUpDownCounter(DbPoolMetrics.MaxInstrument,
            () => _max.Select(kv => new Measurement<int>(kv.Value, new KeyValuePair<string, object?>("pool.name", kv.Key))));
    }

    public void Dispose()
    {
        _pool.Dispose();
        _meter.Dispose();
    }

    private static KeyValuePair<string, object?> Pool(string name) => new("pool.name", name);

    private static KeyValuePair<string, object?> State(string state) => new("state", state);

    [Fact]
    public void Nothing_reported_yet_gives_zero_counts_and_unknown_maximum()
    {
        Assert.Equal(new DbPoolSample(0, 0, null, 0, 0), _pool.Sample());
    }

    [Fact]
    public void Usage_deltas_are_summed_per_state_across_pools()
    {
        _max["a"] = 100;
        _max["b"] = 20;
        // Pool a: two connections created idle, one taken into use. Pool b: one connection in use.
        _usage.Add(1, Pool("a"), State("idle"));
        _usage.Add(1, Pool("a"), State("idle"));
        _usage.Add(-1, Pool("a"), State("idle"));
        _usage.Add(1, Pool("a"), State("used"));
        _usage.Add(1, Pool("b"), State("used"));
        _pending.Add(1, Pool("b"));
        _pending.Add(1, Pool("b"));
        _pending.Add(-1, Pool("b"));
        _timeouts.Add(1, Pool("b"));

        Assert.Equal(new DbPoolSample(Idle: 1, Used: 2, Max: 120, Pending: 1, Timeouts: 1), _pool.Sample());
        Assert.Equal((1L, 1L, 0L, 0L), _pool.ForPool("a"));
        Assert.Equal((0L, 1L, 1L, 1L), _pool.ForPool("b"));
        Assert.Null(_pool.ForPool("c"));

        // Returning the connection to pool b.
        _usage.Add(-1, Pool("b"), State("used"));
        _usage.Add(1, Pool("b"), State("idle"));
        Assert.Equal(new DbPoolSample(Idle: 2, Used: 1, Max: 120, Pending: 1, Timeouts: 1), _pool.Sample());
    }

    [Fact]
    public void Maximum_follows_the_pools_that_still_exist()
    {
        _max["a"] = 50;
        Assert.Equal(50, _pool.Sample().Max);
        _max.Remove("a");
        Assert.Null(_pool.Sample().Max);
    }

    [Fact]
    public void A_pool_whose_opening_was_missed_never_reports_negative_counts()
    {
        _usage.Add(-1, Pool("a"), State("used"));
        _pending.Add(-1, Pool("a"));
        var s = _pool.Sample();
        Assert.Equal(0, s.Used);
        Assert.Equal(0, s.Pending);
    }

    [Fact]
    public void Instruments_of_other_meters_and_unknown_names_are_ignored()
    {
        using var other = new Meter("Other." + Guid.NewGuid().ToString("N")[..8]);
        other.CreateUpDownCounter<int>(DbPoolMetrics.UsageInstrument).Add(5, Pool("a"), State("used"));
        _meter.CreateUpDownCounter<int>("db.client.connections.something_else").Add(5, Pool("a"), State("used"));
        Assert.Equal(new DbPoolSample(0, 0, null, 0, 0), _pool.Sample());
    }

    [Fact]
    public void The_shared_listener_is_running_for_the_real_meter_name()
    {
        Assert.NotNull(DbPoolMetrics.Shared);
        Assert.Equal("MySqlConnector", DbPoolMetrics.MySqlConnectorMeterName);
        var s = DbPoolMetrics.Shared.Sample();
        Assert.True(s.Idle >= 0 && s.Used >= 0 && s.Pending >= 0 && s.Timeouts >= 0);
    }
}
