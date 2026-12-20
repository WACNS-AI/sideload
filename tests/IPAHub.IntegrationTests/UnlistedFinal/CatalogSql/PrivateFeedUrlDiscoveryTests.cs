using System.Text.Json;
using Dapper;
using IPAHub.Application.Ingestion;
using IPAHub.Application.Publication.PrivateFeed;
using IPAHub.Application.Sources;
using IPAHub.Application.Sources.Adapters;
using IPAHub.Infrastructure.Http;
using IPAHub.Infrastructure.Operations;
using IPAHub.Infrastructure.Persistence;
using IPAHub.Infrastructure.Storage;
using IPAHub.IntegrationTests.Infrastructure;
using IPAHub.IntegrationTests.Operations;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace IPAHub.IntegrationTests.UnlistedFinal.CatalogSql;

/// <summary>A private feed URL linked from a source document is never stored as a discovery candidate: the token would be
/// kept in clear, and an approved candidate would publish the unlisted source's apps.</summary>
public sealed class PrivateFeedUrlDiscoveryTests(MySqlFixture db) : IClassFixture<MySqlFixture>, IDisposable
{
    private readonly string _storage = Path.Combine(Path.GetTempPath(), "ipahub-pfu-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 10, 1, 0, 0, TimeSpan.Zero));

    public void Dispose()
    {
        try { Directory.Delete(_storage, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private FileSnapshotStore Snapshots() => new(Options.Create(new StorageOptions { Root = _storage }), db.Db);

    private DiscoveryService Service() => new(
        db.Db, new SourceRepository(db.Db), Snapshots(), new FakeFetcher(), new AdapterRegistry([new AltStoreAdapter()]), new AuditLog(db.Db),
        Options.Create(new DiscoveryOptions()), Options.Create(new IngestionOptions()), Options.Create(new FetcherOptions()), _clock,
        NullLogger<DiscoveryService>.Instance);

    [MySqlFact]
    public async Task A_linked_private_feed_url_is_skipped_and_never_stored()
    {
        var source = await OpsTestData.SourceAsync(db.Db, _clock.GetUtcNow());
        var token = PrivateFeedToken.Generate().Token;
        var ordinary = OpsTestData.UniqueUrl("linked.example.com");
        var json = JsonSerializer.Serialize(new
        {
            name = "Linking source",
            identifier = "com.fixture." + Guid.NewGuid().ToString("N")[..6],
            apps = Array.Empty<object>(),
            sources = new object[]
            {
                PrivateFeedRoutes.Url("https://hub.test", token, "altstore"),
                new { url = $"https://mirror.example.org/private/{token.ToUpperInvariant()}/sidestore.json" },
                ordinary,
            },
        });
        var body = OpsTestData.Utf8(json);
        await Snapshots().SaveAsync(source, Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(body)), body, CancellationToken.None);

        var run = await Service().DiscoverFromSourceAsync(source, CancellationToken.None);
        Assert.Equal(1, run.Inserted);
        Assert.Equal(2, run.Skipped);

        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        var stored = (await c.QueryAsync<string>("SELECT Url FROM DiscoveryCandidates WHERE DiscoveredFromSourceId = @source", new { source })).ToList();
        Assert.Equal([ordinary], stored);
        Assert.Equal(0, await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM DiscoveryCandidates WHERE Url LIKE '%ihf%'"));
    }
}
