using System.Globalization;
using IPAHub.Application.Normalization;
using IPAHub.Contracts;
using IPAHub.Domain;
using Microsoft.Extensions.Primitives;

namespace IPAHub.Application.Publication.Custom;

/// <summary>
/// A validated custom repository request (spec §11), from /custom/{installer}.json?{query} or
/// /custom/{installer}/{path}.json. Equivalent requests have the same <see cref="CanonicalQuery"/>: lists are sorted and
/// de-duplicated, defaults are written out (limit) or dropped (verified=false, sort=updated), and numbers use invariant formatting.
/// </summary>
public sealed record CustomRepoQuery
{
    public const int MaxLimit = 1000;
    public const int MaxUpdatedWithinDays = 365;
    public const int MaxSources = 50;

    public required string Installer { get; init; }
    public IReadOnlySet<AppCategory>? Categories { get; init; }
    public int Limit { get; init; } = MaxLimit;
    public int? UpdatedWithinDays { get; init; }
    public double? MinScore { get; init; }
    public IReadOnlySet<long>? SourceIds { get; init; }
    public bool VerifiedOnly { get; init; }
    /// <summary>Order of the listings. The limit keeps the most recently updated ones whatever this is.</summary>
    public ExportSort Sort { get; init; } = ExportSort.Updated;

    /// <summary>Normalized query string, parameters in ordinal order, e.g. "categories=apps,games&amp;limit=1000".</summary>
    public string CanonicalQuery
    {
        get
        {
            var parts = new List<string>();
            if (Categories is { Count: > 0 } c)
                parts.Add("categories=" + string.Join(',', c.Select(Classifier.Slug).Order(StringComparer.Ordinal)));
            parts.Add("limit=" + Limit.ToString(CultureInfo.InvariantCulture));
            if (MinScore is { } m) parts.Add("minScore=" + m.ToString("0.###", CultureInfo.InvariantCulture));
            // The default is not written, so URLs and identifiers from before this parameter stay the same.
            if (Sort != ExportSort.Updated) parts.Add("sort=" + CustomRepoQueryParser.SortName(Sort));
            if (SourceIds is { Count: > 0 } s) parts.Add("sources=" + string.Join(',', s.Order().Select(x => x.ToString(CultureInfo.InvariantCulture))));
            if (UpdatedWithinDays is { } u) parts.Add("updatedWithin=" + u.ToString(CultureInfo.InvariantCulture));
            if (VerifiedOnly) parts.Add("verified=true");
            return string.Join('&', parts);
        }
    }

    /// <summary>
    /// The canonical query as one path segment: the same name=value pairs separated by
    /// <see cref="CustomRepoQueryParser.PathSeparator"/>, e.g. "categories=apps,games_limit=1000". It uses only letters,
    /// digits and "-._,=", which need no percent-encoding, and stays distinct per filter when lowercased (AltStore and
    /// SideStore lowercase host and path when they derive a source's identity). The separator is the unreserved "_",
    /// not ";": URL parsers that follow RFC 1808 (such as NSURL.path on older systems) split ";" off as a parameter
    /// string, which would drop every filter after the first from the identity.
    /// </summary>
    public string CanonicalPath => CanonicalQuery.Replace('&', CustomRepoQueryParser.PathSeparator);

    /// <summary>Cache key independent of how the request was spelled.</summary>
    public string CacheKey => Installer + "?" + CanonicalQuery;

    public ExportFilter ToFilter() => new()
    {
        Key = "custom",
        Categories = Categories,
        VerifiedOnly = VerifiedOnly,
        UpdatedWithinDays = UpdatedWithinDays,
        MinScore = MinScore,
        SourceIds = SourceIds,
        Limit = Limit,
        Sort = Sort,
    };
}

/// <summary>Outcome of parsing: a query, or the installer is unknown, or field errors (RFC 9457 validation problem).</summary>
public sealed record CustomRepoParseResult(CustomRepoQuery? Query, bool UnknownInstaller, IReadOnlyDictionary<string, string[]> Errors)
{
    public bool IsValid => Query is not null;
}

/// <summary>
/// Parses and validates the custom builder's filters, from a query string (<see cref="Parse"/>) or a path segment
/// (<see cref="ParsePath"/>). Unknown or repeated parameters are errors. The error list is bounded whatever the input:
/// each message appears once per key, at most <see cref="MaxUnknownListed"/> unknown names get their own key (the rest
/// are counted under "parameters"), and unknown categories are reported in one message.
/// </summary>
public static class CustomRepoQueryParser
{
    private const int MaxValueLength = 1024;

