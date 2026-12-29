using System.Collections.Frozen;
using Dapper;
using IPAHub.Infrastructure.Persistence;
using IPAHub.Contracts;
using Microsoft.Extensions.Options;

namespace IPAHub.Infrastructure.ReadModels;

/// <summary>
/// Published applications per public source and category, for the whole directory at one catalog revision: the app
/// count and category chips of a source, the <c>category</c> filter, the app-count sorts and the facet counts of
/// /sources/summary all read this one object, so they cannot disagree with each other.
/// <para>An application is counted for a source when the source has a published listing of one of its variants; a
/// merged application counts once, under the application at the end of its merge chain and in that application's
/// category. That is exactly what GET /sources/{id}/apps lists.</para>
/// </summary>
public sealed class SourceFacets
{
    private static readonly IReadOnlyList<SourceCategoryCount> None = [];

    private readonly FrozenDictionary<long, IReadOnlyList<SourceCategoryCount>> _bySource;
    private readonly FrozenDictionary<long, int> _appCounts;
    private readonly FrozenDictionary<string, IReadOnlyList<long>> _byCategory;
    private readonly FrozenDictionary<long, string> _appIcons;

    /// <param name="categories">Every known category (slug, name) in display order.</param>
    /// <param name="counts">Published applications per source and category slug; a pair may repeat (summed).</param>
    /// <param name="appIcons">Icon of the first published application (lowest id) that has one, per source.</param>
    public SourceFacets(IReadOnlyList<(string Slug, string Name)> categories, IEnumerable<(long SourceId, string Slug, int AppCount)> counts,
        IReadOnlyDictionary<long, string>? appIcons = null)
    {
        _appIcons = (appIcons ?? new Dictionary<long, string>()).ToFrozenDictionary();
        var totals = new Dictionary<(long SourceId, string Slug), int>();
        foreach (var (sourceId, slug, appCount) in counts)
        {
            if (appCount <= 0) continue;
            totals[(sourceId, slug)] = totals.GetValueOrDefault((sourceId, slug)) + appCount;
        }

        // A category the table does not name (an enum value added before its row) is kept, last, under its slug: the
        // per-source total must cover every published application.
        var known = categories.ToList();
        foreach (var slug in totals.Keys.Select(k => k.Slug).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
            if (!known.Exists(c => string.Equals(c.Slug, slug, StringComparison.Ordinal))) known.Add((slug, slug));
        Categories = known.Select(c => new CategoryRef(c.Slug, c.Name)).ToList();

        var order = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < known.Count; i++) order.TryAdd(known[i].Slug, i);
        _bySource = totals.GroupBy(t => t.Key.SourceId)
            .ToFrozenDictionary(g => g.Key, g => (IReadOnlyList<SourceCategoryCount>)g
                .OrderBy(t => order[t.Key.Slug])
                .Select(t => new SourceCategoryCount(t.Key.Slug, known[order[t.Key.Slug]].Name, t.Value))
                .ToList());
        _appCounts = _bySource.ToFrozenDictionary(s => s.Key, s => s.Value.Sum(c => c.AppCount));
        _byCategory = totals.GroupBy(t => t.Key.Slug, StringComparer.Ordinal)
            .ToFrozenDictionary(g => g.Key, g => (IReadOnlyList<long>)g.Select(t => t.Key.SourceId).Order().ToList(), StringComparer.Ordinal);
    }

    /// <summary>A category of the directory.</summary>
    public sealed record CategoryRef(string Slug, string Name);

    public static SourceFacets Empty { get; } = new([], []);

    /// <summary>Every category in display order (<c>Categories.SortOrder</c>), with or without applications.</summary>
    public IReadOnlyList<CategoryRef> Categories { get; }

    /// <summary>Distinct published applications the source lists; 0 when it lists none (or is not public).</summary>
    public int AppCount(long sourceId) => _appCounts.GetValueOrDefault(sourceId);

    /// <summary>The icon shown for a source that states none: that of its first published application with a public icon;
    /// null when no application has one.</summary>
    public string? AppIcon(long sourceId) => _appIcons.GetValueOrDefault(sourceId);

    /// <summary>The source's categories with at least one published application, in display order.</summary>
    public IReadOnlyList<SourceCategoryCount> CategoriesOf(long sourceId) => _bySource.GetValueOrDefault(sourceId, None);

    /// <summary>True when the source lists at least one published application in the category.</summary>
    public bool Lists(long sourceId, string slug) => CategoriesOf(sourceId).Any(c => string.Equals(c.Slug, slug, StringComparison.Ordinal));

    /// <summary>The sources with at least one published application in the category, ascending; empty for none.</summary>
    public IReadOnlyList<long> SourcesIn(string slug) => _byCategory.GetValueOrDefault(slug, []);
}

