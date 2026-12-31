using IPAHub.Application.Normalization;
using IPAHub.Application.Publication;
using IPAHub.Domain;
using IPAHub.Infrastructure.Persistence;
using IPAHub.IntegrationTests.Infrastructure;
using Microsoft.Extensions.Options;

namespace IPAHub.IntegrationTests.PrivateFeedRoute;

/// <summary>The private reader against MySQL: only the unlisted source's own listings, its own stated values, the public
/// listing rules, and the source rule at read time.</summary>
public sealed class PrivateFeedReaderTests(MySqlFixture db) : IClassFixture<MySqlFixture>
{
    private static readonly DateTimeOffset Jan = new(2026, 1, 10, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Feb = new(2026, 2, 20, 0, 0, 0, TimeSpan.Zero);
    private static readonly string ShaPublic = new('a', 64);
    private static readonly string ShaPrivate = new('b', 64);

    private PrivateFeedReader Reader(int maxVersions = 25) =>
        new(db.Db, Options.Create(new CatalogOptions { MaxVersionsPerListing = maxVersions }));

    [MySqlFact]
    public async Task The_most_recently_updated_listings_come_first_like_in_the_public_feeds()
    {
        var seed = new PrivateFeedSeed(db);
        var m = PrivateFeedSeed.Marker();
        var unlisted = await seed.SourceAsync("Unlisted " + m, SourceVisibility.Unlisted);
        NormalizedListing Listing(string key, string name, DateTimeOffset released) =>
            PrivateFeedSeed.Listing($"com.{m}.{key}", name, "priv",
                PrivateFeedSeed.Version($"com.{m}.{key}", "1.0", "priv", released, "14.0", 1, ShaPrivate, "notes"));
        await seed.ObserveAsync(unlisted, Listing("a", "Alpha", Jan), Listing("b", "Mike", Feb), Listing("c", "Zulu", Feb.AddDays(1)));

        var catalog = await Reader().LoadAsync(unlisted, DateTimeOffset.UtcNow, CancellationToken.None);
        Assert.Equal(["Zulu", "Mike", "Alpha"], catalog!.Snapshot.Apps.Select(a => a.Name));
    }

    [MySqlFact]
    public async Task Only_the_sources_own_listings_with_its_own_stated_values_in_both_observation_orders()
    {
        var seed = new PrivateFeedSeed(db);
        var m = PrivateFeedSeed.Marker();
        var listed = await seed.SourceAsync("Listed " + m, SourceVisibility.Listed);
        var unlisted = await seed.SourceAsync("Unlisted " + m, SourceVisibility.Unlisted);
        var shared1 = $"com.{m}.listedfirst";
        var shared2 = $"com.{m}.unlistedfirst";
        var own = $"com.{m}.own";
        var publicOnly = $"com.{m}.publiconly";

        // Listed first for shared1, unlisted first for shared2; each states different values for the same version.
        await seed.ObserveAsync(listed,
            PrivateFeedSeed.Listing(shared1, "Public One", "pub",
                PrivateFeedSeed.Version(shared1, "1.0", "pub", Jan, "14.0", 1111, ShaPublic, "public notes")),
            PrivateFeedSeed.Listing(publicOnly, "Public Only", "pub",
                PrivateFeedSeed.Version(publicOnly, "3.0", "pub", Jan, "14.0", 1111, ShaPublic, "public notes")));
        await seed.ObserveAsync(unlisted,
            PrivateFeedSeed.Listing(shared1, "Private One " + m, "priv",
                PrivateFeedSeed.Version(shared1, "1.0", "priv", Feb, "16.0", 2222, ShaPrivate, "private notes " + m)),
            PrivateFeedSeed.Listing(shared2, "Private Two " + m, "priv",
                PrivateFeedSeed.Version(shared2, "2.0", "priv", Feb, "16.0", 2222, ShaPrivate, "private notes " + m)),
            PrivateFeedSeed.Listing(own, "Private Own " + m, "priv",
                PrivateFeedSeed.Version(own, "5.0", "priv", Feb, "17.0", 3333, ShaPrivate, "own notes " + m)));
        await seed.ObserveAsync(listed,
            PrivateFeedSeed.Listing(shared1, "Public One", "pub",
                PrivateFeedSeed.Version(shared1, "1.0", "pub", Jan, "14.0", 1111, ShaPublic, "public notes")),
            PrivateFeedSeed.Listing(shared2, "Public Two", "pub",
                PrivateFeedSeed.Version(shared2, "2.0", "pub", Jan, "14.0", 1111, ShaPublic, "public notes")),
            PrivateFeedSeed.Listing(publicOnly, "Public Only", "pub",
                PrivateFeedSeed.Version(publicOnly, "3.0", "pub", Jan, "14.0", 1111, ShaPublic, "public notes")));

        var now = DateTimeOffset.UtcNow;
        var catalog = await Reader().LoadAsync(unlisted, now, CancellationToken.None);
        Assert.NotNull(catalog);
        Assert.Equal(unlisted, catalog.Source.Id);
        Assert.Equal(now, catalog.Snapshot.GeneratedAt);
        var source = Assert.Single(catalog.Snapshot.Sources);
        Assert.Equal(unlisted, source.Id);
        Assert.Equal("Unlisted " + m, source.Name);

        var apps = catalog.Snapshot.Apps;
        Assert.Equal(["Private One " + m, "Private Own " + m, "Private Two " + m], apps.Select(a => a.Name));
        Assert.DoesNotContain(apps, a => a.BundleId == publicOnly);

        foreach (var (app, bundle) in apps.Zip(new[] { shared1, own, shared2 }))
        {
            var name = app.Name;
            Assert.Equal(bundle, app.BundleId);
            Assert.Equal("Developer " + name, app.Developer);
            Assert.Equal("Subtitle " + name, app.Subtitle);
            Assert.Equal("Description " + name, app.Description);
            Assert.Equal("https://img.example.com/priv/icon.png", app.IconUrl);
            Assert.Equal(["https://img.example.com/priv/shot1.png", "https://img.example.com/priv/shot2.png"], app.Screenshots);
            Assert.Equal(["Tag priv"], app.Tags);
            Assert.Equal(AppCategory.Utilities, app.Category);
            Assert.Equal(name, app.VariantLabel);
            Assert.False(app.Verified);
            Assert.Null(app.VerifiedVersions);
            Assert.Equal([unlisted], app.SourceIds);

            var v = Assert.Single(app.Versions);
            Assert.Equal(Feb, v.ReleaseDate);
            Assert.Equal(unlisted, v.SourceId);
            Assert.StartsWith("https://priv.dl.example.com/", v.DownloadUrl, StringComparison.Ordinal);
            Assert.Equal(ShaPrivate, v.Sha256);
            Assert.Contains(m, v.Changelog!, StringComparison.Ordinal);
            Assert.NotNull(v.FirstSeenAt);
            Assert.Equal(Feb, app.UpdatedAt);
        }

        Assert.Equal("16.0", apps[0].Versions[0].MinOS);
        Assert.Equal(2222, apps[0].Versions[0].SizeBytes);
        Assert.Equal("17.0", apps[1].Versions[0].MinOS);
        Assert.Equal(3333, apps[1].Versions[0].SizeBytes);
        Assert.Equal("16.0", apps[2].Versions[0].MinOS);
        Assert.Equal(2222, apps[2].Versions[0].SizeBytes);
    }

    [MySqlFact]
    public async Task The_public_listing_rules_apply_and_an_offline_source_past_its_window_lists_nothing()
    {
        var seed = new PrivateFeedSeed(db);
        var m = PrivateFeedSeed.Marker();
        var unlisted = await seed.SourceAsync("Rules " + m, SourceVisibility.Unlisted);
        string[] names = ["takendown", "excluded", "pending", "absentold", "blocked", "expired", "retired", "linkrevoked", "absentrecent", "ok"];
        await seed.ObserveAsync(unlisted, names.Select(n =>
        {
            var bundle = $"com.{m}.{n}";
            return PrivateFeedSeed.Listing(bundle, "App " + n, "priv", PrivateFeedSeed.Version(bundle, "1.0", "priv", Feb));
        }).ToArray());

        async Task SetRow(string name, string set) => await seed.ExecAsync($"""
            UPDATE VersionSources vs JOIN Versions ver ON ver.Id = vs.VersionId JOIN Variants v ON v.Id = ver.VariantId
            JOIN Applications a ON a.Id = v.ApplicationId
            SET {set} WHERE vs.SourceId = @unlisted AND a.CanonicalBundleId = @bundle
            """, new { unlisted, bundle = $"com.{m}.{name}", old = DateTime.UtcNow.AddDays(-30), recent = DateTime.UtcNow.AddDays(-1) });
        async Task SetLink(string name, string set) => await seed.ExecAsync($"""
            UPDATE DownloadLinks l JOIN Versions ver ON ver.Id = l.VersionId JOIN Variants v ON v.Id = ver.VariantId
            JOIN Applications a ON a.Id = v.ApplicationId
            SET {set} WHERE l.SourceId = @unlisted AND a.CanonicalBundleId = @bundle
            """, new { unlisted, bundle = $"com.{m}.{name}", now = DateTime.UtcNow });

        await SetRow("takendown", "vs.Eligibility = 'TakenDown'");
        await SetRow("excluded", "vs.Eligibility = 'Excluded'");
        await SetRow("pending", "vs.Eligibility = 'PendingReview'");
        await SetRow("absentold", "vs.AbsentSince = @old");
        await SetRow("absentrecent", "vs.AbsentSince = @recent");
        await SetLink("blocked", "l.State = 'Blocked'");
        await SetLink("expired", "l.State = 'Expired'");
        await SetLink("retired", "l.RetiredAt = @now");
        await SetLink("linkrevoked", "l.RightsState = 'Revoked'");

        var catalog = await Reader().LoadAsync(unlisted, DateTimeOffset.UtcNow, CancellationToken.None);
        Assert.NotNull(catalog);
        Assert.Equal([$"com.{m}.absentrecent", $"com.{m}.ok"], catalog.Snapshot.Apps.Select(a => a.BundleId).Order(StringComparer.Ordinal));

        // Offline within the freshness window: still listed; past it: an empty feed, not a refused one.
        await seed.ExecAsync("UPDATE Sources SET Status = 'Offline', LastSuccessAt = @at WHERE Id = @unlisted",
            new { unlisted, at = DateTime.UtcNow.AddDays(-1) });
        Assert.Equal(2, (await Reader().LoadAsync(unlisted, DateTimeOffset.UtcNow, CancellationToken.None))!.Snapshot.Apps.Count);
        await seed.ExecAsync("UPDATE Sources SET Status = 'Offline', LastSuccessAt = @at WHERE Id = @unlisted",
            new { unlisted, at = DateTime.UtcNow.AddDays(-60) });
        var offline = await Reader().LoadAsync(unlisted, DateTimeOffset.UtcNow, CancellationToken.None);
        Assert.NotNull(offline);
        Assert.Empty(offline.Snapshot.Apps);
        Assert.Single(offline.Snapshot.Sources);
    }

    [MySqlFact]
    public async Task Null_unless_the_source_is_unlisted_and_meets_the_rights_rule_at_read_time()
    {
        var seed = new PrivateFeedSeed(db);
        var m = PrivateFeedSeed.Marker();
        var listed = await seed.SourceAsync("Listed " + m, SourceVisibility.Listed);
        var unlisted = await seed.SourceAsync("Unlisted " + m, SourceVisibility.Unlisted);
        var bundle = $"com.{m}.app";
        await seed.ObserveAsync(listed, PrivateFeedSeed.Listing(bundle, "App", "pub", PrivateFeedSeed.Version(bundle, "1.0", "pub", Jan)));
        await seed.ObserveAsync(unlisted, PrivateFeedSeed.Listing(bundle, "App", "priv", PrivateFeedSeed.Version(bundle, "1.0", "priv", Jan)));

        var reader = Reader();
        Assert.Null(await reader.LoadAsync(listed, DateTimeOffset.UtcNow, CancellationToken.None));
        Assert.Null(await reader.LoadAsync(long.MaxValue, DateTimeOffset.UtcNow, CancellationToken.None));
        Assert.NotNull(await reader.LoadAsync(unlisted, DateTimeOffset.UtcNow, CancellationToken.None));

        foreach (var (set, restore) in new[]
                 {
                     ("RightsState = 'Unknown'", "RightsState = 'Permitted'"),
                     ("Status = 'Disabled'", "Status = 'Active'"),
                     ("Status = 'PendingApproval'", "Status = 'Active'"),
                     ("TrustState = 'Quarantined'", "TrustState = 'Unreviewed'"),
                     ("TrustState = 'Blocked'", "TrustState = 'Unreviewed'"),
                 })
        {
            await seed.ExecAsync($"UPDATE Sources SET {set} WHERE Id = @unlisted", new { unlisted });
            Assert.Null(await reader.LoadAsync(unlisted, DateTimeOffset.UtcNow, CancellationToken.None));
            await seed.ExecAsync($"UPDATE Sources SET {restore} WHERE Id = @unlisted", new { unlisted });
            Assert.NotNull(await reader.LoadAsync(unlisted, DateTimeOffset.UtcNow, CancellationToken.None));
        }
    }

    [MySqlFact]
    public async Task The_newest_versions_are_kept_and_without_stated_metadata_the_public_view_is_shown()
    {
        var seed = new PrivateFeedSeed(db);
        var m = PrivateFeedSeed.Marker();
        var listed = await seed.SourceAsync("Listed " + m, SourceVisibility.Listed);
        var unlisted = await seed.SourceAsync("Unlisted " + m, SourceVisibility.Unlisted);
        var shared = $"com.{m}.shared";
        var own = $"com.{m}.own";
        await seed.ObserveAsync(listed, PrivateFeedSeed.Listing(shared, "Public Name", "pub", PrivateFeedSeed.Version(shared, "1.0", "pub", Jan)));
        await seed.ObserveAsync(unlisted,
            PrivateFeedSeed.Listing(shared, "Private Name", "priv",
                PrivateFeedSeed.Version(shared, "1.0", "priv", Jan),
                PrivateFeedSeed.Version(shared, "1.2", "priv", null),
                PrivateFeedSeed.Version(shared, "1.1", "priv", Feb)),
            PrivateFeedSeed.Listing(own, "Own Name", "priv", PrivateFeedSeed.Version(own, "1.0", "priv", Jan)));

        var catalog = await Reader(maxVersions: 2).LoadAsync(unlisted, DateTimeOffset.UtcNow, CancellationToken.None);
        var app = Assert.Single(catalog!.Snapshot.Apps, a => a.BundleId == shared);
        Assert.Equal(["1.2", "1.1"], app.Versions.Select(v => v.Version));
        // Undated 1.2: its freshness is the source's own first-seen time.
        Assert.Equal(app.Versions[0].FirstSeenAt, app.UpdatedAt);

        // The first minutes after a Listed source became Unlisted: no stated row yet. The public view of the application.
        await seed.ExecAsync("DELETE FROM SourceListingMetadata WHERE SourceId = @unlisted", new { unlisted });
        catalog = await Reader().LoadAsync(unlisted, DateTimeOffset.UtcNow, CancellationToken.None);
        app = Assert.Single(catalog!.Snapshot.Apps, a => a.BundleId == shared);
        Assert.Equal("Public Name", app.Name);
        Assert.Equal("Developer Public Name", app.Developer);
        Assert.Equal("Description Public Name", app.Description);
        Assert.Equal("https://img.example.com/pub/icon.png", app.IconUrl);
        Assert.Empty(app.Screenshots);
        Assert.Empty(app.Tags);

        // An application only the unlisted source created is a placeholder: named by its bundle id, nothing else.
        var placeholder = Assert.Single(catalog.Snapshot.Apps, a => a.BundleId == own);
        Assert.Equal(own, placeholder.Name);
        Assert.Null(placeholder.Developer);
        Assert.Null(placeholder.Description);
        Assert.Null(placeholder.IconUrl);
    }

    [MySqlFact]
    public async Task Version_fields_come_only_from_the_source_once_it_has_stated_and_else_only_while_the_version_is_published()
    {
        var seed = new PrivateFeedSeed(db);
        var m = PrivateFeedSeed.Marker();
        var listed = await seed.SourceAsync("Listed " + m, SourceVisibility.Listed);
        var unlisted = await seed.SourceAsync("Unlisted " + m, SourceVisibility.Unlisted);
        var bundle = $"com.{m}.versions";
        await seed.ObserveAsync(listed, PrivateFeedSeed.Listing(bundle, "Public Name", "pub",
            PrivateFeedSeed.Version(bundle, "1.0", "pub", Jan, "15.0", changelog: "shared notes " + m)));
        // The unlisted source lists the same version and states no release date, minimum OS or changelog.
        await seed.ObserveAsync(unlisted, PrivateFeedSeed.Listing(bundle, "Private Name", "priv",
            PrivateFeedSeed.Version(bundle, "1.0", "priv", null, null, changelog: null)));

        async Task<IPAHub.Application.Publication.ExportVersion> Only()
        {
            var catalog = await Reader().LoadAsync(unlisted, DateTimeOffset.UtcNow, CancellationToken.None);
            return Assert.Single(Assert.Single(catalog!.Snapshot.Apps, a => a.BundleId == bundle).Versions);
        }

        // It has stated (a stated row exists): its nulls stay null, the shared row's values never fill them.
        var v = await Only();
        Assert.Null(v.ReleaseDate);
        Assert.Null(v.MinOS);
        Assert.Null(v.Changelog);

        // No stated row yet: the shared values while a publishable source publishes the version...
        await seed.ExecAsync("DELETE FROM SourceListingMetadata WHERE SourceId = @unlisted", new { unlisted });
        v = await Only();
        Assert.Equal(Jan, v.ReleaseDate);
        Assert.Equal("15.0", v.MinOS);
        Assert.Equal("shared notes " + m, v.Changelog);

        // ...and nothing once no publishable source does (the public reader no longer shows the version).
        await seed.ExecAsync("UPDATE Sources SET TrustState = 'Blocked' WHERE Id = @listed", new { listed });
        v = await Only();
        Assert.Null(v.ReleaseDate);
        Assert.Null(v.MinOS);
        Assert.Null(v.Changelog);
    }

    [MySqlFact]
    public async Task Back_to_unlisted_before_the_forced_observation_the_feed_still_lists_the_sources_apps()
    {
        // Unlisted -> Listed holds the source's rows (PendingReview) until its next observation as a Listed source; going
        // back to Unlisted before that observation must not leave the private feed empty until the next fetch.
        var seed = new PrivateFeedSeed(db);
        var m = PrivateFeedSeed.Marker();
        var unlisted = await seed.SourceAsync("Unlisted " + m, SourceVisibility.Unlisted);
        var bundle = $"com.{m}.roundtrip";
        await seed.ObserveAsync(unlisted, PrivateFeedSeed.Listing(bundle, "Round Trip " + m, "priv",
            PrivateFeedSeed.Version(bundle, "1.0", "priv", Feb, "16.0", 2222, ShaPrivate, "notes " + m)));
        var before = await Reader().LoadAsync(unlisted, DateTimeOffset.UtcNow, CancellationToken.None);
        Assert.Single(before!.Snapshot.Apps, a => a.BundleId == bundle);

        await seed.SetVisibilityAsync(unlisted, SourceVisibility.Unlisted, SourceVisibility.Listed);
        await seed.SetVisibilityAsync(unlisted, SourceVisibility.Listed, SourceVisibility.Unlisted);

        var after = await Reader().LoadAsync(unlisted, DateTimeOffset.UtcNow, CancellationToken.None);
        Assert.NotNull(after);
        var app = Assert.Single(after.Snapshot.Apps, a => a.BundleId == bundle);
        Assert.Equal("1.0", Assert.Single(app.Versions).Version);
    }
}