    /// <summary>Separates name=value pairs in the path form.</summary>
    public const char PathSeparator = '_';

    /// <summary>Unknown parameter names reported individually; further ones are only counted.</summary>
    public const int MaxUnknownListed = 3;

    /// <summary>Unknown category slugs named in the categories error.</summary>
    public const int MaxCategoriesListed = 3;

    public static IReadOnlyList<string> KnownParameters { get; } = ["categories", "limit", "updatedWithin", "minScore", "sources", "verified", "sort"];

    /// <summary>The values of <c>sort</c>, the default first.</summary>
    public static IReadOnlyList<string> SortNames { get; } = [.. Enum.GetValues<ExportSort>().Select(SortName)];

    /// <summary>The spelling of a sort in a URL: lowercase, because AltStore and SideStore lowercase the path.</summary>
    public static string SortName(ExportSort sort) => sort switch
    {
        ExportSort.Updated => "updated",
        ExportSort.Name => "name",
        ExportSort.Score => "score",
        _ => throw new ArgumentOutOfRangeException(nameof(sort), sort, null),
    };

    /// <summary>
    /// Parses the path form: <paramref name="filters"/> is the segment before ".json" in /custom/{installer}/{filters}.json,
    /// name=value pairs separated by <see cref="PathSeparator"/>, with the same names, values and rules as the query form.
    /// </summary>
    public static CustomRepoParseResult ParsePath(string installer, string? filters)
    {
        var pairs = new List<KeyValuePair<string, StringValues>>();
        var malformed = false;
        foreach (var part in (filters ?? "").Split(PathSeparator))
        {
            var eq = part.IndexOf('=', StringComparison.Ordinal);
            if (eq <= 0)
            {
                malformed = true;
                continue;
            }

            pairs.Add(new KeyValuePair<string, StringValues>(part[..eq], part[(eq + 1)..]));
        }

        // Same name twice is "specify once", as in the query form.
        var grouped = pairs.GroupBy(p => p.Key, StringComparer.Ordinal)
            .Select(g => new KeyValuePair<string, StringValues>(g.Key, new StringValues(g.SelectMany(p => p.Value.ToArray()).ToArray())));
        var result = Parse(installer, grouped);
        if (!malformed || result.UnknownInstaller) return result;

        var errors = result.Errors.ToDictionary(e => e.Key, e => e.Value, StringComparer.Ordinal);
        errors["filters"] = [$"Write the filters as name=value pairs separated by '{PathSeparator}', e.g. categories=games{PathSeparator}limit=100."];
        return new CustomRepoParseResult(null, false, errors);
    }

    public static CustomRepoParseResult Parse(string installer, IEnumerable<KeyValuePair<string, StringValues>> query)
    {
        var errors = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        void Error(string key, string message)
        {
            if (!errors.TryGetValue(key, out var list)) errors[key] = list = [];
            if (!list.Contains(message, StringComparer.Ordinal)) list.Add(message);
        }

        var unknownListed = new HashSet<string>(StringComparer.Ordinal);
        var unknownMore = 0;

        var key = installer?.Trim().ToLowerInvariant() ?? "";
        if (!InstallerKeys.All.Contains(key, StringComparer.Ordinal))
            return new CustomRepoParseResult(null, true, new Dictionary<string, string[]>
            {
                ["installer"] = [$"Unknown installer. Supported: {string.Join(", ", InstallerKeys.All)}."],
            });

        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (rawName, rawValues) in query)
        {
            var name = KnownParameters.FirstOrDefault(p => string.Equals(p, rawName, StringComparison.OrdinalIgnoreCase));
            if (name is null)
            {
                var safe = Safe(rawName);
                if (unknownListed.Contains(safe)) continue;
                if (unknownListed.Count < MaxUnknownListed && !KnownParameters.Contains(safe, StringComparer.Ordinal) && safe != "parameters")
                {
                    unknownListed.Add(safe);
                    Error(safe, $"Unknown parameter. Supported: {string.Join(", ", KnownParameters)}.");
                }
                else unknownMore++;
                continue;
            }

            if (rawValues.Count != 1 || values.ContainsKey(name))
            {
                Error(name, "Specify this parameter once.");
                continue;
            }

            var v = rawValues[0]?.Trim() ?? "";
            if (v.Length == 0)
            {
                Error(name, "Value is empty.");
                continue;
            }

            if (v.Length > MaxValueLength)
            {
                Error(name, $"Value is longer than {MaxValueLength} characters.");
                continue;
            }

            values[name] = v;
        }

