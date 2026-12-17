using Dapper;
using IPAHub.Application.Ports;
using IPAHub.Domain;

namespace IPAHub.Infrastructure.Persistence;

/// <summary>
/// MySQL-backed job queue with leases (spec §6). Claiming uses SELECT … FOR UPDATE SKIP LOCKED so several workers
/// never claim the same job. At-least-once: a crashed worker's lease expires and the job runs again, so handlers
/// must be idempotent.
/// </summary>
public sealed class JobQueue(Db db) : IJobQueue
{
    public async Task<bool> EnqueueAsync(JobType type, long? entityId, string idempotencyKey, DateTimeOffset dueAt, int priority, string? payloadJson,
        CancellationToken ct, int maxAttempts = 5)
    {
        await using var c = await db.OpenAsync(ct);
        // A finished job with the same key is replaced (re-armed); a pending or leased one is left alone.
        var affected = await c.ExecuteAsync(new CommandDefinition("""
            INSERT INTO ScheduledJobs (JobType, EntityId, IdempotencyKey, State, Priority, DueAt, Attempts, MaxAttempts, PayloadJson, CreatedAt, UpdatedAt)
            VALUES (@Type, @entityId, @idempotencyKey, 'Pending', @priority, @dueAt, 0, @maxAttempts, @payloadJson, UTC_TIMESTAMP(6), UTC_TIMESTAMP(6))
            ON DUPLICATE KEY UPDATE
              Attempts = IF(State IN ('Pending','Leased'), Attempts, 0),
              LastError = IF(State IN ('Pending','Leased'), LastError, NULL),
              DueAt = IF(State IN ('Pending','Leased'), LEAST(DueAt, VALUES(DueAt)), VALUES(DueAt)),
              Priority = IF(State IN ('Pending','Leased'), LEAST(Priority, VALUES(Priority)), VALUES(Priority)),
              PayloadJson = IF(State IN ('Pending','Leased'), PayloadJson, VALUES(PayloadJson)),
              MaxAttempts = VALUES(MaxAttempts),
              LeaseOwner = IF(State IN ('Pending','Leased'), LeaseOwner, NULL),
              LeaseExpiresAt = IF(State IN ('Pending','Leased'), LeaseExpiresAt, NULL),
              UpdatedAt = UTC_TIMESTAMP(6),
              State = IF(State IN ('Pending','Leased'), State, 'Pending')
            """, new
        {
            Type = type.ToString(),
            entityId,
            idempotencyKey,
            priority,
            dueAt = dueAt.UtcDateTime,
            maxAttempts,
            payloadJson,
        }, cancellationToken: ct));
        return affected > 0;
    }

    public async Task<IReadOnlyList<JobRecord>> ClaimAsync(string workerId, IReadOnlyCollection<JobType> types, int max, TimeSpan lease,
        DateTimeOffset now, CancellationToken ct)
    {
        if (max <= 0 || types.Count == 0) return [];
        return await db.InTransactionAsync(async (c, tx) =>
        {
            var rows = (await c.QueryAsync<(long Id, string JobType, long? EntityId, string IdempotencyKey, int Attempts, int MaxAttempts, string? PayloadJson,
                string? CorrelationId, DateTime DueAt)>(new CommandDefinition("""
                SELECT Id, JobType, EntityId, IdempotencyKey, Attempts, MaxAttempts, PayloadJson, CorrelationId, DueAt
                FROM ScheduledJobs
                WHERE State = 'Pending' AND DueAt <= @now AND JobType IN @types
                ORDER BY Priority, DueAt
                LIMIT @max
                FOR UPDATE SKIP LOCKED
                """, new { now = now.UtcDateTime, types = types.Select(t => t.ToString()).ToArray(), max }, tx, cancellationToken: ct))).ToList();
            if (rows.Count == 0) return (IReadOnlyList<JobRecord>)[];

            var ids = rows.Select(r => r.Id).ToArray();
            await c.ExecuteAsync(new CommandDefinition("""
                UPDATE ScheduledJobs SET State = 'Leased', LeaseOwner = @workerId, LeaseExpiresAt = @exp, Attempts = Attempts + 1,
                  CorrelationId = COALESCE(CorrelationId, REPLACE(UUID(), '-', '')), UpdatedAt = @now
                WHERE Id IN @ids
                """, new { workerId, exp = (now + lease).UtcDateTime, now = now.UtcDateTime, ids }, tx, cancellationToken: ct));
            var corr = (await c.QueryAsync<(long Id, string CorrelationId)>(new CommandDefinition(
                "SELECT Id, CorrelationId FROM ScheduledJobs WHERE Id IN @ids", new { ids }, tx, cancellationToken: ct))).ToDictionary(x => x.Id, x => x.CorrelationId);
            foreach (var r in rows)
                await c.ExecuteAsync(new CommandDefinition("""
                    INSERT INTO JobExecutions (JobId, JobType, EntityId, Attempt, StartedAt, WorkerId, CorrelationId)
                    VALUES (@Id, @JobType, @EntityId, @Attempt, @now, @workerId, @corr)
                    """, new { r.Id, r.JobType, r.EntityId, Attempt = r.Attempts + 1, now = now.UtcDateTime, workerId, corr = corr[r.Id] }, tx,
                    cancellationToken: ct));

            return rows.Select(r => new JobRecord(r.Id, EnumText.Parse<JobType>(r.JobType), r.EntityId, r.IdempotencyKey, r.Attempts + 1, r.MaxAttempts,
                r.PayloadJson, corr[r.Id], new DateTimeOffset(DateTime.SpecifyKind(r.DueAt, DateTimeKind.Utc)))).ToList();
        }, ct);
    }

