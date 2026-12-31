using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace IPAHub.Infrastructure.ReadModels;

/// <summary>Tuning of the public read models. Section "ReadModels".</summary>
public sealed class ReadModelOptions
{
    public const string Section = "ReadModels";

    /// <summary>Seconds a whole-catalog answer (statistics, category and tag counts, the first /updates page, the
    /// first page of an app list with no filter but a category) is reused while the catalog revision is unchanged. The TTL also bounds staleness from changes that do not bump the
    /// revision (an absent listing passing its grace period). 0 disables the cache.</summary>
    public int CacheSeconds { get; set; } = 300;

    /// <summary>Entries kept at most; expired entries are dropped first when the cache is full.</summary>
    public int CacheMaxEntries { get; set; } = 512;

    /// <summary>A lagging ordering projection (<see cref="PublicAppProjection"/>) is served while a background refresh
    /// runs, as long as its last refresh is at most this many seconds old; older (or never built), a request waits for
    /// the refresh. Requests trigger a refresh on every revision change and at least every
    /// <see cref="ProjectionMaxAgeSeconds"/>, so under traffic the lag is about one refresh duration and requests never
    /// wait; the bound only matters after a long period without list traffic. 0: always wait (read-your-writes).
    /// Applications created after the last refresh are always ordered with live keys, so a lag only delays re-ordering of
    /// existing applications; it never hides or exposes one.</summary>
    public int ProjectionMaxStaleSeconds { get; set; } = 3600;

    /// <summary>A background refresh of a lagging projection starts at most this long after the previous refresh, in
    /// seconds: the lag under constant catalog churn is about this interval plus one refresh duration, and the database
    /// is not kept busy with back-to-back whole-catalog refreshes. Waiting refreshes (see
    /// <see cref="ProjectionMaxStaleSeconds"/>) ignore it.</summary>
    public int ProjectionMinRefreshIntervalSeconds { get; set; } = 60;

    /// <summary>Refresh the projection at least this often even without a revision change, in seconds.</summary>
    public int ProjectionMaxAgeSeconds { get; set; } = 600;

    /// <summary>Applications per refresh batch (one aggregate query and a diff per batch).</summary>
    public int ProjectionBatchSize { get; set; } = 5000;

    /// <summary>The app counts and categories per source (<see cref="SourceFacets"/>, behind /sources, /sources/{id}
    /// and /sources/summary) are one aggregate over every published listing (measured: 1.3 s for 40,000 listings on
    /// the development MySQL server). Once computed they are served for at most this many seconds while a newer
    /// computation runs (after a catalog change or the cache TTL), so source pages do not wait for it. Under traffic
    /// the counts lag by about one computation. Older than this (or never computed), a request waits. 0: always wait
    /// (read-your-writes).</summary>
    public int SourceCountsMaxStaleSeconds { get; set; } = 600;
}

/// <summary>
/// Short-lived in-memory cache for whole-catalog read models, keyed by name and catalog revision (spec §17: no full
/// scans per request). A revision change or the TTL invalidates an entry. Concurrent misses for the same key share one
/// computation, which runs to completion even if the first caller goes away; a failed computation is not cached.
/// </summary>
public sealed class ReadModelCache(IOptions<ReadModelOptions> options, TimeProvider clock, ILogger<ReadModelCache>? logger = null)
{
    private sealed record Entry(long Revision, DateTimeOffset Expires, Lazy<Task<object>> Value);

    /// <summary>The last answer computed through <see cref="GetOrStaleAsync"/> for a key, whatever its revision.</summary>
    private sealed record Kept(DateTimeOffset ComputedAt, object Value);

    private readonly ILogger _log = logger ?? NullLogger<ReadModelCache>.Instance;
    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Kept> _kept = new(StringComparer.Ordinal);

    internal int Count => _entries.Count;

    public async Task<T> GetAsync<T>(string key, long revision, Func<Task<T>> factory, CancellationToken ct) where T : class
    {
        var o = options.Value;
        if (o.CacheSeconds <= 0) return await factory();
        while (true)
        {
            var now = clock.GetUtcNow();
            if (_entries.TryGetValue(key, out var existing) && existing.Revision == revision && existing.Expires > now)
            {
                var task = existing.Value.Value;
                if (!task.IsFaulted && !task.IsCanceled) return (T)await task.WaitAsync(ct);
            }

            var fresh = new Entry(revision, now.AddSeconds(o.CacheSeconds),
                new Lazy<Task<object>>(async () => await factory(), LazyThreadSafetyMode.ExecutionAndPublication));
            var stored = existing is null ? _entries.TryAdd(key, fresh) : _entries.TryUpdate(key, fresh, existing);
            if (!stored) continue; // another caller replaced the entry first: use theirs
            if (_entries.Count > o.CacheMaxEntries) Trim(now, o.CacheMaxEntries);
            try
            {
                return (T)await fresh.Value.Value.WaitAsync(ct);
            }
            catch (Exception) when (fresh.Value.Value.IsFaulted || fresh.Value.Value.IsCanceled)
            {
                _entries.TryRemove(new KeyValuePair<string, Entry>(key, fresh));
                throw;
            }
        }
    }

    /// <summary>
    /// <see cref="GetAsync"/> for an answer readers should not wait for once there is one. The current answer (same
    /// revision, not expired) is returned as before. When it is missing, expired or still being computed, the answer
    /// computed last for <paramref name="key"/> is returned at once if it is at most <paramref name="maxStale"/> old,
    /// and one computation runs in the background (never two at a time for a key: a revision that moves faster than a
    /// computation takes does not stack them). With nothing that recent, the caller waits as in <see cref="GetAsync"/>.
    /// A background computation that fails is logged and not cached: the kept answer is served until it is too old,
    /// then a caller waits and gets the error. <paramref name="maxStale"/> of zero (or a disabled cache) always waits.
    /// </summary>
    public Task<T> GetOrStaleAsync<T>(string key, long revision, Func<Task<T>> factory, TimeSpan maxStale, CancellationToken ct) where T : class
    {
        if (options.Value.CacheSeconds <= 0 || maxStale <= TimeSpan.Zero) return GetAsync(key, revision, factory, ct);

        async Task<T> Compute()
        {
            var value = await factory();
            _kept[key] = new Kept(clock.GetUtcNow(), value);
            return value;
        }

        var now = clock.GetUtcNow();
        _entries.TryGetValue(key, out var entry);
        if (entry is not null && entry.Revision == revision && entry.Expires > now && entry.Value.Value.IsCompletedSuccessfully)
            return Task.FromResult((T)entry.Value.Value.Result);
        if (!_kept.TryGetValue(key, out var kept) || now - kept.ComputedAt > maxStale) return GetAsync(key, revision, Compute, ct);

        if (entry is null || entry.Value.Value.IsCompleted) _ = RefreshAsync(key, revision, Compute);
        return Task.FromResult((T)kept.Value);
    }

    private async Task RefreshAsync<T>(string key, long revision, Func<Task<T>> compute) where T : class
    {
        try
        {
            await GetAsync(key, revision, compute, CancellationToken.None);
        }
        catch (Exception e)
        {
            _log.LogWarning(e, "Computing the read model {Key} in the background failed; the previous answer stays in use", key);
        }
    }

    private void Trim(DateTimeOffset now, int max)
    {
        foreach (var e in _entries)
            if (e.Value.Expires <= now) _entries.TryRemove(e);
        if (_entries.Count <= max) return;
        foreach (var e in _entries.OrderBy(e => e.Value.Expires).Take(_entries.Count - max).ToList())
            _entries.TryRemove(e);
    }
}
