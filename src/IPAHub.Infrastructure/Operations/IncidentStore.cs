using System.Globalization;
using System.Text.Json;
using Dapper;
using IPAHub.Infrastructure.Persistence;
using Microsoft.Extensions.Logging;
using MySqlConnector;

namespace IPAHub.Infrastructure.Operations;

public sealed record IncidentApplyResult(IReadOnlyList<long> Opened, IReadOnlyList<long> Escalated, IReadOnlyList<long> Resolved, int Notifications);

/// <summary>
/// Persists incident reconciliation and queues notifications in the same transaction (spec §15). One open incident
/// per dedup key is guaranteed by the unique OpenDedupKey column (migration 0030), so concurrent evaluators converge.
/// Notifications go to the outbox for every enabled channel with an enabled subscription to the event; the outbox
/// dedup key includes the incident id, so a re-opened incident notifies again but a retry never duplicates.
/// </summary>
public sealed class IncidentStore(Db db, ILogger<IncidentStore> log) : IDatabaseAlertStore
{
    public async Task<IReadOnlyList<OpenIncident>> ListOpenAsync(CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        var rows = await c.QueryAsync<(long Id, string Kind, string DedupKey, string Severity)>(new CommandDefinition(
            "SELECT Id, Kind, DedupKey, Severity FROM Incidents WHERE State = 'Open' ORDER BY Id", cancellationToken: ct));
        return rows.Select(r => new OpenIncident(r.Id, r.Kind, r.DedupKey, EnumText.Parse<IncidentSeverity>(r.Severity))).ToList();
    }

    public async Task<IReadOnlyList<IncidentStreak>> ListStreaksAsync(CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        var rows = await c.QueryAsync<(string DedupKey, string Kind, int Bad, int Good)>(new CommandDefinition(
            "SELECT DedupKey, Kind, BadCount, GoodCount FROM IncidentStreaks ORDER BY DedupKey", cancellationToken: ct));
        return rows.Select(r => new IncidentStreak(r.DedupKey, r.Kind, r.Bad, r.Good)).ToList();
    }

    /// <summary>Writes the streak changes of one reconciliation. Last writer wins: two evaluators racing on one key can
    /// only delay an open or a resolve by one evaluation, never cause one.</summary>
    public async Task SaveStreaksAsync(IReadOnlyCollection<IncidentStreak> save, IReadOnlyCollection<string> delete, DateTimeOffset now, CancellationToken ct)
    {
        if (save.Count == 0 && delete.Count == 0) return;
        var at = now.UtcDateTime;
        await db.InTransactionAsync(async (c, tx) =>
        {
            foreach (var chunk in delete.Distinct(StringComparer.Ordinal).Chunk(500))
                await c.ExecuteAsync(new CommandDefinition("DELETE FROM IncidentStreaks WHERE DedupKey IN @keys", new { keys = chunk }, tx,
                    cancellationToken: ct));
            foreach (var s in save)
                await c.ExecuteAsync(new CommandDefinition("""
                    INSERT INTO IncidentStreaks (DedupKey, Kind, BadCount, GoodCount, UpdatedAt) VALUES (@key, @kind, @bad, @good, @at)
                    ON DUPLICATE KEY UPDATE Kind = VALUES(Kind), BadCount = VALUES(BadCount), GoodCount = VALUES(GoodCount), UpdatedAt = VALUES(UpdatedAt)
                    """, new { key = Cap(s.DedupKey, 191), kind = Cap(s.Kind, 64), bad = s.Bad, good = s.Good, at }, tx, cancellationToken: ct));
            return 0;
        }, ct);
    }

    /// <summary>Records an incident that was detected and notified while the database could not be written (a database
    /// outage) as already resolved. No outbox rows: its notifications were sent directly at the time.</summary>
    public async Task<long> RecordResolvedAsync(IncidentCondition condition, DateTimeOffset openedAt, DateTimeOffset lastSeenAt, DateTimeOffset resolvedAt,
        CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        return await c.ExecuteScalarAsync<long>(new CommandDefinition("""
            INSERT INTO Incidents (Kind, DedupKey, Severity, State, Title, Evidence, OpenedAt, LastSeenAt, ResolvedAt)
            VALUES (@kind, @key, @severity, 'Resolved', @title, @evidence, @openedAt, @lastSeenAt, @resolvedAt);
            SELECT LAST_INSERT_ID();
            """, new
        {
            kind = Cap(condition.Kind, 64),
            key = Cap(condition.DedupKey, 191),
            severity = condition.Severity.ToString(),
            title = Cap(condition.Title, 300),
            evidence = Cap(condition.Evidence, 4000),
            openedAt = openedAt.UtcDateTime,
            lastSeenAt = lastSeenAt.UtcDateTime,
            resolvedAt = resolvedAt.UtcDateTime,
        }, cancellationToken: ct));
    }

