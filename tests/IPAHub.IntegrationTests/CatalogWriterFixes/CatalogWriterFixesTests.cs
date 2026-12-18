using Dapper;
using IPAHub.Application.Normalization;
using IPAHub.Application.Ports;
using IPAHub.Application.Publication;
using IPAHub.Domain;
using IPAHub.Infrastructure.Persistence;
using IPAHub.IntegrationTests.Infrastructure;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace IPAHub.IntegrationTests.CatalogWriterFixes;

/// <summary>
/// Catalog writer fixes against real MySQL: display fields filled by a source that is later blocked, upstream corrections
/// of version metadata, tags that follow their sources and release dates in the future. The class shares one database, so
/// every test uses its own bundle ids, tags and sources.
/// </summary>
public sealed class CatalogWriterFixesTests(MySqlFixture db) : IClassFixture<MySqlFixture>
{
    private static readonly DateTimeOffset Nov1 = new(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 2, 12, 0, 0, TimeSpan.Zero));

    private CatalogWriter Writer => new(db.Db);
    private CatalogReader Reader => new(db.Db, Options.Create(new CatalogOptions()));

    private static string Unique(string prefix) => $"org.cwf.{prefix}.{Guid.NewGuid():N}"[..40];

    private static string Token() => "t" + Guid.NewGuid().ToString("N")[..10];

    private static NormalizedVersion Ver(string url, DateTimeOffset? date = null, string? minOs = null, string? changelog = null, long? size = 1000) =>
        new("1.0", "", date ?? Nov1, url, UrlCanonicalizer.Hash(url), size, minOs, null, changelog, UrlCanonicalizer.Hash(url));

    private static NormalizedListing Listing(string bundle, params NormalizedVersion[] versions) => new()
    {
        CanonicalBundleId = bundle,
        Name = "Fixes App",
        OriginalName = "Fixes App",
        VariantKey = "default",
        VariantLabel = "default",
        Modification = ModificationType.Unknown,
        Category = AppCategory.Games,
        Versions = versions,
    };

    private async Task<SourceRecord> SourceAsync(RightsState rights = RightsState.Permitted)
    {
        var repo = new SourceRepository(db.Db);
        var id = await repo.InsertAsync(new SourceRecord
        {
            Name = "Writer fixes fixture",
            CanonicalUrl = $"https://src.example.com/{Guid.NewGuid():N}.json",
            Format = SourceFormat.AltStore,
            Status = SourceStatus.Active,
            TrustState = TrustState.Unreviewed,
            RightsState = rights,
            ActivityTier = ActivityTier.Normal,
            CreatedAt = _clock.GetUtcNow(),
        }, CancellationToken.None);
        return (await repo.GetAsync(id, CancellationToken.None))!;
    }

    private async Task ExecuteAsync(string sql, object? args = null)
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        await c.ExecuteAsync(sql, args);
    }

    private async Task<T?> SingleAsync<T>(string sql, object? args = null)
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        return await c.QuerySingleOrDefaultAsync<T>(sql, args);
    }

    private async Task<ObservationResult> ApplyAsync(SourceRecord source, params NormalizedListing[] listings)
    {
        _clock.Advance(TimeSpan.FromMinutes(5));
        return await Writer.ApplyObservationAsync(source, listings, _clock.GetUtcNow(), CancellationToken.None);
    }

    private async Task<ExportApp?> SnapshotAppAsync(string bundle) =>
        (await Reader.LoadSnapshotAsync(_clock.GetUtcNow(), CancellationToken.None)).Apps.SingleOrDefault(a => a.BundleId == bundle);

    // ------------------------------------------------------------------ display fields of a blocked filler

    private sealed class DisplayRow
    {
        public string? Description { get; set; }
        public string? IconUrl { get; set; }
        public long? DisplaySourceId { get; set; }
        public long? DescriptionSourceId { get; set; }
        public long? IconSourceId { get; set; }
    }

    private Task<DisplayRow?> DisplayAsync(string bundle) => SingleAsync<DisplayRow>("""
        SELECT Description, IconUrl, DisplaySourceId, DescriptionSourceId, IconSourceId FROM Applications WHERE CanonicalBundleId = @bundle
        """, new { bundle });

    [MySqlFact]
    public async Task Fields_filled_by_a_source_that_is_later_blocked_are_dropped_when_the_provider_refreshes()
    {
        var provider = await SourceAsync();
        var filler = await SourceAsync();
        var bundle = Unique("blocked");
        var providerDoc = Listing(bundle, Ver($"https://dl.example.com/{bundle}/p.ipa"));

        await ApplyAsync(provider, providerDoc);
        await ApplyAsync(filler, Listing(bundle, Ver($"https://cdn.example.com/{bundle}/f.ipa")) with
        {
            Description = "Filler description",
            IconUrl = "https://img.example.com/filler.png",
        });
        var d = (await DisplayAsync(bundle))!;
        Assert.Equal(("Filler description", "https://img.example.com/filler.png"), (d.Description, d.IconUrl));
        Assert.Equal((provider.Id, filler.Id, filler.Id), (d.DisplaySourceId!.Value, d.DescriptionSourceId!.Value, d.IconSourceId!.Value));

        // The filler turns out to be compromised.
        await ExecuteAsync("UPDATE Sources SET TrustState = 'Blocked' WHERE Id = @id", new { id = filler.Id });

        var refresh = await ApplyAsync(provider, providerDoc);
        Assert.True(refresh.CatalogChanged);
        d = (await DisplayAsync(bundle))!;
        Assert.Equal((null, null, provider.Id), (d.Description, d.IconUrl, d.DisplaySourceId!.Value));
        Assert.Equal((null, null), (d.DescriptionSourceId, d.IconSourceId));
        var app = (await SnapshotAppAsync(bundle))!;
        Assert.Null(app.IconUrl);
        Assert.Null(app.Description);

        Assert.False((await ApplyAsync(provider, providerDoc)).CatalogChanged);
    }

    [MySqlFact]
    public async Task Fields_filled_by_a_publishable_source_stay_when_the_provider_refreshes()
    {
        var provider = await SourceAsync();
        var filler = await SourceAsync();
        var bundle = Unique("kept");
        var providerDoc = Listing(bundle, Ver($"https://dl.example.com/{bundle}/p.ipa"));

        await ApplyAsync(provider, providerDoc);
        await ApplyAsync(filler, Listing(bundle, Ver($"https://cdn.example.com/{bundle}/f.ipa")) with { Description = "Filler description" });

        Assert.False((await ApplyAsync(provider, providerDoc)).CatalogChanged);
        Assert.Equal("Filler description", (await DisplayAsync(bundle))!.Description);
    }

    // ------------------------------------------------------------------ version metadata corrections

    private sealed class VersionRow
    {
        public DateTime? ReleaseDate { get; set; }
        public string? MinOS { get; set; }
        public string? Changelog { get; set; }
    }

    private Task<VersionRow?> VersionAsync(string bundle) => SingleAsync<VersionRow>("""
        SELECT ver.ReleaseDate, ver.MinOS, ver.Changelog FROM Versions ver JOIN Variants v ON v.Id = ver.VariantId
        JOIN Applications a ON a.Id = v.ApplicationId WHERE a.CanonicalBundleId = @bundle
        """, new { bundle });

    private Task<long> RevisionAsync() => SingleAsync<long>("SELECT Revision FROM CatalogState WHERE Id = 1");

    [MySqlFact]
    public async Task The_only_source_of_a_version_corrects_its_metadata_and_the_correction_is_published()
    {
        var src = await SourceAsync();
        var bundle = Unique("correct");
        var url = $"https://dl.example.com/{bundle}/1.0.ipa";
        await ApplyAsync(src, Listing(bundle, Ver(url, Nov1, "14.0", "first notes")));

        var oct1 = new DateTimeOffset(2026, 10, 1, 0, 0, 0, TimeSpan.Zero);
        var revision = await RevisionAsync();
        var corrected = await ApplyAsync(src, Listing(bundle, Ver(url, oct1, "16.0", "First notes")));

        Assert.True(corrected.CatalogChanged);
        Assert.True(await RevisionAsync() > revision);
        var v = (await VersionAsync(bundle))!;
        Assert.Equal((oct1.UtcDateTime, "16.0", "First notes"), (v.ReleaseDate!.Value, v.MinOS, v.Changelog));
        // The latest release date follows the corrected (earlier) date instead of only ever moving forward.
        Assert.Equal(oct1.UtcDateTime,
            await SingleAsync<DateTime?>("SELECT LatestReleaseDate FROM Applications WHERE CanonicalBundleId = @bundle", new { bundle }));
        Assert.Equal("16.0", Assert.Single((await SnapshotAppAsync(bundle))!.Versions).MinOS);

        Assert.False((await ApplyAsync(src, Listing(bundle, Ver(url, oct1, "16.0", "First notes")))).CatalogChanged);
        // A source that stops stating a value does not erase it.
        Assert.False((await ApplyAsync(src, Listing(bundle, Ver(url, null, null, null) with { ReleaseDate = null }))).CatalogChanged);
        Assert.Equal("16.0", (await VersionAsync(bundle))!.MinOS);
    }

    [MySqlFact]
    public async Task Another_source_fills_unknown_fields_but_only_the_provider_corrects_known_ones()
    {
        var provider = await SourceAsync();
        var mirror = await SourceAsync();
        var bundle = Unique("second");
        var providerUrl = $"https://dl.example.com/{bundle}/1.0.ipa";
        var mirrorUrl = $"https://mirror.example.com/{bundle}/1.0.ipa";
        await ApplyAsync(provider, Listing(bundle, Ver(providerUrl, Nov1, "14.0")));

        // The mirror fills the unknown changelog (published at once) but does not override the provider's minimum OS.
        var fill = await ApplyAsync(mirror, Listing(bundle, Ver(mirrorUrl, Nov1, "16.0", "Mirror notes")));
        Assert.True(fill.CatalogChanged);
        var v = (await VersionAsync(bundle))!;
        Assert.Equal(("14.0", "Mirror notes"), (v.MinOS, v.Changelog));
        Assert.False((await ApplyAsync(mirror, Listing(bundle, Ver(mirrorUrl, Nov1, "16.0", "Mirror notes")))).CatalogChanged);

        // The provider corrects.
        Assert.True((await ApplyAsync(provider, Listing(bundle, Ver(providerUrl, Nov1, "15.0")))).CatalogChanged);
        Assert.Equal("15.0", (await VersionAsync(bundle))!.MinOS);
        Assert.False((await ApplyAsync(mirror, Listing(bundle, Ver(mirrorUrl, Nov1, "16.0", "Mirror notes")))).CatalogChanged);
        Assert.Equal("15.0", (await VersionAsync(bundle))!.MinOS);
    }

    [MySqlFact]
    public async Task A_provider_that_lost_its_rights_does_not_correct_versions_a_publishable_source_lists()
    {
        var provider = await SourceAsync();
        var mirror = await SourceAsync();
        var bundle = Unique("revoked");
        var providerUrl = $"https://dl.example.com/{bundle}/1.0.ipa";
        await ApplyAsync(provider, Listing(bundle, Ver(providerUrl, Nov1, "14.0", "Provider notes")));
        await ApplyAsync(mirror, Listing(bundle, Ver($"https://mirror.example.com/{bundle}/1.0.ipa", Nov1, "14.0")));
        Assert.Equal(provider.Id, (await DisplayAsync(bundle))!.DisplaySourceId);

        await ExecuteAsync("UPDATE Sources SET RightsState = 'Revoked' WHERE Id = @id", new { id = provider.Id });
        await ApplyAsync(provider, Listing(bundle, Ver(providerUrl, new DateTimeOffset(2026, 10, 1, 0, 0, 0, TimeSpan.Zero), "16.0", "Rewritten notes")));

        var v = (await VersionAsync(bundle))!;
        Assert.Equal((Nov1.UtcDateTime, "14.0", "Provider notes"), (v.ReleaseDate!.Value, v.MinOS, v.Changelog));
    }

    [MySqlFact]
    public async Task A_changed_link_size_is_published()
    {
        var src = await SourceAsync();
        var bundle = Unique("size");
        var url = $"https://dl.example.com/{bundle}/1.0.ipa";
        await ApplyAsync(src, Listing(bundle, Ver(url, size: 1000)));

        Assert.True((await ApplyAsync(src, Listing(bundle, Ver(url, size: 2000)))).CatalogChanged);
        Assert.Equal(2000, Assert.Single((await SnapshotAppAsync(bundle))!.Versions).SizeBytes);
        Assert.False((await ApplyAsync(src, Listing(bundle, Ver(url, size: 2000)))).CatalogChanged);
        // Unknown now: the known size stays.
        Assert.False((await ApplyAsync(src, Listing(bundle, Ver(url, size: null)))).CatalogChanged);
    }

    [MySqlFact]
    public async Task A_release_date_far_in_the_future_is_stored_as_unknown()
    {
        var src = await SourceAsync();
        var bundle = Unique("future");
        await ApplyAsync(src, Listing(bundle, Ver($"https://dl.example.com/{bundle}/1.0.ipa", _clock.GetUtcNow().AddDays(30))));

        Assert.Null((await VersionAsync(bundle))!.ReleaseDate);
        Assert.Null(await SingleAsync<DateTime?>("SELECT LatestReleaseDate FROM Applications WHERE CanonicalBundleId = @bundle", new { bundle }));
    }

    // ------------------------------------------------------------------ tags

    private async Task<List<string>> TagsAsync(string bundle)
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        return (await c.QueryAsync<string>("""
            SELECT t.Name FROM ApplicationTags at JOIN Tags t ON t.Id = at.TagId JOIN Applications a ON a.Id = at.ApplicationId
            WHERE a.CanonicalBundleId = @bundle ORDER BY t.Name
            """, new { bundle })).ToList();
    }

    [MySqlFact]
    public async Task Tags_follow_what_the_source_states_now()
    {
        var src = await SourceAsync();
        var bundle = Unique("tags");
        var (tweaked, games, apps) = (Token(), Token(), Token());
        var url = $"https://dl.example.com/{bundle}/1.0.ipa";

        await ApplyAsync(src, Listing(bundle, Ver(url)) with { Tags = [tweaked, games] });
        Assert.Equal(new[] { tweaked, games }.Order(), await TagsAsync(bundle));

        var moved = await ApplyAsync(src, Listing(bundle, Ver(url)) with { Tags = [apps, games] });
        Assert.True(moved.CatalogChanged);
        Assert.Equal(new[] { apps, games }.Order(), await TagsAsync(bundle));
        Assert.Equal(new[] { apps, games }.Order(), (await SnapshotAppAsync(bundle))!.Tags.Order());
        Assert.False((await ApplyAsync(src, Listing(bundle, Ver(url)) with { Tags = [apps, games] })).CatalogChanged);

        Assert.True((await ApplyAsync(src, Listing(bundle, Ver(url)))).CatalogChanged);
        Assert.Empty(await TagsAsync(bundle));
    }

    [MySqlFact]
    public async Task Tags_of_one_application_from_several_variants_of_a_source_are_combined()
    {
        var src = await SourceAsync();
        var bundle = Unique("tagvariants");
        var (a, b) = (Token(), Token());
        NormalizedListing[] Doc() =>
        [
            Listing(bundle, Ver($"https://dl.example.com/{bundle}/a.ipa")) with { VariantKey = "a-base", Tags = [a] },
            Listing(bundle, Ver($"https://dl.example.com/{bundle}/b.ipa")) with { VariantKey = "b-plus", Tags = [b] },
        ];

        await ApplyAsync(src, Doc());
        Assert.Equal(new[] { a, b }.Order(), await TagsAsync(bundle));
        Assert.False((await ApplyAsync(src, Doc())).CatalogChanged);
    }

    [MySqlFact]
    public async Task Tags_of_a_source_that_may_not_publish_are_left_out_while_a_publishable_source_lists_the_application()
    {
        var unpermitted = await SourceAsync(RightsState.Unknown);
        var permitted = await SourceAsync();
        var bundle = Unique("tagrights");
        var (hidden, shown, later) = (Token(), Token(), Token());

        // Nothing of the application is published yet: the only source's tags are kept.
        await ApplyAsync(unpermitted, Listing(bundle, Ver($"https://u.example.com/{bundle}/1.0.ipa")) with { Tags = [hidden] });
        Assert.Equal([hidden], await TagsAsync(bundle));

        await ApplyAsync(permitted, Listing(bundle, Ver($"https://p.example.com/{bundle}/1.0.ipa")) with { Tags = [shown] });
        Assert.Equal([shown], await TagsAsync(bundle));
        Assert.Equal([shown], (await SnapshotAppAsync(bundle))!.Tags);

        await ApplyAsync(unpermitted, Listing(bundle, Ver($"https://u.example.com/{bundle}/1.0.ipa")) with { Tags = [hidden, later] });
        Assert.Equal([shown], await TagsAsync(bundle));
    }

    [MySqlFact]
    public async Task A_published_tag_no_source_was_recorded_for_is_left_alone()
    {
        var src = await SourceAsync();
        var bundle = Unique("tagadmin");
        var url = $"https://dl.example.com/{bundle}/1.0.ipa";
        var (own, admin) = (Token(), Token());
        await ApplyAsync(src, Listing(bundle, Ver(url)) with { Tags = [own] });
        await ExecuteAsync("""
            INSERT INTO Tags (Slug, Name) VALUES (@admin, @admin);
            INSERT INTO ApplicationTags (ApplicationId, TagId)
            SELECT a.Id, t.Id FROM Applications a, Tags t WHERE a.CanonicalBundleId = @bundle AND t.Slug = @admin;
            """, new { admin, bundle });

        await ApplyAsync(src, Listing(bundle, Ver(url)));
        Assert.Equal([admin], await TagsAsync(bundle));
    }

    // ------------------------------------------------------------------ developer and category of a blocked filler

    private sealed class DeveloperCategoryRow
    {
        public long? DeveloperId { get; set; }
        public string Category { get; set; } = "";
        public long? DeveloperSourceId { get; set; }
        public long? CategorySourceId { get; set; }
    }

    private Task<DeveloperCategoryRow?> DeveloperCategoryAsync(string bundle) => SingleAsync<DeveloperCategoryRow>("""
        SELECT DeveloperId, Category, DeveloperSourceId, CategorySourceId FROM Applications WHERE CanonicalBundleId = @bundle
        """, new { bundle });

    [MySqlFact]
    public async Task Developer_and_category_filled_by_a_source_that_is_later_blocked_are_dropped_when_the_provider_refreshes()
    {
        var provider = await SourceAsync();
        var filler = await SourceAsync();
        var bundle = Unique("devcat");
        var developerKey = Token();
        var providerDoc = Listing(bundle, Ver($"https://dl.example.com/{bundle}/p.ipa")) with { Category = AppCategory.Unknown };

        await ApplyAsync(provider, providerDoc);
        await ApplyAsync(filler, Listing(bundle, Ver($"https://cdn.example.com/{bundle}/f.ipa")) with
        {
            Developer = "Filler Developer " + developerKey,
            DeveloperKey = developerKey,
            Category = AppCategory.Games,
        });
        var d = (await DeveloperCategoryAsync(bundle))!;
        Assert.NotNull(d.DeveloperId);
        Assert.Equal(("Games", filler.Id, filler.Id), (d.Category, d.DeveloperSourceId!.Value, d.CategorySourceId!.Value));
        Assert.Equal(AppCategory.Games, (await SnapshotAppAsync(bundle))!.Category);

        await ExecuteAsync("UPDATE Sources SET TrustState = 'Blocked' WHERE Id = @id", new { id = filler.Id });

        Assert.True((await ApplyAsync(provider, providerDoc)).CatalogChanged);
        d = (await DeveloperCategoryAsync(bundle))!;
        Assert.Equal(((long?)null, "Unknown"), (d.DeveloperId, d.Category));
        Assert.Equal(((long?)null, (long?)null), (d.DeveloperSourceId, d.CategorySourceId));
        var app = (await SnapshotAppAsync(bundle))!;
        Assert.Null(app.Developer);
        Assert.Equal(AppCategory.Unknown, app.Category);
        Assert.False((await ApplyAsync(provider, providerDoc)).CatalogChanged);
    }

    // ------------------------------------------------------------------ an admin-set value under a filler

    [MySqlFact]
    public async Task A_value_no_longer_attributed_to_the_filler_survives_its_changed_refresh()
    {
        // The contract the admin correction relies on: a corrected field is attributed to the provider (source NULL), so the
        // filler's next changed document does not overwrite it.
        var provider = await SourceAsync();
        var filler = await SourceAsync();
        var bundle = Unique("admin");
        await ApplyAsync(provider, Listing(bundle, Ver($"https://dl.example.com/{bundle}/p.ipa")));
        var fillerDoc = Listing(bundle, Ver($"https://cdn.example.com/{bundle}/f.ipa"));
        await ApplyAsync(filler, fillerDoc with { Description = "Filler description" });
        Assert.Equal(filler.Id, (await DisplayAsync(bundle))!.DescriptionSourceId);

        await ExecuteAsync("UPDATE Applications SET Description = 'Admin description', DescriptionSourceId = NULL WHERE CanonicalBundleId = @bundle",
            new { bundle });
        await ApplyAsync(filler, fillerDoc with { Description = "Filler description, second edition" });
        await ApplyAsync(filler, fillerDoc);

        var d = (await DisplayAsync(bundle))!;
        Assert.Equal(("Admin description", (long?)null), (d.Description, d.DescriptionSourceId));
    }

    // ------------------------------------------------------------------ corrections against unpublishable co-listers

    [MySqlFact]
    public async Task The_only_publishable_source_of_a_version_corrects_what_a_blocked_source_stated_first()
    {
        var provider = await SourceAsync();
        var first = await SourceAsync();
        var mirror = await SourceAsync();
        var bundle = Unique("colister");
        // The provider lists another version only, so the mirror is not the version's authority by display.
        await ApplyAsync(provider, Listing(bundle, Ver($"https://dl.example.com/{bundle}/2.0.ipa") with { VersionRaw = "2.0" }));
        await ApplyAsync(first, Listing(bundle, Ver($"https://first.example.com/{bundle}/1.0.ipa", Nov1, "14.0", "Wrong notes")));
        var mirrorDoc = Listing(bundle, Ver($"https://mirror.example.com/{bundle}/1.0.ipa", Nov1, "16.0", "Right notes"));

        // Both publishable: neither overrides the other.
        await ApplyAsync(mirror, mirrorDoc);
        Assert.False((await ApplyAsync(mirror, mirrorDoc)).CatalogChanged);
        Assert.Equal(("14.0", "Wrong notes"), await VersionMetadataAsync(bundle, "1.0"));

        await ExecuteAsync("UPDATE Sources SET TrustState = 'Blocked' WHERE Id = @id", new { id = first.Id });
        Assert.True((await ApplyAsync(mirror, mirrorDoc)).CatalogChanged);
        Assert.Equal(("16.0", "Right notes"), await VersionMetadataAsync(bundle, "1.0"));

        // The blocked source stating its values again changes nothing.
        await ApplyAsync(first, Listing(bundle, Ver($"https://first.example.com/{bundle}/1.0.ipa", Nov1, "14.0", "Wrong notes")));
        Assert.Equal(("16.0", "Right notes"), await VersionMetadataAsync(bundle, "1.0"));
    }

    private async Task<(string? MinOS, string? Changelog)> VersionMetadataAsync(string bundle, string version)
    {
        var v = (await SingleAsync<VersionRow>("""
            SELECT ver.ReleaseDate, ver.MinOS, ver.Changelog FROM Versions ver JOIN Variants v ON v.Id = ver.VariantId
            JOIN Applications a ON a.Id = v.ApplicationId WHERE a.CanonicalBundleId = @bundle AND ver.VersionRaw = @version
            """, new { bundle, version }))!;
        return (v.MinOS, v.Changelog);
    }

    // ------------------------------------------------------------------ re-evaluation without an observation

    [MySqlFact]
    public async Task The_sweep_withdraws_what_a_blocked_source_supplied_without_waiting_for_an_observation_and_restores_its_tags()
    {
        var provider = await SourceAsync();
        var filler = await SourceAsync();
        var bundle = Unique("sweep");
        var (games, tweaked) = (Token(), Token());
        var developerKey = Token();
        await ApplyAsync(provider, Listing(bundle, Ver($"https://dl.example.com/{bundle}/p.ipa")) with { Tags = [games] });
        await ApplyAsync(filler, Listing(bundle, Ver($"https://cdn.example.com/{bundle}/f.ipa")) with
        {
            Description = "Filler description",
            IconUrl = "https://img.example.com/sweep.png",
            Developer = "Sweep Developer " + developerKey,
            DeveloperKey = developerKey,
            Tags = [tweaked],
        });
        Assert.Equal(new[] { games, tweaked }.Order(), await TagsAsync(bundle));

        await ExecuteAsync("UPDATE Sources SET TrustState = 'Blocked' WHERE Id = @id", new { id = filler.Id });
        var revision = await RevisionAsync();
        _clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(1, await SourcePublicationSweep.ApplyAsync(db.Db, filler.Id, _clock.GetUtcNow(), CancellationToken.None));

        Assert.True(await RevisionAsync() > revision);
        var d = (await DisplayAsync(bundle))!;
        Assert.Equal((null, null, provider.Id), (d.Description, d.IconUrl, d.DisplaySourceId!.Value));
        Assert.Null((await DeveloperCategoryAsync(bundle))!.DeveloperId);
        Assert.Equal([games], await TagsAsync(bundle));
        var app = (await SnapshotAppAsync(bundle))!;
        Assert.Null(app.Description);
        Assert.Null(app.Developer);
        Assert.Equal([games], app.Tags);

        // Idempotent.
        revision = await RevisionAsync();
        Assert.Equal(0, await SourcePublicationSweep.ApplyAsync(db.Db, filler.Id, _clock.GetUtcNow(), CancellationToken.None));
        Assert.Equal(revision, await RevisionAsync());

        // Unblocked: its tags count again (its display values come back with its next fill).
        await ExecuteAsync("UPDATE Sources SET TrustState = 'Unreviewed' WHERE Id = @id", new { id = filler.Id });
        Assert.Equal(1, await SourcePublicationSweep.ApplyAsync(db.Db, filler.Id, _clock.GetUtcNow(), CancellationToken.None));
        Assert.Equal(new[] { games, tweaked }.Order(), await TagsAsync(bundle));
    }

    [MySqlFact]
    public async Task The_sweep_leaves_the_values_of_a_publishable_source_and_of_applications_it_does_not_touch()
    {
        var provider = await SourceAsync();
        var filler = await SourceAsync();
        var bundle = Unique("sweepkeep");
        await ApplyAsync(provider, Listing(bundle, Ver($"https://dl.example.com/{bundle}/p.ipa")));
        await ApplyAsync(filler, Listing(bundle, Ver($"https://cdn.example.com/{bundle}/f.ipa")) with { Description = "Filler description" });

        Assert.Equal(0, await SourcePublicationSweep.ApplyAsync(db.Db, filler.Id, _clock.GetUtcNow(), CancellationToken.None));
        Assert.Equal("Filler description", (await DisplayAsync(bundle))!.Description);

        // Blocking the provider withholds the whole display at read time; its own values are not the sweep's to drop.
        await ExecuteAsync("UPDATE Sources SET TrustState = 'Blocked' WHERE Id = @id", new { id = provider.Id });
        Assert.Equal(0, await SourcePublicationSweep.ApplyAsync(db.Db, provider.Id, _clock.GetUtcNow(), CancellationToken.None));
        Assert.Equal("Filler description", (await DisplayAsync(bundle))!.Description);
    }

    [MySqlFact]
    public async Task The_sweep_of_a_provider_granted_its_rights_drops_what_an_unpublishable_source_filled_meanwhile()
    {
        var provider = await SourceAsync(RightsState.Unknown);
        var filler = await SourceAsync(RightsState.Unknown);
        var bundle = Unique("sweepgrant");
        await ApplyAsync(provider, Listing(bundle, Ver($"https://dl.example.com/{bundle}/p.ipa")));
        // Nothing is published yet: the filler may fill the provider's gaps.
        await ApplyAsync(filler, Listing(bundle, Ver($"https://cdn.example.com/{bundle}/f.ipa")) with { Description = "Unpermitted description" });
        Assert.Equal(filler.Id, (await DisplayAsync(bundle))!.DescriptionSourceId);

        await ExecuteAsync("UPDATE Sources SET RightsState = 'Permitted' WHERE Id = @id", new { id = provider.Id });
        var revision = await RevisionAsync();
        Assert.Equal(1, await SourcePublicationSweep.ApplyAsync(db.Db, provider.Id, _clock.GetUtcNow(), CancellationToken.None));

        Assert.True(await RevisionAsync() > revision);
        var d = (await DisplayAsync(bundle))!;
        Assert.Equal((null, (long?)null, provider.Id), (d.Description, d.DescriptionSourceId, d.DisplaySourceId!.Value));
    }
}
