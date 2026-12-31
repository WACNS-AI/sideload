using System.Text.Json;
using IPAHub.Application.Ports;
using IPAHub.Application.Publication;
using IPAHub.Application.Publication.Custom;
using IPAHub.Application.Publication.Exporters;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace IPAHub.UnitTests.Exporters;

public sealed class CustomExportServiceTests : IDisposable
{
    private sealed class FakeCatalog : ICatalogReader, ICatalogState
    {
        public long Revision { get; set; } = 7;
        public int Loads;
        public int FailNext;
        public TimeSpan Delay { get; set; } = TimeSpan.Zero;
        public IReadOnlyList<ExportApp> Apps { get; set; } = ExportFixtures.Apps;

        public async Task<CatalogSnapshot> LoadSnapshotAsync(DateTimeOffset now, CancellationToken ct)
        {
            Interlocked.Increment(ref Loads);
            if (Delay > TimeSpan.Zero) await Task.Delay(Delay, ct);
            if (FailNext > 0)
            {
                FailNext--;
                throw new InvalidOperationException("database unavailable");
            }

            return new CatalogSnapshot(Revision, now, Apps, []);
        }

        public Task<(long Revision, DateTimeOffset? DirtySince)> GetAsync(CancellationToken ct) => Task.FromResult((Revision, (DateTimeOffset?)null));
        public Task MarkDirtyAsync(DateTimeOffset now, CancellationToken ct) => Task.CompletedTask;
        public Task ClearDirtyAsync(long publishedRevision, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class FakeStore : IPublicationStore
    {
        public string? Generation { get; set; } = "20261201T000000-r7-aaaaaa";
        public string? CurrentGeneration() => Generation;
        public IPublicationStaging Begin(string generation) => throw new NotSupportedException();
        public void Activate(string generation) => throw new NotSupportedException();
        public bool Exists(string generation) => generation == Generation;
        public string? ResolveCurrent(string relativePath) => throw new NotSupportedException();
        public string? Resolve(string generation, string relativePath) => throw new NotSupportedException();
        public int Prune(int keep) => throw new NotSupportedException();
        public IReadOnlyList<string> ListGenerations() => Generation is null ? [] : [Generation];
    }

    private readonly FakeCatalog _catalog = new();
    private readonly FakeStore _store = new();
    private readonly FakeTimeProvider _clock = new(ExportFixtures.Now);
    private readonly CatalogSnapshotCache _snapshots;
    private readonly CustomExportService _service;

    public CustomExportServiceTests()
    {
        _snapshots = new CatalogSnapshotCache(_catalog, _catalog, _clock, NullLogger<CatalogSnapshotCache>.Instance);
        _service = new CustomExportService(_snapshots, _store,
            [new AltStoreExporter(), new SideStoreExporter(), new LiveContainerExporter(), new FeatherExporter(), new ESignExporter(), new KSignExporter(),
                new ScarletExporter()],
            Options.Create(new PublicationOptions
            {
                BaseUrl = "https://hub.example.com/",
                RepositoryName = "IPAHub",
                RepositoryIdentifier = "com.ipahub.repo",
                IconUrl = "https://hub.example.com/icon.png",
            }),
            Options.Create(new CustomRepoOptions()), _clock, NullLogger<CustomExportService>.Instance);
    }

    public void Dispose()
    {
        _service.Dispose();
        _snapshots.Dispose();
    }

    private static CustomRepoQuery Q(string installer, string query = "")
    {
        var r = CustomRepoQueryParser.Parse(installer, Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(query));
        Assert.True(r.IsValid);
        return r.Query!;
    }

    private static JsonElement Json(CustomExport e) => ExportFixtures.Parse(e.Body);

    [Fact]
    public async Task No_publication_means_no_output_and_no_catalog_load()
    {
        _store.Generation = null;
        var e = await _service.GetAsync(Q("feather"), CancellationToken.None);
        Assert.Equal(CustomExportStatus.NoPublication, e.Status);
        Assert.Equal(0, _catalog.Loads);
    }

    [Fact]
    public async Task Filters_apply_and_the_document_names_the_custom_url()
    {
        var e = await _service.GetAsync(Q("feather", "categories=games,emulators&limit=1000"), CancellationToken.None);
        Assert.Equal(CustomExportStatus.Ok, e.Status);
        var root = Json(e);
        Assert.Equal(["Delta", "Pixel Quest"], root.GetProperty("apps").EnumerateArray().Select(a => a.GetProperty("name").GetString()).ToList());
        Assert.Equal("https://hub.example.com/custom/feather/categories=emulators,games_limit=1000.json", root.GetProperty("sourceURL").GetString());
        Assert.StartsWith("com.ipahub.repo.custom.feather.", root.GetProperty("identifier").GetString(), StringComparison.Ordinal);
        Assert.Equal("IPAHub (custom)", root.GetProperty("name").GetString());
        Assert.Equal(2, e.Entries);
    }

    /// <summary>An exporter without the counting capability: it writes every listing it is given.</summary>
    private sealed class PlainExporter : ICatalogExporter
    {
        public string Key => "scarlet";
        public string AdapterVersion => "plain/1";

        public void Write(Stream output, IReadOnlyList<ExportApp> apps, RepositoryIdentity identity, CatalogSnapshot snapshot)
        {
            using var w = new Utf8JsonWriter(output);
            w.WriteStartArray();
            foreach (var app in apps) w.WriteStringValue(app.BundleId);
            w.WriteEndArray();
        }
    }

    [Theory]
    [InlineData("altstore", 4)] // one entry per bundle ID: the two YouTube variants become one
    [InlineData("sidestore", 4)]
    [InlineData("livecontainer", 5)]
    [InlineData("feather", 5)]
    [InlineData("ksign", 5)]
    [InlineData("esign", 5)]
    public async Task Entries_is_the_number_of_entries_written_not_the_listings_selected(string installer, int expected)
    {
        var e = await _service.GetAsync(Q(installer), CancellationToken.None);
        Assert.Equal(CustomExportStatus.Ok, e.Status);
        Assert.Equal(expected, e.Entries);
        Assert.Equal(e.Entries, Json(e).GetProperty("apps").GetArrayLength());
    }

    [Fact]
    public async Task Entries_follows_the_filter_and_the_exporters_own_rules_together()
    {
        // Both YouTube variants pass the category filter; AltStore keeps the more recently updated one.
        var alt = await _service.GetAsync(Q("altstore", "categories=apps"), CancellationToken.None);
        Assert.Equal(1, alt.Entries);
        Assert.Equal(1, Json(alt).GetProperty("apps").GetArrayLength());
        var live = await _service.GetAsync(Q("livecontainer", "categories=apps"), CancellationToken.None);
        Assert.Equal(2, live.Entries);
        Assert.Equal(2, Json(live).GetProperty("apps").GetArrayLength());

        // A filter that selects nothing writes an empty feed and says so.
        var none = await _service.GetAsync(Q("altstore", "sources=999"), CancellationToken.None);
        Assert.Equal(0, none.Entries);
        Assert.Equal(0, Json(none).GetProperty("apps").GetArrayLength());

        // Scarlet groups its entries by section: the count is the sum over its arrays.
        var scarlet = await _service.GetAsync(Q("scarlet"), CancellationToken.None);
        Assert.Equal(5, scarlet.Entries);
        Assert.Equal(5, Json(scarlet).EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.Array).Sum(p => p.Value.GetArrayLength()));
    }

