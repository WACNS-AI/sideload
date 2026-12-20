using Dapper;
using IPAHub.Contracts;
using IPAHub.Domain;
using IPAHub.Infrastructure.Persistence;
using IPAHub.IntegrationTests.Api;
using IPAHub.IntegrationTests.Infrastructure;
using static IPAHub.IntegrationTests.UnlistedFoundation.UnlistedFoundationSeed;

namespace IPAHub.IntegrationTests.UnlistedFoundation;

/// <summary>
/// Read-side leftovers of shared rows written while a source was public: a description whose provider became Unlisted
/// never finds the application in search, a placeholder never counts for a source, and a screenshot set from a source that
/// is no longer publishable never stops a filling source from supplying its own.
/// </summary>
[Collection(PublicApiCollection.Name)]
public sealed class UnlistedReadSideTests(MySqlFixture db) : IClassFixture<MySqlFixture>
{
    private readonly UnlistedFoundationSeed _seed = new(db);

    private async Task TransitionAsync(long sourceId, SourceVisibility from, SourceVisibility to)
    {
        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
        await using (var tx = await c.BeginTransactionAsync())
        {
            await c.ExecuteAsync("SELECT Id FROM Sources WHERE Id = @sourceId FOR UPDATE", new { sourceId }, tx);
            await SourceVisibilityTransitions.ApplyAsync(c, tx, sourceId, from, to, _seed.Clock.GetUtcNow().UtcDateTime, CancellationToken.None);
            await tx.CommitAsync();
        }

        await SourcePublicationSweep.ApplyAsync(db.Db, sourceId, _seed.Clock.GetUtcNow(), CancellationToken.None);
    }

    private Task<long> AppIdAsync(string bundle) =>
        _seed.ScalarAsync<long>("SELECT Id FROM Applications WHERE CanonicalBundleId = @bundle", new { bundle });

    [MySqlFact]
    public async Task Search_never_finds_an_application_by_the_description_of_a_provider_that_became_unlisted()
    {
        var marker = Marker();
        var nameWord = "nmw" + Guid.NewGuid().ToString("N")[..10];
        var provider = await _seed.SourceAsync(SourceVisibility.Listed);
        var other = await _seed.SourceAsync(SourceVisibility.Listed);
        var bundle = Bundle("srch");
        await _seed.ApplyAsync(provider, Listing(bundle, "Search " + nameWord, "default", Version($"https://dl.example.com/{bundle}/p.ipa"))
            with { Description = "Description " + marker });
        await _seed.ApplyAsync(other, Listing(bundle, "Search " + nameWord, "default", Version($"https://dl.example.com/{bundle}/o.ipa")));
        var appId = await AppIdAsync(bundle);

        using var factory = new HostFactory(db);
        using var client = factory.CreateClient();
        Assert.Equal([appId], (await ApiSeed.GetAsync<Page<AppSummary>>(client, $"/api/v1/search?q={marker}")).Items.Select(a => a.Id));

        // The provider becomes Unlisted: its description is no longer shown, so it no longer finds the application; the
        // application (still listed by the other source) is found by its name, with or without the hidden word.
        await TransitionAsync(provider.Id, SourceVisibility.Listed, SourceVisibility.Unlisted);
        Assert.Null((await ApiSeed.GetAsync<AppDetail>(client, $"/api/v1/apps/{appId}")).Description);
        Assert.Empty((await ApiSeed.GetAsync<Page<AppSummary>>(client, $"/api/v1/search?q={marker}")).Items);
        Assert.Empty((await ApiSeed.GetAsync<Page<AppSummary>>(client, $"/api/v1/search?q={nameWord}+{marker}")).Items);
        Assert.Empty((await ApiSeed.GetAsync<Page<AppSummary>>(client, $"/api/v1/search?q={marker}&sort=relevance")).Items);
        Assert.Equal([appId], (await ApiSeed.GetAsync<Page<AppSummary>>(client, $"/api/v1/search?q={nameWord}")).Items.Select(a => a.Id));
        Assert.Equal([appId], (await ApiSeed.GetAsync<Page<AppSummary>>(client, $"/api/v1/search?q={nameWord[..6]}+search")).Items
            .Where(a => a.Id == appId).Select(a => a.Id));
        Assert.Equal([appId], (await ApiSeed.GetAsync<Page<AppSummary>>(client, $"/api/v1/search?q={bundle}")).Items.Select(a => a.Id));
    }

