using IPAHub.Application.Ports;
using Microsoft.Extensions.Logging;

namespace IPAHub.Application.Publication.Custom;

/// <summary>
/// Holds the most recent consistent catalog snapshot for on-demand exports (spec §11). The snapshot is loaded with
/// <see cref="ICatalogReader"/> at most once per catalog revision, by one caller at a time; concurrent callers wait for
/// that load and share it. Only one snapshot is kept, so memory is bounded by one catalog. A failed load is not cached.
/// </summary>
public sealed class CatalogSnapshotCache(ICatalogReader reader, ICatalogState state, TimeProvider clock, ILogger<CatalogSnapshotCache> log)
    : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile CatalogSnapshot? _current;
    private long _loads;

    /// <summary>How many snapshots have been loaded since start (diagnostics and tests).</summary>
    public long Loads => Interlocked.Read(ref _loads);

    /// <summary>Revision of the cached snapshot, or null before the first load.</summary>
    public long? CachedRevision => _current?.CatalogRevision;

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
            log.LogInformation("Loaded catalog snapshot revision {Revision} for custom repositories: {Listings} listings in {Ms} ms",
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
