using IPAHub.Host.Workers;
using IPAHub.Infrastructure.Operations;
using IPAHub.Infrastructure.Persistence;
using Microsoft.Extensions.Options;

namespace IPAHub.Host.Operations;

/// <summary>
/// Database outage alert for a process that cannot start (spec §15 "alerts on DB failure"). Migrations run before the
/// host starts, so when MySQL is unreachable at that point <see cref="DatabaseOutageService"/> never runs and nothing
/// would be told. <see cref="MigrateOrAlertAsync"/> runs the migrations and, when they fail because the database cannot
/// be reached, sends one alert through the configuration channels (no MySQL) before rethrowing; a restart loop alerts
/// at most once per <see cref="DatabaseAlertOptions.ReminderMinutes"/>, and the first start that succeeds afterwards
/// sends the recovery message. Like the probe loop, only a process that runs background work (Worker:Enabled) alerts.
/// </summary>
public static class StartupDatabaseAlert
{
    /// <summary>Upper bound on the time spent alerting, so a slow chat API never delays the exit of a failed start.</summary>
    public static readonly TimeSpan AlertTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Applies the migrations (<see cref="MigrationRunner.MigrateAsync"/>). If the database is unreachable, alerts and
    /// rethrows the original exception; any other failure is rethrown untouched. Returns the number of migrations applied.
    /// </summary>
    public static async Task<int> MigrateOrAlertAsync(IServiceProvider services, CancellationToken ct, string? stampPath = null)
    {
        int applied;
        try
        {
            applied = await services.GetRequiredService<MigrationRunner>().MigrateAsync(ct);
        }
        catch (Exception ex) when (DatabaseOutageAlerter.UnreachableCategory(ex) is { } category && !ct.IsCancellationRequested)
        {
            await TryAlertAsync(services, OutageMessageKind.Down, category, stampPath ?? StartupAlertStamp.DefaultPath, ct);
            throw;
        }

        await TryAlertAsync(services, OutageMessageKind.Recovered, null, stampPath ?? StartupAlertStamp.DefaultPath, ct);
        return applied;
    }

    /// <summary>
    /// Sends the start-up Down alert (when none was sent within the reminder window) or, after a recorded Down alert, the
    /// Recovered message. Never throws: a failed alert must not replace the start-up error.
    /// </summary>
    public static async Task<DatabaseProbeResult?> TryAlertAsync(IServiceProvider services, OutageMessageKind kind, string? category, string stampPath,
        CancellationToken ct)
    {
        var log = services.GetService<ILoggerFactory>()?.CreateLogger(typeof(StartupDatabaseAlert).FullName!);
        try
        {
            if (services.GetService<IOptions<WorkerOptions>>()?.Value.Enabled == false) return null;
            var options = services.GetRequiredService<IOptionsMonitor<DatabaseAlertOptions>>().CurrentValue;
            if (!options.Enabled) return null;
            var now = services.GetService<TimeProvider>()?.GetUtcNow() ?? DateTimeOffset.UtcNow;

            if (kind == OutageMessageKind.Recovered)
            {
                if (StartupAlertStamp.Read(stampPath) is null) return null;
            }
            else
            {
                var window = TimeSpan.FromMinutes(Math.Clamp(options.ReminderMinutes, 5, 10080));
                if (!StartupAlertStamp.DownAlertDue(stampPath, now, window))
                {
                    log?.LogError("Database unreachable at start-up ({Category}); already alerted within the last {Minutes} minutes", category,
                        (int)window.TotalMinutes);
                    return null;
                }
            }

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(AlertTimeout);
            var result = await services.GetRequiredService<DatabaseOutageAlerter>().AlertStartupAsync(kind, category, deadline.Token);

            // Down: stamped even when no channel accepted it, so a restart loop does not retry every few seconds.
            // Recovered: cleared once delivered (or nothing was configured), otherwise the next start tries again.
            if (kind == OutageMessageKind.Down) StartupAlertStamp.Write(stampPath, now);
            else if (result.Failed == 0) StartupAlertStamp.Clear(stampPath);

            if (kind == OutageMessageKind.Down)
                log?.LogError("Database unreachable at start-up ({Category}); alert sent to {Sent} channel(s), {Failed} failed", category, result.Sent,
                    result.Failed);
            else
                log?.LogWarning("Database reachable again after a failed start-up; recovery sent to {Sent} channel(s), {Failed} failed", result.Sent,
                    result.Failed);
            return result;
        }
        catch (Exception ex)
        {
            log?.LogWarning("Start-up database alert failed: {Error}", ex.GetType().Name);
            return null;
        }
    }
}
