using System.Text.Json;
using IPAHub.Application.Ports;
using Microsoft.Extensions.Logging;

namespace IPAHub.Application.Publication.Custom;

/// <summary>
/// A snapshot for the custom builder, and whether it is the one the generation was published from. When
/// <see cref="Streamed"/> is true the catalog is too large to hold: <see cref="Snapshot"/> carries only the header (its
/// <see cref="CatalogSnapshot.Apps"/> is empty), and <see cref="SelectAsync"/> picks the listings a filter keeps from an
/// in-memory index and reads only those from the stored file.
/// </summary>
public sealed class SnapshotLease(CatalogSnapshot snapshot, bool published,
    Func<ExportFilter, CancellationToken, Task<IReadOnlyList<ExportApp>>>? select = null)
{
    public CatalogSnapshot Snapshot { get; } = snapshot;
    public bool Published { get; } = published;
    public bool Streamed => select is not null;

    /// <summary>The listings <paramref name="filter"/> keeps, exactly as <see cref="ExportFilter.Apply"/> over
    /// <see cref="Snapshot"/> would return them. A streamed lease throws <see cref="IOException"/> when the file cannot be
    /// read right now, and <see cref="InvalidDataException"/> or <see cref="JsonException"/> when its content is
    /// damaged.</summary>
    public Task<IReadOnlyList<ExportApp>> SelectAsync(ExportFilter filter, CancellationToken ct) =>
        select is null ? Task.FromResult(filter.Apply(Snapshot)) : select(filter, ct);
}

