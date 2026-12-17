using IPAHub.Application.Ingestion;
using IPAHub.Application.Normalization;
using IPAHub.Application.Publication;
using IPAHub.Application.Publication.Exporters;
using IPAHub.Application.Sources;
using IPAHub.Application.Sources.Adapters;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace IPAHub.Application;

public static class ApplicationServiceCollectionExtensions
{
    /// <summary>Pure application services: adapters, normalizer, exporters, ingestion and publication use cases.</summary>
    public static IServiceCollection AddIpaHubApplication(this IServiceCollection services, IConfiguration config)
    {
        services.AddOptions<IngestionOptions>().Bind(config.GetSection(IngestionOptions.Section));
        services.AddOptions<PublicationOptions>().Bind(config.GetSection(PublicationOptions.Section));
        services.TryAddSingleton(TimeProvider.System);

        // Source adapters. Register new ones here.
        services.AddSingleton<ISourceAdapter, AltStoreAdapter>();
        services.AddSourceAdapters();
        services.AddSingleton<AdapterRegistry>();

        services.AddSingleton<Classifier>();
        services.AddSingleton<ListingNormalizer>();

        // Exporters. Register new ones here.
        services.AddSingleton<ICatalogExporter, AltStoreExporter>();
        services.AddSingleton<ICatalogExporter, AltStoreFullExporter>();
        services.AddCatalogExporters();
        services.TryAddSingleton<IEditionCatalog, DefaultEditionCatalog>();

        services.AddScoped<IngestionService>();
        services.AddScoped<PublicationService>();
        return services;
    }
}
