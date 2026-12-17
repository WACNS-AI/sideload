using Dapper;
using IPAHub.Application.Ports;
using IPAHub.Domain;
using IPAHub.Infrastructure.Persistence;
using IPAHub.IntegrationTests.Infrastructure;

namespace IPAHub.IntegrationTests.Jobs;

/// <summary>
/// EnqueueAsync semantics (spec §6): a recurring enqueue (the scheduler) never shortens retry backoff and never revives a
/// Dead or Cancelled job; an explicit request does both; the result is true only when a job was created or re-armed.
/// Each test uses its own idempotency keys, so the tests share one database.
/// </summary>
public sealed class JobQueueEnqueueTests(MySqlFixture db) : IClassFixture<MySqlFixture>
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 17, 9, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(5);

    private JobQueue Queue => new(db.Db);

    private sealed class Row
    {
        public string State { get; set; } = "";
        public int Priority { get; set; }
        public DateTime DueAt { get; set; }
        public int Attempts { get; set; }
        public int MaxAttempts { get; set; }
        public string? PayloadJson { get; set; }
        public string? LastError { get; set; }
        public string? LeaseOwner { get; set; }
    }

    private async Task<Row> Get(string key)
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        return await c.QuerySingleAsync<Row>(
            "SELECT State, Priority, DueAt, Attempts, MaxAttempts, PayloadJson, LastError, LeaseOwner FROM ScheduledJobs WHERE IdempotencyKey = @key",
            new { key });
    }

    private async Task<int> RowCount(string key)
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        return await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM ScheduledJobs WHERE IdempotencyKey = @key", new { key });
    }

    private static Task<bool> Enqueue(JobQueue q, string key, DateTimeOffset dueAt, EnqueueMode mode, int priority = 100, string? payload = null,
        int maxAttempts = 5) =>
        q.EnqueueAsync(JobType.Retention, null, key, dueAt, priority, payload, CancellationToken.None, maxAttempts, mode);

    /// <summary>Claims the job with <paramref name="key"/>. Other tests' due jobs claimed along with it are put back
    /// exactly as they were.</summary>
    private async Task<JobRecord> Claim(JobQueue q, string key, DateTimeOffset now)
    {
        var claimed = await q.ClaimAsync("w-" + key, [JobType.Retention], 50, Lease, now, CancellationToken.None);
        var job = Assert.Single(claimed, j => j.IdempotencyKey == key);
        var others = claimed.Where(j => j.IdempotencyKey != key).Select(j => j.Id).ToArray();
        if (others.Length > 0)
        {
            await using var c = await db.Db.OpenAsync(CancellationToken.None);
            await c.ExecuteAsync("""
                UPDATE ScheduledJobs SET State = 'Pending', Attempts = Attempts - 1, LeaseOwner = NULL, LeaseExpiresAt = NULL WHERE Id IN @others
                """, new { others });
        }

        return job;
    }

    [MySqlFact]
    public async Task A_new_key_creates_a_job_and_a_repeat_coalesces_without_reporting_created()
    {
        var q = Queue;
        const string key = "eq:new";
        Assert.True(await Enqueue(q, key, T0.AddHours(1), EnqueueMode.Recurring, priority: 100, payload: """{"a":1}""", maxAttempts: 3));

        // A repeat for a pending, never-attempted job: due time and priority move earlier, nothing else changes.
        Assert.False(await Enqueue(q, key, T0, EnqueueMode.Recurring, priority: 50, payload: """{"a":2}""", maxAttempts: 9));
        var row = await Get(key);
        Assert.Equal("Pending", row.State);
        Assert.Equal(T0.UtcDateTime, row.DueAt);
        Assert.Equal(50, row.Priority);
        Assert.Equal(3, row.MaxAttempts);
        Assert.Contains("1", row.PayloadJson!, StringComparison.Ordinal);
        Assert.DoesNotContain("2", row.PayloadJson!, StringComparison.Ordinal);

        // A later due time or a lower priority never moves the job back.
        Assert.False(await Enqueue(q, key, T0.AddHours(2), EnqueueMode.Request, priority: 200));
        row = await Get(key);
        Assert.Equal(T0.UtcDateTime, row.DueAt);
        Assert.Equal(50, row.Priority);
        Assert.Equal(1, await RowCount(key));
    }

    [MySqlFact]
    public async Task A_recurring_enqueue_keeps_the_retry_backoff_of_a_failed_job_but_an_explicit_request_pulls_it_forward()
    {
        var q = Queue;
        const string key = "eq:backoff";
        Assert.True(await Enqueue(q, key, T0, EnqueueMode.Recurring));
        var job = await Claim(q, key, T0);
        var retryAt = T0.AddMinutes(8);
        await q.FailAsync(job.Id, "w-" + key, "IOException: disk full", retryAt, T0, CancellationToken.None);

        // The scheduler's next ticks: the source is still due, but the job keeps its backoff.
        for (var tick = 1; tick <= 4; tick++)
            Assert.False(await Enqueue(q, key, T0.AddSeconds(30 * tick), EnqueueMode.Recurring));
        var row = await Get(key);
        Assert.Equal("Pending", row.State);
        Assert.Equal(retryAt.UtcDateTime, row.DueAt);
        Assert.Equal(1, row.Attempts);
        Assert.Empty((await q.ClaimAsync("w-other", [JobType.Retention], 50, Lease, T0.AddMinutes(2), CancellationToken.None))
            .Where(j => j.IdempotencyKey == key));

        // An operator's "refresh now" is an explicit request: it runs the job now, keeping its attempt count.
        Assert.False(await Enqueue(q, key, T0.AddMinutes(3), EnqueueMode.Request));
        row = await Get(key);
        Assert.Equal(T0.AddMinutes(3).UtcDateTime, row.DueAt);
        Assert.Equal(1, row.Attempts);
        Assert.Equal("IOException: disk full", row.LastError);
    }

    [MySqlFact]
    public async Task A_recurring_enqueue_never_revives_a_dead_or_cancelled_job()
    {
        var q = Queue;
        const string dead = "eq:dead";
        Assert.True(await Enqueue(q, dead, T0, EnqueueMode.Recurring, maxAttempts: 1));
        var job = await Claim(q, dead, T0);
        await q.FailAsync(job.Id, "w-" + dead, "boom", T0.AddMinutes(2), T0, CancellationToken.None);
        Assert.Equal("Dead", (await Get(dead)).State);

        const string cancelled = "eq:cancelled";
        Assert.True(await Enqueue(q, cancelled, T0, EnqueueMode.Recurring));
        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
        {
            // What the admin "cancel job" endpoint does.
            await c.ExecuteAsync("""
                UPDATE ScheduledJobs SET State = 'Cancelled', LeaseOwner = NULL, LeaseExpiresAt = NULL, UpdatedAt = @now WHERE IdempotencyKey = @key
                """, new { now = T0.UtcDateTime, key = cancelled });
        }

        for (var tick = 1; tick <= 3; tick++)
        {
            Assert.False(await Enqueue(q, dead, T0.AddSeconds(30 * tick), EnqueueMode.Recurring));
            Assert.False(await Enqueue(q, cancelled, T0.AddSeconds(30 * tick), EnqueueMode.Recurring));
        }

        var deadRow = await Get(dead);
        Assert.Equal("Dead", deadRow.State);
        Assert.Equal(1, deadRow.Attempts);
        Assert.Equal("boom", deadRow.LastError);
        Assert.Equal("Cancelled", (await Get(cancelled)).State);

        // An explicit request (operator refresh, takedown publication) re-arms both with a fresh attempt budget.
        Assert.True(await Enqueue(q, dead, T0.AddMinutes(5), EnqueueMode.Request, maxAttempts: 4));
        Assert.True(await Enqueue(q, cancelled, T0.AddMinutes(5), EnqueueMode.Request));
        deadRow = await Get(dead);
        Assert.Equal("Pending", deadRow.State);
        Assert.Equal(0, deadRow.Attempts);
        Assert.Null(deadRow.LastError);
        Assert.Equal(4, deadRow.MaxAttempts);
        Assert.Equal(T0.AddMinutes(5).UtcDateTime, deadRow.DueAt);
        Assert.Equal("Pending", (await Get(cancelled)).State);
    }

    [MySqlFact]
    public async Task A_recurring_enqueue_re_arms_a_succeeded_job_and_reports_it()
    {
        var q = Queue;
        const string key = "eq:succeeded";
        Assert.True(await Enqueue(q, key, T0, EnqueueMode.Recurring, payload: """{"v":1}"""));
        var job = await Claim(q, key, T0);
        await q.CompleteAsync(job.Id, "w-" + key, T0.AddMinutes(1), CancellationToken.None);

        Assert.True(await Enqueue(q, key, T0.AddHours(1), EnqueueMode.Recurring, priority: 40, payload: """{"v":2}""", maxAttempts: 2));
        var row = await Get(key);
        Assert.Equal("Pending", row.State);
        Assert.Equal(0, row.Attempts);
        Assert.Equal(40, row.Priority);
        Assert.Equal(2, row.MaxAttempts);
        Assert.Equal(T0.AddHours(1).UtcDateTime, row.DueAt);
        Assert.Contains("2", row.PayloadJson!, StringComparison.Ordinal);
        Assert.DoesNotContain("1", row.PayloadJson!, StringComparison.Ordinal);
        Assert.Null(row.LeaseOwner);

        // Now pending: a second enqueue only coalesces.
        Assert.False(await Enqueue(q, key, T0.AddHours(1), EnqueueMode.Recurring));
    }

    [MySqlFact]
    public async Task An_enqueue_for_a_running_job_leaves_it_alone()
    {
        var q = Queue;
        const string key = "eq:leased";
        Assert.True(await Enqueue(q, key, T0, EnqueueMode.Recurring, priority: 100));
        await Claim(q, key, T0);

        Assert.False(await Enqueue(q, key, T0.AddMinutes(-5), EnqueueMode.Request, priority: 1));
        var row = await Get(key);
        Assert.Equal("Leased", row.State);
        Assert.Equal(1, row.Attempts);
        Assert.Equal(100, row.Priority);
        Assert.Equal(T0.UtcDateTime, row.DueAt);
    }

    [MySqlFact]
    public async Task Concurrent_enqueues_of_one_key_report_created_exactly_once()
    {
        var q = Queue;
        const string fresh = "eq:race-new";
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => Enqueue(q, fresh, T0, EnqueueMode.Request))));
        Assert.Single(results, r => r);
        Assert.Equal(1, await RowCount(fresh));

        const string finished = "eq:race-rearm";
        Assert.True(await Enqueue(q, finished, T0, EnqueueMode.Recurring));
        var job = await Claim(q, finished, T0);
        await q.CompleteAsync(job.Id, "w-" + finished, T0, CancellationToken.None);
        results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => Enqueue(q, finished, T0.AddMinutes(1), EnqueueMode.Recurring))));
        Assert.Single(results, r => r);
        Assert.Equal("Pending", (await Get(finished)).State);
    }
}

/// <summary>Which finished jobs an enqueue may re-arm (no database needed).</summary>
public sealed class JobQueueRearmRuleTests
{
    [Theory]
    [InlineData(JobState.Succeeded, EnqueueMode.Recurring, true)]
    [InlineData(JobState.Succeeded, EnqueueMode.Request, true)]
    [InlineData(JobState.Dead, EnqueueMode.Recurring, false)]
    [InlineData(JobState.Dead, EnqueueMode.Request, true)]
    [InlineData(JobState.Cancelled, EnqueueMode.Recurring, false)]
    [InlineData(JobState.Cancelled, EnqueueMode.Request, true)]
    [InlineData(JobState.Failed, EnqueueMode.Recurring, false)]
    [InlineData(JobState.Failed, EnqueueMode.Request, true)]
    [InlineData(JobState.Pending, EnqueueMode.Request, false)]
    [InlineData(JobState.Leased, EnqueueMode.Request, false)]
    public void Only_succeeded_jobs_are_re_armed_by_recurring_enqueues(JobState state, EnqueueMode mode, bool rearm) =>
        Assert.Equal(rearm, JobQueue.CanRearm(state, mode));
}
