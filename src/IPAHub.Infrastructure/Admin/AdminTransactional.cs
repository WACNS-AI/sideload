using System.Text.Json;
using Dapper;
using IPAHub.Application.Ports;
using IPAHub.Domain;
using IPAHub.Infrastructure.Persistence;
using MySqlConnector;

namespace IPAHub.Infrastructure.Admin;

/// <summary>
/// The side effects of an admin change that must commit or roll back with it (spec §10, §11, §12): the catalog
/// revision bump, the immediate publication a takedown asks for, and the audit row. Each runs on the caller's open
/// connection and transaction, so a crash or lost connection after the change can never leave a committed takedown with
/// no dirty catalog and no publish job (the publisher would skip it), or an audited change that rolled back.
/// </summary>
internal static class AdminTransactional
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>Marks the catalog changed: the same statement as <c>ICatalogState.MarkDirtyAsync</c> and the catalog
    /// writer, inside the transaction.</summary>
    public static Task MarkCatalogDirtyAsync(MySqlConnection c, MySqlTransaction tx, DateTimeOffset now, CancellationToken ct) =>
        c.ExecuteAsync(new CommandDefinition(
            "UPDATE CatalogState SET Revision = Revision + 1, DirtySince = COALESCE(DirtySince, @now), UpdatedAt = @now WHERE Id = 1",
            new { now = now.UtcDateTime }, tx, cancellationToken: ct));

    /// <summary>
    /// Queues an immediate publication inside the transaction, with the semantics of
    /// <c>IJobQueue.EnqueueAsync(..., EnqueueMode.Request)</c>: no row inserts a pending job; a pending job is coalesced
    /// (earlier due time, higher priority, attempts kept); a running (leased) job is left alone, and the catalog stays
    /// dirty so the scheduler publishes again after it; a finished job (succeeded, failed, dead or cancelled) is re-armed.
    /// One statement, so concurrent enqueuers never race on the unique idempotency key. MySQL evaluates the update
    /// assignments left to right against already-updated columns, so <c>State</c> is assigned last and every other
    /// assignment reads the row's original state.
    /// </summary>
    public static Task EnqueuePublishAsync(MySqlConnection c, MySqlTransaction tx, DateTimeOffset now, CancellationToken ct) =>
        EnqueueRequestAsync(c, tx, JobType.Publish, null, AdminCatalogService.PublishKey, now, AdminCatalogService.PublishPriority,
            AdminCatalogService.PublishMaxAttempts, ct);

    /// <summary>How a request meets an existing job with its key (see <see cref="EnqueuePublishAsync"/>).</summary>
    private const string OnDuplicateJobSql = """
        ON DUPLICATE KEY UPDATE
          DueAt = CASE State WHEN 'Leased' THEN DueAt WHEN 'Pending' THEN LEAST(DueAt, @dueAt) ELSE @dueAt END,
          Priority = CASE State WHEN 'Leased' THEN Priority WHEN 'Pending' THEN LEAST(Priority, @priority) ELSE @priority END,
          Attempts = IF(State IN ('Leased', 'Pending'), Attempts, 0),
          MaxAttempts = IF(State IN ('Leased', 'Pending'), MaxAttempts, @maxAttempts),
          PayloadJson = IF(State IN ('Leased', 'Pending'), PayloadJson, NULL),
          LastError = IF(State IN ('Leased', 'Pending'), LastError, NULL),
          LeaseOwner = IF(State IN ('Leased', 'Pending'), LeaseOwner, NULL),
          LeaseExpiresAt = IF(State IN ('Leased', 'Pending'), LeaseExpiresAt, NULL),
          UpdatedAt = IF(State = 'Leased', UpdatedAt, UTC_TIMESTAMP(6)),
          State = IF(State = 'Leased', 'Leased', 'Pending')
        """;

    /// <summary>The same request-mode enqueue for any job (e.g. the first fetch of an approved source).</summary>
    public static Task EnqueueRequestAsync(MySqlConnection c, MySqlTransaction tx, JobType type, long? entityId, string key, DateTimeOffset dueAt,
        int priority, int maxAttempts, CancellationToken ct) =>
        c.ExecuteAsync(new CommandDefinition($"""
            INSERT INTO ScheduledJobs (JobType, EntityId, IdempotencyKey, State, Priority, DueAt, Attempts, MaxAttempts, PayloadJson, CreatedAt, UpdatedAt)
            VALUES (@type, @entityId, @key, 'Pending', @priority, @dueAt, 0, @maxAttempts, NULL, UTC_TIMESTAMP(6), UTC_TIMESTAMP(6))
            {OnDuplicateJobSql}
            """, new { type = type.ToString(), entityId, key, priority, dueAt = dueAt.UtcDateTime, maxAttempts }, tx, cancellationToken: ct));

    /// <summary>The request-mode fetch of several sources in one statement.</summary>
    public static Task EnqueueFetchesAsync(MySqlConnection c, MySqlTransaction tx, IReadOnlyCollection<long> sourceIds, DateTimeOffset dueAt, int priority,
        int maxAttempts, CancellationToken ct) =>
        c.ExecuteAsync(new CommandDefinition($"""
            INSERT INTO ScheduledJobs (JobType, EntityId, IdempotencyKey, State, Priority, DueAt, Attempts, MaxAttempts, PayloadJson, CreatedAt, UpdatedAt)
            SELECT @type, s.SourceId, CONCAT(@prefix, s.SourceId), 'Pending', @priority, @dueAt, 0, @maxAttempts, NULL, UTC_TIMESTAMP(6), UTC_TIMESTAMP(6)
            FROM (SELECT Id AS SourceId FROM Sources WHERE Id IN @sourceIds ORDER BY Id) s
            {OnDuplicateJobSql}
            """, new { type = nameof(JobType.FetchSource), prefix = AdminSourceService.FetchKeyPrefix, sourceIds, priority, dueAt = dueAt.UtcDateTime, maxAttempts },
            tx, cancellationToken: ct));

    /// <summary>
    /// Writes the audit row inside the caller's transaction, so the change and its audit commit together. The audit log
    /// registered by the host (<see cref="AuditLog"/>) writes to the same database, so the row is inserted on the open
    /// transaction with the same caps and JSON form. Any other <see cref="IAuditLog"/> cannot join a MySQL transaction;
    /// it is written through its own <see cref="IAuditLog.WriteAsync"/> at this point instead.
    /// Not cancellable once reached: the change it records is about to commit.
    /// </summary>
    public static Task AuditAsync(this IAuditLog audit, MySqlConnection c, MySqlTransaction tx, AdminActor actor, string action, string targetType,
        string? targetId, string reason, object? before, object? after, DateTimeOffset now)
    {
        var entry = new AuditEntry(actor.Name, actor.UserId, action, targetType, targetId, reason.Trim(), before, after, actor.CorrelationId);
        return audit is AuditLog ? InsertAuditAsync(c, tx, entry, now) : audit.WriteAsync(entry, now, CancellationToken.None);
    }

    /// <summary>As <see cref="AuditAsync"/> for several targets of one action and reason, in one statement.</summary>
    public static async Task AuditManyAsync(this IAuditLog audit, MySqlConnection c, MySqlTransaction tx, AdminActor actor, string action, string targetType,
        string reason, IReadOnlyCollection<(string TargetId, object? Before, object? After)> targets, DateTimeOffset now)
    {
        var entries = targets
            .Select(t => new AuditEntry(actor.Name, actor.UserId, action, targetType, t.TargetId, reason.Trim(), t.Before, t.After, actor.CorrelationId)).ToList();
        if (entries.Count == 0) return;
        if (audit is AuditLog) await InsertAuditAsync(c, tx, entries, now);
        else foreach (var e in entries) await audit.WriteAsync(e, now, CancellationToken.None);
    }

    internal static Task InsertAuditAsync(MySqlConnection c, MySqlTransaction tx, AuditEntry e, DateTimeOffset now) => InsertAuditAsync(c, tx, [e], now);

    private static Task InsertAuditAsync(MySqlConnection c, MySqlTransaction tx, IReadOnlyList<AuditEntry> entries, DateTimeOffset now)
    {
        // Only parameter names are composed; every value is a parameter.
        var args = new DynamicParameters();
        args.Add("At", now.UtcDateTime);
        var values = new List<string>(entries.Count);
        for (var i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            values.Add($"(@At, @ActorUserId{i}, @ActorName{i}, @Action{i}, @TargetType{i}, @TargetId{i}, @Reason{i}, @Before{i}, @After{i}, @CorrelationId{i})");
            args.Add($"ActorUserId{i}", e.ActorUserId);
            args.Add($"ActorName{i}", SourceRepository.Cap(e.ActorName, 100));
            args.Add($"Action{i}", SourceRepository.Cap(e.Action, 100));
            args.Add($"TargetType{i}", SourceRepository.Cap(e.TargetType, 64));
            args.Add($"TargetId{i}", SourceRepository.Cap(e.TargetId, 64));
            args.Add($"Reason{i}", SourceRepository.Cap(e.Reason, 1000));
            args.Add($"Before{i}", ToJson(e.Before));
            args.Add($"After{i}", ToJson(e.After));
            args.Add($"CorrelationId{i}", SourceRepository.Cap(e.CorrelationId, 64));
        }

        return c.ExecuteAsync(new CommandDefinition(
            "INSERT INTO AuditLogs (At, ActorUserId, ActorName, Action, TargetType, TargetId, Reason, BeforeJson, AfterJson, CorrelationId) VALUES "
            + string.Join(", ", values), args, tx, cancellationToken: CancellationToken.None));
    }

    /// <summary>Same form as <see cref="AuditLog"/>: web-cased JSON, replaced by a marker beyond 16,000 characters.</summary>
    internal static string? ToJson(object? o)
    {
        if (o is null) return null;
        var s = JsonSerializer.Serialize(o, Json);
        return s.Length > 16_000 ? JsonSerializer.Serialize(new { truncated = true, length = s.Length }, Json) : s;
    }
}