    [MySqlFact]
    public async Task A_relisted_sources_count_leaves_out_placeholders_even_when_their_rows_are_eligible()
    {
        var marker = Marker();
        var listed = await _seed.SourceAsync(SourceVisibility.Listed);
        var source = await _seed.SourceAsync(SourceVisibility.Unlisted);
        var shared = Bundle("cnts");
        var only = Bundle("cnto");
        await _seed.ApplyAsync(listed, Listing(shared, "Count App", "default", Version($"https://dl.example.com/{shared}/1.0.ipa")));
        await _seed.ApplyAsync(source,
            Marked(shared, marker, "Count App", "default", MarkedVersion(shared, marker, "1.0"), MarkedVersion(shared, marker, "2.0")),
            Marked(only, marker, "Count only", "default", MarkedVersion(only, marker)));
        _seed.Clock.Advance(TimeSpan.FromMinutes(1));
        await TransitionAsync(source.Id, SourceVisibility.Unlisted, SourceVisibility.Listed);
        // Made Eligible before the source's next observation adopts the placeholders (not through an include, which
        // keeps them held): the public rule and the per-source counts still leave the placeholders out.
        await _seed.ExecAsync("UPDATE VersionSources SET Eligibility = 'Eligible' WHERE SourceId = @id", new { id = source.Id });

        using var factory = new HostFactory(db);
        using var client = factory.CreateClient();
        var apps = await ApiSeed.GetAsync<Page<AppSummary>>(client, $"/api/v1/sources/{source.Id}/apps?limit=100");
        Assert.Equal([await AppIdAsync(shared)], apps.Items.Select(a => a.Id));
        var summary = (await ApiSeed.GetAsync<Page<SourceSummary>>(client, "/api/v1/sources?limit=100")).Items.Single(s => s.Id == source.Id);
        Assert.Equal(1, summary.PublishedAppCount);
        Assert.Equal(1, summary.Categories!.Sum(c => c.AppCount));
    }

    [MySqlFact]
    public async Task A_filling_source_replaces_a_screenshot_set_from_a_source_that_became_unlisted()
    {
        var marker = Marker();
        var provider = await _seed.SourceAsync(SourceVisibility.Listed);
        var filler = await _seed.SourceAsync(SourceVisibility.Listed);
        var later = await _seed.SourceAsync(SourceVisibility.Listed);
        var bundle = Bundle("shot");
        var mine = new[] { "https://img.example.com/later-1.png" };
        await _seed.ApplyAsync(provider, Listing(bundle, "Shot App", "default", Version($"https://dl.example.com/{bundle}/p.ipa")));
        await _seed.ApplyAsync(filler, Listing(bundle, "Shot App", "default", Version($"https://dl.example.com/{bundle}/f.ipa"))
            with { Screenshots = [$"https://{marker}.example.net/s1.png"] });
        var appId = await AppIdAsync(bundle);
        Task<List<(string Url, long SourceId)>> ShotsAsync() =>
            _seed.ListAsync<(string, long)>("SELECT Url, SourceId FROM Screenshots WHERE ApplicationId = @appId ORDER BY SortOrder", new { appId });

        // The filler supplied the set (the provider states none); a third source only fills, so it leaves it alone.
        Assert.Equal([($"https://{marker}.example.net/s1.png", filler.Id)], await ShotsAsync());
        var laterListing = Listing(bundle, "Shot App", "default", Version($"https://dl.example.com/{bundle}/l.ipa")) with { Screenshots = mine };
        await _seed.ApplyAsync(later, laterListing);
        Assert.Equal(filler.Id, (await ShotsAsync()).Single().SourceId);

        // The filler becomes Unlisted: its set is never shown, and the next source that fills replaces it with its own.
        await TransitionAsync(filler.Id, SourceVisibility.Listed, SourceVisibility.Unlisted);
        await _seed.ApplyAsync(await _seed.ReloadAsync(later), laterListing);
        Assert.Equal([(mine[0], later.Id)], await ShotsAsync());
    }
}
