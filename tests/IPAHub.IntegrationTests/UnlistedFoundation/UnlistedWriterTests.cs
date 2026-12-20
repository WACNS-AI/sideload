using System.Text.Json;
using IPAHub.Application.Normalization;
using IPAHub.Domain;
using IPAHub.IntegrationTests.Infrastructure;
using static IPAHub.IntegrationTests.UnlistedFoundation.UnlistedFoundationSeed;

namespace IPAHub.IntegrationTests.UnlistedFoundation;

/// <summary>
/// The shared-row mechanism (D6) against MySQL: an unlisted source writes nothing to the shared Applications, Variants,
/// Versions, Developers, Tags, Screenshots and tag rows that a public reader could show; it keeps what it states with its
/// own rows; and a listed source adopts its placeholders as if it created them. Every test uses its own marker, bundle ids
/// and sources (the class shares one database).
/// </summary>
public sealed class UnlistedWriterTests(MySqlFixture db) : IClassFixture<MySqlFixture>
{
    private readonly UnlistedFoundationSeed _seed = new(db);

    private sealed class AppRow
    {
        public long Id { get; set; }
        public string Name { get; set; } = "";
        public string? Subtitle { get; set; }
        public string? Description { get; set; }
        public string? IconUrl { get; set; }
        public long? DeveloperId { get; set; }
        public string Category { get; set; } = "";
        public long? DisplaySourceId { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime UpdatedAt { get; set; }
        public DateTime? LatestReleaseDate { get; set; }
        public bool UnlistedOnly { get; set; }
    }

    private sealed class VariantRow
    {
        public long Id { get; set; }
        public string VariantKey { get; set; } = "";
        public string Label { get; set; } = "";
        public string ModificationType { get; set; } = "";
        public string ProvenanceState { get; set; } = "";
        public DateTime CreatedAt { get; set; }
        public bool UnlistedOnly { get; set; }
    }

    private sealed class VersionRow
    {
        public long Id { get; set; }
        public DateTime? ReleaseDate { get; set; }
        public string? MinOS { get; set; }
        public string? Changelog { get; set; }
        public string? MetadataHash { get; set; }
        public DateTime FirstSeenAt { get; set; }
        public bool UnlistedOnly { get; set; }
    }

    private sealed class ProvenanceRow
    {
        public long VersionId { get; set; }
        public string Eligibility { get; set; } = "";
        public DateTime? StatedReleaseDate { get; set; }
        public string? StatedMinOS { get; set; }
        public string? StatedChangelog { get; set; }
    }

    private sealed class MetadataRow
    {
        public long VariantId { get; set; }
        public string Name { get; set; } = "";
        public string VariantLabel { get; set; } = "";
        public string? Developer { get; set; }
        public string? Subtitle { get; set; }
        public string? Description { get; set; }
        public string? IconUrl { get; set; }
        public string Category { get; set; } = "";
        public string ModificationType { get; set; } = "";
        public string? ScreenshotsJson { get; set; }
        public string? TagsJson { get; set; }
        public DateTime UpdatedAt { get; set; }
    }

    private Task<AppRow?> AppAsync(string bundle) => _seed.SingleAsync<AppRow>("""
        SELECT Id, Name, Subtitle, Description, IconUrl, DeveloperId, Category, DisplaySourceId, CreatedAt, UpdatedAt, LatestReleaseDate, UnlistedOnly
        FROM Applications WHERE CanonicalBundleId = @bundle
        """, new { bundle });

    private Task<List<VariantRow>> VariantsAsync(string bundle) => _seed.ListAsync<VariantRow>("""
        SELECT v.Id, v.VariantKey, v.Label, v.ModificationType, v.ProvenanceState, v.CreatedAt, v.UnlistedOnly
        FROM Variants v JOIN Applications a ON a.Id = v.ApplicationId WHERE a.CanonicalBundleId = @bundle ORDER BY v.Id
        """, new { bundle });

    private Task<List<VersionRow>> VersionsAsync(string bundle) => _seed.ListAsync<VersionRow>("""
        SELECT ver.Id, ver.ReleaseDate, ver.MinOS, ver.Changelog, ver.MetadataHash, ver.FirstSeenAt, ver.UnlistedOnly
        FROM Versions ver JOIN Variants v ON v.Id = ver.VariantId JOIN Applications a ON a.Id = v.ApplicationId
        WHERE a.CanonicalBundleId = @bundle ORDER BY ver.Id
        """, new { bundle });

