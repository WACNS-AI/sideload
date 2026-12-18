using IPAHub.Domain;

namespace IPAHub.Application.Publication.Custom;

/// <summary>
/// A compact in-memory index of a stored catalog snapshot too large to hold (spec §11 targets 500,000 listings): per
/// listing only the fields <see cref="ExportFilter.Apply"/> filters and orders by, plus where its line is in the file.
/// Built once per generation by one pass over the file (<see cref="BuildAsync"/>). A build then filters the index, which
/// is kept in the order <see cref="ExportFilter.Apply"/> ranks by (most recently updated first, then application id,
/// then variant id, then stored order), stops at the filter's limit, and reads only those lines from the file
/// (<see cref="PublishedCatalogSnapshot.ReadAtAsync"/>) — so a cache miss parses at most <c>Limit</c> listings instead
/// of the whole catalog, and memory stays a few dozen bytes per listing instead of the listing itself.
/// </summary>
public sealed class SnapshotIndex
{
    /// <summary>Filter and order fields of one listing. <see cref="Score"/> is NaN when the listing has none, which
    /// fails every minimum like a missing score does.</summary>
    private readonly record struct Entry(
        long Offset, int Length, long DateUtcTicks, long ApplicationId, long VariantId, double Score,
        int SourceStart, int SourceCount, AppCategory Category, ModificationType Modification, bool Verified);

    /// <summary>A located listing line: where to read it and which listing it must be.</summary>
    public readonly record struct Hit(long Offset, int Length, long ApplicationId, long VariantId);

    private readonly Entry[] _entries;
    private readonly long[] _sources;

    private SnapshotIndex(CatalogSnapshot header, Entry[] entries, long[] sources)
    {
        Header = header;
        _entries = entries;
        _sources = sources;
    }

    /// <summary>Revision, generation time and sources of the snapshot; <see cref="CatalogSnapshot.Apps"/> is empty.</summary>
    public CatalogSnapshot Header { get; }

    /// <summary>How many listings the snapshot holds.</summary>
    public int Count => _entries.Length;

    /// <summary>Indexes a format 2 snapshot (<see cref="PublishedCatalogSnapshot.ScanAsync"/>), with the same exceptions.
    /// The caller keeps ownership of <paramref name="input"/>.</summary>
    public static async Task<SnapshotIndex> BuildAsync(Stream input, CancellationToken ct)
    {
        var entries = new List<Entry>();
        var sources = new List<long>();
        var header = await PublishedCatalogSnapshot.ScanAsync(input, (offset, length, app) =>
        {
            var start = sources.Count;
            sources.AddRange(app.SourceIds);
            entries.Add(new Entry(offset, length, SortDate(app).UtcTicks, app.ApplicationId, app.VariantId, app.QualityScore ?? double.NaN,
                start, app.SourceIds.Count, app.Category, app.Modification, app.Verified));
        }, ct);

        var array = entries.ToArray();
        entries = null;
        // The order of ExportFilter.Apply: OrderByDescending(date).ThenBy(application).ThenBy(variant), stable, so equal
        // keys keep stored order — which is offset order.
        Array.Sort(array, static (a, b) =>
        {
            var c = b.DateUtcTicks.CompareTo(a.DateUtcTicks);
            if (c == 0) c = a.ApplicationId.CompareTo(b.ApplicationId);
            if (c == 0) c = a.VariantId.CompareTo(b.VariantId);
            return c != 0 ? c : a.Offset.CompareTo(b.Offset);
        });
        return new SnapshotIndex(header, array, sources.ToArray());
    }

    /// <summary>The listings <paramref name="filter"/> keeps before its per-listing shaping: the first <c>Limit</c>
    /// (all when it has none) in ranking order, returned in offset order for one forward pass over the file. Applying
    /// <paramref name="filter"/> to exactly these listings gives the result of applying it to the whole snapshot.</summary>
    public IReadOnlyList<Hit> Select(ExportFilter filter)
    {
        var cats = filter.Categories is { Count: > 0 } c ? c : null;
        var mods = filter.Modifications is { Count: > 0 } m ? m : null;
        var srcs = filter.SourceIds is { Count: > 0 } s ? s : null;
        long? since = filter.UpdatedWithinDays is { } days ? Header.GeneratedAt.AddDays(-days).UtcTicks : null;
        var limit = filter.Limit ?? int.MaxValue;

        var hits = new List<Hit>(Math.Min(limit, 1024));
        foreach (var e in _entries)
        {
            if (hits.Count >= limit) break;
            if (cats is not null && !cats.Contains(e.Category)) continue;
            if (mods is not null && !mods.Contains(e.Modification)) continue;
            if (filter.VerifiedOnly && !e.Verified) continue;
            if (since is { } t && e.DateUtcTicks < t) continue;
            if (filter.MinScore is { } min && !(e.Score >= min)) continue;
            if (srcs is not null && !AnySource(e, srcs)) continue;
            hits.Add(new Hit(e.Offset, e.Length, e.ApplicationId, e.VariantId));
        }

        hits.Sort(static (a, b) => a.Offset.CompareTo(b.Offset));
        return hits;
    }

    private bool AnySource(in Entry e, IReadOnlySet<long> wanted)
    {
        for (var i = e.SourceStart; i < e.SourceStart + e.SourceCount; i++)
            if (wanted.Contains(_sources[i])) return true;
        return false;
    }

    /// <summary>The date <see cref="ExportFilter.Apply"/> filters and ranks by.</summary>
    private static DateTimeOffset SortDate(ExportApp app) => app.Latest.ReleaseDate ?? app.UpdatedAt;
}
