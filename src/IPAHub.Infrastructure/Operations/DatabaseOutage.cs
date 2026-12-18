using System.Globalization;
using System.Net.Sockets;
using Dapper;
using IPAHub.Infrastructure.Notifications;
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

/// <summary>
/// A database channel the outage alerter may notify, as read while the database was reachable: its encrypted stored
/// secret and/or its legacy SecretRef. <see cref="Id"/> is null when the store does not know channel ids.
/// </summary>
public sealed record AlertChannelRecord(long? Id, string Kind, string? SecretRef, string? Target, byte[]? SecretCiphertext);

/// <summary>What the outage alerter needs from the database while it is reachable.</summary>
public interface IDatabaseAlertStore
{
    /// <summary>Enabled channels with an enabled subscription that a critical database incident would notify, that have
    /// a SecretRef (channels with only a stored secret are listed by <see cref="ListAlertChannelRecordsAsync"/>).</summary>
    Task<IReadOnlyList<DatabaseAlertChannel>> ListAlertChannelsAsync(CancellationToken ct);

    /// <summary>Records a finished outage as a resolved incident (no outbox rows: it was notified directly).</summary>
    Task RecordOutageAsync(DatabaseOutage outage, CancellationToken ct);

    /// <summary>The same channels with their ids and encrypted stored secrets. Stores without stored secrets list
    /// <see cref="ListAlertChannelsAsync"/>.</summary>
    async Task<IReadOnlyList<AlertChannelRecord>> ListAlertChannelRecordsAsync(CancellationToken ct) =>
        (await ListAlertChannelsAsync(ct)).Select(c => new AlertChannelRecord(null, c.Kind, c.SecretRef, c.Target, null)).ToList();
}

public sealed record DatabaseProbeResult(DatabaseState State, string? Error, int Sent, int Failed);