    private Task<List<ProvenanceRow>> ProvenanceAsync(long sourceId) => _seed.ListAsync<ProvenanceRow>("""
        SELECT VersionId, Eligibility, StatedReleaseDate, StatedMinOS, StatedChangelog FROM VersionSources WHERE SourceId = @sourceId ORDER BY VersionId
        """, new { sourceId });

    private Task<List<MetadataRow>> MetadataAsync(long sourceId) => _seed.ListAsync<MetadataRow>("""
        SELECT VariantId, Name, VariantLabel, Developer, Subtitle, Description, IconUrl, Category, ModificationType, ScreenshotsJson, TagsJson, UpdatedAt
        FROM SourceListingMetadata WHERE SourceId = @sourceId ORDER BY VariantId
        """, new { sourceId });

    private static string[] Strings(string? json) => json is null ? [] : JsonSerializer.Deserialize<string[]>(json)!;

    private DateTime Now => _seed.Clock.GetUtcNow().UtcDateTime;

    // ------------------------------------------------------------------ (1) unlisted first, then listed

    [MySqlFact]
    public async Task Unlisted_first_then_listed_leaves_nothing_of_the_unlisted_source_in_the_shared_rows()
    {
        var marker = Marker();
        var unlisted = await _seed.SourceAsync(SourceVisibility.Unlisted, trust: TrustState.PublisherVerified);
        var listed = await _seed.SourceAsync(SourceVisibility.Listed);
        var bundle = Bundle("u1st");

        var first = await _seed.ApplyAsync(unlisted, Marked(bundle, marker, "Shared One", "default", MarkedVersion(bundle, marker)));
        Assert.Equal((1, 1, 1, 1), (first.NewApplications, first.NewVariants, first.NewVersions, first.NewLinks));
        var placeholder = (await AppAsync(bundle))!;
        Assert.True(placeholder.UnlistedOnly);
        Assert.Equal(bundle, placeholder.Name);

        var listedUrl = $"https://dl.example.com/{bundle}/1.0.ipa";
        var listedDate = new DateTimeOffset(2026, 11, 5, 0, 0, 0, TimeSpan.Zero);
        var adopt = await _seed.ApplyAsync(listed, Listing(bundle, "Shared One", "default", Version(listedUrl, date: listedDate, minOs: "15.0",
            changelog: "Listed notes")) with
        {
            Developer = "Listed Dev", DeveloperKey = "listed-dev-" + marker[3..], Description = "Listed words", Subtitle = "Listed sub",
            IconUrl = "https://img.example.com/listed.png", Screenshots = ["https://img.example.com/l1.png"], Tags = ["Listedtag"],
        });
        var adoptedAt = Now;
        // Adoption counts as new rows, as if the listed source created them now.
        Assert.Equal((1, 1, 1, 1), (adopt.NewApplications, adopt.NewVariants, adopt.NewVersions, adopt.NewLinks));

        var app = (await AppAsync(bundle))!;
        Assert.False(app.UnlistedOnly);
        Assert.Equal(("Shared One", "Listed sub", "Listed words", "https://img.example.com/listed.png"), (app.Name, app.Subtitle, app.Description, app.IconUrl));
        Assert.Equal(listed.Id, app.DisplaySourceId);
        Assert.Equal("Games", app.Category);
        Assert.Equal(adoptedAt, app.CreatedAt);
        Assert.Equal(adoptedAt, app.UpdatedAt);
        Assert.Equal(listedDate.UtcDateTime, app.LatestReleaseDate);
        Assert.Equal("Listed Dev", await _seed.ScalarAsync<string>("SELECT Name FROM Developers WHERE Id = @id", new { id = app.DeveloperId }));

        var variant = Assert.Single(await VariantsAsync(bundle));
        Assert.False(variant.UnlistedOnly);
        Assert.Equal(("Shared One", "Unknown", "Unverified"), (variant.Label, variant.ModificationType, variant.ProvenanceState));
        Assert.Equal(adoptedAt, variant.CreatedAt);

        var version = Assert.Single(await VersionsAsync(bundle));
        Assert.False(version.UnlistedOnly);
        Assert.Equal((listedDate.UtcDateTime, "15.0", "Listed notes"), (version.ReleaseDate, version.MinOS, version.Changelog));
        Assert.NotNull(version.MetadataHash);
        Assert.Equal(adoptedAt, version.FirstSeenAt);

        Assert.Empty(await _seed.MarkerHitsAsync(marker));
        Assert.Equal(["https://img.example.com/l1.png"], await _seed.ListAsync<string>(
            "SELECT Url FROM Screenshots WHERE ApplicationId = @id ORDER BY SortOrder", new { id = app.Id }));
        Assert.Equal([listed.Id], await _seed.ListAsync<long>(
            "SELECT DISTINCT SourceId FROM ApplicationTagSources WHERE ApplicationId = @id", new { id = app.Id }));

        // Both sources list the version; the export shows the listed source's metadata and link only.
        var exported = (await _seed.Reader.LoadSnapshotAsync(_seed.Clock.GetUtcNow(), CancellationToken.None)).Apps.Single(a => a.BundleId == bundle);
        Assert.Equal(("Shared One", "Listed Dev", "Listed words"), (exported.Name, exported.Developer, exported.Description));
        var v = Assert.Single(exported.Versions);
        Assert.Equal((listedUrl, "Listed notes", (DateTimeOffset?)listedDate), (v.DownloadUrl, v.Changelog, v.ReleaseDate));
        Assert.Equal(adoptedAt, v.FirstSeenAt!.Value.UtcDateTime);
        Assert.Equal(["Listedtag"], exported.Tags);
        Assert.DoesNotContain(marker, JsonSerializer.Serialize(exported), StringComparison.OrdinalIgnoreCase);

        // The unlisted source keeps observing: still nothing of it reaches the shared rows.
        var shared = await _seed.SharedRowsAsync(bundle);
        await _seed.ApplyAsync(unlisted, Marked(bundle, marker, "Shared One", "default", MarkedVersion(bundle, marker)));
        Assert.Equal(shared, await _seed.SharedRowsAsync(bundle));
        Assert.Empty(await _seed.MarkerHitsAsync(marker));
    }

