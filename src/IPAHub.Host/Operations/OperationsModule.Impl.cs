using IPAHub.Host.Operations;
using IPAHub.Host.Workers;
using IPAHub.Infrastructure.Operations;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using OpenTelemetry.Metrics;

namespace IPAHub.Host.Modules;

/// <summary>
/// Operations module: discovery, download checks, retention, quality scoring, health/incidents, notifications and
/// metrics (spec §5, §8, §9, §10, §15). Services live in IPAHub.Infrastructure.Operations; this file wires them into
/// the job worker (one <see cref="IJobHandler"/> per job type), the scheduler (<see cref="IScheduledTask"/>s) and the
/// HTTP pipeline (/metrics).
/// </summary>
public static partial class OperationsModule
{
    public const string MetricsPath = "/metrics";

    private static readonly string[] ProxyHeaders = ["X-Forwarded-For", "Forwarded", "X-Real-IP", "CF-Connecting-IP", "True-Client-IP"];

    static partial void AddCore(IServiceCollection services, IConfiguration config, IWebHostEnvironment env)
    {
        services.AddOptions<DiscoveryOptions>().Bind(config.GetSection(DiscoveryOptions.Section));
        services.AddOptions<DownloadCheckOptions>().Bind(config.GetSection(DownloadCheckOptions.Section));
        services.AddOptions<RetentionOptions>().Bind(config.GetSection(RetentionOptions.Section));
        services.AddOptions<HealthOptions>().Bind(config.GetSection(HealthOptions.Section));
        services.AddOptions<NotificationOptions>().Bind(config.GetSection(NotificationOptions.Section));
        services.AddOptions<MetricsOptions>().Bind(config.GetSection(MetricsOptions.Section));

        // Infrastructure services (registered here because this module owns them).
        services.AddMetrics();
        services.TryAddSingleton<IDiskUsageProbe, DriveDiskUsageProbe>();
        services.AddSingleton<OperationsStore>();
        services.AddSingleton<OperationsMetrics>();
        services.AddSingleton<MetricsSampler>();
        services.AddSingleton<DiscoveryService>();
        services.AddSingleton<DownloadCheckService>();
        services.AddSingleton<RetentionService>();
        services.AddSingleton<QualityService>();
        services.AddSingleton<IncidentStore>();
        services.AddSingleton<HealthMonitor>();
        services.AddSingleton<NotificationSender>();
        services.AddSingleton<NotificationDispatcher>();

        // Telegram/Discord only: fixed destinations validated per request, no redirects, no cookies, and no request
        // logging (the bot token / webhook secret is part of the URL).
        services.AddHttpClient(NotificationSender.HttpClientName, c => c.Timeout = TimeSpan.FromSeconds(60))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                Credentials = null,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                ConnectTimeout = TimeSpan.FromSeconds(10),
            })
            .RemoveAllLoggers();

        // Job handlers: one per job type, scoped like the core handlers.
        AddHandler<DiscoveryJobHandler>(services);
        AddHandler<DownloadCheckJobHandler>(services);
        AddHandler<RetentionJobHandler>(services);
        AddHandler<QualityJobHandler>(services);
        AddHandler<NotificationDeliveryJobHandler>(services);

        // Periodic enqueuers. Singletons so their per-process throttles survive between scheduler ticks.
        services.AddSingleton<IScheduledTask, DiscoveryScheduleTask>();
        services.AddSingleton<IScheduledTask, DownloadCheckScheduleTask>();
        services.AddSingleton<IScheduledTask, RetentionScheduleTask>();
        services.AddSingleton<IScheduledTask, QualityScheduleTask>();
        services.AddSingleton<IScheduledTask, HealthMonitorTask>();

        // Metrics are collected in-process and pulled by /metrics, which only exists when Metrics:Enabled (MapCore).
        // The Prometheus text is written by PrometheusScraper (the pinned Prometheus exporter package returns empty
        // scrapes with the pinned SDK).
        services.AddSingleton<PrometheusScraper>();
        services.AddOpenTelemetry().WithMetrics(m => m
            .AddMeter(OperationsMetrics.MeterName)
            .AddAspNetCoreInstrumentation()
            .AddHttpClientInstrumentation()
            .AddRuntimeInstrumentation()
            .AddReader(sp => sp.GetRequiredService<PrometheusScraper>().Reader));
        _ = env;
    }

    static partial void UseCore(WebApplication app)
    {
        var options = app.Services.GetRequiredService<IOptions<MetricsOptions>>().Value;
        var networks = MetricsAccess.ParseNetworks(options.AllowedNetworks);
        // Gate before the endpoint runs: anything not allowed gets a plain 404, as if nothing were there.
        app.Use(async (ctx, next) =>
        {
            if (ctx.Request.Path.Equals(MetricsPath, StringComparison.OrdinalIgnoreCase))
            {
                var proxied = ProxyHeaders.Any(h => ctx.Request.Headers.ContainsKey(h));
                if (!options.Enabled || !MetricsAccess.IsAllowed(ctx.Connection.RemoteIpAddress, proxied, networks))
                {
                    ctx.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
                }
            }

            await next(ctx);
        });
    }

    static partial void MapCore(WebApplication app)
    {
        if (!app.Services.GetRequiredService<IOptions<MetricsOptions>>().Value.Enabled) return;
        app.MapGet(MetricsPath, async (PrometheusScraper scraper, MetricsSampler sampler, TimeProvider clock, ILoggerFactory logs, CancellationToken ct) =>
            {
                // A process without the scheduler (Worker:Enabled=false) still reports fresh gauges.
                var now = clock.GetUtcNow();
                if (sampler.SampledAt is not { } at || now - at > TimeSpan.FromMinutes(2))
                {
                    try
                    {
                        await sampler.SampleAsync(now, ct);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        logs.CreateLogger(typeof(OperationsModule)).LogWarning("Metrics sampling failed: {Error}", ex.GetType().Name);
                    }
                }

                return Results.Text(await scraper.ScrapeAsync(ct), PrometheusScraper.ContentType);
            })
            .AllowAnonymous()
            .ExcludeFromDescription();
    }

    private static void AddHandler<T>(IServiceCollection services) where T : class, IJobHandler
    {
        services.AddScoped<T>();
        services.AddScoped<IJobHandler>(sp => sp.GetRequiredService<T>());
    }
}
