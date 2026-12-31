using IPAHub.Application.Ports;
using IPAHub.Application.Publication;
using IPAHub.Application.Sources;
using IPAHub.Infrastructure.Admin;
using IPAHub.Infrastructure.Http;
using IPAHub.Infrastructure.Http.Proxies;
using IPAHub.Infrastructure.Icons;
using IPAHub.Infrastructure.Persistence;
using IPAHub.Infrastructure.Storage;
using IPAHub.Infrastructure.Telegram;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace IPAHub.Infrastructure;

public static class InfrastructureServiceCollectionExtensions
{
    public static IServiceCollection AddIpaHubInfrastructure(this IServiceCollection services, IConfiguration config)
    {
        services.AddOptions<DatabaseOptions>().Bind(config.GetSection(DatabaseOptions.Section));
        services.AddOptions<StorageOptions>().Bind(config.GetSection(StorageOptions.Section));
        services.AddOptions<FetcherOptions>().Bind(config.GetSection(FetcherOptions.Section));
        services.AddOptions<ProxyOptions>().Bind(config.GetSection(ProxyOptions.Section));
        services.AddOptions<CatalogOptions>().Bind(config.GetSection(CatalogOptions.Section));

        services.AddSingleton<Db>();
        services.AddSingleton<MigrationRunner>();
        services.AddSingleton<SourceRepository>();
        services.AddSingleton<ISourceRepository>(sp => sp.GetRequiredService<SourceRepository>());
        // Private feed tokens of unlisted sources are looked up through the same repository instance.
        services.AddSingleton<ISourceFeedTokenStore>(sp => sp.GetRequiredService<SourceRepository>());
        // Adapters that need per-source settings (GitHub releases) read them through this port.
        services.AddSingleton<ISourceSettingsReader, SourceSettingsReader>();
        services.AddSingleton<ICatalogWriter, CatalogWriter>();
        services.AddSingleton<CatalogReader>();
        services.AddSingleton<ICatalogReader>(sp => sp.GetRequiredService<CatalogReader>());
        services.AddSingleton<ICatalogState>(sp => sp.GetRequiredService<CatalogReader>());
        services.AddSingleton<IJobQueue, JobQueue>();
        services.AddSingleton<IPublicationRepository, PublicationRepository>();
        services.AddSingleton<IAuditLog, AuditLog>();
        services.AddSingleton<IPublicationStore, FilePublicationStore>();
        // Publication lock (GET_LOCK) and rollback pin: without it a rollback is refused (409) and publication is not
        // serialized across instances (spec §11 rollback).
        services.AddSingleton<IPublicationControl, MySqlPublicationControl>();
        services.AddSingleton<ISnapshotStore, FileSnapshotStore>();
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<OutboundProxyStore>();
        services.AddSingleton<IOutboundProxyStore>(sp => sp.GetRequiredService<OutboundProxyStore>());
        services.AddSingleton<GitHubTokenStore>();
        services.AddSingleton<IGitHubTokenStore>(sp => sp.GetRequiredService<GitHubTokenStore>());
        services.AddSingleton<OutboundExits>();
        services.AddSingleton<IOutboundExits>(sp => sp.GetRequiredService<OutboundExits>());
        services.AddSingleton<ISafeFetcher, SafeFetcher>();
        services.AddSingleton<AppIconFiles>();
        services.AddSingleton<IAppIconReader, AppIconReader>();
        services.AddSingleton<IAppFileReader, AppFileReader>();
        // Telegram channels as sources (ADR 0016).
        services.AddOptions<TelegramOptions>().Bind(config.GetSection(TelegramOptions.Section));
        services.AddSingleton<IntegrationSecretStore>();
        services.AddSingleton<TelegramStore>();
        services.AddSingleton<TelegramPace>();
        services.AddSingleton<TelegramSyncService>();
        services.TryAddSingleton<ITelegramGateway, WTelegramGateway>();
        services.TryAddSingleton<IFileStorage>(sp => new R2FileStorage(sp.GetRequiredService<ISafeFetcher>()));
        services.AddSingleton<TelegramConnection>();
        services.AddSingleton<TelegramDownloads>();
        services.AddSingleton<ITelegramDocuments, TelegramDocuments>();

        services.AddInfrastructureModules(config);
        return services;
    }
}

/// <summary>Extension point for modules added later (read models, identity, notifications…). Each module adds a
/// call here.</summary>
public static partial class InfrastructureModules
{
}

public static class InfrastructureModuleRegistration
{
    public static IServiceCollection AddInfrastructureModules(this IServiceCollection services, IConfiguration config)
    {
        _ = config;
        return services;
    }
}
