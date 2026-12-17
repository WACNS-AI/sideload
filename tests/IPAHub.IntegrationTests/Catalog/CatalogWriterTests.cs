using Dapper;
using IPAHub.Application.Normalization;
using IPAHub.Application.Ports;
using IPAHub.Application.Publication;
using IPAHub.Domain;
using IPAHub.Infrastructure.Persistence;
using IPAHub.IntegrationTests.Infrastructure;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace IPAHub.IntegrationTests.Catalog;

/// <summary>
/// The catalog writer against real MySQL: retired links, one application per bundle id under concurrent ingestion,
/// batched observations, rights read at write time and display metadata from publishable sources only. The class
/// shares one database, so every test uses its own bundle ids and sources.
/// </summary>
public sealed class CatalogWriterTests(MySqlFixture db) : IClassFixture<MySqlFixture>
{
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero));

    private CatalogWriter Writer => new(db.Db);
    private CatalogReader Reader => new(db.Db, Options.Create(new CatalogOptions()));

    private static string Unique(string prefix) => $"org.cw.{prefix}.{Guid.NewGuid():N}"[..40];

    private static NormalizedVersion Ver(string version, string url) =>
        new(version, "", new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero), url, UrlCanonicalizer.Hash(url), 1000, null, null, null, "meta-" + version);

    private static NormalizedListing Listing(string bundle, string name, params NormalizedVersion[] versions) => new()
    {
        CanonicalBundleId = bundle,
        Name = name,
        OriginalName = name,
        VariantKey = "default",
        VariantLabel = "default",
        Modification = ModificationType.Unknown,
        Category = AppCategory.Games,
        Versions = versions,
    };

    private static NormalizedListing Simple(string bundle, string name = "App") =>
        Listing(bundle, name, Ver("1.0", $"https://dl.example.com/{bundle}/1.0.ipa"));

    private async Task<SourceRecord> SourceAsync(RightsState rights = RightsState.Permitted, TrustState trust = TrustState.Unreviewed)
    {
        var repo = new SourceRepository(db.Db);
        var id = await repo.InsertAsync(new SourceRecord
        {
            Name = "Writer fixture",
            CanonicalUrl = $"https://src.example.com/{Guid.NewGuid():N}.json",
            Format = SourceFormat.AltStore,
            Status = SourceStatus.Active,
            TrustState = trust,
            RightsState = rights,
            ActivityTier = ActivityTier.Normal,
            CreatedAt = _clock.GetUtcNow(),
        }, CancellationToken.None);
        return (await repo.GetAsync(id, CancellationToken.None))!;
    }

    private async Task SetRightsAsync(long sourceId, RightsState rights)
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        await c.ExecuteAsync("UPDATE Sources SET RightsState = @rights WHERE Id = @sourceId", new { rights = rights.ToString(), sourceId });
    }

    private async Task<ObservationResult> ApplyAsync(SourceRecord source, params NormalizedListing[] listings)
    {
        _clock.Advance(TimeSpan.FromMinutes(5));
        return await Writer.ApplyObservationAsync(source, listings, _clock.GetUtcNow(), CancellationToken.None);
    }

    private async Task<long> ScalarAsync(string sql, object? args = null)
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        return await c.ExecuteScalarAsync<long>(sql, args);
    }

    private async Task<T?> SingleAsync<T>(string sql, object? args = null)
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        return await c.QuerySingleOrDefaultAsync<T>(sql, args);
    }

    private async Task<ExportApp?> SnapshotAppAsync(string bundle) =>
        (await Reader.LoadSnapshotAsync(_clock.GetUtcNow(), CancellationToken.None)).Apps.SingleOrDefault(a => a.BundleId == bundle);

    // ------------------------------------------------------------------ retired links

    [MySqlFact]
    public async Task Link_the_source_replaced_for_a_listed_version_is_retired_and_restored_when_listed_again()
    {
        var src = await SourceAsync();
        var bundle = Unique("relink");
        var urlA = $"https://dl.example.com/{bundle}/a.ipa";
        var urlB = $"https://cdn.example.com/{bundle}/b.ipa";

        await ApplyAsync(src, Listing(bundle, "Relink", Ver("1.0", urlA)));
        Assert.Equal(urlA, Assert.Single((await SnapshotAppAsync(bundle))!.Versions).DownloadUrl);

        var moved = await ApplyAsync(src, Listing(bundle, "Relink", Ver("1.0", urlB)));
        Assert.True(moved.CatalogChanged);
        Assert.Equal(urlB, Assert.Single((await SnapshotAppAsync(bundle))!.Versions).DownloadUrl);
        Assert.NotNull(await SingleAsync<DateTime?>("SELECT RetiredAt FROM DownloadLinks WHERE UrlHash = @h", new { h = UrlCanonicalizer.Hash(urlA) }));
        Assert.Null(await SingleAsync<DateTime?>("SELECT RetiredAt FROM DownloadLinks WHERE UrlHash = @h", new { h = UrlCanonicalizer.Hash(urlB) }));

        // Seen again unchanged: nothing to publish.
        Assert.False((await ApplyAsync(src, Listing(bundle, "Relink", Ver("1.0", urlB)))).CatalogChanged);

        var back = await ApplyAsync(src, Listing(bundle, "Relink", Ver("1.0", urlA)));
        Assert.True(back.CatalogChanged);
        Assert.Equal(0, back.NewLinks);
        Assert.Equal(urlA, Assert.Single((await SnapshotAppAsync(bundle))!.Versions).DownloadUrl);
        Assert.Null(await SingleAsync<DateTime?>("SELECT RetiredAt FROM DownloadLinks WHERE UrlHash = @h", new { h = UrlCanonicalizer.Hash(urlA) }));
    }

    [MySqlFact]
    public async Task Links_of_a_version_the_source_stopped_listing_keep_the_grace_period()
    {
        var src = await SourceAsync();
        var bundle = Unique("grace");
        var url1 = $"https://dl.example.com/{bundle}/1.ipa";
        var url2 = $"https://dl.example.com/{bundle}/2.ipa";
        await ApplyAsync(src, Listing(bundle, "Grace", Ver("1.0", url1), Ver("2.0", url2)));

        var r = await ApplyAsync(src, Listing(bundle, "Grace", Ver("2.0", url2)));
        Assert.Equal(1, r.MarkedAbsent);
        Assert.Null(await SingleAsync<DateTime?>("SELECT RetiredAt FROM DownloadLinks WHERE UrlHash = @h", new { h = UrlCanonicalizer.Hash(url1) }));
        Assert.Equal(["1.0", "2.0"], (await SnapshotAppAsync(bundle))!.Versions.Select(v => v.Version).Order());
    }

    // ------------------------------------------------------------------ concurrency and batching

    [MySqlFact]
    public async Task Concurrent_ingestion_of_two_sources_creates_one_application_per_bundle_id()
    {
        var a = await SourceAsync();
        var b = await SourceAsync();
        // No developer: the developer upsert does not serialize the two observations.
        var bundles = Enumerable.Range(0, 60).Select(i => Unique($"race{i}")).ToList();
        var forward = bundles.Select(x => Simple(x, "Race")).ToArray();
        var backward = bundles.AsEnumerable().Reverse().Select(x => Simple(x, "Race")).ToArray();

        var at = _clock.GetUtcNow();
        var results = await Task.WhenAll(
            Task.Run(() => Writer.ApplyObservationAsync(a, forward, at, CancellationToken.None)),
            Task.Run(() => Writer.ApplyObservationAsync(b, backward, at, CancellationToken.None)));

        Assert.Equal(bundles.Count, results.Sum(r => r.NewApplications));
        Assert.Equal(0, await ScalarAsync("""
            SELECT COUNT(*) FROM (SELECT CanonicalBundleId FROM Applications WHERE CanonicalBundleId IN @bundles
                                  GROUP BY CanonicalBundleId HAVING COUNT(*) > 1) d
            """, new { bundles }));
        Assert.Equal(bundles.Count, await ScalarAsync("SELECT COUNT(*) FROM Applications WHERE CanonicalBundleId IN @bundles", new { bundles }));
        // Both sources' rows landed on the one application.
        Assert.Equal(bundles.Count * 2, await ScalarAsync("""
            SELECT COUNT(*) FROM VersionSources vs JOIN Versions ver ON ver.Id = vs.VersionId JOIN Variants v ON v.Id = ver.VariantId
            JOIN Applications ap ON ap.Id = v.ApplicationId WHERE ap.CanonicalBundleId IN @bundles
            """, new { bundles }));
    }

    [MySqlFact]
    public async Task Observation_larger_than_a_batch_is_applied_whole_idempotently_and_marks_absent_once()
    {
        var src = await SourceAsync();
        var bundles = Enumerable.Range(0, CatalogWriter.BatchSize * 2 + 17).Select(i => Unique($"batch{i}")).ToList();
        var all = bundles.Select(x => Simple(x)).ToArray();

        var first = await ApplyAsync(src, all);
        Assert.Equal(bundles.Count, first.NewApplications);
        Assert.Equal(bundles.Count, first.NewLinks);
        Assert.True(first.CatalogChanged);

        // The same document at the same instant: nothing changes, nothing is absent.
        var again = await Writer.ApplyObservationAsync(src, all, _clock.GetUtcNow(), CancellationToken.None);
        Assert.Equal((0, 0, 0, 0, 0, false), (again.NewApplications, again.NewVariants, again.NewVersions, again.NewLinks, again.MarkedAbsent,
            again.CatalogChanged));

        // A later document without the first batch's worth of listings marks exactly those absent.
        var revision = await ScalarAsync("SELECT Revision FROM CatalogState WHERE Id = 1");
        var later = await ApplyAsync(src, all.Skip(CatalogWriter.BatchSize).ToArray());
        Assert.Equal(CatalogWriter.BatchSize, later.MarkedAbsent);
        Assert.True(later.CatalogChanged);
        Assert.True(await ScalarAsync("SELECT Revision FROM CatalogState WHERE Id = 1") > revision);
    }

    [MySqlFact]
    public async Task Failing_batch_keeps_earlier_batches_published_and_marks_nothing_absent()
    {
        var src = await SourceAsync();
        var token = Guid.NewGuid().ToString("N")[..10];
        var old = $"org.cw.part.{token}.old";
        await ApplyAsync(src, Simple(old));

        // Sorted by bundle id: the first batch is the BatchSize "a" bundles, the failing listing is alone in the next one.
        var good = Enumerable.Range(0, CatalogWriter.BatchSize).Select(i => Simple($"org.cw.part.{token}.a{i:D4}")).ToList();
        var failing = Simple($"org.cw.part.{token}.z") with { Name = null! }; // Applications.Name is NOT NULL
        var revision = await ScalarAsync("SELECT Revision FROM CatalogState WHERE Id = 1");

        await Assert.ThrowsAnyAsync<MySqlConnector.MySqlException>(() => ApplyAsync(src, [.. good, failing]));

        var bundles = good.Select(l => l.CanonicalBundleId).ToList();
        Assert.Equal(bundles.Count, await ScalarAsync("SELECT COUNT(*) FROM Applications WHERE CanonicalBundleId IN @bundles", new { bundles }));
        Assert.Equal(0, await ScalarAsync("SELECT COUNT(*) FROM Applications WHERE CanonicalBundleId = @b", new { b = failing.CanonicalBundleId }));
        Assert.True(await ScalarAsync("SELECT Revision FROM CatalogState WHERE Id = 1") > revision); // the committed batch is published
        Assert.Null(await SingleAsync<DateTime?>(
            "SELECT vs.AbsentSince FROM VersionSources vs WHERE vs.SourceId = @sid AND vs.FirstSeenAt = (SELECT MIN(FirstSeenAt) FROM VersionSources WHERE SourceId = @sid)",
            new { sid = src.Id }));
        Assert.NotNull(await SnapshotAppAsync(old));
    }

    // ------------------------------------------------------------------ rights at write time

    [MySqlFact]
    public async Task Rights_granted_during_the_fetch_are_applied_not_the_stale_record()
    {
        var src = await SourceAsync(RightsState.Unknown);
        var bundle = Unique("rights");
        await SetRightsAsync(src.Id, RightsState.Permitted); // the admin grant lands while the stale record is in flight

        await ApplyAsync(src, Simple(bundle));

        Assert.Equal("Eligible", await SingleAsync<string>(
            "SELECT Eligibility FROM VersionSources WHERE SourceId = @sid", new { sid = src.Id }));
        Assert.NotNull(await SnapshotAppAsync(bundle));
    }

    [MySqlFact]
    public async Task Rights_revoked_during_the_fetch_keep_new_listings_pending()
    {
        var src = await SourceAsync();
        var bundle = Unique("revoked");
        await SetRightsAsync(src.Id, RightsState.Revoked);

        await ApplyAsync(src, Simple(bundle));

        Assert.Equal("PendingReview", await SingleAsync<string>(
            "SELECT Eligibility FROM VersionSources WHERE SourceId = @sid", new { sid = src.Id }));
    }

    // ------------------------------------------------------------------ display metadata

    private sealed class AppDisplayRow
    {
        public string Name { get; set; } = "";
        public string? Description { get; set; }
        public string? IconUrl { get; set; }
        public long? DisplaySourceId { get; set; }
    }

    private Task<AppDisplayRow?> DisplayAsync(string bundle) =>
        SingleAsync<AppDisplayRow>("SELECT Name, Description, IconUrl, DisplaySourceId FROM Applications WHERE CanonicalBundleId = @bundle", new { bundle });

    private async Task<List<(string Url, long? SourceId)>> ScreenshotsAsync(string bundle)
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        return (await c.QueryAsync<(string, long?)>("""
            SELECT s.Url, s.SourceId FROM Screenshots s JOIN Applications a ON a.Id = s.ApplicationId
            WHERE a.CanonicalBundleId = @bundle ORDER BY s.SortOrder
            """, new { bundle })).ToList();
    }

    [MySqlFact]
    public async Task Display_metadata_comes_from_a_publishable_source_when_one_lists_the_application()
    {
        var unpermitted = await SourceAsync(RightsState.Unknown);
        var permitted = await SourceAsync();
        var bundle = Unique("display");
        var url = $"https://dl.example.com/{bundle}/1.0.ipa";

        await ApplyAsync(unpermitted, Listing(bundle, "Unpermitted Name", Ver("1.0", url)) with
        {
            Description = "Unpermitted description",
            IconUrl = "https://img.example.com/unpermitted.png",
            Screenshots = ["https://img.example.com/unpermitted-1.png"],
        });
        Assert.Equal(unpermitted.Id, (await DisplayAsync(bundle))!.DisplaySourceId);

        // The permitted source takes over and drops what the unpermitted one supplied, even where it states nothing.
        var takeOver = await ApplyAsync(permitted, Listing(bundle, "Permitted Name", Ver("1.0", url)) with
        {
            Screenshots = ["https://img.example.com/permitted-1.png", "https://img.example.com/permitted-2.png"],
        });
        Assert.True(takeOver.CatalogChanged);
        var d = (await DisplayAsync(bundle))!;
        Assert.Equal(("Permitted Name", null, null, permitted.Id), (d.Name, d.Description, d.IconUrl, d.DisplaySourceId));
        Assert.Equal([("https://img.example.com/permitted-1.png", permitted.Id), ("https://img.example.com/permitted-2.png", permitted.Id)],
            await ScreenshotsAsync(bundle));

        // The unpermitted source changes its metadata: nothing of it reaches the application.
        await ApplyAsync(unpermitted, Listing(bundle, "Renamed Unpermitted", Ver("1.0", url)) with
        {
            Description = "Another unpermitted description",
            Screenshots = ["https://img.example.com/unpermitted-2.png"],
        });
        d = (await DisplayAsync(bundle))!;
        Assert.Equal(("Permitted Name", null, permitted.Id), (d.Name, d.Description, d.DisplaySourceId));
        Assert.All(await ScreenshotsAsync(bundle), s => Assert.Equal(permitted.Id, s.SourceId));

        var app = (await SnapshotAppAsync(bundle))!;
        Assert.Equal("Permitted Name", app.Name);
        Assert.Equal(2, app.Screenshots.Count);
    }

    [MySqlFact]
    public async Task Reader_hides_display_metadata_and_screenshots_of_a_provider_that_lost_its_rights()
    {
        var provider = await SourceAsync();
        var mirror = await SourceAsync();
        var bundle = Unique("fallback");
        var url = $"https://dl.example.com/{bundle}/1.0.ipa";
        await ApplyAsync(provider, Listing(bundle, "Provider Name", Ver("1.0", url)) with
        {
            Description = "Provider description",
            IconUrl = "https://img.example.com/provider.png",
            Screenshots = ["https://img.example.com/provider-1.png"],
        });
        await ApplyAsync(mirror, Listing(bundle, "Mirror Name", Ver("1.0", url)));
        Assert.Equal("Provider description", (await SnapshotAppAsync(bundle))!.Description);

        await SetRightsAsync(provider.Id, RightsState.Revoked);

        var app = (await SnapshotAppAsync(bundle))!;
        Assert.Equal([mirror.Id], app.SourceIds);
        Assert.Null(app.Description);
        Assert.Null(app.IconUrl);
        Assert.Empty(app.Screenshots);

        // The mirror's next changed observation makes it the provider.
        await ApplyAsync(mirror, Listing(bundle, "Mirror Name", Ver("1.0", url)) with { Description = "Mirror description" });
        app = (await SnapshotAppAsync(bundle))!;
        Assert.Equal(("Mirror Name", "Mirror description"), (app.Name, app.Description));
        Assert.Equal(mirror.Id, (await DisplayAsync(bundle))!.DisplaySourceId);
    }

    [MySqlFact]
    public async Task Applications_split_from_one_bundle_id_keep_their_own_metadata()
    {
        var src = await SourceAsync();
        var bundle = Unique("split");
        NormalizedListing[] Doc(string? description) =>
        [
            Listing(bundle, "One", Ver("1.0", $"https://dl.example.com/{bundle}/one.ipa")) with { VariantKey = "a-one", Description = description },
            Listing(bundle, "Two", Ver("1.0", $"https://dl.example.com/{bundle}/two.ipa")) with { VariantKey = "b-two", Description = description },
        ];
        await ApplyAsync(src, Doc(null));

        // An admin split: the second variant moves to an application of its own with the same bundle id.
        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
        {
            var created = await c.ExecuteScalarAsync<long>("""
                INSERT INTO Applications (CanonicalBundleId, Name, Category, DisplaySourceId, CreatedAt, UpdatedAt)
                VALUES (@bundle, 'Two', 'Games', @sid, UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
                SELECT LAST_INSERT_ID();
                """, new { bundle, sid = src.Id });
            await c.ExecuteAsync("""
                UPDATE Variants v JOIN Applications a ON a.Id = v.ApplicationId SET v.ApplicationId = @created
                WHERE a.CanonicalBundleId = @bundle AND v.VariantKey = 'b-two'
                """, new { created, bundle });
        }

        await ApplyAsync(src, Doc("Shared description"));

        await using var check = await db.Db.OpenAsync(CancellationToken.None);
        var names = (await check.QueryAsync<(string, string?)>(
            "SELECT Name, Description FROM Applications WHERE CanonicalBundleId = @bundle ORDER BY Id", new { bundle })).ToList();
        Assert.Equal([("One", "Shared description"), ("Two", "Shared description")], names);
    }

    [MySqlFact]
    public async Task Unpublishable_source_does_not_fill_a_legacy_application_a_publishable_source_lists()
    {
        var permitted = await SourceAsync();
        var unpermitted = await SourceAsync(RightsState.Unknown);
        var verifiedUnpermitted = await SourceAsync(RightsState.Unknown, TrustState.PublisherVerified);
        var bundle = Unique("legacy");
        var url = $"https://dl.example.com/{bundle}/1.0.ipa";
        await ApplyAsync(permitted, Listing(bundle, "Legacy", Ver("1.0", url)));
        // Written before providers were recorded.
        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
            await c.ExecuteAsync("UPDATE Applications SET DisplaySourceId = NULL WHERE CanonicalBundleId = @bundle", new { bundle });

        await ApplyAsync(unpermitted, Listing(bundle, "Unpermitted", Ver("1.0", url)) with { Description = "Unpermitted description" });
        await ApplyAsync(verifiedUnpermitted, Listing(bundle, "Verified Unpermitted", Ver("1.0", url)) with { IconUrl = "https://img.example.com/x.png" });

        var d = (await DisplayAsync(bundle))!;
        Assert.Equal(("Legacy", null, null, (long?)null), (d.Name, d.Description, d.IconUrl, d.DisplaySourceId));
    }

    [MySqlFact]
    public async Task Several_variants_of_one_application_do_not_flip_its_metadata_on_every_observation()
    {
        var src = await SourceAsync();
        var bundle = Unique("variants");
        NormalizedListing[] Doc() =>
        [
            Listing(bundle, "Base", Ver("1.0", $"https://dl.example.com/{bundle}/base.ipa")) with { VariantKey = "a-base", Screenshots = ["https://img.example.com/base.png"] },
            Listing(bundle, "Plus", Ver("1.0", $"https://dl.example.com/{bundle}/plus.ipa")) with { VariantKey = "b-plus", Screenshots = ["https://img.example.com/plus.png"] },
        ];

        await ApplyAsync(src, Doc());
        Assert.False((await ApplyAsync(src, Doc())).CatalogChanged);
        Assert.Equal("Base", (await DisplayAsync(bundle))!.Name);
        Assert.Equal([("https://img.example.com/base.png", src.Id)], await ScreenshotsAsync(bundle));
    }
}
