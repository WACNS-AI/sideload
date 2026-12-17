using System.Globalization;
using Dapper;
using IPAHub.Infrastructure.Persistence;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MySqlConnector;

namespace IPAHub.Infrastructure.Operations;

public enum DatabaseState
{
    Up,
    Down,
}

public enum OutageMessageKind
{
    Down,
    Reminder,
    Recovered,
}

/// <summary>A finished outage: from the first failed probe of the run that declared it to the probe that ended it.</summary>
public sealed record DatabaseOutage(DateTimeOffset Since, DateTimeOffset LastFailureAt, DateTimeOffset RecoveredAt, string? LastError);

/// <summary>Result of one probe observation: whether it changed the state.</summary>
public sealed record DatabaseObservation(bool WentDown, DatabaseOutage? Recovered);

/// <summary>A message due to one channel now.</summary>
public sealed record DueOutageMessage(string ChannelKey, OutageMessageKind Kind, DatabaseState State);

/// <summary>
/// In-memory database availability state with hysteresis and per-channel rate limiting (spec §15 "alerts on DB failure").
/// Nothing here touches MySQL, so it keeps working while the database is down. The outage is declared after
/// <c>failuresToAlert</c> consecutive failed probes and over after <c>successesToRecover</c> consecutive good ones. Each
/// channel is told the current state when it differs from what it was last told, a reminder while the outage lasts, and
/// never more than one message per <c>minInterval</c> (a failed delivery waits the same interval before retrying), so a
/// flapping database coalesces into the state current at the end of the window instead of a message per flip.
/// Thread-safe.
/// </summary>
public sealed class DatabaseOutageTracker(int failuresToAlert, int successesToRecover, TimeSpan reminder, TimeSpan minInterval)
{
    private sealed class ChannelState
    {
        public DatabaseState Notified = DatabaseState.Up;
        public DateTimeOffset? LastSentAt;
        public DateTimeOffset? LastAttemptAt;
    }

    private readonly Lock _lock = new();
    private readonly int _failuresToAlert = Math.Max(1, failuresToAlert);
    private readonly int _successesToRecover = Math.Max(1, successesToRecover);
    private readonly Dictionary<string, ChannelState> _channels = new(StringComparer.Ordinal);
    private int _failures;
    private int _successes;
    private DateTimeOffset? _firstFailureAt;
    private DateTimeOffset? _lastFailureAt;

    public DatabaseState State { get; private set; } = DatabaseState.Up;
    /// <summary>First failed probe of the current outage (or of the failure run in progress).</summary>
    public DateTimeOffset? DownSince => _firstFailureAt;
    public string? LastError { get; private set; }

    public DatabaseObservation Observe(bool ok, DateTimeOffset now, string? error = null)
    {
        lock (_lock)
        {
            if (!ok)
            {
                _successes = 0;
                _failures++;
                _firstFailureAt ??= now;
                _lastFailureAt = now;
                LastError = error;
                if (State == DatabaseState.Up && _failures >= _failuresToAlert)
                {
                    State = DatabaseState.Down;
                    return new DatabaseObservation(true, null);
                }

                return new DatabaseObservation(false, null);
            }

            _failures = 0;
            if (State == DatabaseState.Up)
            {
                // A failure run too short to be an outage is forgotten.
                _firstFailureAt = null;
                _lastFailureAt = null;
                return new DatabaseObservation(false, null);
            }

            _successes++;
            if (_successes < _successesToRecover) return new DatabaseObservation(false, null);
            var outage = new DatabaseOutage(_firstFailureAt ?? now, _lastFailureAt ?? now, now, LastError);
            State = DatabaseState.Up;
            _successes = 0;
            _firstFailureAt = null;
            _lastFailureAt = null;
            return new DatabaseObservation(false, outage);
        }
    }

    /// <summary>Messages due now, one at most per channel. Channels no longer listed are forgotten.</summary>
    public IReadOnlyList<DueOutageMessage> Due(IEnumerable<string> channelKeys, DateTimeOffset now)
    {
        lock (_lock)
        {
            var keys = channelKeys.Distinct(StringComparer.Ordinal).ToList();
            foreach (var gone in _channels.Keys.Except(keys, StringComparer.Ordinal).ToList()) _channels.Remove(gone);
            var due = new List<DueOutageMessage>();
            foreach (var key in keys)
            {
                if (!_channels.TryGetValue(key, out var ch)) _channels[key] = ch = new ChannelState();
                if (ch.LastAttemptAt is { } attempted && now - attempted < minInterval && now >= attempted) continue;
                if (State != ch.Notified)
                    due.Add(new DueOutageMessage(key, State == DatabaseState.Down ? OutageMessageKind.Down : OutageMessageKind.Recovered, State));
                else if (State == DatabaseState.Down && (ch.LastSentAt is not { } sent || now - sent >= reminder))
                    due.Add(new DueOutageMessage(key, OutageMessageKind.Reminder, State));
            }

            return due;
        }
    }