    // ------------------------------------------------------------------ (2) listed first, then unlisted

    [MySqlFact]
    public async Task Listed_first_then_unlisted_changes_no_shared_row_and_corrections_still_apply()
    {
        var marker = Marker();
        var listed = await _seed.SourceAsync(SourceVisibility.Listed);
        var unlisted = await _seed.SourceAsync(SourceVisibility.Unlisted, trust: TrustState.PublisherVerified);
        var bundle = Bundle("l1st");
        var url = $"https://dl.example.com/{bundle}/1.0.ipa";
        // The listed document leaves the optional fields unknown (no minimum OS, changelog, developer, description, icon,
        // screenshots or tags): gaps any other source could fill.
        await _seed.ApplyAsync(listed, Listing(bundle, "Shared Two", "default", Version(url)));
        var before = await _seed.SharedRowsAsync(bundle);

        var result = await _seed.ApplyAsync(unlisted, Marked(bundle, marker, "Shared Two", "default", MarkedVersion(bundle, marker)));
        Assert.Equal((0, 0, 0, 1), (result.NewApplications, result.NewVariants, result.NewVersions, result.NewLinks));
        Assert.Equal(before, await _seed.SharedRowsAsync(bundle));
        Assert.Empty(await _seed.MarkerHitsAsync(marker));

        // The listed source's own corrections still apply (it is the version's only listed source).
        var corrected = Nov1.AddDays(3);
        await _seed.ApplyAsync(listed, Listing(bundle, "Shared Two", "default", Version(url, date: corrected, minOs: "16.0", changelog: "Fixed")) with
        {
            Description = "Now described",
        });
        var version = Assert.Single(await VersionsAsync(bundle));
        Assert.Equal((corrected.UtcDateTime, "16.0", "Fixed"), (version.ReleaseDate, version.MinOS, version.Changelog));
        Assert.Equal("Now described", (await AppAsync(bundle))!.Description);
        Assert.Empty(await _seed.MarkerHitsAsync(marker));
    }

