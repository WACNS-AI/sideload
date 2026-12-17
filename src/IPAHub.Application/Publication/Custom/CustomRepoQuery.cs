using System.Globalization;
using IPAHub.Application.Normalization;
using IPAHub.Contracts;
using IPAHub.Domain;
using Microsoft.Extensions.Primitives;

namespace IPAHub.Application.Publication.Custom;

/// <summary>
/// A validated /custom/{installer}.json request (spec §11). Equivalent requests have the same
/// <see cref="CanonicalQuery"/>: lists are sorted and de-duplicated, defaults are written out (limit) or dropped
/// (verified=false), and numbers use invariant formatting.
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
            if (SourceIds is { Count: > 0 } s) parts.Add("sources=" + string.Join(',', s.Order().Select(x => x.ToString(CultureInfo.InvariantCulture))));
            if (UpdatedWithinDays is { } u) parts.Add("updatedWithin=" + u.ToString(CultureInfo.InvariantCulture));
            if (VerifiedOnly) parts.Add("verified=true");
            return string.Join('&', parts);
        }
    }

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
    };
}

/// <summary>Outcome of parsing: a query, or the installer is unknown, or field errors (RFC 9457 validation problem).</summary>
public sealed record CustomRepoParseResult(CustomRepoQuery? Query, bool UnknownInstaller, IReadOnlyDictionary<string, string[]> Errors)
{
    public bool IsValid => Query is not null;
}

/// <summary>Parses and validates the custom builder's query string. Unknown or repeated parameters are errors.</summary>
public static class CustomRepoQueryParser
{
    private const int MaxValueLength = 1024;

    public static IReadOnlyList<string> KnownParameters { get; } = ["categories", "limit", "updatedWithin", "minScore", "sources", "verified"];

    public static CustomRepoParseResult Parse(string installer, IEnumerable<KeyValuePair<string, StringValues>> query)
    {
        var errors = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        void Error(string key, string message)
        {
            if (!errors.TryGetValue(key, out var list)) errors[key] = list = [];
            list.Add(message);
        }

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
                Error(Safe(rawName), $"Unknown parameter. Supported: {string.Join(", ", KnownParameters)}.");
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

        HashSet<AppCategory>? categories = null;
        if (values.TryGetValue("categories", out var cats))
        {
            categories = [];
            foreach (var slug in cats.Split(',', StringSplitOptions.TrimEntries))
            {
                if (Classifier.TryParseSlug(slug, out var c)) categories.Add(c);
                else Error("categories", $"Unknown category '{Safe(slug)}'. Supported: {string.Join(", ", Enum.GetValues<AppCategory>().Select(Classifier.Slug))}.");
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
