using IPAHub.Application.Ports;
using Microsoft.Extensions.Logging;

namespace IPAHub.Application.Publication.Custom;

/// <summary>A snapshot for the custom builder, and whether it is the one the generation was published from.</summary>
public sealed record SnapshotLease(CatalogSnapshot Snapshot, bool Published);

/// <summary>
/// Holds the catalog snapshot for on-demand exports (spec §11). Custom repositories follow the published generation:
/// <see cref="GetForGenerationAsync"/> returns the snapshot stored with that generation
/// (<see cref="PublishedCatalogSnapshot"/>), loaded once per generation. Only a generation without a stored snapshot
/// (built before snapshots were stored) falls back to the live catalog, loaded with <see cref="ICatalogReader"/> at most
/// once per catalog revision. One caller loads at a time; concurrent callers wait and share the result. At most one
/// catalog is held: the live snapshot is released while a published one is in use. A failed load is not cached.
/// </summary>
public sealed class CatalogSnapshotCache(
    ICatalogReader reader,
    ICatalogState state,
    TimeProvider clock,
    ILogger<CatalogSnapshotCache> log,
    IPublishedSnapshotSource? published = null)
    : IDisposable
{
    private sealed record PublishedEntry(string Generation, CatalogSnapshot? Snapshot);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile CatalogSnapshot? _current;
    private volatile PublishedEntry? _published;
    private long _loads;
    private long _publishedLoads;

    /// <summary>How many live snapshots have been loaded since start (diagnostics and tests).</summary>
    public long Loads => Interlocked.Read(ref _loads);

    /// <summary>How many published snapshots have been read since start (diagnostics and tests).</summary>
    public long PublishedLoads => Interlocked.Read(ref _publishedLoads);

    /// <summary>Revision of the cached live snapshot, or null when none is held.</summary>
    public long? CachedRevision => _current?.CatalogRevision;

    /// <summary>The snapshot <paramref name="generation"/> was published from, or the live catalog when that generation
    /// has no stored snapshot.</summary>
    public async Task<SnapshotLease> GetForGenerationAsync(string generation, CancellationToken ct)
    {
        var entry = _published;
        if (entry is null || entry.Generation != generation)
        {
            await _gate.WaitAsync(ct);
            try
            {
                entry = _published;
                if (entry is null || entry.Generation != generation)
                {
                    var started = clock.GetTimestamp();
                    var snapshot = published is null ? null : await published.LoadAsync(generation, ct);
                    Interlocked.Increment(ref _publishedLoads);
                    _published = entry = new PublishedEntry(generation, snapshot);
                    if (snapshot is not null)
                    {
                        _current = null; // one catalog in memory
                        log.LogInformation("Loaded the published catalog snapshot of generation {Generation} (revision {Revision}) for custom repositories: {Listings} listings in {Ms} ms",
                            generation, snapshot.CatalogRevision, snapshot.Apps.Count, (int)clock.GetElapsedTime(started).TotalMilliseconds);
                    }
                    else
                    {
                        log.LogWarning("Generation {Generation} has no stored catalog snapshot; custom repositories use the live catalog until a generation with one is current",
                            generation);
                    }
                }
            }
            finally
            {
                _gate.Release();
            }
        }

        return entry.Snapshot is { } s ? new SnapshotLease(s, true) : new SnapshotLease(await GetAsync(ct), false);
    }

    /// <summary>The live catalog at its latest revision.</summary>
    public async Task<CatalogSnapshot> GetAsync(CancellationToken ct)
    {
        var (revision, _) = await state.GetAsync(ct);
        var cached = _current;
        if (cached is not null && cached.CatalogRevision >= revision) return cached;

        await _gate.WaitAsync(ct);
        try
        {
            cached = _current;
            if (cached is not null && cached.CatalogRevision >= revision) return cached;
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