    [MySqlFact]
    public async Task An_unlisted_co_lister_never_takes_the_correction_right_from_a_listed_source()
    {
        var marker = Marker();
        var provider = await _seed.SourceAsync(SourceVisibility.Listed);
        var filler = await _seed.SourceAsync(SourceVisibility.Listed);
        var unlisted = await _seed.SourceAsync(SourceVisibility.Unlisted);
        var bundle = Bundle("corr");
        // The provider lists another build only, so the filler is not the display provider: it may correct a known value of
        // version 1.0 only while no other (listed) source lists that version.
        await _seed.ApplyAsync(provider, Listing(bundle, "Corr", "default", Version($"https://dl.example.com/{bundle}/2.0.ipa", "2.0")));
        await _seed.ApplyAsync(filler, Listing(bundle, "Corr", "default", Version($"https://cdn.example.com/{bundle}/1.0.ipa", changelog: "Old")));
        await _seed.ApplyAsync(unlisted, Marked(bundle, marker, "Corr", "default", MarkedVersion(bundle, marker)));
        await _seed.ApplyAsync(filler, Listing(bundle, "Corr", "default", Version($"https://cdn.example.com/{bundle}/1.0.ipa", changelog: "New")));

        Assert.Equal("New", await _seed.ScalarAsync<string>("""
            SELECT ver.Changelog FROM Versions ver JOIN Variants v ON v.Id = ver.VariantId JOIN Applications a ON a.Id = v.ApplicationId
            WHERE a.CanonicalBundleId = @bundle AND ver.VersionRaw = '1.0'
            """, new { bundle }));
    }

    // ------------------------------------------------------------------ (3) an app only the unlisted source lists

    [MySqlFact]
    public async Task An_app_only_the_unlisted_source_lists_is_a_placeholder()
    {
        var marker = Marker();
        var unlisted = await _seed.SourceAsync(SourceVisibility.Unlisted, trust: TrustState.PublisherVerified);
        var bundle = $"org.unl.only.{marker}";
        var revisionBefore = (await _seed.CatalogStateAsync()).Revision;

        await _seed.ApplyAsync(unlisted, Marked(bundle, marker, "Only " + marker, "only" + marker, MarkedVersion(bundle, marker)));

        var app = (await AppAsync(bundle))!;
        Assert.True(app.UnlistedOnly);
        Assert.Equal(bundle, app.Name);
        Assert.Equal((null, null, null, null, "Unknown", null),
            (app.Subtitle, app.Description, app.IconUrl, app.DeveloperId, app.Category, app.DisplaySourceId));
        Assert.Null(app.LatestReleaseDate);
        var variant = Assert.Single(await VariantsAsync(bundle));
        Assert.True(variant.UnlistedOnly);
        Assert.Equal(("", "Unknown", "Unverified"), (variant.Label, variant.ModificationType, variant.ProvenanceState));
        // The variant key is what the source's listing is keyed by (a normalizer derives it from the stated name).
        Assert.Equal("only" + marker, variant.VariantKey);
        var version = Assert.Single(await VersionsAsync(bundle));
        Assert.True(version.UnlistedOnly);
        Assert.Equal((null, null, null, null), ((DateTime?)version.ReleaseDate, version.MinOS, version.Changelog, version.MetadataHash));

        Assert.Equal(0, await _seed.ScalarAsync<int>("SELECT COUNT(*) FROM Screenshots WHERE ApplicationId = @id", new { id = app.Id }));
        Assert.Equal(0, await _seed.ScalarAsync<int>("SELECT COUNT(*) FROM ApplicationTagSources WHERE ApplicationId = @id", new { id = app.Id }));
        Assert.Equal(0, await _seed.ScalarAsync<int>("SELECT COUNT(*) FROM ApplicationTags WHERE ApplicationId = @id", new { id = app.Id }));
        // The bundle id is the only place the marker is in a shared row: the application's bundle id and name, the variant key.
        Assert.Equal(new Dictionary<string, int> { ["Applications"] = 1, ["Variants"] = 1 }, await _seed.MarkerHitsAsync(marker));
        // New rows of a non-public source move the revision like any non-public source's (a publication with the same content).
        Assert.True((await _seed.CatalogStateAsync()).Revision > revisionBefore);

        Assert.DoesNotContain((await _seed.Reader.LoadSnapshotAsync(_seed.Clock.GetUtcNow(), CancellationToken.None)).Apps, a => a.BundleId == bundle);
    }