/// <summary>
/// Holds the catalog snapshot for on-demand exports (spec §11). Custom repositories follow the published generation:
/// <see cref="GetForGenerationAsync"/> returns the snapshot stored with that generation
/// (<see cref="PublishedCatalogSnapshot"/>), read once per generation. Only a generation without a stored snapshot
/// (built before snapshots were stored) falls back to the live catalog, loaded with <see cref="ICatalogReader"/> at most
/// once per catalog revision. One caller loads at a time; concurrent callers wait and share the result. A failed load
/// is not cached.
/// <para>
/// Memory is bounded: the previous generation's catalog is released before the next one is read, so the cache never
/// holds two; the live snapshot is released while a published one is in use; and a stored snapshot with more than
/// <c>maxHeldListings</c> listings is not held at all — only a compact index of it is kept (<see cref="SnapshotIndex"/>:
/// the filter fields and file position of each listing), built by one pass over the file when the generation is first
/// used. Each build filters that index and reads only the listings it keeps from the file
/// (<see cref="SnapshotLease.Streamed"/>), so a cache miss costs at most <c>Limit</c> parsed listings, not a parse of
/// the whole catalog.
/// </para>
/// </summary>
public sealed class CatalogSnapshotCache(
    ICatalogReader reader,
    ICatalogState state,
    TimeProvider clock,
    ILogger<CatalogSnapshotCache> log,
    IPublishedSnapshotSource? published = null,
    IPublishedSnapshotFiles? files = null,
    int maxHeldListings = CatalogSnapshotCache.DefaultMaxHeldListings)
    : IDisposable
{
    /// <summary>Largest stored snapshot (in listings) held in memory; a larger one is indexed and read per build.</summary>
    public const int DefaultMaxHeldListings = 5_000;

    /// <param name="Snapshot">The held snapshot, its header only when <paramref name="Index"/> is set, or null when the
    /// generation has no readable stored snapshot.</param>
    /// <param name="Index">The index of a snapshot too large to hold, read per build.</param>
    private sealed record PublishedEntry(string Generation, CatalogSnapshot? Snapshot, SnapshotIndex? Index, int Listings)
    {
        public bool Streamed => Index is not null;
    }

    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile CatalogSnapshot? _current;
    private volatile PublishedEntry? _published;
    private long _loads;
    private long _publishedLoads;
    private long _streamedReads;
    private long _listingsRead;

    /// <summary>How many live snapshots have been loaded since start (diagnostics and tests).</summary>
    public long Loads => Interlocked.Read(ref _loads);

    /// <summary>How many published snapshots have been read since start (diagnostics and tests).</summary>
    public long PublishedLoads => Interlocked.Read(ref _publishedLoads);

    /// <summary>How many builds have read their listings from a stored snapshot too large to hold (diagnostics and
    /// tests).</summary>
    public long StreamedReads => Interlocked.Read(ref _streamedReads);

    /// <summary>How many listings those builds have parsed from the file: at most the filter's limit per build
    /// (diagnostics and tests).</summary>
    public long ListingsReadFromFile => Interlocked.Read(ref _listingsRead);

    /// <summary>Revision of the cached live snapshot, or null when none is held.</summary>
    public long? CachedRevision => _current?.CatalogRevision;

    /// <summary>Listings of the published snapshot held in memory: 0 when none is held or it is streamed.</summary>
    public int HeldPublishedListings => _published is { Snapshot: { } s, Streamed: false } ? s.Apps.Count : 0;

    /// <summary>The snapshot <paramref name="generation"/> was published from, or the live catalog when that generation
    /// has no stored snapshot.</summary>
    public async Task<SnapshotLease> GetForGenerationAsync(string generation, CancellationToken ct)
    {
        var entry = _published;
        if (entry is null || entry.Generation != generation)
        {
            entry = null; // do not keep the previous generation's catalog reachable while waiting
            await _gate.WaitAsync(ct);
            try
            {
                entry = _published;
                if (entry is null || entry.Generation != generation)
                {
                    entry = null;
                    _published = null; // release the previous generation before reading the next: one catalog at a time
                    var started = clock.GetTimestamp();
                    entry = await LoadPublishedAsync(generation, ct);
                    Interlocked.Increment(ref _publishedLoads);
                    _published = entry;
                    if (entry.Snapshot is { } snapshot)
                        log.LogInformation("Read the published catalog snapshot of generation {Generation} (revision {Revision}) for custom repositories: {Listings} listings, {Mode}, in {Ms} ms",
                            generation, snapshot.CatalogRevision, entry.Listings, entry.Streamed ? "indexed, read per build" : "held in memory",
                            (int)clock.GetElapsedTime(started).TotalMilliseconds);
                    else
                        log.LogWarning("Generation {Generation} has no readable catalog snapshot; custom repositories use the live catalog until a generation with one is current",
                            generation);
                }
            }
            finally
            {
                _gate.Release();
            }
        }

        if (entry.Snapshot is not { } s) return new SnapshotLease(await GetAsync(ct), false);
        return entry.Index is { } index ? new SnapshotLease(s, true, (f, c) => ReadSelectedAsync(generation, index, f, c)) : new SnapshotLease(s, true);
    }

    private async Task<PublishedEntry> LoadPublishedAsync(string generation, CancellationToken ct)
    {
        if (files is not null)
        {
            var stream = files.Open(generation);
            if (stream is null) return new PublishedEntry(generation, null, null, 0);
            _current = null; // one catalog in memory
            try
            {
                await using (stream)
                {
                    await using var snapshotReader = await PublishedCatalogSnapshot.OpenAsync(stream, ct);
                    if (!snapshotReader.Streams || snapshotReader.Listings <= Math.Max(0, maxHeldListings))
                    {
                        var apps = new List<ExportApp>(snapshotReader.Listings);
                        await foreach (var app in snapshotReader.ReadListingsAsync(ct)) apps.Add(app);
                        return new PublishedEntry(generation, snapshotReader.Header with { Apps = apps }, null, apps.Count);
                    }
                }

                // Too large to hold: index it in one pass, from the start of the file.
                var indexStream = files.Open(generation);
                if (indexStream is null) return new PublishedEntry(generation, null, null, 0);
                await using (indexStream)
                {
                    var index = await SnapshotIndex.BuildAsync(indexStream, ct);
                    return new PublishedEntry(generation, index.Header, index, index.Count);
                }
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException)
            {
                // Damaged content is recorded for the generation. An IOException is not: the file may read fine a moment
                // later, so it propagates and the load is retried by the next request instead of switching the generation
                // to the live catalog.
                log.LogWarning(ex, "Catalog snapshot of generation {Generation} is unreadable", generation);
                return new PublishedEntry(generation, null, null, 0);
            }
        }

        var loaded = published is null ? null : await published.LoadAsync(generation, ct);
        if (loaded is not null) _current = null; // one catalog in memory
        return new PublishedEntry(generation, loaded, null, loaded?.Apps.Count ?? 0);
    }

    /// <summary>
    /// Records that the stored snapshot of <paramref name="generation"/> turned out damaged after it was indexed (found
    /// only while a build read it), so later requests use the live catalog like a generation without a readable snapshot
    /// instead of failing every build until the next generation. Only content damage should be recorded: a read that
    /// failed for a transient reason (an <see cref="IOException"/>) says nothing about the file. Returns false, and changes
    /// nothing, when <paramref name="generation"/> is not the streamed generation held now (another generation was
    /// loaded meanwhile, or it was already recorded).
    /// </summary>
    public bool MarkUnreadable(string generation, Exception error)
    {
        if (_published is not { Streamed: true } entry || entry.Generation != generation) return false;
        _published = new PublishedEntry(generation, null, null, 0);
        log.LogWarning(error, "Catalog snapshot of generation {Generation} is unreadable; custom repositories use the live catalog until the next generation",
            generation);
        return true;
    }

    /// <summary>The listings <paramref name="filter"/> keeps from a snapshot too large to hold: chosen on the index, then
    /// only those lines are read from the stored file and checked against the index.</summary>
    private async Task<IReadOnlyList<ExportApp>> ReadSelectedAsync(string generation, SnapshotIndex index, ExportFilter filter, CancellationToken ct)
    {
        Interlocked.Increment(ref _streamedReads);
        var hits = index.Select(filter);
        IReadOnlyList<ExportApp> apps = [];
        if (hits.Count > 0)
        {
            var stream = files!.Open(generation)
                ?? throw new InvalidDataException($"The catalog snapshot of generation {generation} is no longer stored.");
            await using (stream)
                apps = await PublishedCatalogSnapshot.ReadAtAsync(stream, hits.Select(h => (h.Offset, h.Length)).ToList(), ct);
            Interlocked.Add(ref _listingsRead, apps.Count);
            for (var i = 0; i < hits.Count; i++)
                if (apps[i].ApplicationId != hits[i].ApplicationId || apps[i].VariantId != hits[i].VariantId)
                    throw new InvalidDataException($"The catalog snapshot of generation {generation} changed after it was indexed.");
        }

        // Every listing here passes the filter and they are its top Limit, so this only shapes and orders them.
        return filter.Apply(index.Header with { Apps = apps });
    }

    /// <summary>The live catalog at its latest revision.</summary>
    public async Task<CatalogSnapshot> GetAsync(CancellationToken ct)
    {
        var (revision, _) = await state.GetAsync(ct);
        var cached = _current;
        if (cached is not null && cached.CatalogRevision >= revision) return cached;
        cached = null;

        await _gate.WaitAsync(ct);
        try
        {
            cached = _current;
            if (cached is not null && cached.CatalogRevision >= revision) return cached;
            _current = cached = null; // release the older revision before loading the next
            var started = clock.GetTimestamp();
            var snapshot = await reader.LoadSnapshotAsync(clock.GetUtcNow(), ct);
            _current = snapshot;
            Interlocked.Increment(ref _loads);
            log.LogInformation("Loaded live catalog snapshot revision {Revision} for custom repositories: {Listings} listings in {Ms} ms",
                snapshot.CatalogRevision, snapshot.Apps.Count, (int)clock.GetElapsedTime(started).TotalMilliseconds);
            return snapshot;
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose() => _gate.Dispose();
}
