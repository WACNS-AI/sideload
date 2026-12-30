using Dapper;
using IPAHub.Application.Publication;
using IPAHub.Contracts;
using IPAHub.Domain;
using IPAHub.Infrastructure.Persistence;
using IPAHub.Infrastructure.ReadModels;
using IPAHub.IntegrationTests.Api;
using IPAHub.IntegrationTests.Infrastructure;
using Microsoft.Extensions.Options;
using static IPAHub.IntegrationTests.Api.ApiSeed;

namespace IPAHub.IntegrationTests.ReadModels;

/// <summary>One file listed by two sources under two names (OpenJKDF2 / Jedi Knight) is one listing in the API and the
/// exports, while a mod with a file of its own under the same bundle ID stays separate.</summary>
public sealed class DuplicateListingReadTests(MySqlFixture db) : IClassFixture<MySqlFixture>
{
    private readonly ApiSeed _seed = new(db);

    [MySqlFact]
    public async Task The_same_file_under_two_names_is_listed_once_and_a_mod_stays_separate()
    {
        using var h = new ReadModelHarness(db);
        var bundle = $"com.{Token()}.app";
        var official = await _seed.SourceAsync("Official", RightsState.Permitted, trust: TrustState.PublisherVerified);
        var second = await _seed.SourceAsync("Second", RightsState.Permitted, trust: TrustState.PublisherVerified);
        var modder = await _seed.SourceAsync("Modder", RightsState.Permitted);
        var now = DateTimeOffset.UtcNow;
        var latest = Version(bundle, "0.9.9", now.AddDays(-2));
        await _seed.ObserveAsync(official, Listing(bundle, "OpenApp", variantKey: "openapp", versions: [latest, Version(bundle, "0.9.8", now.AddDays(-9))]));
        // A higher version text for the very same download address.
        await _seed.ObserveAsync(second, Listing(bundle, "Knight", variantKey: "knight", versions: latest with { VersionRaw = "200", ReleaseDate = now }));
        await _seed.ObserveAsync(modder, Listing(bundle, "OpenApp Plus", variantKey: "openappplus", versions: Version(bundle, "0.5", now.AddDays(-1), host: "mod.example.com")));
        await h.BumpRevisionAsync();
        var id = await _seed.AppIdAsync(bundle);

        var app = (await h.Catalog.GetAppAsync(id, CancellationToken.None))!;
        Assert.Equal(["openapp", "openappplus"], app.Variants.Select(v => v.Key));
        Assert.Equal([official, second], app.Variants[0].SourceIds!);
        Assert.Equal(["openapp", "openappplus"], (await h.Catalog.GetVariantsAsync(id, CancellationToken.None))!.Select(v => v.Key));

        var versions = (await h.Catalog.GetVersionsAsync(VersionsQuery.Parse(id, null, null, null), CancellationToken.None))!;
        Assert.Equal(["0.5", "0.9.8", "0.9.9"], versions.Items.Select(v => v.Version).Order(StringComparer.Ordinal));

        var sources = (await h.Catalog.GetAppSourcesAsync(id, CancellationToken.None))!;
        Assert.Equal([app.Variants[0].Id], sources.Single(s => s.SourceId == second).VariantIds!);

        AppSummary summary;
        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
        await using (var tx = await c.BeginTransactionAsync())
            summary = Assert.Single(await h.Catalog.SummariesAsync(c, tx, [id], CancellationToken.None));
        Assert.Equal(("0.9.9", 2, 3), (summary.LatestVersion, summary.VariantCount, summary.SourceCount));

        var updates = await h.Catalog.UpdatesAsync(UpdatesQuery.Parse(null, "7", null, null), CancellationToken.None);
        Assert.Equal(["0.5", "0.9.9"], updates.Items.Where(u => u.AppId == id).Select(u => u.Version).Order(StringComparer.Ordinal));

        var snapshot = await new CatalogReader(db.Db, Options.Create(new CatalogOptions())).LoadSnapshotAsync(DateTimeOffset.UtcNow, CancellationToken.None);
        var all = new ExportFilter { Key = "all" };
        var exported = all.Apply(snapshot).Where(a => a.ApplicationId == id).ToList();
        Assert.Equal(["openapp", "openappplus"], exported.Select(a => a.VariantKey).Order());
        Assert.Equal((0, 2), (exported.Single(a => a.VariantKey == "openapp").OfficialRank, exported.Single(a => a.VariantKey == "openappplus").OfficialRank));
        // A repository built only from the second source still has the app.
        Assert.Equal("knight", Assert.Single(all with { SourceIds = new HashSet<long> { second } } is var f ? f.Apply(snapshot) : []).VariantKey);
    }

    [MySqlFact]
    public async Task An_expired_offline_sources_file_does_not_hide_the_listing_that_still_offers_it()
    {
        var bundle = $"com.{Token()}.app";
        var active = await _seed.SourceAsync("Active", RightsState.Permitted);
        var offline = await _seed.SourceAsync("Offline", RightsState.Permitted);
        var other = await _seed.SourceAsync("Other", RightsState.Permitted);
        var now = DateTimeOffset.UtcNow;
        var x = Version(bundle, "2.0", now.AddDays(-2));
        var y = Version(bundle, "1.0", now.AddDays(-9));
        await _seed.ObserveAsync(active, Listing(bundle, "First", variantKey: "first", versions: x));
        await _seed.ObserveAsync(offline, Listing(bundle, "First", variantKey: "first", versions: y));
        await _seed.ObserveAsync(other, Listing(bundle, "Second", variantKey: "second", versions: y));
        var id = await _seed.AppIdAsync(bundle);
        var reader = new CatalogReader(db.Db, Options.Create(new CatalogOptions()));
        async Task<string[]> Exported() => new ExportFilter { Key = "all" }.Apply(await reader.LoadSnapshotAsync(now, CancellationToken.None))
            .Where(a => a.ApplicationId == id).Select(a => a.VariantKey).Order().ToArray();

        Assert.Equal(["first"], await Exported());
        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
            await c.ExecuteAsync("UPDATE Sources SET Status = 'Offline', LastSuccessAt = @old WHERE Id = @offline",
                new { offline, old = now.UtcDateTime.AddDays(-400) });
        Assert.Equal(["first", "second"], await Exported());
    }
}