    public void Delivered(string channelKey, DatabaseState state, bool success, DateTimeOffset now)
    {
        lock (_lock)
        {
            if (!_channels.TryGetValue(channelKey, out var ch)) _channels[channelKey] = ch = new ChannelState();
            ch.LastAttemptAt = now;
            if (!success) return;
            ch.Notified = state;
            ch.LastSentAt = now;
        }
    }
}

/// <summary>Checks that MySQL answers. Must not throw for a database failure; it reports it.</summary>
public interface IDatabaseProbe
{
    /// <returns>Null when the database answered, otherwise a short error category (never exception text or a connection string).</returns>
    Task<string?> ProbeAsync(TimeSpan timeout, CancellationToken ct);
}

public sealed class MySqlDatabaseProbe(Db db) : IDatabaseProbe
{
    public async Task<string?> ProbeAsync(TimeSpan timeout, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);
        try
        {
            await using var c = await db.OpenAsync(deadline.Token);
            await c.ExecuteScalarAsync<int>(new CommandDefinition("SELECT 1", commandTimeout: Math.Max(1, (int)timeout.TotalSeconds),
                cancellationToken: deadline.Token));
            return null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return "timeout";
        }
        catch (MySqlException ex)
        {
            return "mysql_" + ex.ErrorCode.ToString().ToLowerInvariant();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return ex.GetType().Name;
        }
    }
}

/// <summary>What the outage alerter needs from the database while it is reachable.</summary>
public interface IDatabaseAlertStore
{
    /// <summary>Enabled channels with an enabled subscription that a critical database incident would notify.</summary>
    Task<IReadOnlyList<DatabaseAlertChannel>> ListAlertChannelsAsync(CancellationToken ct);

    /// <summary>Records a finished outage as a resolved incident (no outbox rows: it was notified directly).</summary>
    Task RecordOutageAsync(DatabaseOutage outage, CancellationToken ct);
}

public sealed record DatabaseProbeResult(DatabaseState State, string? Error, int Sent, int Failed);

