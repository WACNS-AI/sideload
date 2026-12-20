using System.Net;
using IPAHub.Host.Health;
using IPAHub.Host.Modules;
using IPAHub.Host.Operations;
using IPAHub.Host.Publication;
using IPAHub.Host.Security;
using IPAHub.Host.Shared;
using IPAHub.Host.Workers;
using IPAHub.Infrastructure.Operations;
using IPAHub.Infrastructure.Settings;
using IPAHub.Infrastructure.Storage;
using Microsoft.AspNetCore.HttpOverrides;
using Serilog;
using static IPAHub.Infrastructure.Settings.SettingDefinitions;

namespace IPAHub.Host;

/// <summary>Composition root for the web host. Feature modules hook in through <see cref="HostModules"/>.</summary>
public static class HostSetup
{
    /// <summary>Title of the OpenAPI document (/api/openapi/v1.json); the product name, not the assembly name.</summary>
    public const string OpenApiTitle = "Sideload public API";

    public static IServiceCollection AddIpaHubHost(this IServiceCollection services, IConfiguration config, IWebHostEnvironment env)
    {
        services.AddOptions<WorkerOptions>().Bind(config.GetSection(WorkerOptions.Section));
        services.AddProblemDetails();
        services.AddHttpContextAccessor();
        services.AddAuthorization(Policies.Configure);
        services.AddIpaHubRateLimiting();
        services.AddOpenApi("v1", o => o.AddDocumentTransformer((doc, _, _) =>
        {
            doc.Info ??= new();
            doc.Info.Title = OpenApiTitle;
            return Task.CompletedTask;
        }));

        // Behind cloudflared on a private Docker network: trust X-Forwarded-For/Proto only from the configured networks
        // (ForwardedHeaders:KnownNetworks, set to the compose subnet by deploy/compose.yml). The scheme matters: auth
        // cookies are Secure outside Development/Testing and HSTS is only sent on HTTPS requests.
        services.Configure<ForwardedHeadersOptions>(o =>
        {
            o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
            o.KnownIPNetworks.Clear();
            o.KnownProxies.Clear();
            foreach (var cidr in config.GetSection("ForwardedHeaders:KnownNetworks").Get<string[]>() ?? [])
                if (System.Net.IPNetwork.TryParse(cidr, out var net)) o.KnownIPNetworks.Add(net);
        });

        // Core background work.
        services.AddHostedService<SchedulerService>();
        services.AddHostedService<JobWorker>();
        services.AddScoped<FetchSourceJobHandler>();
        services.AddScoped<IJobHandler>(sp => sp.GetRequiredService<FetchSourceJobHandler>());
        services.AddScoped<PublishJobHandler>();
        services.AddScoped<IJobHandler>(sp => sp.GetRequiredService<PublishJobHandler>());

        services.AddHealthEndpoints();

        // Settings the owner edits in the admin UI: a database layer on top of appsettings/environment (attached at
        // start-up by StartUpAsync), refreshed every 15 s, plus the admin settings service and the restart request.
        services.AddSystemSettings(HostSettingDefinitions.All);

        HostModules.AddAll(services, config, env);
        return services;
    }

    public static WebApplication UseIpaHubPipeline(this WebApplication app)
    {
        app.UseForwardedHeaders();
        app.UseCorrelationId();
        app.UseSerilogRequestLogging(o =>
        {
            // Never log query strings (may contain tokens). A private feed path (/private/{token}/...) is logged as
            // /private/[redacted]/... by PrivateFeedLogRedactor in the logger pipeline (Program.cs), which rewrites
            // RequestPath here and in the hosting scope of every event logged during the request.
            o.MessageTemplate = "HTTP {RequestMethod} {RequestPath} responded {StatusCode} in {Elapsed:0.0} ms";
            // The host's own logger (Program.cs registers it without touching the static Log.Logger). Without one,
            // Serilog falls back to the static logger.
            o.Logger = app.Services.GetService<Serilog.ILogger>();
        });
        app.UseExceptionHandler();
        app.UseStatusCodePages();
        HostModules.UseAll(app); // Security module adds authentication/authorization middleware here.
        app.UseRateLimiter();
        app.MapHealthEndpoints();
        app.MapOpenApi("/api/openapi/{documentName}.json");
        app.MapPublicationFiles();
        HostModules.MapAll(app);
        return app;
    }

    /// <summary>
    /// Everything between building the host and listening: migrations (when <c>Database:MigrateOnStart</c>), the database
    /// settings layer, then the start-up tasks. See <see cref="StartUpAsync(IServiceProvider, bool, string, CancellationToken)"/>.
    /// </summary>
    public static Task StartUpAsync(this WebApplication app, CancellationToken ct) =>
        app.Services.StartUpAsync(app.Configuration.GetValue("Database:MigrateOnStart", true), StartupAlertStampPath(app.Configuration), ct);