    [MySqlFact]
    public async Task A_variant_only_the_unlisted_source_lists_is_a_placeholder_under_a_listed_app()
    {
        var marker = Marker();
        var listed = await _seed.SourceAsync(SourceVisibility.Listed);
        var unlisted = await _seed.SourceAsync(SourceVisibility.Unlisted);
        var bundle = Bundle("pvar");
        await _seed.ApplyAsync(listed, Listing(bundle, "Public Variant", "default", Version($"https://dl.example.com/{bundle}/1.0.ipa")));
        var appBefore = await _seed.DumpAsync("SELECT * FROM Applications WHERE CanonicalBundleId = @bundle", new { bundle });

        await _seed.ApplyAsync(unlisted, Marked(bundle, marker, "Hidden " + marker, "hidden" + marker, MarkedVersion(bundle, marker)));
        Assert.Equal(appBefore, await _seed.DumpAsync("SELECT * FROM Applications WHERE CanonicalBundleId = @bundle", new { bundle }));
        var variants = await VariantsAsync(bundle);
        Assert.Equal(2, variants.Count);
        Assert.True(variants[1].UnlistedOnly);
        Assert.Equal("", variants[1].Label);

        var exported = (await _seed.Reader.LoadSnapshotAsync(_seed.Clock.GetUtcNow(), CancellationToken.None)).Apps.Where(a => a.BundleId == bundle).ToList();
        Assert.Equal([variants[0].Id], exported.Select(a => a.VariantId));
        Assert.DoesNotContain(marker, JsonSerializer.Serialize(exported), StringComparison.OrdinalIgnoreCase);
    }

    // ------------------------------------------------------------------ (4), (5), (6) stated metadata and own rows

