using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using IPAHub.Application.Ports;
using IPAHub.Application.Publication;
using IPAHub.Application.Publication.Custom;
using IPAHub.Application.Publication.Exporters;
using IPAHub.Domain;
using IPAHub.Infrastructure.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace IPAHub.UnitTests.Exporters.Custom;

/// <summary>
/// Custom repositories follow the published generation, not the live catalog (review finding: they were built from the
/// live catalog while labelled with the published X-Generation, so unpublished changes leaked and rollbacks were ignored).
/// </summary>
public sealed class PublishedSnapshotTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ipahub-ps-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly FakeTimeProvider _clock = new(ExportFixtures.Now);
    private readonly FilePublicationStore _store;
    private readonly LiveCatalog _live = new();

    private sealed class LiveCatalog : ICatalogReader, ICatalogState
    {
        public long Revision { get; set; } = 100;
        public IReadOnlyList<ExportApp> Apps { get; set; } = [];
        public int Loads;

        public Task<CatalogSnapshot> LoadSnapshotAsync(DateTimeOffset now, CancellationToken ct)
        {
            Loads++;
            return Task.FromResult(new CatalogSnapshot(Revision, now, Apps, []));
        }

        public Task<(long Revision, DateTimeOffset? DirtySince)> GetAsync(CancellationToken ct) => Task.FromResult((Revision, (DateTimeOffset?)null));
        public Task MarkDirtyAsync(DateTimeOffset now, CancellationToken ct) => Task.CompletedTask;
        public Task ClearDirtyAsync(long publishedRevision, CancellationToken ct) => Task.CompletedTask;
    }

    public PublishedSnapshotTests()
    {
        _store = new FilePublicationStore(Options.Create(new StorageOptions { Root = _root }), _clock);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private static ExportApp App(long id, string name, DateTimeOffset? released = null)
    {
        var date = released ?? ExportFixtures.Now.AddDays(-1);
        return new ExportApp
        {
            ApplicationId = id,
            VariantId = id,
            Name = name,
            BundleId = "com.example." + id,
            Category = AppCategory.Games,
            Versions = [new ExportVersion(id * 10, "1.0", null, date, $"https://dl.example.com/{id}.ipa", 1000, null, null, null, 1)],
            UpdatedAt = date,
        };
    }

    /// <summary>Publishes a generation that stores its snapshot, as PublicationService does once it calls
    /// <see cref="PublishedCatalogSnapshot.WriteTo"/>.</summary>
    private void Publish(string generation, CatalogSnapshot snapshot, bool storeSnapshot = true)
    {
        using var staging = _store.Begin(generation);
        staging.WriteFile("repo.json", s => s.Write("{}"u8));
        if (storeSnapshot) PublishedCatalogSnapshot.WriteTo(staging, snapshot);
        staging.Seal();
        _store.Activate(generation);
    }

    private (CustomExportService Service, CatalogSnapshotCache Cache) Service()
    {
        var cache = new CatalogSnapshotCache(_live, _live, _clock, NullLogger<CatalogSnapshotCache>.Instance,
            new FilePublishedSnapshotSource(_store, NullLogger<FilePublishedSnapshotSource>.Instance));
        var service = new CustomExportService(cache, _store, [new AltStoreExporter(), new ScarletExporter()],
            Options.Create(new PublicationOptions { BaseUrl = "https://hub.example.com" }), Options.Create(new CustomRepoOptions()), _clock,
            NullLogger<CustomExportService>.Instance);
        return (service, cache);
    }

    /// <summary>Opens the stored snapshot file like the host's PublishedSnapshotFiles, counting opens.</summary>
    private sealed class Files(FilePublicationStore store) : IPublishedSnapshotFiles
    {
        public int Opens;
        public int Attempts;
        public Action<string>? BeforeOpen { get; set; }
        /// <summary>Replaces an open: returns the stream to use (null for the real file) or throws.</summary>
        public Func<string, Stream?>? Substitute { get; set; }

        public Stream? Open(string generation)
        {
            Interlocked.Increment(ref Attempts);
            BeforeOpen?.Invoke(generation);
            if (Substitute?.Invoke(generation) is { } substitute) return substitute;
            var path = store.Resolve(generation, PublishedCatalogSnapshot.RelativePath);
            if (path is null) return null;
            Interlocked.Increment(ref Opens);
            return File.OpenRead(path);
        }
    }

    private (CustomExportService Service, CatalogSnapshotCache Cache, Files Files) StreamingService(int maxHeldListings)
    {
        var files = new Files(_store);
        var cache = new CatalogSnapshotCache(_live, _live, _clock, NullLogger<CatalogSnapshotCache>.Instance, null, files, maxHeldListings);
        var service = new CustomExportService(cache, _store, [new AltStoreExporter(), new ScarletExporter()],
            Options.Create(new PublicationOptions { BaseUrl = "https://hub.example.com" }), Options.Create(new CustomRepoOptions()), _clock,
            NullLogger<CustomExportService>.Instance);
        return (service, cache, files);
    }

    private static CustomRepoQuery Q(string installer, string query = "") =>
        CustomRepoQueryParser.Parse(installer, Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(query)).Query!;

    private static List<string?> Names(CustomExport e) =>
        ExportFixtures.Parse(e.Body).GetProperty("apps").EnumerateArray().Select(a => a.GetProperty("name").GetString()).ToList();

    [Fact]
    public async Task The_snapshot_round_trips_without_losing_what_custom_filters_need()
    {
        var original = ExportFixtures.Snapshot() with
        {
            Sources = [new ExportSource(3, "Src", "https://src.example.com/a.json", SourceFormat.AltStore, SourceStatus.Active, TrustState.PublisherVerified,
                ExportFixtures.Now, 4, 87.5)],
        };
        using var ms = new MemoryStream();
        PublishedCatalogSnapshot.Write(ms, original);
        Assert.Contains("\"Category\":\"Emulators\"", Encoding.UTF8.GetString(ms.ToArray()), StringComparison.Ordinal); // enums as names
        ms.Position = 0;
        var copy = await PublishedCatalogSnapshot.ReadAsync(ms, CancellationToken.None);

        Assert.Equal(original.CatalogRevision, copy.CatalogRevision);
        Assert.Equal(original.GeneratedAt, copy.GeneratedAt);
        Assert.Equal(original.Sources, copy.Sources);
        Assert.Equal(original.Apps.Count, copy.Apps.Count);
        foreach (var (a, b) in original.Apps.Zip(copy.Apps))
        {
            Assert.Equal(a with { Versions = [], Tags = [], Screenshots = [], SourceIds = [] }, b with { Versions = [], Tags = [], Screenshots = [], SourceIds = [] });
            Assert.Equal(a.Versions, b.Versions);
            Assert.Equal(a.Tags, b.Tags);
            Assert.Equal(a.Screenshots, b.Screenshots);
            Assert.Equal(a.SourceIds, b.SourceIds);
            Assert.Equal(a.ListingId, b.ListingId);
        }

        // Every installer format writes the same bytes from the copy as from the original.
        foreach (var exporter in new ICatalogExporter[] { new AltStoreExporter(), new ESignExporter(), new ScarletExporter() })
            Assert.Equal(ExportFixtures.Export(exporter, original.Apps), ExportFixtures.Export(exporter, copy.Apps));
    }

    [Fact]
    public async Task Something_else_is_not_read_as_a_snapshot()
    {
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            PublishedCatalogSnapshot.ReadAsync(new MemoryStream("{\"Format\":\"other/1\",\"Snapshot\":null}"u8.ToArray()), CancellationToken.None));
        await Assert.ThrowsAnyAsync<JsonException>(() => PublishedCatalogSnapshot.ReadAsync(new MemoryStream("[]"u8.ToArray()), CancellationToken.None));
    }

    [Fact]
    public async Task Custom_output_follows_the_published_generation_not_unpublished_changes_and_follows_rollbacks()
    {
        Publish("g1", new CatalogSnapshot(5, ExportFixtures.Now, [App(1, "Good")], []));
        _clock.Advance(TimeSpan.FromMinutes(1));
        Publish("g2", new CatalogSnapshot(6, _clock.GetUtcNow(), [App(1, "Good"), App(2, "Bad")], []));
        _live.Apps = [App(1, "Good"), App(2, "Bad"), App(3, "Unpublished")]; // catalog moved on, not yet published
        _live.Revision = 7;
        var (service, cache) = Service();
        using var _ = service;
        using var __ = cache;

        var current = await service.GetAsync(Q("altstore"), CancellationToken.None);
        Assert.Equal("g2", current.Generation);
        Assert.Equal(["Bad", "Good"], Names(current));
        Assert.Equal(0, _live.Loads); // the live catalog is not read at all

        _store.Activate("g1"); // operator rolls back to escape "Bad"
        var rolledBack = await service.GetAsync(Q("altstore"), CancellationToken.None);
        Assert.Equal("g1", rolledBack.Generation);
        Assert.Equal(["Good"], Names(rolledBack));
        Assert.Equal(0, _live.Loads);
        Assert.Equal(2, cache.PublishedLoads);
    }

    [Fact]
    public async Task Updated_within_is_relative_to_the_publication_like_the_static_files()
    {
        var published = ExportFixtures.Now;
        Publish("g1", new CatalogSnapshot(5, published, [App(1, "Fresh", published.AddDays(-2)), App(2, "Old", published.AddDays(-20))], []));
        var (service, cache) = Service();
        using var _ = service;
        using var __ = cache;

        _clock.Advance(TimeSpan.FromDays(6)); // a build days later still answers for the publication time
        var e = await service.GetAsync(Q("altstore", "updatedWithin=7"), CancellationToken.None);
        Assert.Equal(["Fresh"], Names(e));
        Assert.Equal(1, e.Entries);
        Assert.Equal(published, e.BuiltAt);
    }

    [Fact]
    public async Task A_generation_without_a_stored_snapshot_falls_back_to_the_live_catalog()
    {
        Publish("legacy", new CatalogSnapshot(5, ExportFixtures.Now, [App(1, "Published")], []), storeSnapshot: false);
        _live.Apps = [App(1, "Published"), App(2, "Live")];
        var (service, cache) = Service();
        using var _ = service;
        using var __ = cache;

        var e = await service.GetAsync(Q("altstore"), CancellationToken.None);
        Assert.Equal(["Live", "Published"], Names(e));
        Assert.Equal(1, _live.Loads);

        // The next generation stores its snapshot: output follows it and the live snapshot is released.
        _clock.Advance(TimeSpan.FromMinutes(1));
        Publish("g2", new CatalogSnapshot(6, _clock.GetUtcNow(), [App(1, "Published")], []));
        var next = await service.GetAsync(Q("altstore"), CancellationToken.None);
        Assert.Equal(["Published"], Names(next));
        Assert.Null(cache.CachedRevision);
        Assert.Equal(1, _live.Loads);
    }

    [Fact]
    public void The_snapshot_is_written_one_listing_per_line_after_a_header()
    {
        using var ms = new MemoryStream();
        PublishedCatalogSnapshot.Write(ms, ExportFixtures.Snapshot());
        var lines = Encoding.UTF8.GetString(ms.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(ExportFixtures.Apps.Count + 1, lines.Length);
        var header = JsonNode.Parse(lines[0])!;
        Assert.Equal(PublishedCatalogSnapshot.Format, header["Format"]!.GetValue<string>());
        Assert.Equal(ExportFixtures.Apps.Count, header["Listings"]!.GetValue<int>());
        Assert.All(lines.Skip(1), l => Assert.NotNull(JsonNode.Parse(l)!["App"]));
    }

    [Fact]
    public async Task A_format_1_document_from_an_older_generation_is_still_read()
    {
        using var ms = new MemoryStream();
        PublishedCatalogSnapshot.Write(ms, ExportFixtures.Snapshot());
        var lines = Encoding.UTF8.GetString(ms.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonNode.Parse(l)!).ToList();
        var v1 = new JsonObject
        {
            ["Format"] = PublishedCatalogSnapshot.FormatV1,
            ["Snapshot"] = new JsonObject
            {
                ["CatalogRevision"] = lines[0]["CatalogRevision"]!.DeepClone(),
                ["GeneratedAt"] = lines[0]["GeneratedAt"]!.DeepClone(),
                ["Apps"] = new JsonArray(lines.Skip(1).Select(l => l["App"]!.DeepClone()).ToArray()),
                ["Sources"] = new JsonArray(),
            },
        };

        var copy = await PublishedCatalogSnapshot.ReadAsync(new MemoryStream(Encoding.UTF8.GetBytes(v1.ToJsonString())), CancellationToken.None);
        Assert.Equal(7, copy.CatalogRevision);
        Assert.Equal(ExportFixtures.Apps.Select(a => a.ListingId), copy.Apps.Select(a => a.ListingId));

        await using var reader = await PublishedCatalogSnapshot.OpenAsync(new MemoryStream(Encoding.UTF8.GetBytes(v1.ToJsonString())), CancellationToken.None);
        Assert.False(reader.Streams); // read whole, so never re-read per build
    }

    [Fact]
    public async Task A_truncated_or_altered_snapshot_is_rejected()
    {
        using var ms = new MemoryStream();
        PublishedCatalogSnapshot.Write(ms, ExportFixtures.Snapshot());
        var lines = Encoding.UTF8.GetString(ms.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);

        var truncated = string.Join('\n', lines[..^1]);
        await Assert.ThrowsAsync<InvalidDataException>(() => PublishedCatalogSnapshot.ReadAsync(new MemoryStream(Encoding.UTF8.GetBytes(truncated)), CancellationToken.None));

        var extra = string.Join('\n', lines.Append(lines[1]));
        await Assert.ThrowsAsync<InvalidDataException>(() => PublishedCatalogSnapshot.ReadAsync(new MemoryStream(Encoding.UTF8.GetBytes(extra)), CancellationToken.None));

        var twoHeaders = string.Join('\n', lines.Prepend(lines[0]));
        await Assert.ThrowsAsync<InvalidDataException>(() => PublishedCatalogSnapshot.ReadAsync(new MemoryStream(Encoding.UTF8.GetBytes(twoHeaders)), CancellationToken.None));

        await Assert.ThrowsAsync<InvalidDataException>(() => PublishedCatalogSnapshot.ReadAsync(new MemoryStream(), CancellationToken.None));
    }

    [Fact]
    public async Task A_catalog_larger_than_the_budget_is_streamed_per_build_not_held()
    {
        // Review finding: the builder deserialized and pinned a whole extra catalog per generation.
        var apps = Enumerable.Range(1, 40).Select(i => App(i, $"App {i:00}", ExportFixtures.Now.AddHours(-i))).ToList();
        Publish("g1", new CatalogSnapshot(5, ExportFixtures.Now, apps, []));
        var (service, cache, files) = StreamingService(maxHeldListings: 10);
        using var _ = service;
        using var __ = cache;

        var top = await service.GetAsync(Q("altstore", "limit=3"), CancellationToken.None);
        Assert.Equal(["App 01", "App 02", "App 03"], Names(top));
        var all = await service.GetAsync(Q("scarlet"), CancellationToken.None);
        Assert.Equal(40, all.Entries);
        Assert.Equal(0, cache.HeldPublishedListings);
        Assert.Equal(2, cache.StreamedReads);
        Assert.Equal(1, cache.PublishedLoads);
        Assert.Equal(4, files.Opens); // the header and the index once, then one read per build
        Assert.Equal(3 + 40, cache.ListingsReadFromFile); // only the listings each output holds
        Assert.Equal(0, _live.Loads);

        // The same filters on a held catalog give the same bytes.
        var (heldService, heldCache, _) = StreamingService(maxHeldListings: 1000);
        using var ___ = heldService;
        using var ____ = heldCache;
        Assert.Equal(top.Body, (await heldService.GetAsync(Q("altstore", "limit=3"), CancellationToken.None)).Body);
        Assert.Equal(all.Body, (await heldService.GetAsync(Q("scarlet"), CancellationToken.None)).Body);
        Assert.Equal(40, heldCache.HeldPublishedListings);
        Assert.Equal(0, heldCache.StreamedReads);
    }

    [Fact]
    public async Task The_previous_generation_is_released_before_the_next_one_is_read()
    {
        Publish("g1", new CatalogSnapshot(5, ExportFixtures.Now, [App(1, "One")], []));
        var (service, cache, files) = StreamingService(maxHeldListings: 1000);
        using var _ = service;
        using var __ = cache;
        var previous = await HeldSnapshotAsync(cache, "g1");

        _clock.Advance(TimeSpan.FromMinutes(1));
        Publish("g2", new CatalogSnapshot(6, _clock.GetUtcNow(), [App(1, "One"), App(2, "Two")], []));
        bool? previousAliveDuringLoad = null;
        files.BeforeOpen = g =>
        {
            if (g != "g2") return;
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            previousAliveDuringLoad = previous.IsAlive;
        };

        var next = await service.GetAsync(Q("altstore"), CancellationToken.None);
        Assert.Equal(["One", "Two"], Names(next));
        Assert.Equal(false, previousAliveDuringLoad);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<WeakReference> HeldSnapshotAsync(CatalogSnapshotCache cache, string generation)
    {
        var lease = await cache.GetForGenerationAsync(generation, CancellationToken.None);
        Assert.False(lease.Streamed);
        return new WeakReference(lease.Snapshot);
    }

    [Theory]
    [InlineData(1000)] // held: the whole file is read up front
    [InlineData(0)] // indexed: the whole file is scanned up front too
    public async Task An_unreadable_stored_snapshot_falls_back_to_the_live_catalog(int maxHeldListings)
    {
        using (var staging = _store.Begin("broken"))
        {
            staging.WriteFile("repo.json", s => s.Write("{}"u8));
            staging.WriteFile(PublishedCatalogSnapshot.RelativePath, s => s.Write("{\"Format\":\"ipahub-catalog-snapshot/2\",\"CatalogRevision\":1,\"GeneratedAt\":\"2026-12-01T00:00:00+00:00\",\"Listings\":2}\n"u8));
            staging.Seal();
        }

        _store.Activate("broken");
        _live.Apps = [App(1, "Live")];
        var (service, cache, _) = StreamingService(maxHeldListings);
        using var _s = service;
        using var _c = cache;
        Assert.Equal(["Live"], Names(await service.GetAsync(Q("altstore"), CancellationToken.None)));
        Assert.Equal(["Live"], Names(await service.GetAsync(Q("altstore", "limit=5"), CancellationToken.None)));
        Assert.Equal(1, _live.Loads);
        Assert.True(cache.StreamedReads <= 1); // a broken file is not re-read on every build
    }

    /// <summary>Publishes <paramref name="count"/> listings as generation <paramref name="generation"/>.</summary>
    private List<ExportApp> PublishMany(string generation, int count, string prefix = "App")
    {
        var apps = Enumerable.Range(1, count).Select(i => App(i, $"{prefix} {i:000}", ExportFixtures.Now.AddHours(-i))).ToList();
        Publish(generation, new CatalogSnapshot(5, _clock.GetUtcNow(), apps, []));
        return apps;
    }

    private static Stream Damaged() => new MemoryStream("not a snapshot line\n"u8.ToArray());

    [Fact]
    public async Task A_cache_miss_on_an_indexed_catalog_parses_only_the_listings_it_outputs()
    {
        // Review finding: every distinct filter above the hold threshold re-parsed the whole stored catalog.
        PublishMany("g1", 300);
        var (service, cache, files) = StreamingService(maxHeldListings: 10);
        using var _ = service;
        using var __ = cache;
        var (heldService, heldCache, _) = StreamingService(maxHeldListings: 1000);
        using var ___ = heldService;
        using var ____ = heldCache;

        var reads = 0L;
        foreach (var q in new[] { "limit=1", "limit=5", "limit=7&updatedWithin=2", "minScore=1&limit=1000", "categories=apps", "sources=1&limit=20" })
        {
            var indexed = await service.GetAsync(Q("altstore", q), CancellationToken.None);
            Assert.Equal((await heldService.GetAsync(Q("altstore", q), CancellationToken.None)).Body, indexed.Body);
            Assert.Equal(reads + indexed.Entries, cache.ListingsReadFromFile);
            reads = cache.ListingsReadFromFile;
        }

        Assert.Equal(1, cache.PublishedLoads); // the file is scanned once per generation, not per build
        Assert.Equal(0, cache.HeldPublishedListings);
        Assert.Equal(0, _live.Loads);
    }

    /// <summary>
    /// Merge finding: the index judged the source allowlist on the listing-level source list and ranked by the release
    /// date alone, while <see cref="ExportFilter.Apply"/> keeps only the versions linked from allowed sources, judges a
    /// trimmed listing on its remaining versions and dates undated builds by their first sighting. Both paths must give
    /// the same bytes, and the indexed one still reads only the listings it keeps.
    /// </summary>
    [Fact]
    public async Task The_indexed_and_held_paths_apply_the_same_source_allowlist_and_recency()
    {
        var now = _clock.GetUtcNow();
        ExportVersion V(long id, string version, long source, DateTimeOffset? released, DateTimeOffset? firstSeen = null) =>
            new(id, version, null, released, $"https://dl{source}.example.com/{id}.ipa", 1000, null, null, null, source, firstSeen);
        ExportApp Listing(long id, string name, params ExportVersion[] versions) => new()
        {
            ApplicationId = id,
            VariantId = id,
            Name = name,
            BundleId = "com.example.mix" + id,
            Category = AppCategory.Games,
            Versions = versions,
            // Deliberately not the version sources: the allowlist is judged on each version's link.
            SourceIds = [99],
            UpdatedAt = versions.Max(v => v.KnownDate) ?? now.AddDays(-30),
        };

        var apps = new List<ExportApp>();
        for (var i = 0; i < 6; i++)
        {
            var b = i * 10L;
            // Newest build from source 2, an older one from source 1: under "sources=1" it ranks by the older date.
            apps.Add(Listing(b + 1, $"Mixed {i}", V(b * 10 + 1, "2.0", 2, now.AddHours(-1 - i)), V(b * 10 + 2, "1.0", 1, now.AddDays(-4 - i))));
            // Only source 1, dated.
            apps.Add(Listing(b + 2, $"One {i}", V(b * 10 + 3, "1.0", 1, now.AddDays(-1 - i))));
            // Only source 1, undated but first seen: dated by its first sighting.
            apps.Add(Listing(b + 3, $"Seen {i}", V(b * 10 + 4, "1.0", 1, null, now.AddHours(-12 - i))));
            // Only source 2.
            apps.Add(Listing(b + 4, $"Two {i}", V(b * 10 + 5, "1.0", 2, now.AddDays(-2 - i))));
            // Source 2 dated, source 1 with no known date at all: trimmed to unknown recency under "sources=1".
            apps.Add(Listing(b + 5, $"Unknown {i}", V(b * 10 + 6, "3.0", 2, now.AddHours(-2 - i)), V(b * 10 + 7, "2.0", 1, null)));
        }

        Publish("g1", new CatalogSnapshot(5, now, apps, []));
        var (service, cache, _) = StreamingService(maxHeldListings: 10);
        using var _s = service;
        using var _c = cache;
        var (heldService, heldCache, _) = StreamingService(maxHeldListings: 1000);
        using var _hs = heldService;
        using var _hc = heldCache;

        foreach (var installer in new[] { "altstore", "scarlet" })
        foreach (var q in new[]
                 {
                     "sources=1&limit=5", "sources=1&limit=12", "sources=1&updatedWithin=3", "sources=1", "sources=2&limit=3",
                     "sources=1,2&limit=4", "limit=4", "updatedWithin=1", "sources=1&updatedWithin=5&limit=3",
                 })
        {
            var reads = cache.ListingsReadFromFile;
            var indexed = await service.GetAsync(Q(installer, q), CancellationToken.None);
            var held = await heldService.GetAsync(Q(installer, q), CancellationToken.None);
            Assert.True(held.Entries > 0, $"{installer}?{q} selects nothing");
            Assert.Equal(Encoding.UTF8.GetString(held.Body), Encoding.UTF8.GetString(indexed.Body));
            // Exactly the listings the filter keeps are read (AltStore may then leave out an undatable one).
            Assert.Equal(Q(installer, q).ToFilter().Apply(new CatalogSnapshot(5, now, apps, [])).Count, cache.ListingsReadFromFile - reads);
        }

        Assert.Equal(0, cache.HeldPublishedListings);
        Assert.Equal(0, _live.Loads);
    }

    [Fact]
    public async Task Damage_found_during_a_build_falls_back_to_the_live_catalog_and_is_remembered()
    {
        PublishMany("g1", 20);
        _live.Apps = [App(1, "Live")];
        var (service, cache, files) = StreamingService(maxHeldListings: 0);
        using var _ = service;
        using var __ = cache;
        Assert.Equal(20, (await service.GetAsync(Q("altstore", "limit=50"), CancellationToken.None)).Entries); // indexed, read fine

        files.Substitute = _ => Damaged(); // the file changes under the index
        var fallback = await service.GetAsync(Q("altstore", "limit=5"), CancellationToken.None);
        Assert.Equal(CustomExportStatus.Ok, fallback.Status);
        Assert.Equal(["Live"], Names(fallback));
        var attempts = files.Attempts;

        Assert.Equal(["Live"], Names(await service.GetAsync(Q("altstore", "limit=6"), CancellationToken.None)));
        Assert.Equal(attempts, files.Attempts); // recorded: not re-read per build
        Assert.Equal(1, _live.Loads);
    }

    [Fact]
    public async Task A_transient_read_error_during_a_build_is_retried_and_does_not_switch_to_the_live_catalog()
    {
        // Review finding: one IOException switched the generation to the live catalog until the next publication.
        PublishMany("g1", 20);
        _live.Apps = [App(1, "Live")];
        var (service, cache, files) = StreamingService(maxHeldListings: 0);
        using var _ = service;
        using var __ = cache;
        Assert.Equal(20, (await service.GetAsync(Q("altstore", "limit=50"), CancellationToken.None)).Entries);

        var failures = 1;
        files.Substitute = _ => failures-- > 0 ? throw new IOException("sharing violation") : (Stream?)null;
        var retried = await service.GetAsync(Q("altstore", "limit=3"), CancellationToken.None);
        Assert.Equal(["App 001", "App 002", "App 003"], Names(retried));

        // Still failing after the retries: unavailable, nothing cached, and the generation keeps its published snapshot.
        files.Substitute = _ => throw new IOException("disk hiccup");
        var builds = service.Builds;
        var unavailable = await service.GetAsync(Q("altstore", "limit=4"), CancellationToken.None);
        Assert.Equal(CustomExportStatus.Unavailable, unavailable.Status);
        Assert.Equal("g1", unavailable.Generation);
        Assert.Empty(unavailable.Body);
        Assert.Equal(builds, service.Builds);

        files.Substitute = null;
        var recovered = await service.GetAsync(Q("altstore", "limit=4"), CancellationToken.None); // not served from the cache
        Assert.Equal(["App 001", "App 002", "App 003", "App 004"], Names(recovered));
        Assert.Equal(0, _live.Loads);
        Assert.Equal(1, cache.PublishedLoads);
    }

    [Fact]
    public async Task A_transient_read_error_while_loading_a_generation_is_not_remembered()
    {
        PublishMany("g1", 20);
        _live.Apps = [App(1, "Live")];
        var (service, cache, files) = StreamingService(maxHeldListings: 0);
        using var _ = service;
        using var __ = cache;

        files.Substitute = _ => throw new IOException("disk hiccup");
        Assert.Equal(CustomExportStatus.Unavailable, (await service.GetAsync(Q("altstore", "limit=2"), CancellationToken.None)).Status);
        Assert.Equal(0, cache.PublishedLoads);

        files.Substitute = null;
        Assert.Equal(["App 001", "App 002"], Names(await service.GetAsync(Q("altstore", "limit=2"), CancellationToken.None)));
        Assert.Equal(1, cache.PublishedLoads);
        Assert.Equal(0, _live.Loads);
    }

    [Fact]
    public async Task Damage_found_by_a_build_of_a_generation_that_was_replaced_meanwhile_falls_back_without_evicting_the_new_one()
    {
        // Review finding: the fallback reloaded the old generation's entry (evicting the new one) and then threw, a 500.
        PublishMany("a", 20, "Old");
        _clock.Advance(TimeSpan.FromMinutes(1));
        PublishMany("b", 20, "New");
        _store.Activate("a");
        _live.Apps = [App(1, "Live")];
        var (service, cache, files) = StreamingService(maxHeldListings: 0);
        using var _ = service;
        using var __ = cache;
        Assert.Equal(20, (await service.GetAsync(Q("altstore", "limit=50"), CancellationToken.None)).Entries);

        files.Substitute = g =>
        {
            if (g != "a") return null;
            files.Substitute = null;
            // While this build of "a" reads its file, "b" is activated and a request for it loads it.
            _store.Activate("b");
            Assert.True(Task.Run(() => cache.GetForGenerationAsync("b", CancellationToken.None)).GetAwaiter().GetResult().Streamed);
            return Damaged();
        };

        var old = await service.GetAsync(Q("altstore", "limit=3"), CancellationToken.None);
        Assert.Equal(CustomExportStatus.Ok, old.Status);
        Assert.Equal("a", old.Generation);
        Assert.Equal(["Live"], Names(old));
        Assert.Equal(2, cache.PublishedLoads);

        var current = await service.GetAsync(Q("altstore", "limit=3"), CancellationToken.None);
        Assert.Equal("b", current.Generation);
        Assert.Equal(["New 001", "New 002", "New 003"], Names(current));
        Assert.Equal(2, cache.PublishedLoads); // "b" stayed loaded
    }
}
