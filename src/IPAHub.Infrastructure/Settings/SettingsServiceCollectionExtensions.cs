using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace IPAHub.Infrastructure.Settings;

public static class SettingsServiceCollectionExtensions
{
    /// <summary>
    /// The settings registry (<see cref="SettingsCatalog.Definitions"/> plus <paramref name="hostDefinitions"/> from the
    /// web host), the admin settings service, the shrink acceptance service, the restarter and the refresh loop of the database configuration layer.
    /// The layer itself is attached at start-up by <see cref="SystemSettingsConfiguration.Attach"/>.
    /// </summary>
    public static IServiceCollection AddSystemSettings(this IServiceCollection services, IEnumerable<SettingDefinition>? hostDefinitions = null)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton(_ => new SettingsRegistry(SettingsCatalog.Definitions.Concat(hostDefinitions ?? []), SettingsCatalog.Relations));
        services.TryAddSingleton<IApplicationRestarter>(sp => new HostApplicationRestarter(sp.GetRequiredService<IHostApplicationLifetime>(),
            sp.GetRequiredService<ILogger<HostApplicationRestarter>>(), sp.GetRequiredService<TimeProvider>(), HostApplicationRestarter.DefaultDelay));
        services.TryAddScoped<SettingsService>();
        services.TryAddScoped<ShrinkAcceptanceService>();
        services.AddHostedService<SystemSettingsRefresher>();
        return services;
    }
}