    [MySqlFact]
    public async Task What_the_unlisted_source_states_is_kept_with_its_own_rows_and_replaced_by_its_next_observation()
    {
        var marker = Marker();
        var unlisted = await _seed.SourceAsync(SourceVisibility.Unlisted);
        var listed = await _seed.SourceAsync(SourceVisibility.Listed);
        var bundle = Bundle("stat");
        var listing = Marked(bundle, marker, "Stated", "default", MarkedVersion(bundle, marker));
        await _seed.ApplyAsync(unlisted, listing);
        var firstAt = Now;

        var variant = Assert.Single(await VariantsAsync(bundle));
        var meta = Assert.Single(await MetadataAsync(unlisted.Id));
        Assert.Equal(variant.Id, meta.VariantId);
        Assert.Equal(("Stated", "Stated " + marker, "Dev " + marker, "Subtitle " + marker, "Description " + marker),
            (meta.Name, meta.VariantLabel, meta.Developer, meta.Subtitle, meta.Description));
        Assert.Equal(($"https://{marker}.example.net/icon.png", "Emulators", "Modified"), (meta.IconUrl, meta.Category, meta.ModificationType));
        Assert.Equal(listing.Screenshots, Strings(meta.ScreenshotsJson));
        Assert.Equal(listing.Tags, Strings(meta.TagsJson));
        Assert.Equal(firstAt, meta.UpdatedAt);

        var own = Assert.Single(await ProvenanceAsync(unlisted.Id));
        Assert.Equal("Eligible", own.Eligibility); // Permitted: Eligible like any source's rows
        Assert.Equal((new DateTime(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc), "99.1", "Changelog " + marker),
            (own.StatedReleaseDate, own.StatedMinOS, own.StatedChangelog));
        Assert.Equal(($"https://{marker}.example.net/{bundle}/1.0.ipa", 4242L, new string('e', 64)),
            await _seed.SingleAsync<(string, long, string)>("SELECT Url, SizeBytes, Sha256Claimed FROM DownloadLinks WHERE SourceId = @id",
                new { id = unlisted.Id }));

        // The next observation replaces what it stated; values it no longer states are gone.
        await _seed.ApplyAsync(unlisted, listing with
        {
            Name = "Stated Again", VariantLabel = "Label two", Developer = null, Subtitle = "Sub two", Description = "Desc two", IconUrl = null,
            Category = AppCategory.Utilities, Modification = ModificationType.OpenSource, Screenshots = ["https://img.example.com/x.png"], Tags = [],
            Versions = [Version($"https://{marker}.example.net/{bundle}/1.0.ipa", date: Nov1, minOs: "14.0", changelog: "Second")],
        });
        meta = Assert.Single(await MetadataAsync(unlisted.Id));
        Assert.Equal(("Stated Again", "Label two", null, "Sub two", "Desc two", null),
            (meta.Name, meta.VariantLabel, meta.Developer, meta.Subtitle, meta.Description, meta.IconUrl));
        Assert.Equal(("Utilities", "OpenSource"), (meta.Category, meta.ModificationType));
        Assert.Equal(["https://img.example.com/x.png"], Strings(meta.ScreenshotsJson));
        Assert.Null(meta.TagsJson);
        Assert.Equal(Now, meta.UpdatedAt);
        own = Assert.Single(await ProvenanceAsync(unlisted.Id));
        Assert.Equal((Nov1.UtcDateTime, "14.0", "Second"), (own.StatedReleaseDate, own.StatedMinOS, own.StatedChangelog));
        // A case-only change is a change (the column collation would call it equal).
        await _seed.ApplyAsync(unlisted, listing with
        {
            Name = "STATED AGAIN", VariantLabel = "Label two", Developer = null, Subtitle = "Sub two", Description = "Desc two", IconUrl = null,
            Category = AppCategory.Utilities, Modification = ModificationType.OpenSource, Screenshots = ["https://img.example.com/x.png"], Tags = [],
            Versions = [Version($"https://{marker}.example.net/{bundle}/1.0.ipa", date: Nov1, minOs: "14.0", changelog: "Second")],
        });
        Assert.Equal("STATED AGAIN", Assert.Single(await MetadataAsync(unlisted.Id)).Name);

        // (5) A listed source's own rows carry no stated values, and it keeps none in SourceListingMetadata.
        await _seed.ApplyAsync(listed, Listing(bundle, "Stated", "default", Version($"https://dl.example.com/{bundle}/1.0.ipa", minOs: "13.0",
            changelog: "Listed")));
        var listedOwn = Assert.Single(await ProvenanceAsync(listed.Id));
        Assert.Equal((null, null, null), ((DateTime?)listedOwn.StatedReleaseDate, listedOwn.StatedMinOS, listedOwn.StatedChangelog));
        Assert.Empty(await MetadataAsync(listed.Id));
        // The unlisted source's stated values are untouched by the listed observation.
        Assert.Equal("Second", Assert.Single(await ProvenanceAsync(unlisted.Id)).StatedChangelog);
    }

    [MySqlFact]
    public async Task An_unlisted_source_without_rights_has_pending_rows_and_still_writes_no_shared_metadata()
    {
        var marker = Marker();
        var unlisted = await _seed.SourceAsync(SourceVisibility.Unlisted, RightsState.Unknown);
        var bundle = Bundle("pend");
        await _seed.ApplyAsync(unlisted, Marked(bundle, marker, "Pending", "default", MarkedVersion(bundle, marker)));
        Assert.Equal("PendingReview", Assert.Single(await ProvenanceAsync(unlisted.Id)).Eligibility);
        Assert.Equal(new Dictionary<string, int>(), await _seed.MarkerHitsAsync(marker));
        Assert.Single(await MetadataAsync(unlisted.Id));
    }

    // ------------------------------------------------------------------ (7) idempotence

