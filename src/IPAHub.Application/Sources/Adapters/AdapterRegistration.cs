using Microsoft.Extensions.DependencyInjection;

namespace IPAHub.Application.Sources.Adapters;

/// <summary>Registers the source adapters other than AltStore (owned by the adapters module).</summary>
public static class AdapterRegistration
{
    public static IServiceCollection AddSourceAdapters(this IServiceCollection services)
    {
        return services;
    }
}
