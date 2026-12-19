using IPAHub.Application.Normalization;
using IPAHub.Domain;

namespace IPAHub.Infrastructure.ReadModels;

/// <summary>Allowlisted sort fields for application lists (spec §12). <see cref="Relevance"/> is used by /search only.</summary>
public enum AppSort
{
    Updated,
    Name,
    Score,
    Created,
    Relevance,
}

/// <summary>Validated filters for /apps, /search and /sources/{id}/apps. Build with <see cref="Parse"/>.</summary>
public sealed record AppListQuery
{
    public static readonly IReadOnlyList<string> SortNames = ["updated", "name", "score", "created"];
    public static readonly IReadOnlyList<string> OrderNames = ["asc", "desc"];
    public const int MaxUpdatedWithinDays = 3650;

    public SearchTerms? Search { get; init; }
    public AppCategory? Category { get; init; }
    public string? Tag { get; init; }
    public long? SourceId { get; init; }
    public ModificationType? Modification { get; init; }
    /// <summary>Only apps with a published version whose known minimum OS is at most this (major*10000+minor*100+patch).
    /// Versions with unknown minimum OS never match: compatibility is not assumed.</summary>
    public int? MinOsKey { get; init; }
    public int? UpdatedWithinDays { get; init; }
    public double? MinScore { get; init; }
    /// <summary>True: only apps with a verified listing (publisher-verified source and verified provenance).</summary>
    public bool VerifiedOnly { get; init; }
    public AppSort Sort { get; init; } = AppSort.Updated;
    public bool Descending { get; init; } = true;
    public PageCursor? Cursor { get; init; }
    public int Limit { get; init; } = QueryParams.DefaultLimit;

    public string CursorSort => Sort == AppSort.Relevance ? "search" : $"apps:{Sort.ToString().ToLowerInvariant()}:{(Descending ? "desc" : "asc")}";

    /// <summary>Parses raw query-string values; throws <see cref="QueryValidationException"/> on bad input.</summary>
    public static AppListQuery Parse(string? q = null, string? category = null, string? tag = null, string? source = null,
        string? modification = null, string? minOS = null, string? updatedWithin = null, string? minScore = null, string? verified = null,
        string? sort = null, string? order = null, string? cursor = null, string? limit = null, bool searchRequired = false)
    {
        AppCategory? cat = null;
        if (!string.IsNullOrWhiteSpace(category))
        {
            if (!Classifier.TryParseSlug(category, out var c))
                throw new QueryValidationException("category", $"Unknown category '{Short(category)}'. See /api/v1/categories for the slugs.");
            cat = c;
        }

        string? tagSlug = null;
        if (!string.IsNullOrWhiteSpace(tag))
        {
            tagSlug = tag.Trim().ToLowerInvariant();
            if (tagSlug.Length > 64) throw new QueryValidationException("tag", "'tag' must be at most 64 characters.");
        }

        var search = searchRequired || !string.IsNullOrWhiteSpace(q) ? SearchTerms.Parse(q) : null;
        AppSort s;
        bool desc;
        if (searchRequired)
        {
            if (!string.IsNullOrWhiteSpace(sort) || !string.IsNullOrWhiteSpace(order))
                throw new QueryValidationException("sort", "Search results are ordered by relevance; 'sort' and 'order' are not accepted.");
            s = AppSort.Relevance;
            desc = true;
        }
        else
        {
            s = QueryParams.OneOf(sort, "sort", SortNames) switch
            {
                "name" => AppSort.Name,
                "score" => AppSort.Score,
                "created" => AppSort.Created,
                _ => AppSort.Updated,
            };
            var o = QueryParams.OneOf(order, "order", OrderNames);
            desc = o is null ? s != AppSort.Name : o == "desc";
        }

        var result = new AppListQuery
        {
            Search = search,
            Category = cat,
            Tag = tagSlug,
            SourceId = QueryParams.Id(source, "source"),
            Modification = QueryParams.Enum<ModificationType>(modification, "modification"),
            MinOsKey = QueryParams.OsVersion(minOS, "minOS"),
            UpdatedWithinDays = QueryParams.Int(updatedWithin, "updatedWithin", 1, MaxUpdatedWithinDays),
            MinScore = QueryParams.Double(minScore, "minScore", 0, 100),
            VerifiedOnly = QueryParams.Bool(verified, "verified") ?? false,
            Sort = s,
            Descending = desc,
            Limit = QueryParams.Limit(limit),
        };
        return result with { Cursor = PageCursor.Decode(cursor, result.CursorSort) };
    }

    internal static string Short(string s) => s.Length <= 40 ? s : s[..40] + "…";
}

/// <summary>Validated filters for /updates.</summary>
public sealed record UpdatesQuery(AppCategory? Category, int? Days, PageCursor? Cursor, int Limit)
{
    public const string CursorSort = "updates";
    public const int MaxDays = 365;

    public static UpdatesQuery Parse(string? category, string? days, string? cursor, string? limit)
    {
        AppCategory? cat = null;
        if (!string.IsNullOrWhiteSpace(category))
        {
            if (!Classifier.TryParseSlug(category, out var c))
                throw new QueryValidationException("category", $"Unknown category '{AppListQuery.Short(category)}'. See /api/v1/categories for the slugs.");
            cat = c;
        }

        return new UpdatesQuery(cat, QueryParams.Int(days, "days", 1, MaxDays), PageCursor.Decode(cursor, CursorSort), QueryParams.Limit(limit));
    }
}

/// <summary>Validated filters for /sources (approved sources only).</summary>
public enum SourceSort { Name, EntriesDesc, EntriesAsc }

public sealed record SourcesQuery(SourceStatus? Status, string? LikeText, PageCursor? Cursor, int Limit,
    TrustState? Trust = null, SourceSort Sort = SourceSort.Name)
{
    public string CursorSort => CursorSortFor(Sort);

    public static SourcesQuery Parse(string? status, string? q, string? cursor, string? limit, string? trust = null, string? sort = null)
    {
        var order = QueryParams.Enum<SourceSort>(sort, "sort") ?? SourceSort.Name;
        return new(QueryParams.Enum(status, "status", PublishedFilter.SourceStatuses), QueryParams.LikeText(q, "q"),
            PageCursor.Decode(cursor, CursorSortFor(order)), QueryParams.Limit(limit), QueryParams.Enum<TrustState>(trust, "trust"), order);
    }

    private static string CursorSortFor(SourceSort sort) => $"sources:{sort.ToString().ToLowerInvariant()}";
}

/// <summary>Paging for /apps/{id}/versions; the cursor is bound to the application and variant filter.</summary>
public sealed record VersionsQuery(long ApplicationId, long? VariantId, PageCursor? Cursor, int Limit)
{
    public static string CursorSortFor(long appId, long? variantId) => $"versions:{appId}:{variantId?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "all"}";

    public static VersionsQuery Parse(long appId, string? variant, string? cursor, string? limit)
    {
        var v = QueryParams.Id(variant, "variant");
        return new VersionsQuery(appId, v, PageCursor.Decode(cursor, CursorSortFor(appId, v)), QueryParams.Limit(limit));
    }
}