        if (unknownMore > 0)
            Error("parameters", $"{unknownMore} more unknown parameter{(unknownMore == 1 ? "" : "s")} not listed. Supported: {string.Join(", ", KnownParameters)}.");

        HashSet<AppCategory>? categories = null;
        if (values.TryGetValue("categories", out var cats))
        {
            categories = [];
            var unknown = new List<string>();
            var unknownCount = 0;
            foreach (var slug in cats.Split(',', StringSplitOptions.TrimEntries))
            {
                if (Classifier.TryParseSlug(slug, out var c))
                {
                    categories.Add(c);
                    continue;
                }

                if (unknown.Count < MaxCategoriesListed) unknown.Add("'" + Safe(slug) + "'");
                unknownCount++;
            }

            if (unknownCount > 0)
            {
                var more = unknownCount - unknown.Count;
                Error("categories", $"Unknown categor{(unknownCount == 1 ? "y" : "ies")} {string.Join(", ", unknown)}{(more > 0 ? $" and {more} more" : "")}. " +
                    $"Supported: {string.Join(", ", Enum.GetValues<AppCategory>().Select(Classifier.Slug))}.");
            }
        }

        var limit = CustomRepoQuery.MaxLimit;
        if (values.TryGetValue("limit", out var l))
        {
            if (!int.TryParse(l, NumberStyles.None, CultureInfo.InvariantCulture, out limit) || limit is < 1 or > CustomRepoQuery.MaxLimit)
                Error("limit", $"Must be a whole number from 1 to {CustomRepoQuery.MaxLimit}.");
        }

        int? updatedWithin = null;
        if (values.TryGetValue("updatedWithin", out var u))
        {
            if (int.TryParse(u, NumberStyles.None, CultureInfo.InvariantCulture, out var days) && days is >= 1 and <= CustomRepoQuery.MaxUpdatedWithinDays)
                updatedWithin = days;
            else Error("updatedWithin", $"Must be a whole number of days from 1 to {CustomRepoQuery.MaxUpdatedWithinDays}.");
        }

        double? minScore = null;
        if (values.TryGetValue("minScore", out var m))
        {
            if (m.Length <= 16 && double.TryParse(m, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var score) && score is >= 0 and <= 100)
                minScore = Math.Round(score, 3);
            else Error("minScore", "Must be a number from 0 to 100.");
        }

        HashSet<long>? sources = null;
        if (values.TryGetValue("sources", out var s))
        {
            sources = [];
            foreach (var part in s.Split(',', StringSplitOptions.TrimEntries))
            {
                if (long.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0) sources.Add(id);
                else
                {
                    Error("sources", "Must be a comma-separated list of positive source ids.");
                    break;
                }
            }

            if (sources.Count > CustomRepoQuery.MaxSources) Error("sources", $"At most {CustomRepoQuery.MaxSources} source ids.");
        }

        var verified = false;
        if (values.TryGetValue("verified", out var ver))
        {
            switch (ver.ToLowerInvariant())
            {
                case "true" or "1": verified = true; break;
                case "false" or "0": verified = false; break;
                default: Error("verified", "Must be true or false."); break;
            }
        }

        var sort = ExportSort.Updated;
        if (values.TryGetValue("sort", out var o))
        {
            var match = Enum.GetValues<ExportSort>().Where(x => string.Equals(SortName(x), o, StringComparison.OrdinalIgnoreCase)).ToList();
            if (match.Count == 1) sort = match[0];
            else Error("sort", $"Must be one of: {string.Join(", ", SortNames)}.");
        }

        if (errors.Count > 0)
            return new CustomRepoParseResult(null, false, errors.ToDictionary(e => e.Key, e => e.Value.ToArray(), StringComparer.Ordinal));

        return new CustomRepoParseResult(new CustomRepoQuery
        {
            Installer = key,
            Categories = categories,
            Limit = limit,
            UpdatedWithinDays = updatedWithin,
            MinScore = minScore,
            SourceIds = sources,
            VerifiedOnly = verified,
            Sort = sort,
        }, false, new Dictionary<string, string[]>());
    }

    /// <summary>Echoes user input in an error message only as short, printable ASCII.</summary>
    private static string Safe(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var clean = new string(s.Where(ch => ch is >= ' ' and <= '~').Take(40).ToArray());
        return clean.Length < s.Length ? clean + "..." : clean;
    }
}