    [Fact]
    public async Task An_undated_listing_is_dropped_only_where_dates_are_required_and_is_not_counted_there()
    {
        _catalog.Apps =
        [
            .. ExportFixtures.Apps,
            new ExportApp
            {
                ApplicationId = 9,
                VariantId = 90,
                Name = "Undated",
                BundleId = "com.example.undated",
                IconUrl = "https://cdn.example.com/undated.png",
                Category = IPAHub.Domain.AppCategory.Utilities,
                SourceIds = [1],
                UpdatedAt = ExportFixtures.Now.AddDays(-3),
                Versions = [new ExportVersion(900, "1.0", null, null, "https://dl.example.com/undated.ipa", null, null, null, null, 1)],
            },
        ];

        var alt = await _service.GetAsync(Q("altstore"), CancellationToken.None);
        Assert.Equal(4, alt.Entries);
        Assert.DoesNotContain(Json(alt).GetProperty("apps").EnumerateArray(), a => a.GetProperty("bundleIdentifier").GetString() == "com.example.undated");
        var feather = await _service.GetAsync(Q("feather"), CancellationToken.None);
        Assert.Equal(6, feather.Entries);
        Assert.Equal(6, Json(feather).GetProperty("apps").GetArrayLength());
    }

    [Fact]
    public async Task Counting_does_not_change_a_byte_of_the_output_or_the_etag()
    {
        // The body is what the exporter's sourceURL overload has always written for this URL and identity, and the ETag
        // is still derived from generation, canonical query and content only.
        foreach (var (installer, exporter) in new (string, ISourceUrlExporter)[]
                 {
                     ("altstore", new AltStoreExporter()), ("sidestore", new SideStoreExporter()), ("livecontainer", new LiveContainerExporter()),
                     ("feather", new FeatherExporter()), ("ksign", new KSignExporter()),
                 })
        {
            var query = Q(installer, "categories=apps,games");
            var e = await _service.GetAsync(query, CancellationToken.None);
            var snapshot = new CatalogSnapshot(7, ExportFixtures.Now, ExportFixtures.Apps, []);
            using var expected = new MemoryStream();
            exporter.Write(expected, query.ToFilter().Apply(snapshot), _service.Identity(query), snapshot, _service.SourceUrl(query));
            Assert.Equal(expected.ToArray(), e.Body);

            var contentHash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(e.Body));
            var tag = System.Security.Cryptography.SHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(_store.Generation + "\n" + query.CacheKey + "\n" + contentHash));
            Assert.Equal("\"" + Convert.ToHexStringLower(tag)[..32] + "\"", e.ETag);
        }
    }

    [Fact]
    public async Task An_exporter_that_cannot_count_reports_the_listings_it_was_given()
    {
        using var snapshots = new CatalogSnapshotCache(_catalog, _catalog, _clock, NullLogger<CatalogSnapshotCache>.Instance);
        using var service = new CustomExportService(snapshots, _store, [new PlainExporter()],
            Options.Create(new PublicationOptions { BaseUrl = "https://hub.example.com/", RepositoryName = "IPAHub", RepositoryIdentifier = "com.ipahub.repo" }),
            Options.Create(new CustomRepoOptions()), _clock, NullLogger<CustomExportService>.Instance);
        var e = await service.GetAsync(Q("scarlet"), CancellationToken.None);
        Assert.Equal(5, e.Entries);
        Assert.Equal(5, Json(e).GetArrayLength());
    }

    [Fact]
    public async Task Limit_caps_the_listings_most_recent_first()
    {
        var e = await _service.GetAsync(Q("livecontainer", "limit=2"), CancellationToken.None);
        var names = Json(e).GetProperty("apps").EnumerateArray().Select(a => a.GetProperty("name").GetString()).ToList();
        Assert.Equal(["YouTube (uYou+)", "Delta"], names); // the two most recently updated, newest first

        var byName = await _service.GetAsync(Q("livecontainer", "limit=2&sort=name"), CancellationToken.None);
        Assert.Equal(["Delta", "YouTube (uYou+)"], Json(byName).GetProperty("apps").EnumerateArray().Select(a => a.GetProperty("name").GetString()));
    }

    [Fact]
    public async Task Verified_min_score_and_sources_filters_apply()
    {
        Assert.Single(Json(await _service.GetAsync(Q("ksign", "verified=true"), CancellationToken.None)).GetProperty("apps").EnumerateArray());
        var scored = Json(await _service.GetAsync(Q("ksign", "minScore=70"), CancellationToken.None)).GetProperty("apps").EnumerateArray()
            .Select(a => a.GetProperty("name").GetString()).ToList();
        Assert.Equal(["Delta", "YouTube"], scored);
        var fromTwo = Json(await _service.GetAsync(Q("ksign", "sources=2"), CancellationToken.None)).GetProperty("apps").EnumerateArray()
            .Select(a => a.GetProperty("name").GetString()).ToList();
        // Pixel Quest is listed by sources 1 and 2, but its only published link is source 1's: it is not served from 2.
        Assert.Equal(["YouTube (uYou+)", "No Icon Tool"], fromTwo);
    }

    [Fact]
    public async Task Updated_within_is_relative_to_the_build_time_not_the_snapshot_time()
    {
        var recent = await _service.GetAsync(Q("esign", "updatedWithin=7"), CancellationToken.None);
        Assert.Equal(["YouTube (uYou+)"], Json(recent).GetProperty("apps").EnumerateArray().Select(a => a.GetProperty("name").GetString()).ToList());

        // Thirty days later, same catalog revision and a new publication: the snapshot is reused, the window moves.
        _clock.Advance(TimeSpan.FromDays(30));
        _store.Generation = "20261231T000000-r7-bbbbbb";
        var later = await _service.GetAsync(Q("esign", "updatedWithin=7"), CancellationToken.None);
        Assert.Equal(0, Json(later).GetProperty("apps").GetArrayLength());
        Assert.Equal(1, _catalog.Loads);
    }

    [Fact]
    public async Task Output_is_cached_per_generation_and_canonical_query()
    {
        var a = await _service.GetAsync(Q("feather", "categories=games,apps"), CancellationToken.None);
        var b = await _service.GetAsync(Q("Feather", "categories=apps,games&limit=1000&verified=false"), CancellationToken.None);
        Assert.Same(a, b);
        Assert.Equal(1, _service.Builds);

        var other = await _service.GetAsync(Q("feather", "categories=games"), CancellationToken.None);
        Assert.NotEqual(a.ETag, other.ETag);
        Assert.Equal(2, _service.Builds);

        _store.Generation = "20261202T000000-r7-cccccc";
        var next = await _service.GetAsync(Q("feather", "categories=games,apps"), CancellationToken.None);
        Assert.NotSame(a, next);
        Assert.NotEqual(a.ETag, next.ETag); // the generation is part of the ETag
        Assert.Equal(a.Body, next.Body); // same revision, same content
        Assert.Equal(3, _service.Builds);
        Assert.Equal(1, _catalog.Loads);
    }

    [Fact]
    public async Task Snapshot_is_loaded_once_per_revision_even_under_concurrency()
    {
        _catalog.Delay = TimeSpan.FromMilliseconds(50);
        var queries = new[] { "", "limit=1", "limit=2", "categories=games", "verified=true", "minScore=10", "sources=1", "updatedWithin=30" };
        var tasks = queries.SelectMany(q => new[] { "feather", "esign", "scarlet" }.Select(i => _service.GetAsync(Q(i, q), CancellationToken.None))).ToList();
        await Task.WhenAll(tasks);
        Assert.Equal(1, _catalog.Loads);
        Assert.Equal(7, _snapshots.CachedRevision);

        _catalog.Revision = 8;
        _store.Generation = "20261201T010000-r8-dddddd";
        await Task.WhenAll(Enumerable.Range(1, 10).Select(i => _service.GetAsync(Q("feather", $"limit={i}"), CancellationToken.None)));
        Assert.Equal(2, _catalog.Loads);
        Assert.Equal(8, _snapshots.CachedRevision);
    }

    [Fact]
    public async Task A_failed_snapshot_load_is_not_cached()
    {
        _catalog.FailNext = 1;
        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.GetAsync(Q("feather"), CancellationToken.None));
        Assert.Equal(0, _service.Builds);
        var ok = await _service.GetAsync(Q("feather"), CancellationToken.None);
        Assert.Equal(CustomExportStatus.Ok, ok.Status);
        Assert.Equal(2, _catalog.Loads);
    }

    [Fact]
    public async Task Etag_is_strong_and_stable_for_the_same_content()
    {
        var a = await _service.GetAsync(Q("scarlet", "limit=3"), CancellationToken.None);
        Assert.Matches("^\"[0-9a-f]{32}\"$", a.ETag);
        using var fresh = new CustomExportService(_snapshots, _store, [new ScarletExporter()],
            Options.Create(new PublicationOptions { BaseUrl = "https://hub.example.com", RepositoryName = "IPAHub", RepositoryIdentifier = "com.ipahub.repo",
                IconUrl = "https://hub.example.com/icon.png" }),
            Options.Create(new CustomRepoOptions()), _clock, NullLogger<CustomExportService>.Instance);
        var b = await fresh.GetAsync(Q("scarlet", "limit=3"), CancellationToken.None);
        Assert.Equal(a.ETag, b.ETag);
        Assert.Equal(a.Body, b.Body);
    }

    [Fact]
    public async Task Every_installer_builds_valid_json()
    {
        foreach (var installer in IPAHub.Contracts.InstallerKeys.All)
        {
            var e = await _service.GetAsync(Q(installer), CancellationToken.None);
            Assert.Equal(JsonValueKind.Object, Json(e).ValueKind);
        }
    }

    /// <summary>AltStore's and SideStore's URL.normalized(): host and path, lowercased, without scheme, query or fragment.</summary>
    private static string AltStoreSourceId(string url)
    {
        var u = new Uri(url);
        return (u.Host + Uri.UnescapeDataString(u.AbsolutePath)).TrimEnd('/').ToLowerInvariant();
    }

    [Theory]
    [InlineData("altstore")]
    [InlineData("sidestore")]
    public async Task Custom_sources_with_different_filters_keep_distinct_identities_in_altstore_and_sidestore(string installer)
    {
        // Review finding: every custom URL was {base}/custom/{installer}.json?{query}; both apps drop the query when they
        // derive a source's identity, so a second custom repository collided with the first.
        var queries = new[] { "", "categories=games", "categories=apps", "categories=apps,games", "limit=5", "minScore=72.5", "sources=1,2",
            "updatedWithin=30", "verified=true", "categories=developer-tools&limit=3&minScore=10&sources=3&updatedWithin=7&verified=true" };
        var ids = new List<string>();
        foreach (var q in queries)
        {
            var root = Json(await _service.GetAsync(Q(installer, q), CancellationToken.None));
            var sourceUrl = root.GetProperty("sourceURL").GetString()!;
            Assert.DoesNotContain('?', sourceUrl);
            ids.Add(AltStoreSourceId(sourceUrl));

            // The URL written into the document serves the same filter.
            var segment = new Uri(sourceUrl).AbsolutePath.Split('/')[^1];
            var reparsed = CustomRepoQueryParser.ParsePath(installer, Uri.UnescapeDataString(segment[..^".json".Length]));
            Assert.True(reparsed.IsValid);
            Assert.Equal(Q(installer, q).CacheKey, reparsed.Query!.CacheKey);
        }

        Assert.Equal(ids.Count, ids.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public async Task Output_cache_is_bounded_by_size()
    {
        using var tiny = new CustomExportService(_snapshots, _store, [new ScarletExporter()],
            Options.Create(new PublicationOptions { BaseUrl = "https://hub.example.com" }),
            Options.Create(new CustomRepoOptions { CacheSizeLimitBytes = 100 }), _clock, NullLogger<CustomExportService>.Instance);
        var a = await tiny.GetAsync(Q("scarlet"), CancellationToken.None);
        var b = await tiny.GetAsync(Q("scarlet"), CancellationToken.None);
        Assert.True(a.Body.Length > 100);
        Assert.Equal(2, tiny.Builds); // too large to cache: rebuilt, still served
        Assert.Equal(a.ETag, b.ETag);
        Assert.Equal(1, _catalog.Loads); // the snapshot is still shared
        Assert.Equal(TimeSpan.FromSeconds(300), _service.MaxAge);
    }
}
