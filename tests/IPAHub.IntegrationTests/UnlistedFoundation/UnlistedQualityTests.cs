using IPAHub.Domain;
using IPAHub.Infrastructure.Operations;
using IPAHub.Infrastructure.Persistence;
using IPAHub.IntegrationTests.Infrastructure;
using IPAHub.IntegrationTests.Operations;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace IPAHub.IntegrationTests.UnlistedFoundation;

/// <summary>Quality scoring of an unlisted source: scored like any other (the admin pages show it), but its score is in no
/// public output, so a band change of it never marks the catalog dirty. Its own database: scoring reads every source.</summary>
public sealed class UnlistedQualityTests(MySqlFixture db) : IClassFixture<MySqlFixture>
{
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero));

    private Task<QualityRunResult> RunAsync() =>
        new QualityService(db.Db, new CatalogReader(db.Db, Options.Create(new CatalogOptions())), _clock, NullLogger<QualityService>.Instance)
            .RunAsync(CancellationToken.None);

    [MySqlFact]
    public async Task A_band_change_of_an_unlisted_source_does_not_mark_the_catalog_dirty()
    {
        var now = _clock.GetUtcNow();
        var src = await OpsTestData.SourceAsync(db.Db, now, lastSuccess: now.AddHours(-2));
        await OpsTestData.FetchAsync(db.Db, src, now.AddDays(-1), FetchOutcome.Changed, 6);
        await OpsTestData.FetchAsync(db.Db, src, now.AddDays(-2), FetchOutcome.Unchanged, 4);
        var listing = await OpsTestData.ListingAsync(db.Db, src, now, complete: true);
        await OpsTestData.LinkAsync(db.Db, listing, src, now, LinkState.Available, lastCheckedAt: now);
        var seed = new UnlistedFoundationSeed(db);
        await seed.ExecAsync("UPDATE Sources SET Visibility = 'Unlisted' WHERE Id = @src", new { src });
        await seed.ExecAsync("UPDATE CatalogState SET DirtySince = NULL WHERE Id = 1");
        var revision = await OpsTestData.RevisionAsync(db.Db);

        var result = await RunAsync();
        Assert.Equal(1, result.Scored); // unknown -> a score: a band change
        Assert.NotNull(await seed.ScalarAsync<decimal?>("SELECT QualityScore FROM Sources WHERE Id = @src", new { src }));
        Assert.False(result.CatalogMarkedDirty);
        Assert.Equal(revision, await OpsTestData.RevisionAsync(db.Db));

        // The same band change of the source Listed is what marks the catalog dirty.
        await seed.ExecAsync("UPDATE Sources SET Visibility = 'Listed', QualityScore = NULL WHERE Id = @src", new { src });
        Assert.True((await RunAsync()).CatalogMarkedDirty);
        Assert.True(await OpsTestData.RevisionAsync(db.Db) > revision);
    }
}
