using IPAHub.Application.Ports;
using IPAHub.Application.Publication;
using IPAHub.Application.Publication.Exporters;
using IPAHub.Domain;
using IPAHub.Infrastructure.Storage;
using IPAHub.UnitTests.Exporters;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace IPAHub.UnitTests.Publication;

/// <summary>An in-memory catalog: <see cref="MarkDirtyAsync"/> bumps the revision like CatalogReader does.</summary>
internal sealed class FakeCatalog(CatalogSnapshot snapshot) : ICatalogReader, ICatalogState
{
    public CatalogSnapshot Snapshot { get; set; } = snapshot;
    public long Revision { get; private set; } = snapshot.CatalogRevision;
    public DateTimeOffset? DirtySince { get; private set; }
    public int MarkDirtyCalls { get; private set; }

    /// <summary>Runs when a snapshot is loaded (e.g. to cancel the publication mid-build).</summary>
    public Action? OnLoad { get; set; }

    public Task<CatalogSnapshot> LoadSnapshotAsync(DateTimeOffset now, CancellationToken ct)
    {
        OnLoad?.Invoke();
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(Snapshot with { CatalogRevision = Revision, GeneratedAt = now });
    }

    public Task<(long Revision, DateTimeOffset? DirtySince)> GetAsync(CancellationToken ct) => Task.FromResult((Revision, DirtySince));

    public Task MarkDirtyAsync(DateTimeOffset now, CancellationToken ct)
    {
        MarkDirtyCalls++;
        Revision++;
        DirtySince ??= now;
        return Task.CompletedTask;
    }

    public Task ClearDirtyAsync(long publishedRevision, CancellationToken ct)
    {
        if (Revision == publishedRevision) DirtySince = null;
        return Task.CompletedTask;
    }
}

/// <summary>In-memory Publications table with the repository's state rules, and injectable MarkCurrent failures.</summary>
internal sealed class FakePublications : IPublicationRepository
{
    private readonly List<PublicationRecord> _rows = [];
    public Dictionary<long, IReadOnlyList<PublicationFileRecord>> Files { get; } = [];

    /// <summary>How many of the next MarkCurrent calls throw.</summary>
    public int FailMarkCurrent { get; set; }

    public PublicationRecord Row(long id) => _rows.Single(r => r.Id == id);

    public Task<long> CreateAsync(long revision, string generation, long? previousId, DateTimeOffset now, CancellationToken ct)
    {
        var id = _rows.Count + 1L;
        _rows.Add(new PublicationRecord(id, revision, PublicationState.Building, generation, null, previousId, 0, 0, now, null, null));
        return Task.FromResult(id);
    }

    public Task CompleteAsync(long id, PublicationState state, string? manifestHash, int entryCount, long totalBytes, int durationMs,
        IReadOnlyList<PublicationFileRecord> files, string? error, DateTimeOffset now, CancellationToken ct)
    {
        Replace(id, r => r with { State = state, ManifestHash = manifestHash, EntryCount = entryCount, TotalBytes = totalBytes, CompletedAt = now, Error = error });
        if (files.Count > 0) Files[id] = files;
        return Task.CompletedTask;
    }

    public Task MarkCurrentAsync(long id, DateTimeOffset now, CancellationToken ct)
    {
        if (FailMarkCurrent > 0)
        {
            FailMarkCurrent--;
            throw new TimeoutException("database unavailable");
        }

        foreach (var r in _rows.Where(r => r.State == PublicationState.Current && r.Id != id).ToList())
            Replace(r.Id, x => x with { State = PublicationState.Superseded });
        Replace(id, r => r with { State = PublicationState.Current, CompletedAt = r.CompletedAt ?? now });
        return Task.CompletedTask;
    }

    public Task<PublicationRecord?> GetCurrentAsync(CancellationToken ct) =>
        Task.FromResult(_rows.Where(r => r.State == PublicationState.Current).OrderByDescending(r => r.Id).FirstOrDefault());

    public Task<PublicationRecord?> GetAsync(long id, CancellationToken ct) => Task.FromResult(_rows.FirstOrDefault(r => r.Id == id));

