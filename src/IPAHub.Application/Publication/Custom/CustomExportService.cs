using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using IPAHub.Application.Ports;
using IPAHub.Application.Publication.Exporters;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace IPAHub.Application.Publication.Custom;

public sealed class CustomRepoOptions
{
    public const string Section = "CustomRepos";
    /// <summary>Upper bound of the output cache, in bytes of cached JSON. An output larger than this is served but not
    /// cached.</summary>
    public long CacheSizeLimitBytes { get; set; } = 64L * 1024 * 1024;
    /// <summary>How long one built output is reused within a publication generation (also the client max-age).</summary>
    public int CacheSeconds { get; set; } = 300;
    /// <summary>Concurrent builds on a cache miss; further misses wait.</summary>
    public int MaxConcurrentBuilds { get; set; } = 2;
}

public enum CustomExportStatus
{
    Ok,
    /// <summary>Nothing has been published yet; custom repositories follow the published generation.</summary>
    NoPublication,
}

/// <summary>One built custom repository. <see cref="ETag"/> is strong and derived from the generation, the canonical
/// query and the content.</summary>
public sealed record CustomExport(CustomExportStatus Status, string? Generation, byte[] Body, string? ETag, int Entries, DateTimeOffset BuiltAt)
{
    public static CustomExport NoPublication { get; } = new(CustomExportStatus.NoPublication, null, [], null, 0, default);
}

/// <summary>
/// Builds /custom/{installer}/{filters}.json and /custom/{installer}.json?{filters} (spec §11) from the catalog snapshot the current generation was published from
/// (<see cref="CatalogSnapshotCache.GetForGenerationAsync"/>), with the same filter semantics as the static editions
/// (<see cref="ExportFilter.Apply"/>), and keeps the output in a bounded in-memory cache keyed by (current publication
/// generation, canonical query). A new publication or a rollback therefore starts a fresh cache generation, and the
/// output follows the generation named in X-Generation, not unpublished catalog changes.
/// </summary>
public sealed class CustomExportService : IDisposable
{
    private readonly CatalogSnapshotCache _snapshots;
    private readonly IPublicationStore _store;
    private readonly Dictionary<string, ICatalogExporter> _exporters;
    private readonly IOptions<PublicationOptions> _publication;
    private readonly CustomRepoOptions _options;
    private readonly TimeProvider _clock;
    private readonly ILogger<CustomExportService> _log;
    private readonly MemoryCache _cache;
    private readonly SemaphoreSlim _builds;
    private long _builtCount;