    public async Task ExtendLeaseAsync(long jobId, string workerId, TimeSpan lease, DateTimeOffset now, CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        await c.ExecuteAsync(new CommandDefinition(
            "UPDATE ScheduledJobs SET LeaseExpiresAt = @exp, UpdatedAt = @now WHERE Id = @jobId AND LeaseOwner = @workerId AND State = 'Leased'",
            new { exp = (now + lease).UtcDateTime, now = now.UtcDateTime, jobId, workerId }, cancellationToken: ct));
    }

    public async Task CompleteAsync(long jobId, string workerId, DateTimeOffset now, CancellationToken ct)
    {
        await db.InTransactionAsync(async (c, tx) =>
        {
            await c.ExecuteAsync(new CommandDefinition("""
                UPDATE ScheduledJobs SET State = 'Succeeded', LeaseOwner = NULL, LeaseExpiresAt = NULL, LastError = NULL, UpdatedAt = @now
                WHERE Id = @jobId AND LeaseOwner = @workerId
                """, new { now = now.UtcDateTime, jobId, workerId }, tx, cancellationToken: ct));
            await FinishExecution(c, tx, jobId, workerId, "Succeeded", null, now, ct);
            return 0;
        }, ct);
    }

    public async Task FailAsync(long jobId, string workerId, string error, DateTimeOffset? retryAt, DateTimeOffset now, CancellationToken ct)
    {
        error = error.Length > 2000 ? error[..2000] : error;
        await db.InTransactionAsync(async (c, tx) =>
        {
            await c.ExecuteAsync(new CommandDefinition("""
                UPDATE ScheduledJobs SET
                  State = CASE WHEN @retryAt IS NULL OR Attempts >= MaxAttempts THEN 'Dead' ELSE 'Pending' END,
                  DueAt = COALESCE(@retryAt, DueAt), LeaseOwner = NULL, LeaseExpiresAt = NULL, LastError = @error, UpdatedAt = @now
                WHERE Id = @jobId AND LeaseOwner = @workerId
                """, new { retryAt = retryAt?.UtcDateTime, error, now = now.UtcDateTime, jobId, workerId }, tx, cancellationToken: ct));
            await FinishExecution(c, tx, jobId, workerId, "Failed", error, now, ct);
            return 0;
        }, ct);
    }

    public async Task<int> RecoverExpiredLeasesAsync(DateTimeOffset now, CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        return await c.ExecuteAsync(new CommandDefinition("""
            UPDATE ScheduledJobs SET State = CASE WHEN Attempts >= MaxAttempts THEN 'Dead' ELSE 'Pending' END,
              LeaseOwner = NULL, LeaseExpiresAt = NULL, LastError = 'lease expired', UpdatedAt = @now
            WHERE State = 'Leased' AND LeaseExpiresAt < @now
            """, new { now = now.UtcDateTime }, cancellationToken: ct));
    }

    public async Task ReleaseAllAsync(string workerId, DateTimeOffset now, CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        // Released on shutdown: the attempt did not run to completion, so it is not counted.
        await c.ExecuteAsync(new CommandDefinition("""
            UPDATE ScheduledJobs SET State = 'Pending', Attempts = GREATEST(Attempts - 1, 0), LeaseOwner = NULL, LeaseExpiresAt = NULL, UpdatedAt = @now
            WHERE State = 'Leased' AND LeaseOwner = @workerId
            """, new { workerId, now = now.UtcDateTime }, cancellationToken: ct));
    }

    private static Task FinishExecution(MySqlConnector.MySqlConnection c, MySqlConnector.MySqlTransaction tx, long jobId, string workerId, string outcome,
        string? error, DateTimeOffset now, CancellationToken ct) =>
        c.ExecuteAsync(new CommandDefinition("""
            UPDATE JobExecutions SET FinishedAt = @now, Outcome = @outcome, Error = @error
            WHERE JobId = @jobId AND WorkerId = @workerId AND FinishedAt IS NULL
            """, new { now = now.UtcDateTime, outcome, error, jobId, workerId }, tx, cancellationToken: ct));
}
