using System.Text;
using System.Text.Json;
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
}
