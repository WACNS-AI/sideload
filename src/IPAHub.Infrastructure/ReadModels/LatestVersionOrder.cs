using IPAHub.Domain;

namespace IPAHub.Infrastructure.ReadModels;

/// <summary>One published version as the "latest version" rule sees it.</summary>
internal readonly record struct VersionRank(string VersionRaw, string BuildRaw, DateTime? ReleaseDate, DateTime FirstSeenAt, long Id);

/// <summary>
/// The "latest version" rule of the exports (/repo.json and the other installer files), so the API's
/// <c>latestVersion</c> names the same build: the highest version by <see cref="VersionOrdering"/> on the raw version,
/// then on the raw build number; ties (equal versions, e.g. "1.2" and "1.2.0", or one build in two variants) go to the
/// newer release date (a known date before an unknown one), then the later first-seen time, then the higher id. Dates
/// never outrank the version: an undated old build first seen today is not newer than a dated newer build.
/// </summary>
internal sealed class LatestVersionOrder : IComparer<VersionRank>
{
    public static readonly LatestVersionOrder Instance = new();

    /// <summary>Ascending: the latest version compares greatest.</summary>
    public int Compare(VersionRank x, VersionRank y)
    {
        var c = VersionOrdering.Instance.Compare(x.VersionRaw, y.VersionRaw);
        if (c != 0) return c;
        c = VersionOrdering.Instance.Compare(x.BuildRaw, y.BuildRaw);
        if (c != 0) return c;
        c = Nullable.Compare(x.ReleaseDate, y.ReleaseDate);
        if (c != 0) return c;
        c = x.FirstSeenAt.CompareTo(y.FirstSeenAt);
        return c != 0 ? c : x.Id.CompareTo(y.Id);
    }

    /// <summary>The latest of <paramref name="rows"/> (which must not be empty) by <paramref name="rank"/>.</summary>
    public static T Latest<T>(IEnumerable<T> rows, Func<T, VersionRank> rank) => rows.MaxBy(rank, Instance)!;

    /// <summary>
    /// SQL key of the first version component when <paramref name="versionRaw"/> starts with a number (after an optional
    /// "v"), else NULL. <see cref="VersionOrdering"/> compares that number first, so among versions that start with a
    /// number only those with the highest key can be the latest; versions without a key (text first, empty) stay
    /// candidates. Digits beyond 18 are cut as <see cref="VersionOrdering"/> does.
    /// </summary>
    public static string LeadingNumberSql(string versionRaw) =>
        $"(CASE WHEN {versionRaw} REGEXP '^[vV]?[0-9]' THEN CAST(LEFT(REGEXP_SUBSTR({versionRaw}, '[0-9]+'), 18) AS UNSIGNED) END)";
}
