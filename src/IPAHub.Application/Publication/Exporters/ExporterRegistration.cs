using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace IPAHub.Application.Publication.Exporters;

/// <summary>Registers the installer exporters other than AltStore (owned by the exporters module).</summary>
public static class ExporterRegistration
{
    public static IServiceCollection AddCatalogExporters(this IServiceCollection services)
    {
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ICatalogExporter, SideStoreExporter>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ICatalogExporter, LiveContainerExporter>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ICatalogExporter, FeatherExporter>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ICatalogExporter, KSignExporter>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ICatalogExporter, ESignExporter>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<ICatalogExporter, ScarletExporter>());
        return services;
    }
}
