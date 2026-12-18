using System.Net;
using IPAHub.Domain;
using IPAHub.Host.Workers;
using IPAHub.Infrastructure.Operations;
using IPAHub.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace IPAHub.IntegrationTests.Operations;

/// <summary>The real host: the operations module wires its handlers and tasks, and /metrics is gated.</summary>
public sealed class OperationsHostTests(MySqlFixture db) : IClassFixture<MySqlFixture>
{
    /// <summary>TestServer has no remote address; give requests a chosen one, as Kestrel would.</summary>
    private sealed class RemoteIpFilter(IPAddress ip) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((HttpContext ctx, RequestDelegate n) =>
            {
                ctx.Connection.RemoteIpAddress = ip;
                return n(ctx);
            });
            next(app);
        };
    }

    private static WebApplicationFactoryHost Host(MySqlFixture db, bool enabled, IPAddress? remote, string? networks = null) => new(db, enabled, remote, networks);

    private sealed class WebApplicationFactoryHost : IDisposable
    {
        private readonly HostFactory _factory;
        private readonly Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> _configured;

        public WebApplicationFactoryHost(MySqlFixture db, bool enabled, IPAddress? remote, string? networks)
        {
            _factory = new HostFactory(db);
            _configured = _factory.WithWebHostBuilder(b =>
            {
                b.UseSetting("Metrics:Enabled", enabled ? "true" : "false");
                if (networks is not null) b.UseSetting("Metrics:AllowedNetworks:0", networks);
                if (remote is not null) b.ConfigureServices(s => s.AddSingleton<IStartupFilter>(new RemoteIpFilter(remote)));
            });
        }

        public HttpClient Client() => _configured.CreateClient();
        public IServiceProvider Services => _configured.Services;

        public void Dispose()
        {
            _configured.Dispose();
            _factory.Dispose();
        }
    }

    [MySqlFact]
    public async Task Module_registers_one_handler_per_job_type_and_its_scheduled_tasks()
    {
        using var host = Host(db, enabled: false, remote: null);
        using var scope = host.Services.CreateScope();
        var handlers = scope.ServiceProvider.GetServices<IJobHandler>().ToList();
        // The worker maps job types to handlers with ToDictionary: duplicates would crash it.
        Assert.Equal(handlers.Count, handlers.Select(h => h.Type).Distinct().Count());
        foreach (var type in new[] { JobType.Discovery, JobType.DownloadCheck, JobType.Retention, JobType.QualityScore, JobType.NotificationDelivery })
            Assert.Contains(handlers, h => h.Type == type);

        var tasks = scope.ServiceProvider.GetServices<IScheduledTask>().Select(t => t.GetType().Name).ToList();
        Assert.Contains("DiscoveryScheduleTask", tasks);
        Assert.Contains("DownloadCheckScheduleTask", tasks);
        Assert.Contains("RetentionScheduleTask", tasks);
        Assert.Contains("QualityScheduleTask", tasks);
        Assert.Contains("HealthMonitorTask", tasks);
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<NotificationDispatcher>());

        // The worker's queue holds back source fetches and publications at the critical disk mark; one wrapper only.
        var queue = Assert.IsType<IPAHub.Host.Operations.DiskCriticalJobQueue>(host.Services.GetRequiredService<IPAHub.Application.Ports.IJobQueue>());
        Assert.IsType<IPAHub.Infrastructure.Persistence.JobQueue>(queue.Inner);
        Assert.Same(queue, host.Services.GetRequiredService<IPAHub.Application.Ports.IJobQueue>());

        // Database outage alerts run on their own hosted service, not as a scheduled task (the scheduler needs MySQL).
        Assert.Contains(host.Services.GetServices<Microsoft.Extensions.Hosting.IHostedService>(), s => s is IPAHub.Host.Operations.DatabaseOutageService);
        var alerter = host.Services.GetRequiredService<DatabaseOutageAlerter>();
        Assert.Null((await alerter.ProbeOnceAsync(CancellationToken.None)).Error); // the real probe reaches the test database
        Assert.Equal(DatabaseState.Up, alerter.State);
    }

    [MySqlFact]
    public async Task Metrics_are_404_when_disabled_even_from_loopback()
    {
        using var host = Host(db, enabled: false, remote: IPAddress.Loopback);
        foreach (var path in new[] { "/metrics", "/metrics/" })
            Assert.Equal(HttpStatusCode.NotFound, (await host.Client().GetAsync(new Uri(path, UriKind.Relative))).StatusCode);
    }

    [MySqlFact]
    public async Task Metrics_are_served_to_loopback_when_enabled()
    {
        using var host = Host(db, enabled: true, remote: IPAddress.Loopback);
        var client = host.Client();
        var resp = await client.GetAsync(new Uri("/metrics", UriKind.Relative));
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var text = await resp.Content.ReadAsStringAsync();
        Assert.StartsWith("text/plain", resp.Content.Headers.ContentType?.MediaType, StringComparison.Ordinal);
        // Gauges are sampled on scrape when the scheduler is not running in this process.
        Assert.Contains("# TYPE ipahub_jobs_queue_depth gauge", text, StringComparison.Ordinal);
        Assert.Contains("ipahub_incidents_open ", text, StringComparison.Ordinal);
        Assert.Contains("ipahub_disk_used_percent ", text, StringComparison.Ordinal);

        // Through a proxy (forwarding headers present) it is hidden again.
        using var proxied = new HttpRequestMessage(HttpMethod.Get, new Uri("/metrics/", UriKind.Relative));
        proxied.Headers.Add("X-Forwarded-For", "203.0.113.7");
        Assert.Equal(HttpStatusCode.NotFound, (await client.SendAsync(proxied)).StatusCode);
    }

    [MySqlFact]
    public async Task Metrics_are_404_for_other_networks_and_unknown_addresses()
    {
        using (var host = Host(db, enabled: true, remote: IPAddress.Parse("203.0.113.9")))
        {
            var client = host.Client();
            // Path variants the router treats as the same endpoint must not slip past the access check.
            foreach (var path in new[] { "/metrics", "/metrics/", "/METRICS", "/Metrics/" })
                Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(new Uri(path, UriKind.Relative))).StatusCode);
        }
        using (var host = Host(db, enabled: true, remote: null))
            Assert.Equal(HttpStatusCode.NotFound, (await host.Client().GetAsync(new Uri("/metrics", UriKind.Relative))).StatusCode);
        using (var host = Host(db, enabled: true, remote: IPAddress.Parse("10.9.8.7"), networks: "10.9.0.0/16"))
            Assert.Equal(HttpStatusCode.OK, (await host.Client().GetAsync(new Uri("/metrics", UriKind.Relative))).StatusCode);
    }
}
