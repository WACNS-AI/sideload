using Dapper;
using IPAHub.Application.Ingestion;
using IPAHub.Application.Ports;
using IPAHub.Domain;
using IPAHub.Infrastructure.Persistence;
using IPAHub.IntegrationTests.Infrastructure;

namespace IPAHub.IntegrationTests.Ingestion;

/// <summary>SourceRepository.ReconcileAliasesAsync against real MySQL: URLs a source was permanently redirected to become
/// aliases that FindByUrlHashAsync (submissions, discovery) resolves to the source; aliases whose redirect is gone are
/// removed; a source holds at most SourceAliasRules.MaxAliasesPerSource of them.</summary>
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

        var changes = await sources.ReconcileAliasesAsync(id, [moved], T0, CancellationToken.None);

        Assert.Equal(new AliasChanges(1, 0), changes);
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

        Assert.Equal(new AliasChanges(1, 0), await sources.ReconcileAliasesAsync(id, [moved, moved], T0, CancellationToken.None));
        Assert.Equal(new AliasChanges(0, 0), await sources.ReconcileAliasesAsync(id, [moved], T0.AddHours(1), CancellationToken.None));

        Assert.Single(await Aliases(moved));
    }

    [MySqlFact]
    public async Task Never_takes_a_url_from_another_source()
    {
        var sources = new SourceRepository(db.Db);
        var (a, aUrl) = await AddSource(sources);
        var (b, bUrl) = await AddSource(sources);
        var bAlias = NewUrl("b-alias.example.com");
        Assert.Equal(new AliasChanges(1, 0), await sources.ReconcileAliasesAsync(b, [bAlias], T0, CancellationToken.None));

        // A redirects to B's canonical URL, to B's alias, and to its own URL: none of these change hands.
        var changes = await sources.ReconcileAliasesAsync(a, [bUrl, bAlias, aUrl], T0, CancellationToken.None);

        Assert.Equal(new AliasChanges(0, 0), changes);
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

        Assert.Equal(new AliasChanges(0, 0), await sources.ReconcileAliasesAsync(id, [overlong], T0, CancellationToken.None));
        Assert.Equal(new AliasChanges(0, 0), await sources.ReconcileAliasesAsync(long.MaxValue, [orphan], T0, CancellationToken.None));
        Assert.Equal(new AliasChanges(0, 0), await sources.ReconcileAliasesAsync(id, [], T0, CancellationToken.None));
        Assert.Empty(await Aliases(orphan));
    }

    private async Task<List<string>> AliasesOf(long sourceId)
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        return (await c.QueryAsync<string>("SELECT Url FROM SourceAliases WHERE SourceId = @sourceId ORDER BY Id", new { sourceId })).ToList();
    }

    [MySqlFact]
    public async Task Aliases_whose_redirect_is_gone_are_removed_and_only_the_sources_own()
    {
        var sources = new SourceRepository(db.Db);
        var (a, _) = await AddSource(sources);
        var (b, _) = await AddSource(sources);
        var first = NewUrl();
        var second = NewUrl();
        var bAlias = NewUrl();
        await sources.ReconcileAliasesAsync(a, [first, second], T0, CancellationToken.None);
        await sources.ReconcileAliasesAsync(b, [bAlias], T0, CancellationToken.None);

        // The redirect to `first` stopped: it is dropped, `second` stays.
        Assert.Equal(new AliasChanges(0, 1), await sources.ReconcileAliasesAsync(a, [second], T0.AddHours(1), CancellationToken.None));
        Assert.Equal([second], await AliasesOf(a));
        Assert.Null(await sources.FindByUrlHashAsync(UrlCanonicalizer.Hash(first), CancellationToken.None));

        // No redirect at all: every alias of A goes; B's are untouched.
        Assert.Equal(new AliasChanges(0, 1), await sources.ReconcileAliasesAsync(a, [], T0.AddHours(2), CancellationToken.None));
        Assert.Empty(await AliasesOf(a));
        Assert.Equal([bAlias], await AliasesOf(b));

        // Once freed, the URL can become another source's alias.
        Assert.Equal(new AliasChanges(1, 0), await sources.ReconcileAliasesAsync(b, [bAlias, first], T0.AddHours(3), CancellationToken.None));
        Assert.Equal(b, (await sources.FindByUrlHashAsync(UrlCanonicalizer.Hash(first), CancellationToken.None))!.Id);
    }

    [MySqlFact]
    public async Task Rotating_redirect_target_keeps_the_row_count_bounded()
    {
        var sources = new SourceRepository(db.Db);
        var (id, _) = await AddSource(sources);
        var stem = NewUrl().Replace(".json", "", StringComparison.Ordinal);

        for (var poll = 0; poll < 12; poll++)
        {
            var target = $"{stem}-{poll}.json";
            await sources.ReconcileAliasesAsync(id, [target], T0.AddMinutes(poll), CancellationToken.None);
            Assert.Equal([target], await AliasesOf(id));
        }
    }

    [MySqlFact]
    public async Task A_source_holds_at_most_the_alias_cap()
    {
        var sources = new SourceRepository(db.Db);
        var (id, _) = await AddSource(sources);
        var urls = Enumerable.Range(0, SourceAliasRules.MaxAliasesPerSource + 3).Select(_ => NewUrl()).ToList();

        var changes = await sources.ReconcileAliasesAsync(id, urls, T0, CancellationToken.None);

        Assert.Equal(SourceAliasRules.MaxAliasesPerSource, changes.Added);
        Assert.Equal(urls.Take(SourceAliasRules.MaxAliasesPerSource), await AliasesOf(id));
    }
}
