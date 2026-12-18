using System.Net;
using Dapper;
using IPAHub.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace IPAHub.IntegrationTests.Metrics;

/// <summary>The real host's /metrics exposes the fetch-bytes, publication, backup and connection-pool metrics.</summary>
public sealed class MetricsEndpointTests(MySqlFixture db) : IClassFixture<MySqlFixture>
{
    /// <summary>TestServer has no remote address; make requests loopback, as Kestrel would report them.</summary>
    private sealed class LoopbackFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((HttpContext ctx, RequestDelegate n) =>
            {
                ctx.Connection.RemoteIpAddress = IPAddress.Loopback;
                return n(ctx);
            });
            next(app);
        };
    }

    [MySqlFact]
    public async Task Scrape_includes_pool_publication_and_backup_metrics()
    {
        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
        {
            await c.ExecuteAsync("INSERT INTO BackupHistory (StartedAt, FinishedAt, State) VALUES (@t, @t, 'Succeeded')",
                new { t = DateTime.UtcNow.AddHours(-2) });
            var pub = await c.ExecuteScalarAsync<long>("""
                INSERT INTO Publications (CatalogRevision, State, Generation, TotalBytes, CreatedAt, CompletedAt) VALUES (1, 'Current', @g, 10, @t, @t);
                SELECT LAST_INSERT_ID();
                """, new { g = Guid.NewGuid().ToString("N"), t = DateTime.UtcNow });
            await c.ExecuteAsync("""
                INSERT INTO PublicationFiles (PublicationId, Path, Format, FilterKey, SizeBytes, Sha256, EntryCount) VALUES (@pub, 'repo.json', 'AltStore', 'all', 10, @sha, 1)
                """, new { pub, sha = new string('b', 64) });
        }

        using var factory = new HostFactory(db);
        using var host = factory.WithWebHostBuilder(b =>
        {
            b.UseSetting("Metrics:Enabled", "true");
            b.ConfigureServices(s => s.AddSingleton<IStartupFilter>(new LoopbackFilter()));
        });
        var resp = await host.CreateClient().GetAsync(new Uri("/metrics", UriKind.Relative));
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var text = await resp.Content.ReadAsStringAsync();

        Assert.Contains("# TYPE ipahub_db_pool_connections gauge\n", text, StringComparison.Ordinal);
        Assert.Contains("ipahub_db_pool_connections{state=\"idle\"} ", text, StringComparison.Ordinal);
        Assert.Contains("ipahub_db_pool_connections{state=\"used\"} ", text, StringComparison.Ordinal);
        Assert.Contains("# TYPE ipahub_db_pool_max gauge\n", text, StringComparison.Ordinal); // the sampler opened a pool
        Assert.Contains("# TYPE ipahub_db_pool_pending_requests gauge\n", text, StringComparison.Ordinal);
        Assert.Contains("# TYPE ipahub_db_pool_timeouts_total counter\n", text, StringComparison.Ordinal);
        Assert.Contains("# TYPE ipahub_publication_size_bytes gauge\n", text, StringComparison.Ordinal);
        Assert.Contains("# TYPE ipahub_publication_files gauge\n", text, StringComparison.Ordinal);
        Assert.Contains("# TYPE ipahub_backup_age_seconds gauge\n", text, StringComparison.Ordinal);
        Assert.Contains("# TYPE ipahub_backup_last_failed gauge\n", text, StringComparison.Ordinal);
        Assert.DoesNotContain("pool_name", text, StringComparison.Ordinal); // the connection-string-derived pool name stays in memory
    }
}
