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
/// The publication snapshot (<see cref="CatalogReader.LoadSnapshotAsync"/>) against real MySQL: version order by version
/// then build with dates only as tie-breaks, the per-listing version cap applied while the rows stream, freshness from
/// published versions only, verified-only versions and links, and the Offline freshness window. The class shares one
/// database, so every test uses its own bundle ids and sources and looks only at its own listings.
/// </summary>
public sealed class CatalogReaderTests(MySqlFixture db) : IClassFixture<MySqlFixture>
{
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero));

    private CatalogWriter Writer => new(db.Db);

    private CatalogReader Reader(CatalogOptions? options = null) => new(db.Db, Options.Create(options ?? new CatalogOptions()));

    private static string Unique(string prefix) => $"org.it.cr.{prefix}.{Guid.NewGuid():N}"[..40];

    private static DateTimeOffset Day(int month, int day) => new(2026, month, day, 0, 0, 0, TimeSpan.Zero);

    private static NormalizedVersion Ver(string urlPrefix, string version, DateTimeOffset? released, string build = "", string? changelog = null)
    {
        var url = $"{urlPrefix}/{version}-{build}.ipa";
        return new(version, build, released, url, UrlCanonicalizer.Hash(url), 1000, null, null, changelog, $"meta-{version}-{build}");
    }

    private static NormalizedListing Listing(string bundle, string name, params NormalizedVersion[] versions) => new()
    {
        CanonicalBundleId = bundle,
        Name = name,
        OriginalName = name,
        VariantKey = "default",
        VariantLabel = name,
        Modification = ModificationType.Unknown,
        Category = AppCategory.Utilities,
        Description = $"{name} description",
        Versions = versions,
    };

    private async Task<SourceRecord> SourceAsync(TrustState trust = TrustState.Unreviewed, RightsState rights = RightsState.Permitted)
    {
        var repo = new SourceRepository(db.Db);
        var id = await repo.InsertAsync(new SourceRecord
        {
            Name = "Reader fixture",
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

    private async Task ApplyAsync(SourceRecord source, params NormalizedListing[] listings)
    {
        _clock.Advance(TimeSpan.FromMinutes(5));
        await Writer.ApplyObservationAsync(source, listings, _clock.GetUtcNow(), CancellationToken.None);
    }

    private async Task ExecAsync(string sql, object? args = null)
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        await c.ExecuteAsync(sql, args);
    }

    private async Task<long> AppIdAsync(string bundle)
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        return await c.ExecuteScalarAsync<long>("SELECT MIN(Id) FROM Applications WHERE CanonicalBundleId = @bundle", new { bundle });
    }

    private async Task<List<ExportApp>> AppsAsync(string bundle, CatalogOptions? options = null) =>
        (await Reader(options).LoadSnapshotAsync(_clock.GetUtcNow(), CancellationToken.None)).Apps.Where(a => a.BundleId == bundle).ToList();

    private async Task<ExportApp> SingleAsync(string bundle, CatalogOptions? options = null) => Assert.Single(await AppsAsync(bundle, options));

    private static List<string> Order(ExportApp a) => a.Versions.Select(v => v.Build is null ? v.Version : $"{v.Version}({v.Build})").ToList();

    // ------------------------------------------------------------------ version order

    [MySqlFact]
    public async Task An_undated_old_version_first_seen_now_does_not_outrank_a_dated_newer_one()
    {
        var src = await SourceAsync();
        var bundle = Unique("order");
        var prefix = $"https://dl.example.com/{bundle}";
        // First ingestion: every version is first seen now (2026-12-01), later than 2.0's release date.
        await ApplyAsync(src, Listing(bundle, "Order",
            Ver(prefix, "1.0", null, changelog: "first release"),
            Ver(prefix, "2.0", Day(11, 1), changelog: "second release"),
            Ver(prefix, "1.5", Day(10, 1))));

        var app = await SingleAsync(bundle);
        Assert.Equal(["2.0", "1.5", "1.0"], Order(app));
        Assert.Equal("2.0", app.Latest.Version);
        Assert.Equal(Day(11, 1), app.Latest.ReleaseDate);
        // Changelogs are read separately from the streamed rows, once per kept version.
        Assert.Equal("second release", app.Latest.Changelog);
        Assert.Equal("first release", app.Versions[2].Changelog);
        Assert.Null(app.Versions[1].Changelog);
    }

    [MySqlFact]
    public async Task Builds_of_one_version_are_ordered_by_build_and_dates_only_break_ties()
    {
        var src = await SourceAsync();
        var bundle = Unique("build");
        var prefix = $"https://dl.example.com/{bundle}";
        await ApplyAsync(src, Listing(bundle, "Build",
            Ver(prefix, "3.0", Day(11, 20), build: "9"),
            Ver(prefix, "3.0", Day(11, 1), build: "10"),
            Ver(prefix, "3.0", Day(11, 25)),
            Ver(prefix, "2.0", Day(11, 30))));

        var app = await SingleAsync(bundle);
        // Build 10 is newer than build 9 although released earlier; an empty build is the oldest of its version.
        Assert.Equal(["3.0(10)", "3.0(9)", "3.0", "2.0"], Order(app));
    }

    [MySqlFact]
    public async Task The_version_cap_keeps_the_newest_versions_by_version_order()
    {
        var src = await SourceAsync();
        var bundle = Unique("cap");
        var prefix = $"https://dl.example.com/{bundle}";
        // Release dates run against version order, so a date-first cap would keep 1.0 and 2.0.
        await ApplyAsync(src, Listing(bundle, "Cap",
            Ver(prefix, "1.0", Day(11, 25)),
            Ver(prefix, "2.0", Day(11, 20)),
            Ver(prefix, "3.0", Day(11, 15)),
            Ver(prefix, "4.0", Day(11, 10)),
            Ver(prefix, "5.0", Day(11, 5))));

        var app = await SingleAsync(bundle, new CatalogOptions { MaxVersionsPerListing = 2 });
        Assert.Equal(["5.0", "4.0"], Order(app));
        // Freshness is over the published (kept) versions only.
        Assert.Equal(Day(11, 10), app.UpdatedAt);

        var all = await SingleAsync(bundle);
        Assert.Equal(["5.0", "4.0", "3.0", "2.0", "1.0"], Order(all));
        Assert.Equal(Day(11, 25), all.UpdatedAt);
    }

    // ------------------------------------------------------------------ freshness

    [MySqlFact]
    public async Task Freshness_comes_from_published_versions_not_from_application_updated_at()
    {
        var src = await SourceAsync();
        var pending = await SourceAsync(rights: RightsState.Unknown); // never publishable
        var bundle = Unique("fresh");
        var prefix = $"https://dl.example.com/{bundle}";
        await ApplyAsync(src, Listing(bundle, "Fresh", Ver(prefix, "1.0", Day(10, 1))));
        // A source that is not publishable lists a newer build: Applications.UpdatedAt moves, the published catalog does not.
        await ApplyAsync(pending, Listing(bundle, "Fresh", Ver($"https://other.example.com/{bundle}", "9.0", null)));
        await ExecAsync("UPDATE Applications SET UpdatedAt = @at WHERE CanonicalBundleId = @bundle", new { at = Day(11, 30).UtcDateTime, bundle });

        var app = await SingleAsync(bundle);
        Assert.Equal(["1.0"], Order(app));
        Assert.Equal(Day(10, 1), app.UpdatedAt);
    }

    [MySqlFact]
    public async Task An_undated_published_version_is_as_fresh_as_its_first_sighting()
    {
        var src = await SourceAsync();
        var bundle = Unique("undated");
        await ApplyAsync(src, Listing(bundle, "Undated", Ver($"https://dl.example.com/{bundle}", "1.0", null)));
        var firstSeen = _clock.GetUtcNow();
        _clock.Advance(TimeSpan.FromDays(3));
        await ExecAsync("UPDATE Applications SET UpdatedAt = @at WHERE CanonicalBundleId = @bundle", new { at = _clock.GetUtcNow().UtcDateTime, bundle });

        var app = await SingleAsync(bundle);
        Assert.Null(app.Latest.ReleaseDate);
        Assert.Equal(firstSeen, app.UpdatedAt);
        // The build carries its first sighting, so formats that require a version date (AltStore) still list it.
        Assert.Equal(firstSeen, app.Latest.FirstSeenAt);
        Assert.Equal(firstSeen, app.Latest.KnownDate);
    }

    // ------------------------------------------------------------------ verified editions

    [MySqlFact]
    public async Task Verified_versions_carry_only_links_and_versions_from_publisher_verified_sources()
    {
        var publisher = await SourceAsync(TrustState.PublisherVerified);
        var community = await SourceAsync(TrustState.CommunityReviewed);
        var bundle = Unique("verified");
        var pub = $"https://publisher.example.com/{bundle}";
        var com = $"https://mirror.example.com/{bundle}";
        await ApplyAsync(publisher, Listing(bundle, "Verified", Ver(pub, "2.1", Day(11, 1)), Ver(pub, "2.0", Day(10, 1))));
        await ApplyAsync(community, Listing(bundle, "Verified", Ver(com, "3.0", Day(11, 20)), Ver(com, "2.1", Day(11, 1))));
        var appId = await AppIdAsync(bundle);
        await ExecAsync("UPDATE Variants SET ProvenanceState = 'Verified' WHERE ApplicationId = @appId", new { appId });
        // The publisher's new link is not checked yet (Unknown), the community link is known to work: the publisher's stays.
        await ExecAsync("UPDATE DownloadLinks SET State = 'Available' WHERE SourceId = @id", new { id = community.Id });

        var app = await SingleAsync(bundle);
        Assert.True(app.Verified);
        Assert.Equal(["2.1", "2.0", "3.0"], Order(app)); // the publisher's versions first, whatever number another source states
        Assert.StartsWith(pub, app.Versions[0].DownloadUrl, StringComparison.Ordinal);
        Assert.StartsWith(com, app.Versions[2].DownloadUrl, StringComparison.Ordinal);
        Assert.Equal([publisher.Id, community.Id], app.SourceIds.Order().ToList());

        Assert.NotNull(app.VerifiedVersions);
        Assert.Equal(["2.1", "2.0"], app.VerifiedVersions!.Select(v => v.Version).ToList());
        Assert.All(app.VerifiedVersions!, v =>
        {
            Assert.Equal(publisher.Id, v.SourceId);
            Assert.StartsWith(pub, v.DownloadUrl, StringComparison.Ordinal);
            Assert.NotNull(v.FirstSeenAt);
        });
        Assert.Equal(Day(11, 1), app.VerifiedUpdatedAt);
        Assert.Equal(Day(11, 20), app.UpdatedAt);
    }

    [MySqlFact]
    public async Task A_broken_publisher_link_no_longer_leads_and_the_cap_keeps_the_publishers_versions()
    {
        var publisher = await SourceAsync(TrustState.PublisherVerified);
        var other = await SourceAsync(TrustState.Unreviewed);
        var bundle = Unique("official");
        await ApplyAsync(publisher, Listing(bundle, "App", Ver($"https://publisher.example.com/{bundle}", "2.10.1", Day(10, 1))));
        await ApplyAsync(other, Listing(bundle, "App", Ver($"https://other.example.com/{bundle}", "2.10.11", Day(11, 1)),
            Ver($"https://other.example.com/{bundle}", "Latest", Day(11, 2))));
        Assert.Equal("2.10.1", (await SingleAsync(bundle)).Latest.Version);

        var capped = await new CatalogReader(db.Db, Options.Create(new CatalogOptions { MaxVersionsPerListing = 1 })).LoadSnapshotAsync(DateTimeOffset.UtcNow, CancellationToken.None);
        Assert.Equal("2.10.1", Assert.Single(capped.Apps.Single(a => a.BundleId == bundle).Versions).Version);

        await ExecAsync("UPDATE DownloadLinks SET State = 'Unavailable' WHERE SourceId = @id", new { id = publisher.Id });
        Assert.Equal("Latest", (await SingleAsync(bundle)).Latest.Version);
    }

    [MySqlFact]
    public async Task Texts_that_versions_repeat_are_held_once()
    {
        var source = await SourceAsync();
        var bundle = Unique("shared");
        await ApplyAsync(source, Listing(bundle, "App", Ver($"https://a.example.com/{bundle}", "1.0", Day(10, 1)) with { MinOS = "15.0" },
            Ver($"https://a.example.com/{bundle}", "2.0", Day(11, 1)) with { MinOS = "15.0" }));

        var versions = (await SingleAsync(bundle)).Versions;

        Assert.Equal(["15.0", "15.0"], versions.Select(v => v.MinOS));
        Assert.Same(versions[0].MinOS, versions[1].MinOS);
    }

    [MySqlFact]
    public async Task A_listing_without_verified_provenance_or_without_a_publisher_verified_source_is_not_verified()
    {
        var publisher = await SourceAsync(TrustState.PublisherVerified);
        var community = await SourceAsync(TrustState.CommunityReviewed);
        var claimed = Unique("claimed");
        var mirrored = Unique("mirrored");
        await ApplyAsync(publisher, Listing(claimed, "Claimed", Ver($"https://publisher.example.com/{claimed}", "1.0", Day(11, 1))));
        await ApplyAsync(community, Listing(mirrored, "Mirrored", Ver($"https://mirror.example.com/{mirrored}", "1.0", Day(11, 1))));
        // Provenance Verified but only a community source lists it.
        await ExecAsync("UPDATE Variants SET ProvenanceState = 'Verified' WHERE ApplicationId = @appId", new { appId = await AppIdAsync(mirrored) });

        foreach (var bundle in new[] { claimed, mirrored })
        {
            var app = await SingleAsync(bundle);
            Assert.False(app.Verified);
            Assert.Null(app.VerifiedVersions);
            Assert.Null(app.VerifiedUpdatedAt);
        }
    }

    // ------------------------------------------------------------------ Offline freshness window

    [MySqlFact]
    public async Task Listings_of_a_source_offline_past_the_freshness_window_are_not_published()
    {
        var recent = await SourceAsync();
        var stale = await SourceAsync();
        var degraded = await SourceAsync();
        var both = await SourceAsync();
        var recentBundle = Unique("offrecent");
        var staleBundle = Unique("offstale");
        var degradedBundle = Unique("degraded");
        var sharedBundle = Unique("offshared");
        await ApplyAsync(recent, Listing(recentBundle, "Recent", Ver($"https://a.example.com/{recentBundle}", "1.0", Day(11, 1))));
        await ApplyAsync(stale, Listing(staleBundle, "Stale", Ver($"https://b.example.com/{staleBundle}", "1.0", Day(11, 1))),
            Listing(sharedBundle, "Shared", Ver($"https://b.example.com/{sharedBundle}", "2.0", Day(11, 1))));
        await ApplyAsync(degraded, Listing(degradedBundle, "Degraded", Ver($"https://c.example.com/{degradedBundle}", "1.0", Day(11, 1))));
        await ApplyAsync(both, Listing(sharedBundle, "Shared", Ver($"https://d.example.com/{sharedBundle}", "1.0", Day(10, 1))));

        var now = _clock.GetUtcNow();
        await ExecAsync("UPDATE Sources SET Status = 'Offline', LastSuccessAt = @at WHERE Id = @id", new { at = now.AddDays(-29).UtcDateTime, id = recent.Id });
        await ExecAsync("UPDATE Sources SET Status = 'Offline', LastSuccessAt = @at WHERE Id = @id", new { at = now.AddDays(-31).UtcDateTime, id = stale.Id });
        await ExecAsync("UPDATE Sources SET Status = 'Degraded', LastSuccessAt = @at WHERE Id = @id", new { at = now.AddDays(-90).UtcDateTime, id = degraded.Id });

        Assert.Single(await AppsAsync(recentBundle));
        Assert.Empty(await AppsAsync(staleBundle));
        Assert.Single(await AppsAsync(degradedBundle)); // only Offline sources age out
        // A listing also published by a healthy source keeps only that source's versions and links.
        var shared = await SingleAsync(sharedBundle);
        Assert.Equal(["1.0"], Order(shared));
        Assert.Equal([both.Id], shared.SourceIds);

        // The window is configurable.
        Assert.Single(await AppsAsync(staleBundle, new CatalogOptions { OfflineFreshnessDays = 60 }));
        Assert.Empty(await AppsAsync(recentBundle, new CatalogOptions { OfflineFreshnessDays = 7 }));
    }

    [MySqlFact]
    public async Task An_offline_source_that_never_succeeded_ages_from_its_creation()
    {
        var src = await SourceAsync();
        var bundle = Unique("offnever");
        await ApplyAsync(src, Listing(bundle, "Never", Ver($"https://e.example.com/{bundle}", "1.0", Day(11, 1))));
        await ExecAsync("UPDATE Sources SET Status = 'Offline', LastSuccessAt = NULL WHERE Id = @id", new { id = src.Id });

        Assert.Single(await AppsAsync(bundle)); // created minutes ago
        _clock.Advance(TimeSpan.FromDays(31));
        Assert.Empty(await AppsAsync(bundle));
    }

    // ------------------------------------------------------------------ merges and multiple sources while streaming

    [MySqlFact]
    public async Task A_merged_application_is_listed_under_a_target_that_has_no_published_listing_of_its_own()
    {
        var src = await SourceAsync();
        var hidden = await SourceAsync(rights: RightsState.Unknown);
        var targetBundle = Unique("mtarget");
        var mergedBundle = Unique("mmerged");
        await ApplyAsync(hidden, Listing(targetBundle, "Target Name", Ver($"https://f.example.com/{targetBundle}", "1.0", Day(11, 1))));
        await ApplyAsync(src, Listing(mergedBundle, "Merged Name", Ver($"https://g.example.com/{mergedBundle}", "4.0", Day(11, 2))));
        var targetId = await AppIdAsync(targetBundle);
        await ExecAsync("UPDATE Applications SET MergedIntoId = @targetId WHERE CanonicalBundleId = @mergedBundle", new { targetId, mergedBundle });

        Assert.Empty(await AppsAsync(targetBundle));
        var app = await SingleAsync(mergedBundle);
        Assert.Equal(targetId, app.ApplicationId);
        Assert.Equal("Target Name", app.Name);
        Assert.Equal(["4.0"], Order(app));
        // The target's display metadata came from a source that is not publishable.
        Assert.Null(app.Description);
    }

    [MySqlFact]
    public async Task Every_source_row_of_a_version_is_seen_so_the_best_link_wins_whatever_the_row_order()
    {
        var sources = new List<SourceRecord>();
        for (var i = 0; i < 4; i++) sources.Add(await SourceAsync());
        var bundle = Unique("links");
        foreach (var s in sources)
            await ApplyAsync(s, Listing(bundle, "Links", Ver($"https://h{s.Id}.example.com/{bundle}", "1.0", Day(11, 1)),
                Ver($"https://h{s.Id}.example.com/{bundle}", "0.9", Day(10, 1))));
        // Only the highest source id has a link known to work for 1.0; for 0.9 the lowest source id wins.
        var best = sources[^1];
        await ExecAsync("""
            UPDATE DownloadLinks l JOIN Versions ver ON ver.Id = l.VersionId SET l.State = 'Available'
            WHERE l.SourceId = @id AND ver.VersionRaw = '1.0'
            """, new { id = best.Id });

        var app = await SingleAsync(bundle, new CatalogOptions { MaxVersionsPerListing = 1 });
        Assert.Equal(["1.0"], Order(app));
        Assert.Equal(best.Id, app.Latest.SourceId);
        Assert.Equal(sources.Select(s => s.Id).Order().ToList(), app.SourceIds);

        var all = await SingleAsync(bundle);
        Assert.Equal(sources.Min(s => s.Id), all.Versions[1].SourceId);
    }
}