    public Task RecordOutageAsync(DatabaseOutage outage, CancellationToken ct)
    {
        var minutes = Math.Max(0, (outage.RecoveredAt - outage.Since).TotalMinutes);
        var condition = new IncidentCondition(IncidentKinds.DatabaseUnavailable, IncidentKinds.DatabaseUnavailable, IncidentSeverity.Critical,
            string.Create(CultureInfo.InvariantCulture, $"Database unreachable for {minutes:0.#} minutes"),
            JsonSerializer.Serialize(new { lastError = outage.LastError, lastFailureAt = outage.LastFailureAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture) }));
        return RecordResolvedAsync(condition, outage.Since, outage.LastFailureAt, outage.RecoveredAt, ct);
    }

    public async Task<IReadOnlyList<DatabaseAlertChannel>> ListAlertChannelsAsync(CancellationToken ct) =>
        (await ListAlertChannelRecordsAsync(ct))
        .Where(r => !string.IsNullOrWhiteSpace(r.SecretRef))
        .Select(r => new DatabaseAlertChannel { Kind = r.Kind, SecretRef = r.SecretRef!, Target = r.Target })
        .ToList();

    /// <summary>Enabled channels with an enabled subscription (event and filter) that a critical database incident would
    /// notify, with their encrypted stored secret and SecretRef fallback, one row per channel.</summary>
    public async Task<IReadOnlyList<AlertChannelRecord>> ListAlertChannelRecordsAsync(CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        var rows = await c.QueryAsync<AlertChannelRow>(new CommandDefinition("""
            SELECT ch.Id, ch.Kind, ch.SecretRef, ch.SecretCiphertext, ch.Target, s.FilterJson FROM Subscriptions s
            JOIN NotificationChannels ch ON ch.Id = s.ChannelId
            WHERE s.IsEnabled = 1 AND ch.IsEnabled = 1 AND s.EventType IN @types
            ORDER BY ch.Id, s.Id
            """, new { types = NotificationEvents.MatchingSubscriptions(NotificationEvents.IncidentOpened) }, cancellationToken: ct));
        return rows
            .Where(r => Matches(r.FilterJson, IncidentKinds.DatabaseUnavailable, IncidentSeverity.Critical))
            .Where(r => r.SecretCiphertext is { Length: > 0 } || !string.IsNullOrWhiteSpace(r.SecretRef))
            .DistinctBy(r => r.Id)
            .Select(r => new AlertChannelRecord(r.Id, r.Kind, r.SecretRef, r.Target, r.SecretCiphertext))
            .ToList();
    }

    private sealed class AlertChannelRow
    {
        public long Id { get; set; }
        public string Kind { get; set; } = "";
        public string? SecretRef { get; set; }
        public byte[]? SecretCiphertext { get; set; }
        public string? Target { get; set; }
        public string? FilterJson { get; set; }
    }

    public async Task<IncidentApplyResult> ApplyAsync(IncidentPlan plan, DateTimeOffset now, CancellationToken ct)
    {
        var opened = new List<long>();
        var escalated = new List<long>();
        var resolved = new List<long>();
        var notifications = 0;
        var at = now.UtcDateTime;

        foreach (var u in plan.Update)
        {
            await db.InTransactionAsync(async (c, tx) =>
            {
                var severityBefore = await c.ExecuteScalarAsync<string?>(new CommandDefinition(
                    "SELECT Severity FROM Incidents WHERE Id = @Id AND State = 'Open' FOR UPDATE", new { u.Id }, tx, cancellationToken: ct));
                if (severityBefore is null) return 0;
                await c.ExecuteAsync(new CommandDefinition("""
                    UPDATE Incidents SET LastSeenAt = GREATEST(LastSeenAt, @at), Severity = @severity, Title = @title, Evidence = @evidence
                    WHERE Id = @Id AND State = 'Open'
                    """, new { u.Id, at, severity = u.Condition.Severity.ToString(), title = Cap(u.Condition.Title, 300), evidence = Cap(u.Condition.Evidence, 4000) },
                    tx, cancellationToken: ct));
                if (u.Condition.Severity > EnumText.Parse<IncidentSeverity>(severityBefore))
                {
                    escalated.Add(u.Id);
                    notifications += await QueueAsync(c, tx, u.Id, NotificationEvents.IncidentOpened, u.Condition.Kind, u.Condition.Severity, u.Condition.Title,
                        now, ct);
                }

                return 0;
            }, ct);
        }

        foreach (var cond in plan.Open)
        {
            await db.InTransactionAsync(async (c, tx) =>
            {
                var param = new
                {
                    kind = Cap(cond.Kind, 64),
                    key = Cap(cond.DedupKey, 191),
                    severity = cond.Severity.ToString(),
                    title = Cap(cond.Title, 300),
                    evidence = Cap(cond.Evidence, 4000),
                    at,
                };
                long? id = null;
                try
                {
                    var inserted = await c.ExecuteAsync(new CommandDefinition("""
                        INSERT INTO Incidents (Kind, DedupKey, Severity, State, Title, Evidence, OpenedAt, LastSeenAt)
                        VALUES (@kind, @key, @severity, 'Open', @title, @evidence, @at, @at)
                        """, param, tx, cancellationToken: ct));
                    if (inserted == 1)
                        id = await c.ExecuteScalarAsync<long>(new CommandDefinition("SELECT LAST_INSERT_ID()", transaction: tx, cancellationToken: ct));
                }
                catch (MySqlException ex) when (ex.ErrorCode == MySqlErrorCode.DuplicateKeyEntry)
                {
                    // Another evaluator opened it first: just refresh it.
                    await c.ExecuteAsync(new CommandDefinition(
                        "UPDATE Incidents SET LastSeenAt = GREATEST(LastSeenAt, @at) WHERE OpenDedupKey = @key", param, tx, cancellationToken: ct));
                }

                if (id is { } newId)
                {
                    opened.Add(newId);
                    notifications += await QueueAsync(c, tx, newId, NotificationEvents.IncidentOpened, cond.Kind, cond.Severity, cond.Title, now, ct);
                }

                return 0;
            }, ct);
        }

        foreach (var r in plan.Resolve)
        {
            await db.InTransactionAsync(async (c, tx) =>
            {
                var row = await c.QuerySingleOrDefaultAsync<(string Kind, string Severity, string Title)?>(new CommandDefinition(
                    "SELECT Kind, Severity, Title FROM Incidents WHERE Id = @Id AND State = 'Open' FOR UPDATE", new { r.Id }, tx, cancellationToken: ct));
                if (row is not { } inc) return 0;
                await c.ExecuteAsync(new CommandDefinition(
                    "UPDATE Incidents SET State = 'Resolved', ResolvedAt = @at WHERE Id = @Id AND State = 'Open'", new { r.Id, at }, tx,
                    cancellationToken: ct));
                resolved.Add(r.Id);
                notifications += await QueueAsync(c, tx, r.Id, NotificationEvents.IncidentResolved, inc.Kind, EnumText.Parse<IncidentSeverity>(inc.Severity),
                    inc.Title, now, ct);
                return 0;
            }, ct);
        }

        if (opened.Count + escalated.Count + resolved.Count > 0)
            log.LogInformation("Incidents: {Opened} opened, {Escalated} escalated, {Resolved} resolved, {Notifications} notifications queued",
                opened.Count, escalated.Count, resolved.Count, notifications);
        return new IncidentApplyResult(opened, escalated, resolved, notifications);
    }

    private sealed class SubscriptionRow
    {
        public long ChannelId { get; set; }
        public string? FilterJson { get; set; }
    }

    private static async Task<int> QueueAsync(MySqlConnection c, MySqlTransaction tx, long incidentId, string eventType, string kind,
        IncidentSeverity severity, string title, DateTimeOffset now, CancellationToken ct)
    {
        var subs = await c.QueryAsync<SubscriptionRow>(new CommandDefinition("""
            SELECT s.ChannelId, s.FilterJson FROM Subscriptions s
            JOIN NotificationChannels ch ON ch.Id = s.ChannelId
            WHERE s.IsEnabled = 1 AND ch.IsEnabled = 1 AND s.EventType IN @types
            ORDER BY s.ChannelId
            """, new { types = NotificationEvents.MatchingSubscriptions(eventType) }, tx, cancellationToken: ct));
        var channels = subs.Where(s => Matches(s.FilterJson, kind, severity)).Select(s => s.ChannelId).Distinct().ToList();
        if (channels.Count == 0) return 0;

        var (msgTitle, body) = NotificationText.ForIncident(eventType, kind, severity, title, now);
        var dedup = string.Create(CultureInfo.InvariantCulture,
            $"incident:{incidentId}:{(eventType == NotificationEvents.IncidentResolved ? "resolved" : "open:" + severity.ToString().ToLowerInvariant())}");
        var queued = 0;
        foreach (var channelId in channels)
            queued += await c.ExecuteAsync(new CommandDefinition("""
                INSERT IGNORE INTO NotificationOutbox (ChannelId, DedupKey, EventType, Title, Body, State, Attempts, NextAttemptAt, CreatedAt)
                VALUES (@channelId, @dedup, @eventType, @msgTitle, @body, 'Pending', 0, @at, @at)
                """, new { channelId, dedup, eventType, msgTitle, body, at = now.UtcDateTime }, tx, cancellationToken: ct));
        return queued;
    }

    /// <summary>Optional subscription filter: <c>{"minSeverity":"Major","kinds":["disk_usage"]}</c>. A malformed filter
    /// matches nothing rather than everything.</summary>
    internal static bool Matches(string? filterJson, string kind, IncidentSeverity severity)
    {
        if (string.IsNullOrWhiteSpace(filterJson)) return true;
        try
        {
            using var doc = JsonDocument.Parse(filterJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            if (root.TryGetProperty("minSeverity", out var min) && min.ValueKind == JsonValueKind.String)
            {
                if (!Enum.TryParse<IncidentSeverity>(min.GetString(), ignoreCase: true, out var minSeverity)) return false;
                if (severity < minSeverity) return false;
            }

            if (root.TryGetProperty("kinds", out var kinds) && kinds.ValueKind == JsonValueKind.Array)
                return kinds.EnumerateArray().Any(k => k.ValueKind == JsonValueKind.String && string.Equals(k.GetString(), kind, StringComparison.Ordinal));
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string? Cap(string? s, int max) => s is null || s.Length <= max ? s : s[..max];
}
