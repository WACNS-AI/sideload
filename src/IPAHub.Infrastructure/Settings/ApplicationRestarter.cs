using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace IPAHub.Infrastructure.Settings;

/// <summary>Restarts the application on request (POST /admin/system/restart).</summary>
public interface IApplicationRestarter
{
    void RequestRestart();
}

/// <summary>
/// Graceful stop through <see cref="IHostApplicationLifetime.StopApplication"/> after a short delay, so the 202 answer
/// reaches the client first. Background jobs get the host's shutdown time to finish; the container's restart policy
/// (restart: unless-stopped) starts the process again.
/// </summary>
public sealed class HostApplicationRestarter(IHostApplicationLifetime lifetime, ILogger<HostApplicationRestarter> log, TimeProvider clock, TimeSpan delay)
    : IApplicationRestarter
{
    public static readonly TimeSpan DefaultDelay = TimeSpan.FromSeconds(1);

    private int _requested;

    public void RequestRestart()
    {
        if (Interlocked.Exchange(ref _requested, 1) == 1) return;
        log.LogWarning("Restart requested from the admin API; stopping the application");
        _ = Task.Run(async () =>
        {
            if (delay > TimeSpan.Zero) await Task.Delay(delay, clock);
            lifetime.StopApplication();
        });
    }
}
