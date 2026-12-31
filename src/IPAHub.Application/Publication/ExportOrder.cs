namespace IPAHub.Application.Publication;

/// <summary>The order of the listings in an output file. Installers show a feed in the order it is written.</summary>
public enum ExportSort
{
    /// <summary>Most recently updated first (<see cref="ExportFilter.Recency"/>). The default of every feed: LiveContainer's
    /// source browser (LCAltStoreSourcesView.swift) shows only the first 50 listings of a source, so the start of the file is what people see.</summary>
    Updated,

    /// <summary>By name: letters first, then digits, then symbols, ignoring case.</summary>
    Name,

    /// <summary>Highest quality score first, unknown last.</summary>
    Score,
}

/// <summary>Puts listings in the order of an <see cref="ExportSort"/>. Every order is total (it ends with the ids), so the
/// same catalog always gives the same file.</summary>
public static class ExportOrder
{
    /// <summary>Most recently updated first, then ids. Unknown recency (a listing trimmed by a source allowlist whose
    /// remaining builds have no known date) goes last.</summary>
    public static IOrderedEnumerable<ExportApp> MostRecentFirst(IEnumerable<ExportApp> apps, Func<ExportApp, DateTimeOffset?>? recency = null) =>
        apps.OrderByDescending(a => (recency is null ? ExportFilter.Recency(a, versionsRemoved: false) : recency(a)) ?? DateTimeOffset.MinValue)
            .ThenBy(a => a.ApplicationId).ThenBy(a => a.VariantId);

    /// <summary>Reorders listings that are already most recent first; equal names or scores stay in that order.</summary>
    public static IEnumerable<ExportApp> Arrange(IEnumerable<ExportApp> mostRecentFirst, ExportSort sort) => sort switch
    {
        ExportSort.Updated => mostRecentFirst,
        ExportSort.Name => mostRecentFirst.OrderBy(a => NameGroup(a.Name)).ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase),
        ExportSort.Score => mostRecentFirst.OrderByDescending(a => a.QualityScore ?? double.NegativeInfinity),
        _ => throw new ArgumentOutOfRangeException(nameof(sort), sort, null),
    };

    /// <summary>0 for a name that starts with a letter (of any script), 1 for a digit, 2 for anything else, so a list by
    /// name does not open with "!Download" and "$?".</summary>
    private static int NameGroup(string name)
    {
        if (string.IsNullOrEmpty(name)) return 2;
        return char.IsLetter(name, 0) ? 0 : char.IsDigit(name, 0) ? 1 : 2;
    }
}