    public CustomExportService(CatalogSnapshotCache snapshots, IPublicationStore store, IEnumerable<ICatalogExporter> exporters,
        IOptions<PublicationOptions> publication, IOptions<CustomRepoOptions> options, TimeProvider clock, ILogger<CustomExportService> log)
    {
        _snapshots = snapshots;
        _store = store;
        _exporters = exporters.ToDictionary(e => e.Key, StringComparer.OrdinalIgnoreCase);
        _publication = publication;
        _options = options.Value;
        _clock = clock;
        _log = log;
        // A private cache: a size limit on the shared IMemoryCache would force every other user to set entry sizes.
        _cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = Math.Max(1, _options.CacheSizeLimitBytes) });
        _builds = new SemaphoreSlim(Math.Max(1, _options.MaxConcurrentBuilds));
    }

    /// <summary>How many outputs have been built (cache misses), for diagnostics and tests.</summary>
    public long Builds => Interlocked.Read(ref _builtCount);

    public TimeSpan MaxAge => TimeSpan.FromSeconds(Math.Max(1, _options.CacheSeconds));

    public async Task<CustomExport> GetAsync(CustomRepoQuery query, CancellationToken ct)
    {
        var generation = _store.CurrentGeneration();
        if (generation is null) return CustomExport.NoPublication;

        var key = generation + "\n" + query.CacheKey;
        if (_cache.TryGetValue(key, out CustomExport? hit) && hit is not null) return hit;

        await _builds.WaitAsync(ct);
        try
        {
            if (_cache.TryGetValue(key, out hit) && hit is not null) return hit;
            var built = await BuildAsync(query, generation, ct);
            _cache.Set(key, built, new MemoryCacheEntryOptions
            {
                Size = built.Body.Length + (key.Length * 2) + 256,
                AbsoluteExpirationRelativeToNow = MaxAge,
            });
            return built;
        }
        finally
        {
            _builds.Release();
        }
    }

    private async Task<CustomExport> BuildAsync(CustomRepoQuery query, string generation, CancellationToken ct)
    {
        if (!_exporters.TryGetValue(query.Installer, out var exporter))
            throw new InvalidOperationException($"No exporter is registered for installer '{query.Installer}'.");

        var started = _clock.GetTimestamp();
        var now = _clock.GetUtcNow();
        var (lease, apps) = await SelectAsync(query.ToFilter(), generation, now, ct);
        var (snapshot, published) = (lease.Snapshot, lease.Published);
        var view = published ? snapshot : snapshot with { GeneratedAt = now };
        var identity = Identity(query);
        var sourceUrl = SourceUrl(query);

        byte[] body;
        using (var ms = new MemoryStream())
        {
            if (exporter is ISourceUrlExporter withUrl) withUrl.Write(ms, apps, identity, view, sourceUrl);
            else exporter.Write(ms, apps, identity, view);
            body = ms.ToArray();
        }

        var contentHash = Convert.ToHexStringLower(SHA256.HashData(body));
        var tag = SHA256.HashData(Encoding.UTF8.GetBytes(generation + "\n" + query.CacheKey + "\n" + contentHash));
        var etag = "\"" + Convert.ToHexStringLower(tag)[..32] + "\"";
        Interlocked.Increment(ref _builtCount);
        _log.LogInformation("Built custom repository {Installer}?{Query} for generation {Generation} from the {Origin} catalog (revision {Revision}): {Listings} listings, {Bytes} bytes, {Ms} ms",
            query.Installer, query.CanonicalQuery, generation, published ? lease.Streamed ? "published (streamed)" : "published" : "live",
            snapshot.CatalogRevision, apps.Count, body.Length,
            (int)_clock.GetElapsedTime(started).TotalMilliseconds);
        return new CustomExport(CustomExportStatus.Ok, generation, body, etag, apps.Count, published ? snapshot.GeneratedAt : now);
    }

    /// <summary>The listings of one output, from the generation's snapshot. The generation's own snapshot is used as
    /// published, so "updatedWithin" is relative to the publication time and agrees with the static files of the same
    /// X-Generation; the live fallback is relative to the time of this build. A catalog too large to hold is read from the
    /// stored file one listing at a time, holding at most one output; if that file proves unreadable past its header, the
    /// generation is marked so and this build (and later ones) use the live catalog.</summary>
    private async Task<(SnapshotLease Lease, IReadOnlyList<ExportApp> Apps)> SelectAsync(ExportFilter filter, string generation, DateTimeOffset now,
        CancellationToken ct)
    {
        var lease = await _snapshots.GetForGenerationAsync(generation, ct);
        if (!lease.Streamed) return (lease, filter.Apply(lease.Published ? lease.Snapshot : lease.Snapshot with { GeneratedAt = now }));
        try
        {
            return (lease, await StreamingFilter.ApplyAsync(filter, lease.Snapshot, lease.ReadListingsAsync(ct), ct));
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or IOException)
        {
            _snapshots.MarkUnreadable(generation, ex);
        }

        lease = await _snapshots.GetForGenerationAsync(generation, ct);
        if (lease.Streamed) throw new InvalidOperationException($"The catalog snapshot of generation {generation} is unreadable.");
        return (lease, filter.Apply(lease.Published ? lease.Snapshot : lease.Snapshot with { GeneratedAt = now }));
    }

    /// <summary>
    /// The canonical URL of this output, with the filters in the path: {base}/custom/{installer}/{canonical path}.json
    /// (<see cref="CustomRepoQuery.CanonicalPath"/>). AltStore and SideStore derive a source's identity from its URL
    /// without the query string, so two custom repositories that differed only in the query collided there; the path
    /// form gives every filter its own identity. The query form keeps working and names this URL as well.
    /// </summary>
    public string SourceUrl(CustomRepoQuery query) => SourceUrl(_publication.Value.BaseUrl, query);

    /// <inheritdoc cref="SourceUrl(CustomRepoQuery)"/>
    public static string SourceUrl(string baseUrl, CustomRepoQuery query) =>
        baseUrl.TrimEnd('/') + "/custom/" + query.Installer + "/" + query.CanonicalPath + ".json";

    /// <summary>
    /// Same repository identity as the static files, but with a distinct identifier per canonical query, for installers
    /// that key sources by identifier. AltStore and SideStore ignore it and key sources by URL, which
    /// <see cref="SourceUrl(CustomRepoQuery)"/> keeps distinct per filter.
    /// </summary>
    public RepositoryIdentity Identity(CustomRepoQuery query)
    {
        var o = _publication.Value;
        var suffix = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(query.CacheKey)))[..10];
        return new RepositoryIdentity(o.RepositoryName + " (custom)", o.RepositoryIdentifier + ".custom." + query.Installer + "." + suffix,
            o.BaseUrl.TrimEnd('/'), o.IconUrl, o.Description, o.Website);
    }

    public void Dispose()
    {
        _cache.Dispose();
        _builds.Dispose();
    }
}
