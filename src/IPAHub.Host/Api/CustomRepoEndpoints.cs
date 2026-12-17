namespace IPAHub.Host.Api;

/// <summary>/custom/{installer}.json — filtered, installer-specific editions (spec §11). Implemented by the exporters
/// module; the public API module maps it.</summary>
public static partial class CustomRepoEndpoints
{
    public static IEndpointRouteBuilder MapCustomRepos(this IEndpointRouteBuilder app)
    {
        MapCore(app);
        return app;
    }

    static partial void MapCore(IEndpointRouteBuilder app);
}
