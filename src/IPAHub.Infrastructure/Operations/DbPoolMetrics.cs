using System.Diagnostics.Metrics;
using System.Runtime.CompilerServices;

namespace IPAHub.Infrastructure.Operations;

/// <summary>Connection-pool totals across every MySqlConnector pool in this process. <see cref="Max"/> is null until a pool
/// has reported its maximum size (no pool exists yet).</summary>
public sealed record DbPoolSample(long Idle, long Used, long? Max, long Pending, long Timeouts);

/// <summary>
/// Mirrors MySqlConnector's own connection-pool instruments (meter "MySqlConnector": db.client.connections.usage by
/// state, .max, .pending_requests, .timeouts) so <see cref="OperationsMetrics"/> can expose them without a new package.
/// Usage and pending requests are up/down counters that only report changes, so the listener has to exist before the
/// first connection opens: <see cref="Shared"/> is started by this assembly's module initializer, which runs before any
/// other code in IPAHub.Infrastructure (and therefore before <c>Db</c> opens a connection). The pool.name tag is derived
/// from the connection string; it is used only to keep pools apart in memory and is never exported.
/// </summary>
public sealed class DbPoolMetrics : IDisposable
{
    public const string MySqlConnectorMeterName = "MySqlConnector";
    internal const string UsageInstrument = "db.client.connections.usage";
    internal const string MaxInstrument = "db.client.connections.max";
    internal const string PendingInstrument = "db.client.connections.pending_requests";
    internal const string TimeoutsInstrument = "db.client.connections.timeouts";

    private static readonly HashSet<string> Mirrored = new(StringComparer.Ordinal) { UsageInstrument, MaxInstrument, PendingInstrument, TimeoutsInstrument };

    private readonly string _meterName;
    private readonly MeterListener _listener;
    private readonly Lock _lock = new();
    private readonly Lock _sampleGate = new();
    private readonly Dictionary<string, PoolCounts> _pools = new(StringComparer.Ordinal);
    private Dictionary<string, long>? _collectingMax;

    /// <summary>The process-wide listener on MySqlConnector's meter.</summary>
    public static DbPoolMetrics Shared { get; } = new(MySqlConnectorMeterName);

    internal DbPoolMetrics(string meterName)
    {
        _meterName = meterName;
        _listener = new MeterListener
        {
            InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == _meterName && Mirrored.Contains(instrument.Name)) listener.EnableMeasurementEvents(instrument);
            },
        };
        _listener.SetMeasurementEventCallback<int>((i, v, tags, _) => OnMeasurement(i.Name, v, tags));
        _listener.SetMeasurementEventCallback<long>((i, v, tags, _) => OnMeasurement(i.Name, v, tags));
        _listener.Start();
    }

    /// <summary>Current totals. Pulls the pools' maximum sizes (an observable instrument: reads pool settings, no I/O).
    /// Idle and used never go below zero, even if a connection somehow opened before the listener started.</summary>
    public DbPoolSample Sample()
    {
        lock (_sampleGate)
        {
            var max = new Dictionary<string, long>(StringComparer.Ordinal);
            _collectingMax = max;
            try
            {
                _listener.RecordObservableInstruments();
            }
            finally
            {
                _collectingMax = null;
            }

            lock (_lock)
            {
                long idle = 0, used = 0, pending = 0, timeouts = 0;
                foreach (var p in _pools.Values)
                {
                    idle += Math.Max(0, p.Idle);
                    used += Math.Max(0, p.Used);
                    pending += Math.Max(0, p.Pending);
                    timeouts += p.Timeouts;
                }

                return new DbPoolSample(idle, used, max.Count == 0 ? null : max.Values.Sum(), pending, timeouts);
            }
        }
    }

    /// <summary>Totals for one pool by its MySqlConnector pool name; for tests that must not see other pools in the process.</summary>
    internal (long Idle, long Used, long Pending, long Timeouts)? ForPool(string poolName)
    {
        lock (_lock)
            return _pools.TryGetValue(poolName, out var p) ? (p.Idle, p.Used, p.Pending, p.Timeouts) : null;
    }

    private void OnMeasurement(string instrument, long value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        string pool = "", state = "";
        foreach (var tag in tags)
        {
            if (tag.Key == "pool.name") pool = tag.Value as string ?? "";
            else if (tag.Key == "state") state = tag.Value as string ?? "";
        }

        if (instrument == MaxInstrument)
        {
            var collecting = _collectingMax;
            if (collecting is not null) collecting[pool] = value;
            return;
        }

        lock (_lock)
        {
            if (!_pools.TryGetValue(pool, out var p)) _pools[pool] = p = new PoolCounts();
            switch (instrument)
            {
                case UsageInstrument when state == "idle":
                    p.Idle += value;
                    break;
                case UsageInstrument when state == "used":
                    p.Used += value;
                    break;
                case PendingInstrument:
                    p.Pending += value;
                    break;
                case TimeoutsInstrument:
                    p.Timeouts += value;
                    break;
            }
        }
    }

    public void Dispose() => _listener.Dispose();

    private sealed class PoolCounts
    {
        public long Idle;
        public long Used;
        public long Pending;
        public long Timeouts;
    }
}

internal static class DbPoolMetricsStartup
{
    /// <summary>Starts <see cref="DbPoolMetrics.Shared"/> when this assembly loads, before any connection can open.</summary>
#pragma warning disable CA2255 // Deliberate: the up/down counters must be observed from the very first pooled connection.
    [ModuleInitializer]
    internal static void Start() => _ = DbPoolMetrics.Shared;
#pragma warning restore CA2255
}