/// <summary>
/// Probes the database and notifies the configured channels directly (no outbox, no MySQL) when it has been unreachable
/// for <see cref="DatabaseAlertOptions.FailuresToAlert"/> consecutive probes, with reminders and a recovery message
/// (spec §15). Channels: <see cref="DatabaseAlertOptions.Channels"/> from configuration plus, when enabled, the incident
/// channels from the database, cached while it is reachable. The cache holds the database channels with their stored
/// secrets already decrypted (or their SecretRef fallback), so alerts go out while MySQL is down; it is refreshed every
/// <see cref="DatabaseAlertOptions.ChannelRefreshMinutes"/> and on the next good probe after an admin change
/// (<see cref="NotificationChannelChanges"/>). Finished outages are recorded as resolved incidents once the database
/// accepts writes again. Messages are fixed text: no hosts, connection strings or exception messages.
/// </summary>
public sealed class DatabaseOutageAlerter(
    IDatabaseProbe probe,
    IDatabaseAlertStore store,
    NotificationSender sender,
    IOptionsMonitor<DatabaseAlertOptions> options,
    TimeProvider clock,
    ILogger<DatabaseOutageAlerter> log,
    NotificationChannelChanges? changes = null)
{
    /// <summary>
    /// Where one alert goes. <see cref="Secret"/> (decrypted from the database; never logged) is tried first; when it is
    /// missing or its send fails, <see cref="SecretRef"/> (read from configuration at send time) is used. With neither,
    /// <see cref="Error"/> says why.
    /// </summary>
    private sealed record AlertTarget(string Kind, string? Target, string? SecretRef, string? Secret, string? Error)
    {
        public override string ToString() => $"AlertTarget {{ Kind = {Kind}, Target = {Target}, SecretRef = {SecretRef}, Error = {Error} }}";
    }

    private readonly Lock _lock = new();
    private readonly List<DatabaseOutage> _unrecorded = [];
    private readonly NotificationChannelChanges _changes = changes ?? NotificationChannelChanges.Shared;
    private DatabaseOutageTracker? _tracker;
    private IReadOnlyList<KeyValuePair<string, AlertTarget>> _cachedChannels = [];
    private DateTimeOffset? _channelsLoadedAt;
    private long _channelsVersion;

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
                result = await SendAsync(channel, body, ct);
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

        var version = _changes.Version;
        if (_channelsLoadedAt is { } loaded && version == _channelsVersion
            && now - loaded < TimeSpan.FromMinutes(Math.Clamp(o.ChannelRefreshMinutes, 1, 1440)) && now >= loaded) return;
        try
        {
            var records = await store.ListAlertChannelRecordsAsync(ct);
            _cachedChannels = records.Select(Resolve).OfType<KeyValuePair<string, AlertTarget>>().ToList();
            _channelsLoadedAt = now;
            _channelsVersion = version;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Keep the previous copy: it is exactly what is needed if the database is going down.
            log.LogWarning("Could not refresh database alert channels: {Error}", ex.GetType().Name);
        }
    }

    /// <summary>
    /// A database channel as it will be used during an outage. A stored secret is decrypted now (the key ring is local,
    /// but a cached plaintext also survives a key ring that becomes unreadable later). The channel's key never depends
    /// on the stored secret, so storing, rotating or losing it does not re-send "Down": a channel with a SecretRef (the
    /// admin API never removes one) keeps the configuration key kind|ref|target, so it stays deduplicated with an
    /// identical configured channel; a channel with only a stored secret is keyed by its id.
    /// </summary>
    private KeyValuePair<string, AlertTarget>? Resolve(AlertChannelRecord r)
    {
        if (string.IsNullOrWhiteSpace(r.Kind)) return null;
        var hasRef = !string.IsNullOrWhiteSpace(r.SecretRef);
        string? key = hasRef ? ChannelKey(r.Kind, r.SecretRef!, r.Target)
            : r.Id is { } id ? "db:" + id.ToString(CultureInfo.InvariantCulture)
            : null;
        if (key is null) return null;
        if (r.SecretCiphertext is { Length: > 0 })
        {
            var stored = sender.Secrets.Resolve(r.SecretCiphertext, null);
            if (stored.Value is not null) return new(key, new AlertTarget(r.Kind, r.Target, hasRef ? r.SecretRef : null, stored.Value, null));
            if (hasRef)
            {
                log.LogWarning("The stored secret of notification channel {ChannelId} cannot be decrypted; database alerts use its configuration fallback", r.Id);
                return new(key, new AlertTarget(r.Kind, r.Target, r.SecretRef, null, null));
            }

            log.LogWarning("The stored secret of notification channel {ChannelId} cannot be decrypted and it has no fallback; enter the secret again", r.Id);
            return new(key, new AlertTarget(r.Kind, r.Target, null, null, NotificationSecretErrors.Undecryptable));
        }

        return hasRef ? new(key, new AlertTarget(r.Kind, r.Target, r.SecretRef, null, null)) : null;
    }

    /// <summary>
    /// The configured channels plus, when enabled, the cached database channels. A database channel with the same key
    /// as a configured one (same kind, SecretRef and target) is the same chat and gets one message; when the database
    /// copy carries a decrypted stored secret it is used, as everywhere else (stored first, configuration fallback), so
    /// a configuration token made stale by a rotation in the admin UI is not what the alert is sent with.
    /// </summary>
    private Dictionary<string, AlertTarget> Channels(DatabaseAlertOptions o)
    {
        var all = ConfiguredChannels(o);
        if (o.UseDatabaseChannels)
            foreach (var (key, target) in _cachedChannels)
            {
                if (target.Secret is not null) all[key] = target;
                else all.TryAdd(key, target);
            }

        return all;
    }

    private static Dictionary<string, AlertTarget> ConfiguredChannels(DatabaseAlertOptions o)
    {
        var all = new Dictionary<string, AlertTarget>(StringComparer.Ordinal);
        foreach (var ch in o.Channels)
        {
            if (ch is null || string.IsNullOrWhiteSpace(ch.Kind) || string.IsNullOrWhiteSpace(ch.SecretRef)) continue;
            all.TryAdd(ChannelKey(ch), new AlertTarget(ch.Kind, ch.Target, ch.SecretRef, null, null));
        }

        return all;
    }

    /// <summary>
    /// Sends with the stored secret; when that is refused (for example a revoked bot token stored in the admin UI) and
    /// the channel also has a SecretRef, tries the configured secret once, so a break-glass chat whose configured token
    /// still works is not silenced by a bad stored one.
    /// </summary>
    private async Task<DeliveryResult> SendAsync(AlertTarget channel, string body, CancellationToken ct)
    {
        if (channel.Secret is not null)
        {
            var stored = await sender.SendWithSecretAsync(channel.Kind, channel.Secret, channel.Target, body, ct);
            if (stored.Success || channel.SecretRef is null) return stored;
            log.LogWarning("Database alert with the stored secret of a {ChannelKind} channel failed ({Error}); trying its configuration fallback",
                channel.Kind, stored.Error);
        }

        if (channel.SecretRef is not null) return await sender.SendAsync(channel.Kind, channel.SecretRef, channel.Target, body, ct);
        return new DeliveryResult(false, channel.Error ?? NotificationSecretErrors.Missing);
    }

    /// <summary>
    /// The short error category when <paramref name="ex"/> (or an exception inside it) shows the database could not be
    /// reached or refused the connection: no route or connect timeout, too many connections, access denied, unknown
    /// database. Null for anything else (a failing migration statement, a lock that was not granted). Never exception text.
    /// </summary>
    public static string? UnreachableCategory(Exception? ex)
    {
        var pending = new Stack<Exception>();
        if (ex is not null) pending.Push(ex);
        var seen = 0;
        while (pending.Count > 0 && seen++ < 32)
        {
            var e = pending.Pop();
            switch (e)
            {
                case MySqlException m when m.ErrorCode is MySqlErrorCode.UnableToConnectToHost or MySqlErrorCode.ConnectionCountError
                    or MySqlErrorCode.TooManyUserConnections or MySqlErrorCode.AccessDenied or MySqlErrorCode.DatabaseAccessDenied
                    or MySqlErrorCode.UnknownDatabase:
                    return "mysql_" + m.ErrorCode.ToString().ToLowerInvariant();
                case SocketException:
                    return "socket";
                case TimeoutException:
                    return "timeout";
            }

            if (e is AggregateException agg)
                foreach (var inner in agg.InnerExceptions)
                    pending.Push(inner);
            else if (e.InnerException is { } inner)
                pending.Push(inner);
        }

        return null;
    }

    /// <summary>
    /// Start-up alert, for a process that cannot start because the database is unreachable (the probe loop never runs
    /// then): sends one <see cref="OutageMessageKind.Down"/> message, or the matching <see cref="OutageMessageKind.Recovered"/>
    /// once a later start succeeds, to the channels from configuration only (no MySQL). Fixed text: the category, never
    /// hosts, connection strings or exception messages. Does nothing when database alerts are disabled. Never throws for
    /// a failed delivery.
    /// </summary>
    public async Task<DatabaseProbeResult> AlertStartupAsync(OutageMessageKind kind, string? category, CancellationToken ct)
    {
        var o = options.CurrentValue;
        var state = kind == OutageMessageKind.Recovered ? DatabaseState.Up : DatabaseState.Down;
        if (!o.Enabled) return new DatabaseProbeResult(state, category, 0, 0);

        var now = clock.GetUtcNow();
        var title = kind == OutageMessageKind.Recovered
            ? "Database reachable again; the service started"
            : $"Database unreachable at start-up ({category ?? "unknown"}); the service did not start";
        var eventType = kind == OutageMessageKind.Recovered ? NotificationEvents.IncidentResolved : NotificationEvents.IncidentOpened;
        var body = NotificationText.ForIncident(eventType, IncidentKinds.DatabaseUnavailable, IncidentSeverity.Critical, title, now).Body;

        var channels = ConfiguredChannels(o);
        int sent = 0, failed = 0;
        foreach (var channel in channels.Values)
        {
            DeliveryResult result;
            try
            {
                result = await SendAsync(channel, body, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                result = new DeliveryResult(false, ex.GetType().Name);
            }

            if (result.Success) sent++;
            else
            {
                failed++;
                log.LogWarning("Start-up database {Kind} alert to a {ChannelKind} channel failed: {Error}", kind, channel.Kind, result.Error);
            }
        }

        return new DatabaseProbeResult(state, category, sent, failed);
    }

    internal static string ChannelKey(DatabaseAlertChannel ch) => ChannelKey(ch.Kind, ch.SecretRef, ch.Target);

    private static string ChannelKey(string kind, string secretRef, string? target) =>
        string.Join('\u001f', kind.Trim().ToLowerInvariant(), secretRef.Trim(), target?.Trim() ?? "");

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

/// <summary>
/// Remembers, across process restarts, that a start-up database alert was sent: a container restarting in a loop while
/// MySQL is down sends one alert per <c>window</c> instead of one per restart, and the first start that succeeds afterwards
/// knows to send the recovery message. A small file holding the UTC time of the last alert; any I/O problem is treated
/// as "no stamp" (alert rather than stay silent).
/// </summary>
public static class StartupAlertStamp
{
    public static string DefaultPath => Path.Combine(Path.GetTempPath(), "ipahub-startup-db-alert.stamp");

    /// <summary>The time of the last start-up alert, or null when none is recorded.</summary>
    public static DateTimeOffset? Read(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            return DateTimeOffset.TryParse(File.ReadAllText(path).Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)
                ? at.ToUniversalTime()
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Whether a down alert is due: none recorded, or the last one is at least <paramref name="window"/> old (or in the future).</summary>
    public static bool DownAlertDue(string path, DateTimeOffset now, TimeSpan window) =>
        Read(path) is not { } last || now - last >= window || now < last;

    public static void Write(string path, DateTimeOffset now)
    {
        try
        {
            File.WriteAllText(path, now.UtcDateTime.ToString("O", CultureInfo.InvariantCulture));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort: without the stamp the next restart alerts again.
        }
    }

    public static void Clear(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
