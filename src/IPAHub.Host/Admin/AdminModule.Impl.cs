using IPAHub.Host.Admin;
using IPAHub.Infrastructure.Admin;

namespace IPAHub.Host.Modules;

/// <summary>Admin API under /api/v1/admin (spec §12, §13). Users and API keys are mapped by the security module.</summary>
public static partial class AdminModule
{
    static partial void AddCore(IServiceCollection services, IConfiguration config, IWebHostEnvironment env)
    {
        services.AddAdminInfrastructure();
        services.Configure<SystemMetricsOptions>(config.GetSection("Admin:SystemMetrics"));
        _ = env;
    }

    static partial void MapCore(WebApplication app) => app.MapAdminApi();
}
