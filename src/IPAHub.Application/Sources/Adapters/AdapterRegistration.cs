using Microsoft.Extensions.DependencyInjection;

namespace IPAHub.Application.Sources.Adapters;

/// <summary>Registers the source adapters other than AltStore (which ApplicationServiceCollectionExtensions registers).</summary>
public static class AdapterRegistration
{
    public static IServiceCollection AddSourceAdapters(this IServiceCollection services)
    {
        services.AddSingleton<ISourceAdapter, ESignAdapter>();
        services.AddSingleton<ISourceAdapter, ScarletAdapter>();
        services.AddSingleton<ISourceAdapter, GitHubReleasesAdapter>();
        services.AddSingleton<ISourceAdapter, GitLabReleasesAdapter>();
        services.AddSingleton<ISourceAdapter, TelegramAdapter>();
        return services;
    }
}