    public Task<IReadOnlyList<PublicationRecord>> ListAsync(int limit, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<PublicationRecord>>(_rows.OrderByDescending(r => r.Id).Take(limit).ToList());

    private void Replace(long id, Func<PublicationRecord, PublicationRecord> change)
    {
        var i = _rows.FindIndex(r => r.Id == id);
        _rows[i] = change(_rows[i]);
    }
}

/// <summary>In-process <see cref="IPublicationControl"/>: a non-waiting lock, a pin field and a settable revocation.</summary>
internal sealed class FakeControl : IPublicationControl
{
    private readonly SemaphoreSlim _lock = new(1, 1);
    public PublicationPin? Pin { get; set; }

    /// <summary>Returns the reason a publication was revoked, or null.</summary>
    public Func<PublicationRecord, string?> Revoked { get; set; } = _ => null;

    public async Task<IAsyncDisposable?> TryLockAsync(TimeSpan wait, CancellationToken ct) =>
        await _lock.WaitAsync(TimeSpan.Zero, ct) ? new Release(_lock) : null;

    private sealed class Release(SemaphoreSlim s) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            s.Release();
            return ValueTask.CompletedTask;
        }
    }

    public Task<PublicationPin?> GetPinAsync(CancellationToken ct) => Task.FromResult(Pin);

    public Task SetPinAsync(PublicationPin pin, CancellationToken ct)
    {
        Pin = pin;
        return Task.CompletedTask;
    }

    public Task<bool> ClearPinAsync(long publicationId, CancellationToken ct)
    {
        if (Pin?.PublicationId != publicationId) return Task.FromResult(false);
        Pin = null;
        return Task.FromResult(true);
    }

    public Task<string?> RevokedSinceAsync(PublicationRecord publication, CancellationToken ct) => Task.FromResult(Revoked(publication));
}

/// <summary>A publication service over a temporary FilePublicationStore and the fakes above.</summary>
internal sealed class PublicationHarness : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ipahub-pub-" + Guid.NewGuid().ToString("N")[..8]);

    public sealed class EditionList(IReadOnlyList<EditionDefinition> editions) : IEditionCatalog
    {
        public IReadOnlyList<EditionDefinition> Editions { get; } = editions;
    }

    public static IReadOnlyList<EditionDefinition> DefaultEditions { get; } =
    [
        new("repo.json", "altstore", new ExportFilter { Key = "all" }),
        new("repo.full.json", "altstore-full", new ExportFilter { Key = "all" }),
        new("repo.games.json", "altstore", new ExportFilter { Key = "games", Categories = new HashSet<AppCategory> { AppCategory.Games } }),
        new("repo.sidestore.json", "sidestore", new ExportFilter { Key = "all" }),
        new("repo.esign.json", "esign", new ExportFilter { Key = "all" }),
        new("repo.scarlet.json", "scarlet", new ExportFilter { Key = "all" }),
    ];

    public FakeCatalog Catalog { get; }
    public FakePublications Publications { get; } = new();
    public FakeControl Control { get; } = new();
    public FilePublicationStore Store { get; }
    public FakeTimeProvider Clock { get; } = new(ExportFixtures.Now);
    public PublicationService Service { get; }

    public PublicationHarness(IEnumerable<ICatalogExporter>? extraExporters = null, IReadOnlyList<EditionDefinition>? editions = null, bool withControl = true)
    {
        Catalog = new FakeCatalog(ExportFixtures.Snapshot());
        Store = new FilePublicationStore(Options.Create(new StorageOptions { Root = _root }), Clock);
        ICatalogExporter[] exporters =
            [new AltStoreExporter(), new AltStoreFullExporter(), new SideStoreExporter(), new ESignExporter(), new ScarletExporter(), .. extraExporters ?? []];
        Service = new PublicationService(Catalog, Catalog, Publications, Store, exporters, new EditionList(editions ?? DefaultEditions),
            Options.Create(new PublicationOptions { BaseUrl = "https://sideload.example.com", RepositoryIdentifier = "com.wacns.sideload" }), Clock,
            NullLogger<PublicationService>.Instance, withControl ? Control : null);
    }

    /// <summary>Publishes after a catalog change (what the scheduler's Publish job runs) and asserts it succeeded.</summary>
    public async Task<PublicationOutcome> PublishChangeAsync()
    {
        Clock.Advance(TimeSpan.FromMinutes(5));
        await Catalog.MarkDirtyAsync(Clock.GetUtcNow(), CancellationToken.None);
        var outcome = await Service.PublishAsync(CancellationToken.None);
        Assert.True(outcome.Published, outcome.Error);
        return outcome;
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
