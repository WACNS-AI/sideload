using IPAHub.Domain;

namespace IPAHub.Application.Publication;

/// <summary>Which listings go into one output file. Every filter is applied in <see cref="ExportFilter.Apply"/> so all
/// exporters agree on what "games" or "recent" means.</summary>
public sealed record ExportFilter
{
    /// <summary>Stable key used in file names and PublicationFiles.FilterKey, e.g. "all", "games", "lite".</summary>
    public required string Key { get; init; }
    public IReadOnlySet<AppCategory>? Categories { get; init; }
    public IReadOnlySet<ModificationType>? Modifications { get; init; }
    public bool VerifiedOnly { get; init; }
    public int? UpdatedWithinDays { get; init; }
    public double? MinScore { get; init; }
    /// <summary>
    /// Source allowlist: a listing keeps only the versions whose published link comes from one of these sources
    /// (<see cref="ExportVersion.SourceId"/>), and is left out when none remain, so every download URL in the output
    /// comes from an allowed source. The newest remaining version becomes the listing's latest, and the
    /// <see cref="UpdatedWithinDays"/> and <see cref="Limit"/> recency checks judge a listing that lost versions on the
    /// remaining ones alone (<see cref="Recency"/>), never on the listing-wide update time that the removed sources move.
    /// The snapshot holds one link per
    /// version (the reader's preferred one), so a version whose preferred link is from another source is left out even
    /// when an allowed source lists it too.
    /// </summary>
    public IReadOnlySet<long>? SourceIds { get; init; }
    /// <summary>Maximum listings (most recently updated first, by <see cref="Recency"/>). Null means no cap.</summary>
    public int? Limit { get; init; }
    /// <summary>The order of the output. It never changes which listings <see cref="Limit"/> keeps: those are the most
    /// recently updated ones whatever the order.</summary>
    public ExportSort Sort { get; init; } = ExportSort.Updated;
    /// <summary>Maximum versions per listing in the output, newest first. Null keeps all. Versions with a known date
    /// (<see cref="ExportVersion.KnownDate"/>) fill the slots first, so a format that requires dates does not lose a
    /// listing whose newest builds are undated while older dated ones exist; undated ones fill any slots left.</summary>
    public int? MaxVersionsPerApp { get; init; }

    public IReadOnlyList<ExportApp> Apply(CatalogSnapshot snapshot)
    {
        IEnumerable<ExportApp> q = snapshot.Apps;
        // Listings the source allowlist removed versions from: their recency is judged on the remaining versions alone.
        var trimmed = new HashSet<(long, long)>();
        if (SourceIds is { Count: > 0 } srcs)
        {
            var kept = new List<ExportApp>(snapshot.Apps.Count);
            foreach (var app in snapshot.Apps)
            {
                if (RestrictToSources(app, srcs) is not { } r) continue;
                if (r.Versions.Count != app.Versions.Count) trimmed.Add((r.ApplicationId, r.VariantId));
                kept.Add(r);
            }

            q = kept;
        }

        DateTimeOffset? RecencyOf(ExportApp a) => Recency(a, trimmed.Contains((a.ApplicationId, a.VariantId)));
        if (Categories is { Count: > 0 } cats) q = q.Where(a => cats.Contains(a.Category));
        if (Modifications is { Count: > 0 } mods) q = q.Where(a => mods.Contains(a.Modification));
        if (VerifiedOnly) q = q.Where(a => a.Verified);
        if (UpdatedWithinDays is { } days)
        {
            var since = snapshot.GeneratedAt.AddDays(-days);
            q = q.Where(a => RecencyOf(a) is { } r && r >= since);
        }

        if (MinScore is { } min) q = q.Where(a => a.QualityScore is { } s && s >= min);

        // A listing that only repeats another one's files is left out where that one is present with them, before the limit counts.
        var passed = q.ToList();
        var present = passed.Select(a => a.VariantId).ToHashSet();
        q = passed.Where(a => a.DuplicateOfVariantId is not { } original || !present.Contains(original) || !StillRepeats(a.RepeatedLinks, SourceIds));

        // Unknown recency (a trimmed listing whose remaining builds have no known date) sorts last.
        q = ExportOrder.MostRecentFirst(q, RecencyOf);
        if (Limit is { } limit) q = q.Take(limit);
        // Deterministic order for output (spec §11): the chosen sort, then recency, then ids.
        var list = ExportOrder.Arrange(q, Sort).ToList();
        if (MaxVersionsPerApp is { } maxV)
            list = list.Select(a => a.Versions.Count <= maxV ? a : a with { Versions = TakeVersions(a.Versions, maxV) }).ToList();

        return list;
    }

