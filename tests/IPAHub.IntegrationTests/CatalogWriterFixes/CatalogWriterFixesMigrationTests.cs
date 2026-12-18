using Dapper;
using IPAHub.Application.Normalization;
using IPAHub.Application.Ports;
using IPAHub.Domain;
using IPAHub.Infrastructure.Persistence;
using IPAHub.IntegrationTests.Infrastructure;

namespace IPAHub.IntegrationTests.CatalogWriterFixes;

/// <summary>
/// The data statements of migration 0150 against rows written before it: tags recorded without their source and release
/// dates far in the future. The statements touch every row of the database, so this class has a database of its own; they
/// run again here on rows shaped like the legacy ones (the schema statements already ran with the fixture's migration).
/// </summary>
public sealed class CatalogWriterFixesMigrationTests(MySqlFixture db) : IClassFixture<MySqlFixture>
{
    private const string Migration = "0150_catalog_writer_fixes.sql";

    private static IReadOnlyList<string> DataStatements() =>
        MigrationRunner.Split(MigrationRunner.LoadEmbedded().Single(m => m.Name.EndsWith(Migration, StringComparison.Ordinal)).Sql)
            .Where(s => !s.StartsWith("ALTER ", StringComparison.OrdinalIgnoreCase) && !s.StartsWith("CREATE ", StringComparison.OrdinalIgnoreCase))
            .ToList();

    private async Task RunDataStatementsAsync()
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        foreach (var stmt in DataStatements()) await c.ExecuteAsync(stmt);
    }

    private sealed class StateRow
    {
        public long Revision { get; set; }
        public DateTime? DirtySince { get; set; }
    }

    [MySqlFact]
    public async Task Future_dates_are_cleared_the_latest_date_recomputed_legacy_tags_attributed_and_the_catalog_marked_dirty()
    {
        Assert.Equal(4, DataStatements().Count);
        var now = DateTimeOffset.UtcNow;
        var repo = new SourceRepository(db.Db);
        var sourceId = await repo.InsertAsync(new SourceRecord
        {
            Name = "Migration fixture",
            CanonicalUrl = $"https://src.example.com/{Guid.NewGuid():N}.json",
            Format = SourceFormat.AltStore,
            Status = SourceStatus.Active,
            TrustState = TrustState.Unreviewed,
            RightsState = RightsState.Permitted,
            ActivityTier = ActivityTier.Normal,
            CreatedAt = now,
        }, CancellationToken.None);
        var source = (await repo.GetAsync(sourceId, CancellationToken.None))!;
        var bundle = "org.cwf.migration." + Guid.NewGuid().ToString("N")[..12];
        var tag = "t" + Guid.NewGuid().ToString("N")[..10];
        var known = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc);
        NormalizedVersion Ver(string version) =>
            new(version, "", known, $"https://dl.example.com/{bundle}/{version}.ipa", UrlCanonicalizer.Hash($"https://dl.example.com/{bundle}/{version}.ipa"),
                1000, null, null, null, UrlCanonicalizer.Hash(version));
        await new CatalogWriter(db.Db).ApplyObservationAsync(source, [
            new NormalizedListing
            {
                CanonicalBundleId = bundle,
                Name = "Migration App",
                OriginalName = "Migration App",
                VariantKey = "default",
                VariantLabel = "default",
                Modification = ModificationType.Unknown,
                Category = AppCategory.Games,
                Tags = [tag],
                Versions = [Ver("1.0"), Ver("2.0")],
            },
        ], now, CancellationToken.None);

        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        var appId = await c.ExecuteScalarAsync<long>("SELECT Id FROM Applications WHERE CanonicalBundleId = @bundle", new { bundle });
        // The legacy state: a mistyped year pinned 2.0 (and the application) years ahead, and tags carry no source.
        var pinned = new DateTime(2099, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        await c.ExecuteAsync("""
            UPDATE Versions ver JOIN Variants v ON v.Id = ver.VariantId SET ver.ReleaseDate = @pinned
            WHERE v.ApplicationId = @appId AND ver.VersionRaw = '2.0';
            UPDATE Applications SET LatestReleaseDate = @pinned WHERE Id = @appId;
            DELETE FROM ApplicationTagSources WHERE ApplicationId = @appId;
            UPDATE CatalogState SET Revision = 41, DirtySince = NULL WHERE Id = 1;
            """, new { pinned, appId });

        await RunDataStatementsAsync();

        var dates = (await c.QueryAsync<(string Version, DateTime? ReleaseDate)>("""
            SELECT ver.VersionRaw, ver.ReleaseDate FROM Versions ver JOIN Variants v ON v.Id = ver.VariantId
            WHERE v.ApplicationId = @appId ORDER BY ver.VersionRaw
            """, new { appId })).ToList();
        Assert.Equal([("1.0", (DateTime?)known), ("2.0", null)], dates);
        Assert.Equal(known, await c.ExecuteScalarAsync<DateTime?>("SELECT LatestReleaseDate FROM Applications WHERE Id = @appId", new { appId }));
        Assert.Equal(sourceId, await c.ExecuteScalarAsync<long>("""
            SELECT ats.SourceId FROM ApplicationTagSources ats JOIN Tags t ON t.Id = ats.TagId WHERE ats.ApplicationId = @appId AND t.Slug = @tag
            """, new { appId, tag }));
        var state = await c.QuerySingleAsync<StateRow>("SELECT Revision, DirtySince FROM CatalogState WHERE Id = 1");
        Assert.Equal(42, state.Revision);
        Assert.NotNull(state.DirtySince);

        // Nothing left to clean up: running again changes nothing, the revision included.
        await RunDataStatementsAsync();
        Assert.Equal(42, await c.ExecuteScalarAsync<long>("SELECT Revision FROM CatalogState WHERE Id = 1"));
        Assert.Equal(1, await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM ApplicationTagSources WHERE ApplicationId = @appId", new { appId }));
    }
}
