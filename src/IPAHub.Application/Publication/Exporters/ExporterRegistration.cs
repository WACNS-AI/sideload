using Microsoft.Extensions.DependencyInjection;

namespace IPAHub.Application.Publication.Exporters;

/// <summary>Registers the installer exporters other than AltStore (owned by the exporters module).</summary>
public static class ExporterRegistration
{
    public static IServiceCollection AddCatalogExporters(this IServiceCollection services)
    {
        return services;
    }
}
