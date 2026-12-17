using IPAHub.Host.Api;
using IPAHub.Infrastructure.ReadModels;

namespace IPAHub.Host.Modules;

/// <summary>Public REST API (spec §12): read models, /api/v1 endpoints, /status.json and the custom repository builder.</summary>
public static partial class PublicApiModule
{
    static partial void AddCore(IServiceCollection services, IConfiguration config, IWebHostEnvironment env)
    {
        _ = config;
        _ = env;
        services.AddReadModels();
        services.AddCustomRepos();
    }

    static partial void MapCore(WebApplication app)
    {
        app.MapPublicApi();
        app.MapCustomRepos();
    }
}
