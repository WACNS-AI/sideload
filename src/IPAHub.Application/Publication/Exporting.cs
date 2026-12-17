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
    public IReadOnlySet<long>? SourceIds { get; init; }
    /// <summary>Maximum listings (most recently updated first). Null means no cap.</summary>
    public int? Limit { get; init; }
    /// <summary>Maximum versions per listing in the output. Null keeps all.</summary>
    public int? MaxVersionsPerApp { get; init; }

    public IReadOnlyList<ExportApp> Apply(CatalogSnapshot snapshot)
    {
        IEnumerable<ExportApp> q = snapshot.Apps;
        if (Categories is { Count: > 0 } cats) q = q.Where(a => cats.Contains(a.Category));
        if (Modifications is { Count: > 0 } mods) q = q.Where(a => mods.Contains(a.Modification));
        if (VerifiedOnly) q = q.Where(a => a.Verified);
        if (UpdatedWithinDays is { } days)
        {
            var since = snapshot.GeneratedAt.AddDays(-days);
            q = q.Where(a => (a.Latest.ReleaseDate ?? a.UpdatedAt) >= since);
        }

        if (MinScore is { } min) q = q.Where(a => a.QualityScore is { } s && s >= min);
        if (SourceIds is { Count: > 0 } srcs) q = q.Where(a => a.SourceIds.Any(srcs.Contains));

        q = q.OrderByDescending(a => a.Latest.ReleaseDate ?? a.UpdatedAt).ThenBy(a => a.ApplicationId).ThenBy(a => a.VariantId);
        if (Limit is { } limit) q = q.Take(limit);
        var list = q.ToList();
        if (MaxVersionsPerApp is { } maxV)
            list = list.Select(a => a.Versions.Count <= maxV ? a : a with { Versions = a.Versions.Take(maxV).ToList() }).ToList();

        // Deterministic order for output (spec §11): by name, then id.
        return list.OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase).ThenBy(a => a.ApplicationId).ThenBy(a => a.VariantId).ToList();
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
