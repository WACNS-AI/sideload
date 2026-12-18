using System.Net;
using Dapper;
using IPAHub.Infrastructure.Operations;
using IPAHub.IntegrationTests.Infrastructure;
using IPAHub.IntegrationTests.Operations;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace IPAHub.IntegrationTests.Metrics;

/// <summary>
/// The real host's /metrics exposes the fetch-bytes, publication, backup and connection-pool metrics with the values the
/// host's own sampler reads from the database. Serial: see <see cref="MetricsHostCollection"/>.
/// </summary>
[Collection(MetricsHostCollection.Name)]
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
            // The newest backup succeeded (last_failed 0) but its restore drill failed (restore_drill_last_failed 1).
            await c.ExecuteAsync("""
                INSERT INTO BackupHistory (StartedAt, FinishedAt, State, StorageKey, RestoreTestedAt, RestoreStatus)
                VALUES (@t, @t, 'Succeeded', 'sideload-a.sql.gz', @drill, 'Failed')
                """, new { t = DateTime.UtcNow.AddHours(-2), drill = DateTime.UtcNow.AddHours(-1) });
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
        using var client = host.CreateClient();
        var text = await ScrapeAsync(client);

        Assert.Contains("# TYPE ipahub_db_pool_connections gauge\n", text, StringComparison.Ordinal);
        Assert.Contains("ipahub_db_pool_connections{state=\"idle\"} ", text, StringComparison.Ordinal);
        Assert.Contains("ipahub_db_pool_connections{state=\"used\"} ", text, StringComparison.Ordinal);
        Assert.Contains("# TYPE ipahub_db_pool_max gauge\n", text, StringComparison.Ordinal); // the sampler opened a pool
        Assert.Contains("# TYPE ipahub_db_pool_pending_requests gauge\n", text, StringComparison.Ordinal);
        Assert.Contains("# TYPE ipahub_db_pool_timeouts_total counter\n", text, StringComparison.Ordinal);
        Assert.Contains("# TYPE ipahub_publication_size_bytes gauge\n", text, StringComparison.Ordinal);
        Assert.Contains("ipahub_publication_size_bytes 10\n", text, StringComparison.Ordinal);
        Assert.Contains("# TYPE ipahub_publication_files gauge\n", text, StringComparison.Ordinal);
        Assert.Contains("ipahub_publication_files 1\n", text, StringComparison.Ordinal);
        Assert.Contains("# TYPE ipahub_backup_age_seconds gauge\n", text, StringComparison.Ordinal);
        Assert.Contains("# TYPE ipahub_backup_last_failed gauge\n", text, StringComparison.Ordinal);
        Assert.Contains("ipahub_backup_last_failed 0\n", text, StringComparison.Ordinal);
        Assert.Contains("# TYPE ipahub_backup_restore_drill_last_failed gauge\n", text, StringComparison.Ordinal);
        Assert.Contains("ipahub_backup_restore_drill_last_failed 1\n", text, StringComparison.Ordinal);
        // The first sample only sets the fetch-history watermark: nothing fetched since start-up, so no bytes yet.
        Assert.DoesNotContain("ipahub_source_fetch_bytes_total{", text, StringComparison.Ordinal);

        // A fetch recorded after start-up. /metrics resamples only when the last sample is over 2 minutes old, so the
        // host's own sampler takes the next sample, as the scheduler's health task would.
        var source = await OpsTestData.SourceAsync(db.Db, DateTimeOffset.UtcNow);
        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
            await c.ExecuteAsync("""
                INSERT INTO SourceFetchHistory (SourceId, StartedAt, DurationMs, Result, Bytes) VALUES (@source, @t, 100, 'Changed', 4096)
                """, new { source, t = DateTime.UtcNow });
        await host.Services.GetRequiredService<MetricsSampler>().SampleAsync(DateTimeOffset.UtcNow, CancellationToken.None);
        text = await ScrapeAsync(client);

        Assert.Contains("# TYPE ipahub_source_fetch_bytes_total counter\n", text, StringComparison.Ordinal);
        Assert.Contains("ipahub_source_fetch_bytes_total{outcome=\"Changed\"} 4096\n", text, StringComparison.Ordinal);
        Assert.DoesNotContain("pool_name", text, StringComparison.Ordinal); // the connection-string-derived pool name stays in memory
    }

    private static async Task<string> ScrapeAsync(HttpClient client)
    {
        using var resp = await client.GetAsync(new Uri("/metrics", UriKind.Relative));
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        return await resp.Content.ReadAsStringAsync();
    }
}
