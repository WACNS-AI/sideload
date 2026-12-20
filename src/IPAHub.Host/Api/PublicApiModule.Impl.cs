using IPAHub.Host.Api;
using IPAHub.Infrastructure.ReadModels;

namespace IPAHub.Host.Modules;

/// <summary>Public REST API (spec §12): read models, /api/v1 endpoints, /status.json, the custom repository builder and the
/// private feeds of unlisted sources (/private/{token}/{installer}.json, not in the OpenAPI document).</summary>
public static partial class PublicApiModule
{
    static partial void AddCore(IServiceCollection services, IConfiguration config, IWebHostEnvironment env)
    {
        _ = config;
        _ = env;
        services.AddReadModels();
        services.AddCustomRepos();
        services.AddPrivateFeed();
    }

    static partial void MapCore(WebApplication app)
    {
        app.MapPublicApi();
        app.MapCustomRepos();
        app.MapPrivateFeed();
    }
}