/// <summary>
/// Probes the database and notifies the configured channels directly (no outbox, no MySQL) when it has been unreachable
/// for <see cref="DatabaseAlertOptions.FailuresToAlert"/> consecutive probes, with reminders and a recovery message
/// (spec §15). Channels: <see cref="DatabaseAlertOptions.Channels"/> from configuration plus, when enabled, the incident
/// channels from the database, cached while it is reachable. Finished outages are recorded as resolved incidents once
/// the database accepts writes again. Messages are fixed text: no hosts, connection strings or exception messages.
/// </summary>
public sealed class DatabaseOutageAlerter(
    IDatabaseProbe probe,
    IDatabaseAlertStore store,
    NotificationSender sender,
    IOptionsMonitor<DatabaseAlertOptions> options,
    TimeProvider clock,
    ILogger<DatabaseOutageAlerter> log)
{
    private readonly Lock _lock = new();
    private readonly List<DatabaseOutage> _unrecorded = [];
    private DatabaseOutageTracker? _tracker;
    private IReadOnlyList<DatabaseAlertChannel> _cachedChannels = [];
    private DateTimeOffset? _channelsLoadedAt;

    public DatabaseState State => Tracker().State;

    private DatabaseOutageTracker Tracker()
    {
        lock (_lock)
        {
            if (_tracker is not null) return _tracker;
            var o = options.CurrentValue;
            return _tracker = new DatabaseOutageTracker(o.FailuresToAlert, o.SuccessesToRecover, TimeSpan.FromMinutes(Math.Clamp(o.ReminderMinutes, 5, 10080)),
                TimeSpan.FromSeconds(Math.Clamp(o.MinMessageIntervalSeconds, 10, 86400)));
        }
    }

    public async Task<DatabaseProbeResult> ProbeOnceAsync(CancellationToken ct)
    {
        var o = options.CurrentValue;
        var tracker = Tracker();
        var error = await probe.ProbeAsync(TimeSpan.FromSeconds(Math.Clamp(o.ProbeTimeoutSeconds, 1, 120)), ct);
        var now = clock.GetUtcNow();
        var observation = tracker.Observe(error is null, now, error);

        if (observation.WentDown)
            log.LogError("Database unreachable for {Failures} consecutive probes since {Since:O} ({Error})", Math.Max(1, o.FailuresToAlert),
                tracker.DownSince, error);
        else if (error is not null)
            log.LogWarning("Database probe failed ({Error})", error);
        if (observation.Recovered is { } outage)
        {
            log.LogWarning("Database reachable again after {Minutes:0.#} minutes", (outage.RecoveredAt - outage.Since).TotalMinutes);
            lock (_lock) _unrecorded.Add(outage);
        }

        if (error is null) await WhileUpAsync(o, now, ct);

        var channels = Channels(o);
        int sent = 0, failed = 0;
        foreach (var due in tracker.Due(channels.Keys, now))
        {
            var channel = channels[due.ChannelKey];
            var body = Body(due.Kind, tracker, now);
            DeliveryResult result;
            try
            {
                result = await sender.SendAsync(channel.Kind, channel.SecretRef, channel.Target, body, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                result = new DeliveryResult(false, ex.GetType().Name);
            }

            tracker.Delivered(due.ChannelKey, due.State, result.Success, clock.GetUtcNow());
            if (result.Success) sent++;
            else
            {
                failed++;
                log.LogWarning("Database {Kind} alert to a {ChannelKind} channel failed: {Error}", due.Kind, channel.Kind, result.Error);
            }
        }

        return new DatabaseProbeResult(tracker.State, error, sent, failed);
    }

    /// <summary>The database answered: record finished outages and refresh the cached channel list (both best effort).</summary>
    private async Task WhileUpAsync(DatabaseAlertOptions o, DateTimeOffset now, CancellationToken ct)
    {
        List<DatabaseOutage> pending;
        lock (_lock) pending = [.. _unrecorded];
        foreach (var outage in pending)
        {
            try
            {
                await store.RecordOutageAsync(outage, ct);
                lock (_lock) _unrecorded.Remove(outage);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogWarning("Could not record the database outage yet: {Error}", ex.GetType().Name);
                break;
            }
        }

        if (!o.UseDatabaseChannels)
        {
            _cachedChannels = [];
            return;
        }

        if (_channelsLoadedAt is { } loaded && now - loaded < TimeSpan.FromMinutes(Math.Clamp(o.ChannelRefreshMinutes, 1, 1440)) && now >= loaded) return;
        try
        {
            _cachedChannels = await store.ListAlertChannelsAsync(ct);
            _channelsLoadedAt = now;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Keep the previous copy: it is exactly what is needed if the database is going down.
            log.LogWarning("Could not refresh database alert channels: {Error}", ex.GetType().Name);
        }
    }

    private Dictionary<string, DatabaseAlertChannel> Channels(DatabaseAlertOptions o)
    {
        var all = new Dictionary<string, DatabaseAlertChannel>(StringComparer.Ordinal);
        foreach (var ch in o.Channels.Concat(o.UseDatabaseChannels ? _cachedChannels : []))
        {
            if (ch is null || string.IsNullOrWhiteSpace(ch.Kind) || string.IsNullOrWhiteSpace(ch.SecretRef)) continue;
            all.TryAdd(ChannelKey(ch), ch);
        }

        return all;
    }

    internal static string ChannelKey(DatabaseAlertChannel ch) =>
        string.Join('\u001f', ch.Kind.Trim().ToLowerInvariant(), ch.SecretRef.Trim(), ch.Target?.Trim() ?? "");

    internal static string Body(OutageMessageKind kind, DatabaseOutageTracker tracker, DateTimeOffset now)
    {
        var since = tracker.DownSince ?? now;
        var minutes = Math.Max(0, (now - since).TotalMinutes);
        var title = kind switch
        {
            OutageMessageKind.Down => Inv($"Database unreachable since {since.UtcDateTime:yyyy-MM-dd HH:mm} UTC ({tracker.LastError ?? "unknown"}); ingestion and publication are stalled"),
            OutageMessageKind.Reminder => Inv($"Database still unreachable after {minutes:0} minutes ({tracker.LastError ?? "unknown"})"),
            _ => "Database reachable again",
        };
        var eventType = kind == OutageMessageKind.Recovered ? NotificationEvents.IncidentResolved : NotificationEvents.IncidentOpened;
        return NotificationText.ForIncident(eventType, IncidentKinds.DatabaseUnavailable, IncidentSeverity.Critical, title, now).Body;
    }

    private static string Inv(FormattableString s) => s.ToString(CultureInfo.InvariantCulture);
}
