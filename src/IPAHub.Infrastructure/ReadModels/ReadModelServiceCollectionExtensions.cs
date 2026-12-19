using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace IPAHub.Infrastructure.ReadModels;

public static class ReadModelServiceCollectionExtensions
{
    /// <summary>Public read models (catalog, sources, status) and the public submission/report writers.</summary>
    public static IServiceCollection AddReadModels(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddOptions<ReportOptions>().BindConfiguration(ReportOptions.Section);
        services.AddOptions<ReadModelOptions>().BindConfiguration(ReadModelOptions.Section);
        services.AddSingleton<ReadModelCache>();
        services.AddSingleton<PublicAppProjection>();
        services.AddSingleton<CatalogQueries>();
        services.AddSingleton<SourceFacetQueries>();
        services.AddSingleton<SourceQueries>();
        services.AddSingleton<StatusQueries>();
        services.AddSingleton<ReporterHasher>();
        services.AddSingleton<PublicSubmissions>();
        return services;
    }
}
