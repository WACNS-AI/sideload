using System.Net;
using IPAHub.Host.Health;
using IPAHub.Host.Modules;
using IPAHub.Host.Publication;
using IPAHub.Host.Shared;
using IPAHub.Host.Workers;
using Microsoft.AspNetCore.HttpOverrides;
using Serilog;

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
        HostModules.AddAll(services, config, env);
        return services;
    }

    public static WebApplication UseIpaHubPipeline(this WebApplication app)
    {
        app.UseForwardedHeaders();
        app.UseCorrelationId();
        app.UseSerilogRequestLogging(o =>
        {
            // Never log query strings (may contain tokens).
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

    /// <summary>One-time start-up work after migrations (e.g. creating the owner account). Runs before listening.</summary>
    public static async Task RunStartupTasksAsync(this IServiceProvider services, CancellationToken ct)
    {
        await using var scope = services.CreateAsyncScope();
        foreach (var task in scope.ServiceProvider.GetServices<IStartupTask>())
            await task.RunAsync(ct);
    }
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
