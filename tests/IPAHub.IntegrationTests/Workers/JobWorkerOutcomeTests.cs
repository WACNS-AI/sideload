using IPAHub.Application.Ports;
using IPAHub.Domain;
using IPAHub.Host.Workers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace IPAHub.IntegrationTests.Workers;

/// <summary>
/// Recording a job's outcome is separate from running it: a database error while recording a success must never turn the
/// finished work into a failed attempt (re-run, or Dead on the last attempt).
/// </summary>
public sealed class JobWorkerOutcomeTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);

    /// <summary>Hands out one job, then nothing. CompleteAsync throws for the first <c>completeFailures</c> calls.</summary>
    private sealed class FlakyQueue(int completeFailures) : IJobQueue
    {
        private readonly Lock _lock = new();
        private bool _handedOut;
        public int CompleteCalls;
        public int FailCalls;
        public DateTimeOffset? FailRetryAt;
        public string? FailError;
        public readonly TaskCompletionSource Settled = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<IReadOnlyList<JobRecord>> ClaimAsync(string workerId, IReadOnlyCollection<JobType> types, int max, TimeSpan lease, DateTimeOffset now,
            CancellationToken ct)
        {
            lock (_lock)
            {
                if (_handedOut) return Task.FromResult<IReadOnlyList<JobRecord>>([]);
                _handedOut = true;
                return Task.FromResult<IReadOnlyList<JobRecord>>([new JobRecord(1, JobType.Retention, null, "retention:test", 3, 3, null, "corr", now)]);
            }
        }

        public Task CompleteAsync(long jobId, string workerId, DateTimeOffset now, CancellationToken ct)
        {
            var call = Interlocked.Increment(ref CompleteCalls);
            if (call <= completeFailures)
            {
                if (call == JobWorker.OutcomeRecordAttempts) Settled.TrySetResult();
                throw new TimeoutException("MySQL connection blip");
            }

            Settled.TrySetResult();
            return Task.CompletedTask;
        }

        public Task FailAsync(long jobId, string workerId, string error, DateTimeOffset? retryAt, DateTimeOffset now, CancellationToken ct)
        {
            Interlocked.Increment(ref FailCalls);
            FailRetryAt = retryAt;
            FailError = error;
            Settled.TrySetResult();
            return Task.CompletedTask;
        }

        public Task<bool> EnqueueAsync(JobType type, long? entityId, string idempotencyKey, DateTimeOffset dueAt, int priority, string? payloadJson,
            CancellationToken ct, int maxAttempts = 5, EnqueueMode mode = EnqueueMode.Request) => Task.FromResult(false);

        public Task ExtendLeaseAsync(long jobId, string workerId, TimeSpan lease, DateTimeOffset now, CancellationToken ct) => Task.CompletedTask;
        public Task<int> RecoverExpiredLeasesAsync(DateTimeOffset now, CancellationToken ct) => Task.FromResult(0);
        public Task ReleaseAllAsync(string workerId, DateTimeOffset now, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class Handler(Func<JobHandlerResult> run) : IJobHandler
    {
        public int Runs;
        public JobType Type => JobType.Retention;

        public Task<JobHandlerResult> HandleAsync(JobRecord job, CancellationToken ct)
        {
            Interlocked.Increment(ref Runs);
            return Task.FromResult(run());
        }
    }

    private static async Task RunWorkerAsync(FlakyQueue queue, Handler handler)
    {
        var services = new ServiceCollection();
        services.AddSingleton(handler);
        services.AddSingleton<IJobHandler>(handler);
        await using var provider = services.BuildServiceProvider();
        var worker = new JobWorker(provider.GetRequiredService<IServiceScopeFactory>(), queue,
            Options.Create(new WorkerOptions { Concurrency = 1, PollMilliseconds = 10, OutcomeRetryMilliseconds = 1, WorkerId = "w-test" }),
            TimeProvider.System, NullLogger<JobWorker>.Instance);

        await worker.StartAsync(CancellationToken.None);
        await queue.Settled.Task.WaitAsync(Wait);
        // Stopping waits for the running job to finish, so everything it would record has been recorded by now.
        await worker.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task A_transient_error_recording_success_is_retried_and_never_recorded_as_a_failure()
    {
        var queue = new FlakyQueue(completeFailures: 2);
        var handler = new Handler(() => JobHandlerResult.Ok);
        await RunWorkerAsync(queue, handler);

        Assert.Equal(1, handler.Runs);
        Assert.Equal(3, queue.CompleteCalls);
        Assert.Equal(0, queue.FailCalls);
    }

    [Fact]
    public async Task A_success_that_cannot_be_recorded_is_left_to_its_lease_rather_than_failed()
    {
        var queue = new FlakyQueue(completeFailures: int.MaxValue);
        var handler = new Handler(() => JobHandlerResult.Ok);
        await RunWorkerAsync(queue, handler);

        Assert.Equal(1, handler.Runs);
        Assert.Equal(JobWorker.OutcomeRecordAttempts, queue.CompleteCalls);
        Assert.Equal(0, queue.FailCalls);
    }

    [Fact]
    public async Task A_handler_exception_is_recorded_as_a_failure_with_backoff()
    {
        var queue = new FlakyQueue(completeFailures: 0);
        var handler = new Handler(() => throw new InvalidOperationException("adapter bug"));
        var before = DateTimeOffset.UtcNow;
        await RunWorkerAsync(queue, handler);

        Assert.Equal(0, queue.CompleteCalls);
        Assert.Equal(1, queue.FailCalls);
        Assert.Equal("InvalidOperationException: adapter bug", queue.FailError);
        // Third attempt: 2^3 = 8 minutes.
        Assert.InRange(queue.FailRetryAt!.Value, before.AddMinutes(8), DateTimeOffset.UtcNow.AddMinutes(8));
    }

    [Fact]
    public async Task A_handler_retry_result_is_recorded_as_a_failure()
    {
        var queue = new FlakyQueue(completeFailures: 0);
        var at = DateTimeOffset.UtcNow.AddMinutes(30);
        var handler = new Handler(() => JobHandlerResult.Retry("upstream busy", at));
        await RunWorkerAsync(queue, handler);

        Assert.Equal(0, queue.CompleteCalls);
        Assert.Equal(1, queue.FailCalls);
        Assert.Equal(at, queue.FailRetryAt);
        Assert.Equal("upstream busy", queue.FailError);
    }
}
