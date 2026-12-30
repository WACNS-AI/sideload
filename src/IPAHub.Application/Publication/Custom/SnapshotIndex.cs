using IPAHub.Domain;

namespace IPAHub.Application.Publication.Custom;

/// <summary>
/// A compact in-memory index of a stored catalog snapshot too large to hold (spec §11 targets 500,000 listings): per
/// listing only the fields <see cref="ExportFilter.Apply"/> filters and orders by, plus where its line is in the file.
/// Built once per generation by one pass over the file (<see cref="BuildAsync"/>). A build then filters the index, which
/// is kept in the order <see cref="ExportFilter.Apply"/> ranks by (most recently updated first, then application id,
/// then variant id, then stored order), stops at the filter's limit (a source allowlist ranks its candidates first, since
/// a listing that loses versions to it is judged on the remaining ones), and reads only those lines from the file
/// (<see cref="PublishedCatalogSnapshot.ReadAtAsync"/>) — so a cache miss parses at most <c>Limit</c> listings instead
/// of the whole catalog, and memory stays a few dozen bytes per listing instead of the listing itself.
/// </summary>
public sealed class SnapshotIndex
{
    /// <summary>Filter and order fields of one listing. <see cref="Score"/> is NaN when the listing has none, which
    /// fails every minimum like a missing score does. <see cref="SourceStart"/>/<see cref="SourceCount"/> locate its
    /// <see cref="VersionSource"/> runs: the sources its versions link to, which the source allowlist is judged on.</summary>
    private readonly record struct Entry(
        long Offset, int Length, long DateUtcTicks, long ApplicationId, long VariantId, double Score,
        int SourceStart, int SourceCount, AppCategory Category, ModificationType Modification, bool Verified,
        long DuplicateOf);

    /// <summary>One source the versions of a listing link to (<see cref="ExportVersion.SourceId"/>), with the newest
    /// <see cref="ExportVersion.KnownDate"/> among those versions (<see cref="NoDate"/> when none is known): enough to
    /// judge the listing as <see cref="ExportFilter.Apply"/> does after its source allowlist removed other sources'
    /// versions (<see cref="ExportFilter.Recency"/>).</summary>
    private readonly record struct VersionSource(long SourceId, long NewestKnownUtcTicks);

    private const long NoDate = long.MinValue;

    /// <summary>A located listing line: where to read it and which listing it must be.</summary>
    public readonly record struct Hit(long Offset, int Length, long ApplicationId, long VariantId);

    private readonly Entry[] _entries;
    private readonly VersionSource[] _sources;
    /// <summary>Entry position of each variant that another listing repeats (few).</summary>
    private readonly Dictionary<long, int> _originals = [];

    /// <summary><see cref="ExportApp.RepeatedLinks"/> of each listing that repeats another (few).</summary>
    private readonly Dictionary<long, IReadOnlyList<RepeatedLink>> _repeated;

