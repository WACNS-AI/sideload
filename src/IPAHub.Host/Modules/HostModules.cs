namespace IPAHub.Host.Modules;

/// <summary>
/// Feature modules of the host. Each module owns its folder and one static class with Add/Use/Map methods; this file
/// only lists them, in order. Order matters for Use (auth before static files and endpoints).
/// </summary>
public static class HostModules
{
    public static void AddAll(IServiceCollection services, IConfiguration config, IWebHostEnvironment env)
    {
        SecurityModule.Add(services, config, env);
        PublicApiModule.Add(services, config, env);
        AdminModule.Add(services, config, env);
        OperationsModule.Add(services, config, env);
        WebModule.Add(services, config, env);
    }

    /// <summary>Security runs first so authentication, authorization and CSRF also apply to the static files the web
    /// module serves (its middleware short-circuits for files under wwwroot). Security headers come from an
    /// <see cref="IStartupFilter"/> of the security module and wrap the whole pipeline.</summary>
    public static void UseAll(WebApplication app)
    {
        SecurityModule.Use(app);
        WebModule.Use(app);
        PublicApiModule.Use(app);
        AdminModule.Use(app);
        OperationsModule.Use(app);
    }

    public static void MapAll(WebApplication app)
    {
        PublicApiModule.Map(app);
        AdminModule.Map(app);
        OperationsModule.Map(app);
        WebModule.Map(app);
    }
}

/// <summary>Authentication, authorization, RBAC, API keys, CSRF, rate limiting, security headers. (Security module.)</summary>
public static partial class SecurityModule
{
    public static void Add(IServiceCollection services, IConfiguration config, IWebHostEnvironment env) => AddCore(services, config, env);
    public static void Use(WebApplication app) => UseCore(app);
    static partial void AddCore(IServiceCollection services, IConfiguration config, IWebHostEnvironment env);
    static partial void UseCore(WebApplication app);
}

/// <summary>Public REST API under /api/v1 (spec §12) and dynamic JSON such as /status.json and /custom/*. (Public API module.)</summary>
public static partial class PublicApiModule
{
    public static void Add(IServiceCollection services, IConfiguration config, IWebHostEnvironment env) => AddCore(services, config, env);
    public static void Use(WebApplication app) => UseCore(app);
    public static void Map(WebApplication app) => MapCore(app);
    static partial void AddCore(IServiceCollection services, IConfiguration config, IWebHostEnvironment env);
    static partial void UseCore(WebApplication app);
    static partial void MapCore(WebApplication app);
}

/// <summary>Admin API under /api/v1/admin (spec §12). (Admin module.)</summary>
public static partial class AdminModule
{
    public static void Add(IServiceCollection services, IConfiguration config, IWebHostEnvironment env) => AddCore(services, config, env);
    public static void Use(WebApplication app) => UseCore(app);
    public static void Map(WebApplication app) => MapCore(app);
    static partial void AddCore(IServiceCollection services, IConfiguration config, IWebHostEnvironment env);
    static partial void UseCore(WebApplication app);
    static partial void MapCore(WebApplication app);
}

/// <summary>Background operations beyond fetch/publish: discovery, download checks, retention, quality scoring,
/// notifications, incidents, metrics. (Operations module.)</summary>
public static partial class OperationsModule
{
    public static void Add(IServiceCollection services, IConfiguration config, IWebHostEnvironment env) => AddCore(services, config, env);
    public static void Use(WebApplication app) => UseCore(app);
    public static void Map(WebApplication app) => MapCore(app);
    static partial void AddCore(IServiceCollection services, IConfiguration config, IWebHostEnvironment env);
    static partial void UseCore(WebApplication app);
    static partial void MapCore(WebApplication app);
}

/// <summary>Static public site and admin UI from wwwroot. (Web module.)</summary>
public static partial class WebModule
{
    public static void Add(IServiceCollection services, IConfiguration config, IWebHostEnvironment env) => AddCore(services, config, env);
    public static void Use(WebApplication app) => UseCore(app);
    public static void Map(WebApplication app) => MapCore(app);
    static partial void AddCore(IServiceCollection services, IConfiguration config, IWebHostEnvironment env);
    static partial void UseCore(WebApplication app);
    static partial void MapCore(WebApplication app);
}
