using IPAHub.Application.Publication;
using IPAHub.Application.Publication.Custom;
using IPAHub.Application.Publication.Exporters;
using IPAHub.Domain;

namespace IPAHub.UnitTests.Exporters;

/// <summary>Repeated listings in the exports, and which listing the one-per-bundle-ID formats keep.</summary>
public sealed class DuplicateExportTests
{
    private static ExportApp App(long variant, string version, int day, long source, long? official = null, long[]? publishers = null,
        long? duplicateOf = null, double score = 50, string? build = null)
    {
        var date = new DateTimeOffset(2026, 11, day, 0, 0, 0, TimeSpan.Zero);
        return new ExportApp
        {
            ApplicationId = 1,
            VariantId = variant,
            Name = "App",
            VariantKey = "v" + variant,
            VariantLabel = "Name " + variant,
            BundleId = "com.example.app",
            Category = AppCategory.Apps,
            QualityScore = score,
            SourceIds = [source],
            OfficialSourceId = official,
            PublisherSourceIds = publishers,
            DuplicateOfVariantId = duplicateOf,
            UpdatedAt = date,
            Versions = [new ExportVersion(variant * 10, version, build, date, $"https://dl.example.com/{variant}.ipa", 1, null, null, null, source)],
        };
    }

    private static string Kept(ICatalogExporter exporter, params ExportApp[] apps)
    {
        var app = Assert.Single(ExportFixtures.Parse(ExportFixtures.Export(exporter, apps)).GetProperty("apps").EnumerateArray());
        return app.GetProperty("downloadURL").GetString()!.Split('/')[^1];
    }

    [Fact]
    public void One_per_bundle_id_formats_prefer_the_official_app_over_a_newer_fork()
    {
        // The Feather case: the fork's source is trusted for its own builds, and its build is newer.
        var fork = App(1, "99", 20, source: 115, official: 13, publishers: [115]);
        var official = App(2, "2.10.1", 9, source: 13, official: 13, publishers: [13]);
        Assert.Equal("2.ipa", Kept(new AltStoreExporter(), fork, official));
        Assert.Equal("2.ipa", Kept(new SideStoreExporter(), fork, official));
    }

    [Fact]
    public void A_verified_publisher_comes_before_other_sources() =>
        Assert.Equal("2.ipa", Kept(new AltStoreExporter(), App(1, "3.0", 20, 5), App(2, "1.0", 1, 6, publishers: [6])));

    [Fact]
    public void Without_a_publisher_the_highest_version_wins_then_the_build_then_the_date()
    {
        Assert.Equal("2.ipa", Kept(new AltStoreExporter(), App(1, "3.7.24", 14, 5), App(2, "5.4.33", 4, 5)));
        Assert.Equal("2.ipa", Kept(new AltStoreExporter(), App(1, "1.0", 14, 5, build: "9"), App(2, "1.0", 4, 5, build: "10")));
        Assert.Equal("2.ipa", Kept(new AltStoreExporter(), App(1, "1.0", 4, 5), App(2, "1.0", 14, 5)));
    }

    [Fact]
    public void A_beta_or_a_bare_tag_never_replaces_a_numbered_release()
    {
        // Seen live on 2026-12-30: TVBox Swift, BuildBox and COD4iOS.
        var stable = App(2, "v1.3.0", 4, 5);
        Assert.Equal("2.ipa", Kept(new AltStoreExporter(), App(1, "2.0", 14, 5) with { VariantKey = "stock:beta" }, stable));
        Assert.Equal("2.ipa", Kept(new SideStoreExporter(), App(1, "test9", 14, 5), stable));
        Assert.Equal("2.ipa", Kept(new AltStoreExporter(), App(1, "R5_FINAL", 14, 5), App(2, "1.0.4", 4, 5)));
        // The official beta still comes before somebody else's release, and a beta alone is listed.
        Assert.Equal("1.ipa", Kept(new AltStoreExporter(), App(1, "1.0", 1, 6, publishers: [6]) with { VariantKey = "stock:beta" }, stable));
        Assert.Equal("1.ipa", Kept(new AltStoreExporter(), App(1, "nightly", 1, 6) with { VariantKey = "stock:beta" }));
    }

    [Fact]
    public async Task A_repeated_listing_appears_only_where_its_original_does_not()
    {
        var original = App(1, "0.9.9", 20, source: 32, score: 60);
        var copy = App(2, "build 200", 21, source: 115, duplicateOf: 1, score: 90);
        var orphan = App(3, "1.0", 5, source: 32, duplicateOf: 77);
        var catalog = ExportFixtures.Snapshot([original, copy, orphan]);
        using var file = new MemoryStream();
        PublishedCatalogSnapshot.Write(file, catalog);
        file.Position = 0;
        var index = await SnapshotIndex.BuildAsync(file, CancellationToken.None);

        void Check(ExportFilter filter, params long[] expected)
        {
            Assert.Equal(expected, filter.Apply(catalog).Select(a => a.VariantId).Order());
            Assert.Equal(expected, index.Select(filter).Select(h => h.VariantId).Order());
        }

        var all = new ExportFilter { Key = "all" };
        Check(all, 1, 3);
        Check(all with { Limit = 2 }, 1, 3); // the copy does not use up a place
        Check(all with { SourceIds = new HashSet<long> { 115 } }, 2); // a repository built from the copy's source keeps the app
        Check(all with { SourceIds = new HashSet<long> { 32, 115 } }, 1, 3);
        Check(all with { MinScore = 80 }, 2);
    }

    [Fact]
    public async Task A_source_allowlist_that_takes_the_shared_file_from_the_original_keeps_the_repeated_listing()
    {
        // Original: file X from source 1 and file Y from source 2. Copy: file X from source 3.
        var original = App(1, "2.0", 20, source: 2);
        original = original with { SourceIds = [1, 2], Versions = [original.Versions[0], App(9, "1.0", 5, source: 1).Versions[0]] };
        var copy = App(2, "1.0", 5, source: 3, duplicateOf: 1) with { RepeatedLinks = [new RepeatedLink(3, [1])] };
        var catalog = ExportFixtures.Snapshot([original, copy]);
        using var file = new MemoryStream();
        PublishedCatalogSnapshot.Write(file, catalog);
        file.Position = 0;
        var index = await SnapshotIndex.BuildAsync(file, CancellationToken.None);

        foreach (var (sources, expected) in new (long[], long[])[] { ([2, 3], [1, 2]), ([1, 3], [1]), ([1, 2, 3], [1]), ([], [1]) })
        {
            var filter = new ExportFilter { Key = "f", SourceIds = sources.ToHashSet() };
            Assert.Equal(expected, filter.Apply(catalog).Select(a => a.VariantId).Order());
            Assert.Equal(expected, index.Select(filter).Select(h => h.VariantId).Order());
        }
    }
}
