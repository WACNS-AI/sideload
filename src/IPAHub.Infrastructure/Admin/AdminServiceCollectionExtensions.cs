using IPAHub.Infrastructure.Http.Proxies;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace IPAHub.Infrastructure.Admin;

public static class AdminServiceCollectionExtensions
{
    /// <summary>Admin use cases (Dapper over MySQL). Scoped because rollback uses the scoped publication service.</summary>
    public static IServiceCollection AddAdminInfrastructure(this IServiceCollection services)
    {
        services.AddOptions<SystemMetricsOptions>();
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<SystemMetrics>();
        services.TryAddScoped<AdminSourceService>();
        services.TryAddScoped<AdminFeedTokenService>();
        services.TryAddScoped<AdminCatalogService>();
        services.TryAddScoped<AdminAppFileService>();
        services.TryAddScoped<AdminOperationsService>();
        services.TryAddSingleton<IProxyChecker, ProxyChecker>();
        services.TryAddSingleton<AdminProxyService>();
        services.TryAddSingleton<IGitHubTokenChecker, GitHubTokenChecker>();
        services.TryAddScoped<AdminGitHubTokenService>();
        services.TryAddSingleton<AdminTelegramService>();
        return services;
    }
}