/// <summary>
/// Reads <see cref="SourceFacets"/>: one grouped query over every published listing, computed once per catalog revision
/// (and cache TTL, <see cref="ReadModelCache"/>), never per request (spec §17).
/// <para>The query reads every published listing (measured in ReadModelQueryPlanTests: about six rows read per
/// listing, 1.3 s for 40,000 listings), and the list, the detail page and the summary of the source directory all
/// start with it. They do not wait for it once it has run: the previous object is served while the next one is
/// computed (<see cref="ReadModelOptions.SourceCountsMaxStaleSeconds"/>), so a count can lag a catalog change by one
/// computation. The statement carries no time limit on purpose: a limit shorter than the query needs would fail every
/// computation and with it every request for the directory.</para>
/// </summary>
public sealed class SourceFacetQueries(CatalogQueries catalog, ReadModelCache cache, IOptions<ReadModelOptions> options)
{
    public const string CacheKey = "source-facets";

    private sealed class CountRow
    {
        public long SourceId { get; set; }
        public string Category { get; set; } = "";
        public long AppCount { get; set; }
        public long? IconAppId { get; set; }
    }

    private sealed class IconRow
    {
        public long Id { get; set; }
        public string IconUrl { get; set; } = "";
    }

    private sealed class CategoryRow
    {
        public string Slug { get; set; } = "";
        public string Name { get; set; } = "";
    }

    /// <summary>
    /// Distinct published applications per source and category. The listing rule is the public API's
    /// (<see cref="PublishedFilter.Listing"/>, with <c>@grace</c>) without placeholder rows
    /// (<see cref="SourceVisibilityTransitions.NoPlaceholderSql"/>, which the reader also drops), so the counts equal what
    /// GET /sources/{id}/apps lists. A variant's application is resolved along its merge chain
    /// (<see cref="PublishedFilter.ListedUnder"/>): a merged application counts under its target, a cyclic or too long
    /// chain under nothing. <c>IconAppId</c> is the first of them (lowest id) whose icon is set and may be shown
    /// (<see cref="CatalogQueries.DisplayPublishable"/>).
    /// </summary>
    internal static readonly string CountsSql = $"""
        SELECT vs.SourceId, a.Category, COUNT(DISTINCT a.Id) AS AppCount,
               MIN(CASE WHEN a.IconUrl IS NOT NULL AND {CatalogQueries.DisplayPublishable("a")} THEN a.Id END) AS IconAppId
        FROM VersionSources vs
        JOIN Sources s ON s.Id = vs.SourceId
        JOIN DownloadLinks l ON l.VersionId = vs.VersionId AND l.SourceId = vs.SourceId
        JOIN Versions ver ON ver.Id = vs.VersionId
        JOIN Variants v ON v.Id = ver.VariantId
        {PublishedFilter.ListedUnderJoins("v.ApplicationId")}
        JOIN Applications a ON a.Id = {PublishedFilter.ListedUnder()}
        WHERE {PublishedFilter.Listing("")}
          AND {SourceVisibilityTransitions.NoPlaceholderSql}
        GROUP BY vs.SourceId, a.Category
        """;

    public async Task<SourceFacets> GetAsync(CancellationToken ct)
    {
        var revision = await catalog.CurrentRevisionAsync(ct);
        var maxStale = TimeSpan.FromSeconds(Math.Max(0, options.Value.SourceCountsMaxStaleSeconds));
        return await cache.GetOrStaleAsync(CacheKey, revision, () => ComputeAsync(CancellationToken.None), maxStale, ct);
    }

    private Task<SourceFacets> ComputeAsync(CancellationToken ct) =>
        catalog.ReadAsync(async (c, tx) =>
        {
            var rows = (await c.QueryAsync<CountRow>(new CommandDefinition(CountsSql, new { grace = catalog.Grace() }, tx, cancellationToken: ct))).ToList();
            var counts = rows
                .Select(r => (r.SourceId, CatalogQueries.CategorySlug(r.Category), (int)r.AppCount))
                .ToList();
            var categories = (await c.QueryAsync<CategoryRow>(new CommandDefinition(
                    "SELECT Slug, Name FROM Categories ORDER BY SortOrder, Slug", transaction: tx, cancellationToken: ct)))
                .Select(r => (r.Slug, r.Name))
                .ToList();
            var iconApps = rows.Where(r => r.IconAppId is not null).GroupBy(r => r.SourceId).ToDictionary(g => g.Key, g => g.Min(r => r.IconAppId!.Value));
            if (iconApps.Count == 0) return new SourceFacets(categories, counts);
            var icons = (await c.QueryAsync<IconRow>(new CommandDefinition("SELECT Id, IconUrl FROM Applications WHERE Id IN @ids AND IconUrl IS NOT NULL",
                new { ids = iconApps.Values.Distinct().ToList() }, tx, cancellationToken: ct))).ToDictionary(r => r.Id, r => r.IconUrl);
            return new SourceFacets(categories, counts,
                iconApps.Where(i => icons.ContainsKey(i.Value)).ToDictionary(i => i.Key, i => icons[i.Value]));
        }, ct);
}