    /// <summary>
    /// Start-up with the database outage alert around all of it, whether or not migrations run here (production sets
    /// Database:MigrateOnStart=false and migrates out of band, so the start-up tasks are the first database access):
    /// when the database is unreachable the configured channels get the Down alert (at most once per reminder window,
    /// tracked by the stamp at <paramref name="stampPath"/>) and the error is rethrown so the process exits; the first
    /// start that gets through sends the recovery. The settings layer never fails start-up: without a database it logs
    /// and configuration and defaults apply.
    /// </summary>
    public static async Task StartUpAsync(this IServiceProvider services, bool migrate, string stampPath, CancellationToken ct)
    {
        try
        {
            if (migrate) await services.GetRequiredService<Infrastructure.Persistence.MigrationRunner>().MigrateAsync(ct);
            // After the migrations (the SystemSettings table exists) and before anything resolves an IOptions<T> of a
            // registry setting: IOptions values are computed once per process, so the database values must already be
            // in the configuration when the first one is read (the alert below reads IOptions<WorkerOptions>).
            SystemSettingsConfiguration.Attach(services);
            await services.RunStartupTasksAsync(ct);
        }
        catch (Exception ex) when (DatabaseOutageAlerter.UnreachableCategory(ex) is { } category && !ct.IsCancellationRequested)
        {
            await StartupDatabaseAlert.TryAlertAsync(services, OutageMessageKind.Down, category, stampPath, ct);
            throw;
        }

        await StartupDatabaseAlert.TryAlertAsync(services, OutageMessageKind.Recovered, null, stampPath, ct);
    }

    /// <summary>
    /// The start-up alert stamp under Storage:Root (the /data volume in production), so the once-per-window limit holds
    /// across a restart loop; the temp directory is a tmpfs in the container and is emptied by every restart.
    /// </summary>
    public static string StartupAlertStampPath(IConfiguration config)
    {
        var root = config[$"{StorageOptions.Section}:Root"];
        if (string.IsNullOrWhiteSpace(root)) root = new StorageOptions().Root;
        try
        {
            Directory.CreateDirectory(root);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort: StartupAlertStamp tolerates a missing directory (the next start then alerts again).
        }

        return Path.Combine(Path.GetFullPath(root), StartupAlertFileName);
    }

    public const string StartupAlertFileName = "startup-db-alert.stamp";

    /// <summary>One-time start-up work after migrations (e.g. creating the owner account). Runs before listening.</summary>
    public static async Task RunStartupTasksAsync(this IServiceProvider services, CancellationToken ct)
    {
        await using var scope = services.CreateAsyncScope();
        foreach (var task in scope.ServiceProvider.GetServices<IStartupTask>())
            await task.RunAsync(ct);
    }
}

/// <summary>Settings of the web host's own options classes in the settings registry (see <see cref="SettingsCatalog"/>).
/// Every consumer reads them through IOptions, so they apply after a restart.</summary>
public static class HostSettingDefinitions
{
    public const string WorkerGroup = "Worker";

    public static IReadOnlyList<SettingDefinition> All { get; } =
    [
        Int<WorkerOptions>(WorkerOptions.Section, o => o.Concurrency, WorkerGroup, "Jobs at once",
            "Background jobs this process runs at the same time.", 1, 32),
        Seconds<WorkerOptions>(WorkerOptions.Section, o => o.LeaseSeconds, WorkerGroup, "Job lease",
            "Seconds a claimed job is reserved for this worker; a job whose worker stopped is picked up again after this time.", 30, 3600),
        Int<WorkerOptions>(WorkerOptions.Section, o => o.PollMilliseconds, WorkerGroup, "Queue check interval (ms)",
            "Milliseconds between checks of the job queue.", 100, 60_000),
        Int<WorkerOptions>(WorkerOptions.Section, o => o.OutcomeRetryMilliseconds, WorkerGroup, "Result retry delay (ms)",
            "Milliseconds before a job result is written again after a database error; doubles with each retry.", 1, 60_000),
        Seconds<SecurityOptions>(SecurityOptions.Section, o => o.ApiKeyTouchSeconds, "Security", "API key last-used update interval",
            "Fewest seconds between two updates of an API key's last-used time.", 1, 86_400),
        Text<SecurityOptions>(SecurityOptions.Section, o => o.TotpIssuer, "Security", "Authenticator app issuer",
            "Name shown in authenticator apps for new two-factor sign-in enrollments. Existing enrollments keep the old name.", 100,
            required: true, v => v.Contains(':', StringComparison.Ordinal) ? "The issuer must not contain a colon." : null),
    ];
}

public interface IStartupTask
{
    Task RunAsync(CancellationToken ct);
}

/// <summary>Docker HEALTHCHECK: exit 0 when /health/live answers 200 within 8 s.</summary>
public static class HealthProbe
{
    public static async Task<int> RunAsync()
    {
        var port = Environment.GetEnvironmentVariable("ASPNETCORE_HTTP_PORTS")?.Split(';', ',')[0] ?? "8080";
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
            using var resp = await http.GetAsync($"http://127.0.0.1:{port}/health/live");
            return resp.StatusCode == HttpStatusCode.OK ? 0 : 1;
        }
        catch (Exception)
        {
            return 1;
        }
    }
}
