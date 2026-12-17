using Dapper;
using IPAHub.Application.Publication;
using IPAHub.Infrastructure.Persistence;
using IPAHub.Infrastructure.ReadModels;
using IPAHub.IntegrationTests.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace IPAHub.IntegrationTests.ReadModels;

/// <summary>The public read models wired by hand against a fixture database, with options a test can tighten.</summary>
internal sealed class ReadModelHarness : IDisposable
{
    public ReadModelHarness(MySqlFixture db, ReadModelOptions? options = null)
    {
        Options = options ?? new ReadModelOptions { ProjectionMaxStaleSeconds = 0 };
        var o = Microsoft.Extensions.Options.Options.Create(Options);
        var catalogOptions = Microsoft.Extensions.Options.Options.Create(new CatalogOptions());
        Projection = new PublicAppProjection(db.Db, catalogOptions, o, TimeProvider.System, NullLogger<PublicAppProjection>.Instance);
        Cache = new ReadModelCache(o, TimeProvider.System);
        Catalog = new CatalogQueries(db.Db, catalogOptions, TimeProvider.System, Projection, Cache);
        Status = new StatusQueries(db.Db, Catalog, catalogOptions,
            Microsoft.Extensions.Options.Options.Create(new PublicationOptions { BaseUrl = "https://hub.test" }), TimeProvider.System, Cache);
        Db = db;
    }

    public ReadModelOptions Options { get; }
    public PublicAppProjection Projection { get; }
    public ReadModelCache Cache { get; }
    public CatalogQueries Catalog { get; }
    public StatusQueries Status { get; }
    private MySqlFixture Db { get; }

    /// <summary>What every catalog change does: bump the revision (CatalogWriter / ICatalogState.MarkDirtyAsync).</summary>
    public async Task BumpRevisionAsync()
    {
        await using var c = await Db.Db.OpenAsync(CancellationToken.None);
        await c.ExecuteAsync("UPDATE CatalogState SET Revision = Revision + 1 WHERE Id = 1");
    }

    public async Task ExecuteAsync(string sql, object? args = null)
    {
        await using var c = await Db.Db.OpenAsync(CancellationToken.None);
        await c.ExecuteAsync(sql, args);
    }

    public void Dispose() => Projection.Dispose();
}
