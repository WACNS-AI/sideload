using IPAHub.Application.Ingestion;
using IPAHub.Host.Operations;
using IPAHub.Host.Workers;
using IPAHub.Infrastructure.Operations;
using IPAHub.Infrastructure.Persistence;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using OpenTelemetry.Metrics;

namespace IPAHub.Host.Modules;

/// <summary>
/// Operations module: discovery, download checks, retention, quality scoring, health/incidents, notifications and
/// metrics (spec §5, §8, §9, §10, §15). Services live in IPAHub.Infrastructure.Operations; this file wires them into
/// the job worker (one <see cref="IJobHandler"/> per job type), the scheduler (<see cref="IScheduledTask"/>s) and the
/// /metrics endpoint. No middleware (UseCore is not implemented).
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
        services.AddOptions<SourceFailureAggregationOptions>().Bind(config.GetSection(SourceFailureAggregationOptions.Section));
        services.AddOptions<NotificationOptions>().Bind(config.GetSection(NotificationOptions.Section));
        services.AddOptions<MetricsOptions>().Bind(config.GetSection(MetricsOptions.Section));
        services.AddOptions<DatabaseAlertOptions>().Bind(config.GetSection(DatabaseAlertOptions.Section));

        // Infrastructure services (registered here because this module owns them).
        services.AddMetrics();
        services.TryAddSingleton<IDiskUsageProbe, DriveDiskUsageProbe>();
        // At the critical disk mark (95 %) the worker stops claiming source fetches and publications (spec §3); they wait
        // as Pending jobs. The core registrations run before the modules, so the queue is wrapped here.
        DiskCriticalJobQueue.Decorate(services);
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
        // Ingestion bookkeeping (parse fingerprints, suspicious-shrink acceptance). IngestionService takes it as an
        // optional dependency; registered here because the core registration file is owned elsewhere.
        services.TryAddSingleton<IIngestionStateStore, IngestionStateStore>();

        // Database outage alerts: their own probe, state in memory and direct delivery, so they work while MySQL is down.
        services.AddSingleton<IDatabaseProbe, MySqlDatabaseProbe>();
        services.AddSingleton<IDatabaseAlertStore>(sp => sp.GetRequiredService<IncidentStore>());
        services.AddSingleton<DatabaseOutageAlerter>();
        services.AddHostedService<DatabaseOutageService>();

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
        AddHandler<TelegramSyncJobHandler>(services);

        // Periodic enqueuers. Singletons so their per-process throttles survive between scheduler ticks.
        services.AddSingleton<IScheduledTask, DiscoveryScheduleTask>();
        services.AddSingleton<IScheduledTask, DownloadCheckScheduleTask>();
        services.AddSingleton<IScheduledTask, RetentionScheduleTask>();
        services.AddSingleton<IScheduledTask, QualityScheduleTask>();
        services.AddSingleton<IScheduledTask, HealthMonitorTask>();
        services.AddSingleton<IScheduledTask, TelegramScheduleTask>();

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

    /// <summary>
    /// /metrics is always routed so the access decision is made inside the endpoint: the router treats /metrics/,
    /// /METRICS etc. as the same endpoint, and a path-matching middleware in front of it could be bypassed. Anything not
    /// allowed (disabled, not loopback or an allowed network, or arriving through a proxy) gets a plain 404.
    /// </summary>
    static partial void MapCore(WebApplication app)
    {
        var options = app.Services.GetRequiredService<IOptions<MetricsOptions>>().Value;
        var networks = MetricsAccess.ParseNetworks(options.AllowedNetworks);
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
            .AddEndpointFilter(async (ctx, next) =>
            {
                var http = ctx.HttpContext;
                var proxied = ProxyHeaders.Any(h => http.Request.Headers.ContainsKey(h));
                return options.Enabled && MetricsAccess.IsAllowed(http.Connection.RemoteIpAddress, proxied, networks)
                    ? await next(ctx)
                    : Results.NotFound();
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