    [MySqlFact]
    public async Task Applying_the_same_unlisted_observation_twice_changes_nothing_but_LastSeenAt()
    {
        var marker = Marker();
        var unlisted = await _seed.SourceAsync(SourceVisibility.Unlisted);
        var listed = await _seed.SourceAsync(SourceVisibility.Listed);
        var shared = Bundle("idem");
        var only = Bundle("idmo");
        await _seed.ApplyAsync(listed, Listing(shared, "Idem", "default", Version($"https://dl.example.com/{shared}/1.0.ipa")) with { Tags = ["Idemtag"] });
        NormalizedListing[] doc =
        [
            Marked(shared, marker, "Idem", "default", MarkedVersion(shared, marker), MarkedVersion(shared, marker, "2.0")),
            Marked(only, marker, "Idem only", "default", MarkedVersion(only, marker)),
        ];
        await _seed.ApplyAsync(unlisted, doc);

        async Task<string> StateAsync() =>
            await _seed.SharedRowsAsync(shared) + await _seed.SharedRowsAsync(only)
            + await _seed.DumpAsync("SELECT * FROM VersionSources WHERE SourceId = @id ORDER BY VersionId", new { id = unlisted.Id }, "LastSeenAt")
            + await _seed.DumpAsync("SELECT * FROM DownloadLinks WHERE SourceId = @id ORDER BY Id", new { id = unlisted.Id }, "LastSeenAt")
            + await _seed.DumpAsync("SELECT * FROM SourceListingMetadata WHERE SourceId = @id ORDER BY VariantId", new { id = unlisted.Id })
            + await _seed.DumpAsync("SELECT * FROM CatalogState", null);

        var before = await StateAsync();
        var again = await _seed.ApplyAsync(unlisted, doc);
        Assert.False(again.CatalogChanged);
        Assert.Equal((0, 0, 0, 0, 0), (again.NewApplications, again.NewVariants, again.NewVersions, again.NewLinks, again.MarkedAbsent));
        Assert.Equal(before, await StateAsync());
        Assert.Equal(Now, await _seed.ScalarAsync<DateTime>("SELECT MAX(LastSeenAt) FROM VersionSources WHERE SourceId = @id", new { id = unlisted.Id }));
    }

    // ------------------------------------------------------------------ the record and the row disagree

    [MySqlFact]
    public async Task A_record_read_while_Listed_of_a_source_that_is_now_Unlisted_writes_placeholders()
    {
        var marker = Marker();
        var source = await _seed.SourceAsync(SourceVisibility.Listed);
        await _seed.ExecAsync("UPDATE Sources SET Visibility = 'Unlisted' WHERE Id = @id", new { id = source.Id });
        var bundle = Bundle("race");
        await _seed.ApplyAsync(source, Marked(bundle, marker, "Race", "default", MarkedVersion(bundle, marker))); // the stale record says Listed

        var app = (await AppAsync(bundle))!;
        Assert.True(app.UnlistedOnly);
        Assert.Null(app.DeveloperId);
        Assert.Equal(0, await _seed.ScalarAsync<int>("SELECT COUNT(*) FROM ApplicationTagSources WHERE ApplicationId = @id", new { id = app.Id }));
        Assert.Single(await MetadataAsync(source.Id));
        // The dimension rows are created only under the Sources row read FOR SHARE, never from the stale record: no
        // Developers or Tags row carries what the now-unlisted source stated (their names are fixed by the first writer).
        var hits = await _seed.MarkerHitsAsync(marker);
        Assert.False(hits.ContainsKey("Developers"), "Developers row from an unlisted source");
        Assert.False(hits.ContainsKey("Tags"), "Tags row from an unlisted source");
    }

    [MySqlFact]
    public async Task A_record_read_while_Unlisted_of_a_source_that_is_now_Listed_writes_its_full_display()
    {
        var source = await _seed.SourceAsync(SourceVisibility.Unlisted);
        await _seed.ExecAsync("UPDATE Sources SET Visibility = 'Listed' WHERE Id = @id", new { id = source.Id });
        var bundle = Bundle("race2");
        var key = "racedev" + Guid.NewGuid().ToString("N")[..8];
        await _seed.ApplyAsync(source, Listing(bundle, "Race Two", "default", Version($"https://dl.example.com/{bundle}/1.0.ipa")) with
        {
            Developer = "Race Dev", DeveloperKey = key, Tags = ["Racetag" + key],
        });

        var app = (await AppAsync(bundle))!;
        Assert.False(app.UnlistedOnly);
        Assert.Equal("Race Two", app.Name);
        Assert.Equal("Race Dev", await _seed.ScalarAsync<string>("SELECT Name FROM Developers WHERE Id = @id", new { id = app.DeveloperId }));
        Assert.Equal(1, await _seed.ScalarAsync<int>("SELECT COUNT(*) FROM ApplicationTagSources WHERE ApplicationId = @id", new { id = app.Id }));
        Assert.Empty(await MetadataAsync(source.Id));
    }
}
