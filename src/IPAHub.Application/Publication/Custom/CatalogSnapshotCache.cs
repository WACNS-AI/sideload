using System.Runtime.CompilerServices;
using System.Text.Json;
using IPAHub.Application.Ports;
using Microsoft.Extensions.Logging;

namespace IPAHub.Application.Publication.Custom;

/// <summary>
/// A snapshot for the custom builder, and whether it is the one the generation was published from. When
/// <see cref="Streamed"/> is true the catalog is too large to hold: <see cref="Snapshot"/> carries only the header (its
/// <see cref="CatalogSnapshot.Apps"/> is empty) and <see cref="ReadListingsAsync"/> reads the listings from the stored
/// file one at a time.
/// </summary>
public sealed class SnapshotLease(CatalogSnapshot snapshot, bool published, Func<CancellationToken, IAsyncEnumerable<ExportApp>>? listings = null)
{
    public CatalogSnapshot Snapshot { get; } = snapshot;
    public bool Published { get; } = published;
    public bool Streamed => listings is not null;

    /// <summary>Every listing of the snapshot, in stored order.</summary>
    public IAsyncEnumerable<ExportApp> ReadListingsAsync(CancellationToken ct) => listings is null ? Held(Snapshot.Apps, ct) : listings(ct);

    private static async IAsyncEnumerable<ExportApp> Held(IReadOnlyList<ExportApp> apps, [EnumeratorCancellation] CancellationToken ct)
    {
        foreach (var app in apps)
        {
            ct.ThrowIfCancellationRequested();
            yield return app;
        }

        await Task.CompletedTask;
    }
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
/// <c>maxHeldListings</c> listings is not held at all — only its header is kept, and each build streams the listings
/// from the file (<see cref="SnapshotLease.Streamed"/>), so memory stays proportional to one output, not to the catalog.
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
    /// <summary>Largest stored snapshot (in listings) held in memory; a larger one is streamed per build.</summary>
    public const int DefaultMaxHeldListings = 5_000;

    /// <param name="Snapshot">The held snapshot, its header only when <paramref name="Streamed"/>, or null when the
    /// generation has no stored snapshot.</param>
    private sealed record PublishedEntry(string Generation, CatalogSnapshot? Snapshot, bool Streamed, int Listings);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile CatalogSnapshot? _current;
    private volatile PublishedEntry? _published;
    private long _loads;
    private long _publishedLoads;
    private long _streamedReads;

    /// <summary>How many live snapshots have been loaded since start (diagnostics and tests).</summary>
    public long Loads => Interlocked.Read(ref _loads);

    /// <summary>How many published snapshots have been read since start (diagnostics and tests).</summary>
    public long PublishedLoads => Interlocked.Read(ref _publishedLoads);

    /// <summary>How many times a stored snapshot too large to hold has been streamed for a build (diagnostics and
    /// tests).</summary>
    public long StreamedReads => Interlocked.Read(ref _streamedReads);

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
                            generation, snapshot.CatalogRevision, entry.Listings, entry.Streamed ? "streamed per build" : "held in memory",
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
        return entry.Streamed ? new SnapshotLease(s, true, c => StreamAsync(generation, c)) : new SnapshotLease(s, true);
    }

    private async Task<PublishedEntry> LoadPublishedAsync(string generation, CancellationToken ct)
    {
        if (files is not null)
        {
            var stream = files.Open(generation);
            if (stream is null) return new PublishedEntry(generation, null, false, 0);
            _current = null; // one catalog in memory
            try
            {
                await using (stream)
                {
                    await using var snapshotReader = await PublishedCatalogSnapshot.OpenAsync(stream, ct);
                    if (snapshotReader.Streams && snapshotReader.Listings > Math.Max(0, maxHeldListings))
                        return new PublishedEntry(generation, snapshotReader.Header, true, snapshotReader.Listings);
                    var apps = new List<ExportApp>(snapshotReader.Listings);
                    await foreach (var app in snapshotReader.ReadListingsAsync(ct)) apps.Add(app);
                    return new PublishedEntry(generation, snapshotReader.Header with { Apps = apps }, false, apps.Count);
                }
            }
            catch (Exception ex) when (ex is JsonException or InvalidDataException or IOException)
            {
                log.LogWarning(ex, "Catalog snapshot of generation {Generation} is unreadable", generation);
                return new PublishedEntry(generation, null, false, 0);
            }
        }

        var loaded = published is null ? null : await published.LoadAsync(generation, ct);
        if (loaded is not null) _current = null; // one catalog in memory
        return new PublishedEntry(generation, loaded, false, loaded?.Apps.Count ?? 0);
    }

    /// <summary>
    /// Records that the streamed snapshot of <paramref name="generation"/> turned out unreadable past its header (found
    /// only while a build read it), so later requests use the live catalog like a generation without a readable snapshot
    /// instead of failing every build until the next generation.
    /// </summary>
    public void MarkUnreadable(string generation, Exception error)
    {
        if (_published is not { Streamed: true } entry || entry.Generation != generation) return;
        _published = new PublishedEntry(generation, null, false, 0);
        log.LogWarning(error, "Catalog snapshot of generation {Generation} is unreadable; custom repositories use the live catalog until the next generation",
            generation);
    }

    private async IAsyncEnumerable<ExportApp> StreamAsync(string generation, [EnumeratorCancellation] CancellationToken ct)
    {
        Interlocked.Increment(ref _streamedReads);
        var stream = files!.Open(generation)
            ?? throw new InvalidDataException($"The catalog snapshot of generation {generation} is no longer stored.");
        await using (stream)
        {
            await using var snapshotReader = await PublishedCatalogSnapshot.OpenAsync(stream, ct);
            await foreach (var app in snapshotReader.ReadListingsAsync(ct)) yield return app;
        }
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
