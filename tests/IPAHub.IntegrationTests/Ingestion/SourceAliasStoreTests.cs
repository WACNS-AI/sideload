using Dapper;
using IPAHub.Application.Ports;
using IPAHub.Domain;
using IPAHub.Infrastructure.Persistence;
using IPAHub.IntegrationTests.Infrastructure;

namespace IPAHub.IntegrationTests.Ingestion;

/// <summary>SourceRepository.AddAliasesAsync against real MySQL: URLs a source was permanently redirected to become
/// aliases that FindByUrlHashAsync (submissions, discovery) resolves to the source.</summary>
public sealed class SourceAliasStoreTests(MySqlFixture db) : IClassFixture<MySqlFixture>
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    private static string NewUrl(string host = "src.example.com") => $"https://{host}/{Guid.NewGuid():N}.json";

    private static async Task<(long Id, string Url)> AddSource(SourceRepository sources)
    {
        var url = NewUrl();
        var id = await sources.InsertAsync(new SourceRecord
        {
            Name = "Fixture",
            CanonicalUrl = url,
            Format = SourceFormat.AltStore,
            Status = SourceStatus.Active,
            TrustState = TrustState.Unreviewed,
            RightsState = RightsState.Permitted,
            ActivityTier = ActivityTier.Normal,
            CreatedAt = T0,
        }, CancellationToken.None);
        return (id, url);
    }

    private async Task<List<(long SourceId, string Url, DateTime CreatedAt)>> Aliases(string url)
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        return (await c.QueryAsync<(long, string, DateTime)>("SELECT SourceId, Url, CreatedAt FROM SourceAliases WHERE UrlHash = @h",
            new { h = UrlCanonicalizer.Hash(url) })).ToList();
    }

    [MySqlFact]
    public async Task Redirect_target_becomes_an_alias_that_resolves_to_the_source()
    {
        var sources = new SourceRepository(db.Db);
        var (id, _) = await AddSource(sources);
        var moved = NewUrl("moved.example.com");

        var added = await sources.AddAliasesAsync(id, [moved], T0, CancellationToken.None);

        Assert.Equal(1, added);
        var row = Assert.Single(await Aliases(moved));
        Assert.Equal(id, row.SourceId);
        Assert.Equal(moved, row.Url);
        Assert.Equal(T0.UtcDateTime, DateTime.SpecifyKind(row.CreatedAt, DateTimeKind.Utc));
        Assert.Equal(id, (await sources.FindByUrlHashAsync(UrlCanonicalizer.Hash(moved), CancellationToken.None))!.Id);
    }

    [MySqlFact]
    public async Task Adding_again_is_a_no_op()
    {
        var sources = new SourceRepository(db.Db);
        var (id, _) = await AddSource(sources);
        var moved = NewUrl("moved.example.com");

        Assert.Equal(1, await sources.AddAliasesAsync(id, [moved, moved], T0, CancellationToken.None));
        Assert.Equal(0, await sources.AddAliasesAsync(id, [moved], T0.AddHours(1), CancellationToken.None));

        Assert.Single(await Aliases(moved));
    }

    [MySqlFact]
    public async Task Never_takes_a_url_from_another_source()
    {
        var sources = new SourceRepository(db.Db);
        var (a, aUrl) = await AddSource(sources);
        var (b, bUrl) = await AddSource(sources);
        var bAlias = NewUrl("b-alias.example.com");
        Assert.Equal(1, await sources.AddAliasesAsync(b, [bAlias], T0, CancellationToken.None));

        // A redirects to B's canonical URL, to B's alias, and to its own URL: none of these change hands.
        var added = await sources.AddAliasesAsync(a, [bUrl, bAlias, aUrl], T0, CancellationToken.None);

        Assert.Equal(0, added);
        Assert.Empty(await Aliases(bUrl));
        Assert.Empty(await Aliases(aUrl));
        Assert.Equal(b, Assert.Single(await Aliases(bAlias)).SourceId);
        Assert.Equal(b, (await sources.FindByUrlHashAsync(UrlCanonicalizer.Hash(bUrl), CancellationToken.None))!.Id);
    }

    [MySqlFact]
    public async Task Overlong_urls_and_unknown_sources_are_skipped()
    {
        var sources = new SourceRepository(db.Db);
        var (id, _) = await AddSource(sources);
        var overlong = "https://long.example.com/" + new string('a', 2048);
        var orphan = NewUrl("orphan.example.com");

        Assert.Equal(0, await sources.AddAliasesAsync(id, [overlong], T0, CancellationToken.None));
        Assert.Equal(0, await sources.AddAliasesAsync(long.MaxValue, [orphan], T0, CancellationToken.None));
        Assert.Equal(0, await sources.AddAliasesAsync(id, [], T0, CancellationToken.None));
        Assert.Empty(await Aliases(orphan));
    }
}
