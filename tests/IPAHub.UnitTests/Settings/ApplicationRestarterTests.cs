using IPAHub.Infrastructure.Settings;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace IPAHub.UnitTests.Settings;

public sealed class ApplicationRestarterTests
{
    private sealed class FakeLifetime : IHostApplicationLifetime
    {
        public TaskCompletionSource Stopped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int StopCalls;
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;

        public void StopApplication()
        {
            Interlocked.Increment(ref StopCalls);
            Stopped.TrySetResult();
        }
    }

    [Fact]
    public async Task A_restart_request_stops_the_application_gracefully_once()
    {
        var lifetime = new FakeLifetime();
        var restarter = new HostApplicationRestarter(lifetime, NullLogger<HostApplicationRestarter>.Instance, TimeProvider.System, TimeSpan.Zero);

        restarter.RequestRestart();
        restarter.RequestRestart(); // a double click does not stop twice
        await lifetime.Stopped.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(50);
        Assert.Equal(1, lifetime.StopCalls);
    }

    [Fact]
    public async Task The_stop_waits_for_the_delay_so_the_answer_is_sent_first()
    {
        var lifetime = new FakeLifetime();
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider();
        var restarter = new HostApplicationRestarter(lifetime, NullLogger<HostApplicationRestarter>.Instance, clock, TimeSpan.FromSeconds(1));

        restarter.RequestRestart();
        await Task.Delay(100);
        Assert.Equal(0, lifetime.StopCalls);
        // The timer may be created on the thread pool after RequestRestart returns: advance until it fires.
        for (var i = 0; i < 100 && !lifetime.Stopped.Task.IsCompleted; i++)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(20);
        }

        await lifetime.Stopped.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, lifetime.StopCalls);
    }
}
