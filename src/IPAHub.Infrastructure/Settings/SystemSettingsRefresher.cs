using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace IPAHub.Infrastructure.Settings;

/// <summary>Refreshes the database configuration layer every <see cref="SystemSettingsConfiguration.RefreshInterval"/>
/// (a fingerprint query; the rows are read only when something changed). Runs in every process that has the layer,
/// whether or not it runs background jobs, because live settings apply per process.</summary>
public sealed class SystemSettingsRefresher(IConfiguration config, ILogger<SystemSettingsRefresher> log, TimeProvider? clock = null) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(SystemSettingsConfiguration.RefreshInterval, clock ?? TimeProvider.System);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                if (SystemSettingsConfiguration.Find(config) is not { } layer) continue;
                try
                {
                    if (await layer.RefreshAsync(stoppingToken)) log.LogInformation("System settings changed in the database; configuration reloaded");
                }
                catch (ObjectDisposedException)
                {
                    return; // the configuration was disposed: the host is shutting down
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
