using System.Text.Json;
using IPAHub.Application.Ports;
using IPAHub.Application.Publication;
using IPAHub.Application.Publication.Exporters;
using IPAHub.Domain;
using IPAHub.Infrastructure.Storage;
using IPAHub.UnitTests.Exporters;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace IPAHub.UnitTests.Catalog;

/// <summary>The manifest and the publication record count the listings each file actually holds, not the listings
/// the filter selected (exporters drop duplicate bundle ids and, where dates are required, listings with no dated
/// version; a missing icon gets a placeholder and never drops a listing).</summary>
public sealed class PublicationEntryCountTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ipahub-counts-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private sealed class Catalog(CatalogSnapshot snapshot) : ICatalogReader, ICatalogState
    {
        public Task<CatalogSnapshot> LoadSnapshotAsync(DateTimeOffset now, CancellationToken ct) => Task.FromResult(snapshot);
        public Task<(long Revision, DateTimeOffset? DirtySince)> GetAsync(CancellationToken ct) => Task.FromResult((snapshot.CatalogRevision, (DateTimeOffset?)snapshot.GeneratedAt));
        public Task MarkDirtyAsync(DateTimeOffset now, CancellationToken ct) => Task.CompletedTask;
        public Task ClearDirtyAsync(long publishedRevision, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class Publications : IPublicationRepository
    {
        public IReadOnlyList<PublicationFileRecord> Files { get; private set; } = [];
        public int EntryCount { get; private set; }
        public Task<long> CreateAsync(long revision, string generation, long? previousId, DateTimeOffset now, CancellationToken ct) => Task.FromResult(1L);

        public Task CompleteAsync(long id, PublicationState state, string? manifestHash, int entryCount, long totalBytes, int durationMs,
            IReadOnlyList<PublicationFileRecord> files, string? error, DateTimeOffset now, CancellationToken ct)
        {
            Assert.Null(error);
            Files = files;
            EntryCount = entryCount;
            return Task.CompletedTask;
        }

        public Task MarkCurrentAsync(long id, DateTimeOffset now, CancellationToken ct) => Task.CompletedTask;
        public Task<PublicationRecord?> GetCurrentAsync(CancellationToken ct) => Task.FromResult<PublicationRecord?>(null);
        public Task<PublicationRecord?> GetAsync(long id, CancellationToken ct) => Task.FromResult<PublicationRecord?>(null);
        public Task<IReadOnlyList<PublicationRecord>> ListAsync(int limit, CancellationToken ct) => Task.FromResult<IReadOnlyList<PublicationRecord>>([]);
    }

    /// <summary>A third-party exporter without the counting capability: assumed to write everything it is given.</summary>
    private sealed class PlainExporter : ICatalogExporter
    {
        public string Key => "plain";
        public string AdapterVersion => "plain/1";

        public void Write(Stream output, IReadOnlyList<ExportApp> apps, RepositoryIdentity identity, CatalogSnapshot snapshot)
        {
            using var w = new Utf8JsonWriter(output);
            w.WriteStartArray();
            foreach (var a in apps) w.WriteStringValue(a.ListingId);
            w.WriteEndArray();
        }
    }

    private sealed class AllEditions : IEditionCatalog
    {
        public IReadOnlyList<EditionDefinition> Editions { get; } =
        [
            new("repo.json", "altstore", new ExportFilter { Key = "all" }),
            new("repo.full.json", "altstore-full", new ExportFilter { Key = "all" }),
            new("repo.feather.json", "feather", new ExportFilter { Key = "all" }),
            new("repo.sidestore.json", "sidestore", new ExportFilter { Key = "all" }),
            new("repo.esign.json", "esign", new ExportFilter { Key = "all" }),
            new("repo.scarlet.json", "scarlet", new ExportFilter { Key = "all" }),
            new("repo.plain.json", "plain", new ExportFilter { Key = "all" }),
        ];
    }

    [Fact]
    public async Task Manifest_records_the_listings_each_file_holds()
    {
        var snapshot = ExportFixtures.Snapshot();
        var catalog = new Catalog(snapshot);
        var publications = new Publications();
        var store = new FilePublicationStore(Options.Create(new StorageOptions { Root = _root }));
        // No repository icon: Feather and SideStore give the two listings without an icon the placeholder icon and keep them.
        var service = new PublicationService(catalog, catalog, publications, store,
            [new AltStoreExporter(), new AltStoreFullExporter(), new FeatherExporter(), new SideStoreExporter(), new ESignExporter(), new ScarletExporter(), new PlainExporter()],
            new AllEditions(), Options.Create(new PublicationOptions { BaseUrl = "https://hub.example.com", IconUrl = null }),
            new FakeTimeProvider(ExportFixtures.Now), NullLogger<PublicationService>.Instance);

        var outcome = await service.PublishAsync(CancellationToken.None, force: true);
        Assert.True(outcome.Published, outcome.Error);

        var counts = publications.Files.ToDictionary(f => f.Path, f => f.EntryCount);
        Assert.Equal(4, counts["repo.json"]);           // one of the two YouTube variants (unique bundle ids)
        Assert.Equal(5, counts["repo.full.json"]);      // duplicates allowed
        Assert.Equal(5, counts["repo.feather.json"]);   // icon required: placeholder icon, nothing dropped; duplicates allowed
        Assert.Equal(4, counts["repo.sidestore.json"]); // dates required (the tool's first-seen date stands in), unique bundle ids
        Assert.Equal(5, counts["repo.esign.json"]);
        Assert.Equal(5, counts["repo.scarlet.json"]);
        Assert.Equal(5, counts["repo.plain.json"]);
        Assert.Equal(snapshot.Apps.Count, publications.EntryCount);

        // Each count matches the file and the manifest.
        foreach (var path in new[] { "repo.json", "repo.full.json", "repo.feather.json", "repo.sidestore.json" })
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(store.ResolveCurrent(path)!));
            Assert.Equal(counts[path], doc.RootElement.GetProperty("apps").GetArrayLength());
        }

        // Placeholder icons, never a dropped listing, in the formats whose clients require an icon.
        using (var feather = JsonDocument.Parse(File.ReadAllBytes(store.ResolveCurrent("repo.feather.json")!)))
            Assert.All(feather.RootElement.GetProperty("apps").EnumerateArray(), a => Assert.False(string.IsNullOrEmpty(a.GetProperty("iconURL").GetString())));

        using var manifest = JsonDocument.Parse(File.ReadAllBytes(store.ResolveCurrent("manifest.json")!));
        foreach (var f in manifest.RootElement.GetProperty("files").EnumerateArray())
        {
            var path = f.GetProperty("path").GetString()!;
            if (counts.TryGetValue(path, out var expected)) Assert.Equal(expected, f.GetProperty("entries").GetInt32());
        }
    }

    [Fact]
    public void Counting_write_returns_what_was_written_and_writes_the_same_bytes()
    {
        var snapshot = ExportFixtures.Snapshot();
        var apps = ExportFixtures.Ordered(snapshot);
        foreach (var exporter in new AltStoreExporter[] { new(), new AltStoreFullExporter(), new FeatherExporter(), new SideStoreExporter() })
        {
            using var plain = new MemoryStream();
            exporter.Write(plain, apps, ExportFixtures.IdentityWithoutIcon, snapshot);
            using var counted = new MemoryStream();
            var n = exporter.WriteCounted(counted, apps, ExportFixtures.IdentityWithoutIcon, snapshot);
            Assert.Equal(plain.ToArray(), counted.ToArray());
            using var doc = JsonDocument.Parse(counted.ToArray());
            Assert.Equal(doc.RootElement.GetProperty("apps").GetArrayLength(), n);
        }
    }

    [Fact]
    public void Counting_write_with_a_source_url_writes_that_url_and_the_same_listings()
    {
        var snapshot = ExportFixtures.Snapshot();
        var apps = ExportFixtures.Ordered(snapshot);
        var exporter = new SideStoreExporter();
        using var plain = new MemoryStream();
        var expected = exporter.WriteCounted(plain, apps, ExportFixtures.Identity, snapshot);
        using var withUrl = new MemoryStream();
        var n = exporter.WriteCounted(withUrl, apps, ExportFixtures.Identity, snapshot, "https://hub.example.com/repo.games.json");
        Assert.Equal(expected, n);
        using var doc = JsonDocument.Parse(withUrl.ToArray());
        Assert.Equal("https://hub.example.com/repo.games.json", doc.RootElement.GetProperty("sourceURL").GetString());
        Assert.Equal(n, doc.RootElement.GetProperty("apps").GetArrayLength());
    }
}