    /// <summary>
    /// When the listing was last updated, for <see cref="UpdatedWithinDays"/> and <see cref="Limit"/>: the known date
    /// (<see cref="ExportVersion.KnownDate"/>: release date, else first seen) of its latest version, else
    /// <see cref="ExportApp.UpdatedAt"/>. When the source allowlist removed some of its versions
    /// (<paramref name="versionsRemoved"/>) the listing is judged on the remaining versions alone: the newest known date
    /// among them, never <see cref="ExportApp.UpdatedAt"/>, which moves with the removed sources' activity too. Such a
    /// listing whose remaining builds have no known date has unknown recency (null): it is not "updated within" any
    /// window and ranks last for the limit.
    /// </summary>
    public static DateTimeOffset? Recency(ExportApp app, bool versionsRemoved) =>
        versionsRemoved ? app.Versions.Max(v => v.KnownDate) : app.Latest.KnownDate ?? app.UpdatedAt;

    /// <summary>Whether every file a repeated listing keeps under the source allowlist is also one its original keeps.</summary>
    public static bool StillRepeats(IReadOnlyList<RepeatedLink>? links, IReadOnlySet<long>? allowed) =>
        links is null || allowed is not { Count: > 0 }
        || links.All(l => !allowed.Contains(l.SourceId) || l.OriginalSourceIds.Any(allowed.Contains));

    /// <summary>The listing with only the versions linked from <paramref name="sources"/>, or null when none are.</summary>
    private static ExportApp? RestrictToSources(ExportApp app, IReadOnlySet<long> sources)
    {
        if (app.Versions.All(v => sources.Contains(v.SourceId)))
            return app.SourceIds.All(sources.Contains) ? app : app with { SourceIds = app.SourceIds.Where(sources.Contains).ToList() };
        var versions = app.Versions.Where(v => sources.Contains(v.SourceId)).ToList();
        if (versions.Count == 0) return null;
        return app with { Versions = versions, SourceIds = app.SourceIds.Where(sources.Contains).ToList() };
    }

    /// <summary>The first <paramref name="max"/> versions, preferring dated ones, in their original (newest-first) order.</summary>
    private static List<ExportVersion> TakeVersions(IReadOnlyList<ExportVersion> versions, int max)
    {
        var keep = versions.Select((v, i) => (v, i)).Where(x => x.v.KnownDate is not null).Take(max).Select(x => x.i).ToHashSet();
        foreach (var (_, i) in versions.Select((v, i) => (v, i)).Where(x => x.v.KnownDate is null))
        {
            if (keep.Count >= max) break;
            keep.Add(i);
        }

        return versions.Where((_, i) => keep.Contains(i)).ToList();
    }
}

/// <summary>Writes one installer format. Implementations must be deterministic: same snapshot and filter, same bytes.</summary>
public interface ICatalogExporter
{
    /// <summary>Format key, e.g. "altstore", "esign", "scarlet". Used in file names: repo.{key}.json.</summary>
    string Key { get; }
    string AdapterVersion { get; }

    void Write(Stream output, IReadOnlyList<ExportApp> apps, RepositoryIdentity identity, CatalogSnapshot snapshot);
}
