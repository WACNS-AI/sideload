using IPAHub.Host.Workers;
using IPAHub.Infrastructure.Operations;
using Microsoft.Extensions.Options;

namespace IPAHub.Host.Operations;

/// <summary>
/// Runs <see cref="DatabaseOutageAlerter"/> on its own timer, outside the scheduler: the scheduler tick fails at its first
/// query while MySQL is down, so nothing scheduled can report a database outage (spec §15 "alerts on DB failure").
/// Runs in the process that runs background work (Worker:Enabled), like the health monitor, so replicas without workers
/// do not alert twice. Never lets an exception escape: a stopped BackgroundService would stop the host.
/// </summary>
public sealed class DatabaseOutageService(
    DatabaseOutageAlerter alerter,
    IOptions<WorkerOptions> worker,
    IOptionsMonitor<DatabaseAlertOptions> options,
    TimeProvider clock,
    ILogger<DatabaseOutageService> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!worker.Value.Enabled || !options.CurrentValue.Enabled) return;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Clamp(options.CurrentValue.ProbeSeconds, 5, 3600)), clock);
        try
        {
            do
            {
                try
                {
                    await alerter.ProbeOnceAsync(stoppingToken);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    log.LogError("Database outage probe failed: {Error}", ex.GetType().Name);
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