    private SnapshotIndex(CatalogSnapshot header, Entry[] entries, VersionSource[] sources, Dictionary<long, IReadOnlyList<RepeatedLink>> repeated)
    {
        _repeated = repeated;
        Header = header;
        _entries = entries;
        _sources = sources;
        var wanted = entries.Where(e => e.DuplicateOf != 0).Select(e => e.DuplicateOf).ToHashSet();
        if (wanted.Count == 0) return;
        for (var i = 0; i < entries.Length; i++)
            if (wanted.Contains(entries[i].VariantId)) _originals[entries[i].VariantId] = i;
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
        var sources = new List<VersionSource>();
        var repeated = new Dictionary<long, IReadOnlyList<RepeatedLink>>();
        var header = await PublishedCatalogSnapshot.ScanAsync(input, (offset, length, app) =>
        {
            var start = sources.Count;
            foreach (var v in app.Versions)
            {
                var date = v.KnownDate?.UtcTicks ?? NoDate;
                var i = start;
                while (i < sources.Count && sources[i].SourceId != v.SourceId) i++;
                if (i == sources.Count) sources.Add(new VersionSource(v.SourceId, date));
                else if (date > sources[i].NewestKnownUtcTicks) sources[i] = sources[i] with { NewestKnownUtcTicks = date };
            }

            if (app.DuplicateOfVariantId is not null && app.RepeatedLinks is { } links) repeated[app.VariantId] = links;
            entries.Add(new Entry(offset, length, SortDate(app).UtcTicks, app.ApplicationId, app.VariantId, app.QualityScore ?? double.NaN,
                start, sources.Count - start, app.Category, app.Modification, app.Verified,
                app.DuplicateOfVariantId ?? 0));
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
        return new SnapshotIndex(header, array, sources.ToArray(), repeated);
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

        // A listing the source allowlist removed versions from is judged on the remaining versions alone, which can
        // move it in the ranking: collect every candidate with its own date, rank, then take the limit.
        if (srcs is not null)
        {
            var candidates = new List<(Entry Entry, long Date)>();
            foreach (var e in _entries)
            {
                if (cats is not null && !cats.Contains(e.Category)) continue;
                if (mods is not null && !mods.Contains(e.Modification)) continue;
                if (filter.VerifiedOnly && !e.Verified) continue;
                if (filter.MinScore is { } min && !(e.Score >= min)) continue;
                if (RecencyWithin(e, srcs) is not { } date) continue;
                // Unknown recency (NoDate) is not "updated within" any window, and ranks last like DateTimeOffset.MinValue.
                if (since is { } t && (date == NoDate || date < t)) continue;
                if (IsRepeated(e, filter, since)) continue;
                candidates.Add((e, date == NoDate ? DateTimeOffset.MinValue.UtcTicks : date));
            }

            // Apply's order: recency descending, then application, then variant, then stored order (offset).
            candidates.Sort(static (a, b) =>
            {
                var c = b.Date.CompareTo(a.Date);
                if (c == 0) c = a.Entry.ApplicationId.CompareTo(b.Entry.ApplicationId);
                if (c == 0) c = a.Entry.VariantId.CompareTo(b.Entry.VariantId);
                return c != 0 ? c : a.Entry.Offset.CompareTo(b.Entry.Offset);
            });
            var kept = candidates.Take(limit).Select(x => new Hit(x.Entry.Offset, x.Entry.Length, x.Entry.ApplicationId, x.Entry.VariantId)).ToList();
            kept.Sort(static (a, b) => a.Offset.CompareTo(b.Offset));
            return kept;
        }

        var hits = new List<Hit>(Math.Min(limit, 1024));
        foreach (var e in _entries)
        {
            if (hits.Count >= limit) break;
            if (cats is not null && !cats.Contains(e.Category)) continue;
            if (mods is not null && !mods.Contains(e.Modification)) continue;
            if (filter.VerifiedOnly && !e.Verified) continue;
            if (since is { } t && e.DateUtcTicks < t) continue;
            if (filter.MinScore is { } min && !(e.Score >= min)) continue;
            if (IsRepeated(e, filter, since)) continue;
            hits.Add(new Hit(e.Offset, e.Length, e.ApplicationId, e.VariantId));
        }

        hits.Sort(static (a, b) => a.Offset.CompareTo(b.Offset));
        return hits;
    }

    /// <summary>Whether <paramref name="e"/> is left out because its original is in the result with the same files.</summary>
    private bool IsRepeated(in Entry e, ExportFilter filter, long? since) =>
        e.DuplicateOf != 0 && Passes(e.DuplicateOf, filter, since)
        && ExportFilter.StillRepeats(_repeated.GetValueOrDefault(e.VariantId), filter.SourceIds);

    /// <summary>Whether the listing of <paramref name="variantId"/> passes every condition of <paramref name="filter"/>
    /// (before its limit): then a listing that only repeats it is left out, as in <see cref="ExportFilter.Apply"/>.</summary>
    private bool Passes(long variantId, ExportFilter filter, long? since)
    {
        if (!_originals.TryGetValue(variantId, out var i)) return false;
        var e = _entries[i];
        if (filter.Categories is { Count: > 0 } cats && !cats.Contains(e.Category)) return false;
        if (filter.Modifications is { Count: > 0 } mods && !mods.Contains(e.Modification)) return false;
        if (filter.VerifiedOnly && !e.Verified) return false;
        if (filter.MinScore is { } min && !(e.Score >= min)) return false;
        var date = filter.SourceIds is { Count: > 0 } srcs ? RecencyWithin(e, srcs) : e.DateUtcTicks;
        return date is { } d && (since is not { } t || d != NoDate && d >= t);
    }

    /// <summary>
    /// The listing under the source allowlist <paramref name="allowed"/>, as <see cref="ExportFilter.Apply"/> judges it:
    /// null when none of its versions links to an allowed source (the listing is left out); its usual date when every
    /// version does; otherwise the newest known date among the remaining versions (<see cref="NoDate"/> when none is
    /// known), never the listing-wide date that the removed sources move (<see cref="ExportFilter.Recency"/>).
    /// </summary>
    private long? RecencyWithin(in Entry e, IReadOnlySet<long> allowed)
    {
        var any = false;
        var trimmed = false;
        var newest = NoDate;
        for (var i = e.SourceStart; i < e.SourceStart + e.SourceCount; i++)
        {
            var vs = _sources[i];
            if (!allowed.Contains(vs.SourceId))
            {
                trimmed = true;
                continue;
            }

            any = true;
            if (vs.NewestKnownUtcTicks > newest) newest = vs.NewestKnownUtcTicks;
        }

        if (!any) return null;
        return trimmed ? newest : e.DateUtcTicks;
    }

    /// <summary>The date <see cref="ExportFilter.Apply"/> filters and ranks by when no version is removed.</summary>
    private static DateTimeOffset SortDate(ExportApp app) => ExportFilter.Recency(app, versionsRemoved: false) ?? app.UpdatedAt;
}
