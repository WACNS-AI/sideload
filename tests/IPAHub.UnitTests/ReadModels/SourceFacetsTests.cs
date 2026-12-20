using Dapper;
using IPAHub.Contracts;
using IPAHub.Infrastructure.ReadModels;

namespace IPAHub.UnitTests.ReadModels;

/// <summary>
/// The in-memory half of the sources directory: <see cref="SourceFacets"/> (app counts and categories per source), the
/// app-count paging (<see cref="SourceQueries.PageByApps"/>), the summary counts (<see cref="SourceQueries.Summarize"/>)
/// and the fixed SQL they are fed from.
/// </summary>
public sealed class SourceFacetsTests
{
    private static readonly IReadOnlyList<(string Slug, string Name)> Categories =
    [
        ("games", "Games"), ("apps", "Apps"), ("emulators", "Emulators"), ("utilities", "Utilities"), ("developer-tools", "Developer tools"),
        ("unknown", "Uncategorized"),
    ];

    /// <summary>Source 1: 3 games, 2 utilities. Source 2: 1 app. Source 3: 2 games. Source 4 lists nothing.</summary>
    private static SourceFacets Facets() => new(Categories,
        [(1, "utilities", 2), (1, "games", 3), (2, "apps", 1), (3, "games", 2), (5, "games", 0)]);

    [Fact]
    public void A_source_reports_its_categories_in_display_order_and_their_sum()
    {
        var f = Facets();
        Assert.Equal([new SourceCategoryCount("games", "Games", 3), new SourceCategoryCount("utilities", "Utilities", 2)], f.CategoriesOf(1));
        Assert.Equal(5, f.AppCount(1));
        Assert.Equal(f.CategoriesOf(1).Sum(c => c.AppCount), f.AppCount(1));
        Assert.Equal(1, f.AppCount(2));
        Assert.True(f.Lists(1, "games"));
        Assert.False(f.Lists(1, "apps"));
    }

    [Fact]
    public void A_source_without_published_apps_has_count_zero_and_no_categories()
    {
        var f = Facets();
        foreach (var id in new long[] { 4, 5, 999 })
        {
            Assert.Equal(0, f.AppCount(id));
            Assert.Empty(f.CategoriesOf(id));
            Assert.False(f.Lists(id, "games"));
        }

        Assert.Equal(0, SourceFacets.Empty.AppCount(1));
        Assert.Empty(SourceFacets.Empty.Categories);
    }

    [Fact]
    public void A_category_lists_its_sources_ascending_and_an_empty_one_lists_none()
    {
        var f = Facets();
        Assert.Equal([1L, 3L], f.SourcesIn("games"));
        Assert.Equal([2L], f.SourcesIn("apps"));
        Assert.Empty(f.SourcesIn("emulators"));
        Assert.Empty(f.SourcesIn("warez"));
        Assert.Equal(Categories.Select(c => c.Slug), f.Categories.Select(c => c.Slug));
    }

    [Fact]
    public void Repeated_pairs_are_summed_and_a_category_without_a_row_is_kept_last()
    {
        // Two enum names can share a slug, and an enum value can exist before its Categories row: no app is lost.
        var f = new SourceFacets([("games", "Games")], [(1, "games", 1), (1, "games", 2), (1, "new-kind", 4)]);
        Assert.Equal([new SourceCategoryCount("games", "Games", 3), new SourceCategoryCount("new-kind", "new-kind", 4)], f.CategoriesOf(1));
        Assert.Equal(7, f.AppCount(1));
        Assert.Equal(["games", "new-kind"], f.Categories.Select(c => c.Slug));
    }

    // ------------------------------------------------------------------ app-count paging

    private static readonly Dictionary<long, int> Counts = new() { [1] = 5, [2] = 1, [3] = 2, [4] = 0, [6] = 2, [7] = 0, [8] = 5 };

    private static List<long> WalkByApps(bool descending, int limit)
    {
        var seen = new List<long>();
        (long Count, long Id)? after = null;
        for (var guard = 0; guard < 50; guard++)
        {
            var (ids, more) = SourceQueries.PageByApps(Counts.Keys.OrderByDescending(id => id), id => Counts[id], descending, after, limit);
            Assert.True(ids.Count <= limit);
            seen.AddRange(ids);
            if (!more) return seen;
            Assert.Equal(limit, ids.Count);
            after = (Counts[ids[^1]], ids[^1]);
        }

        throw new Xunit.Sdk.XunitException("The paging did not end.");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(7)]
    [InlineData(50)]
    public void Pages_by_app_count_have_no_duplicates_or_omissions_with_ties_and_zero_counts(int limit)
    {
        Assert.Equal([1L, 8L, 3L, 6L, 2L, 4L, 7L], WalkByApps(descending: true, limit));
        Assert.Equal([4L, 7L, 2L, 3L, 6L, 1L, 8L], WalkByApps(descending: false, limit));
    }

    [Fact]
    public void A_page_reports_more_only_when_rows_follow()
    {
        var (ids, more) = SourceQueries.PageByApps([1, 2, 3], id => Counts[id], descending: true, after: null, limit: 3);
        Assert.Equal([1L, 3L, 2L], ids);
        Assert.False(more);
        (ids, more) = SourceQueries.PageByApps([1, 2, 3], id => Counts[id], descending: true, after: null, limit: 2);
        Assert.Equal([1L, 3L], ids);
        Assert.True(more);
        (ids, more) = SourceQueries.PageByApps([], id => Counts[id], descending: true, after: null, limit: 2);
        Assert.Empty(ids);
        Assert.False(more);
        // A cursor past the end, or one whose row no longer matches the filters, simply continues from its position.
        (ids, more) = SourceQueries.PageByApps([1, 2, 3], id => Counts[id], descending: true, after: (0, 99), limit: 2);
        Assert.Empty(ids);
        Assert.False(more);
        (ids, _) = SourceQueries.PageByApps([1, 2, 3], id => Counts[id], descending: true, after: (3, 50), limit: 5);
        Assert.Equal([3L, 2L], ids);
    }

    // ------------------------------------------------------------------ summary

    private static SourceQueries.FacetRow Row(long id, string status, string trust) => new() { Id = id, Status = status, TrustState = trust };

    private static readonly IReadOnlyList<SourceQueries.FacetRow> Rows =
    [
        Row(1, "Active", "PublisherVerified"), Row(2, "Active", "Unreviewed"), Row(3, "Degraded", "PublisherVerified"),
        Row(4, "Offline", "CommunityReviewed"),
    ];

    private static Dictionary<string, int> Map(IReadOnlyList<FacetCount> counts) => counts.ToDictionary(c => c.Key, c => c.Count);

    [Fact]
    public void Summary_without_filters_counts_every_source_and_carries_every_key()
    {
        var s = SourceQueries.Summarize(9, Rows, Facets(), SourcesQuery.ParseFilters(null, null, null, null), 42);
        Assert.Equal(9, s.Total);
        Assert.Equal(4, s.Matching);
        Assert.Equal(42, s.CatalogRevision);
        Assert.Equal(["Active", "Degraded", "Offline"], s.ByStatus.Select(c => c.Key));
        Assert.Equal([2, 1, 1], s.ByStatus.Select(c => c.Count));
        Assert.Equal(["PublisherVerified", "CommunityReviewed", "Unreviewed"], s.ByTrust.Select(c => c.Key));
        Assert.Equal([2, 1, 1], s.ByTrust.Select(c => c.Count));
        Assert.Equal(["games", "apps", "emulators", "utilities", "developer-tools", "unknown"], s.ByCategory.Select(c => c.Key));
        Assert.Equal([2, 1, 0, 1, 0, 0], s.ByCategory.Select(c => c.Count));
    }

    [Fact]
    public void Each_facet_is_counted_with_the_other_filters_and_without_its_own()
    {
        var s = SourceQueries.Summarize(9, Rows, Facets(), SourcesQuery.ParseFilters("Active", null, "PublisherVerified", "games"), 1);
        Assert.Equal(1, s.Matching); // source 1
        // Status counts ignore status=Active: verified sources with games are 1 (Active) and 3 (Degraded).
        Assert.Equal(new Dictionary<string, int> { ["Active"] = 1, ["Degraded"] = 1, ["Offline"] = 0 }, Map(s.ByStatus));
        // Trust counts ignore trust: active sources with games are only source 1.
        Assert.Equal(new Dictionary<string, int> { ["PublisherVerified"] = 1, ["CommunityReviewed"] = 0, ["Unreviewed"] = 0 }, Map(s.ByTrust));
        // Category counts ignore category: the active verified source 1 lists games and utilities.
        Assert.Equal(new Dictionary<string, int>
        {
            ["games"] = 1, ["apps"] = 0, ["emulators"] = 0, ["utilities"] = 1, ["developer-tools"] = 0, ["unknown"] = 0,
        }, Map(s.ByCategory));
    }

    [Theory]
    [InlineData(null, null, null)]
    [InlineData("Active", null, null)]
    [InlineData(null, "PublisherVerified", null)]
    [InlineData(null, null, "games")]
    [InlineData("Degraded", "PublisherVerified", "games")]
    [InlineData("Offline", "CommunityReviewed", "games")]
    [InlineData("Active", "Unreviewed", "apps")]
    [InlineData(null, "Quarantined", null)]
    public void The_selected_value_of_every_facet_counts_the_matching_sources(string? status, string? trust, string? category)
    {
        var q = SourcesQuery.ParseFilters(status, null, trust, category);
        var s = SourceQueries.Summarize(4, Rows, Facets(), q, 1);
        if (status is not null) Assert.Equal(s.Matching, Map(s.ByStatus)[status]);
        else Assert.Equal(s.Matching, s.ByStatus.Sum(c => c.Count));
        if (trust is not null) Assert.Equal(s.Matching, Map(s.ByTrust).GetValueOrDefault(trust));
        else Assert.Equal(s.Matching, s.ByTrust.Sum(c => c.Count));
        if (category is not null) Assert.Equal(s.Matching, Map(s.ByCategory)[category]);
    }

    [Fact]
    public void A_summary_of_no_sources_still_carries_every_key_with_zero()
    {
        var s = SourceQueries.Summarize(0, [], Facets(), SourcesQuery.ParseFilters(null, "nothing", null, null), 1);
        Assert.Equal((0, 0), (s.Total, s.Matching));
        Assert.Equal(3, s.ByStatus.Count);
        Assert.Equal(3, s.ByTrust.Count);
        Assert.Equal(6, s.ByCategory.Count);
        Assert.All(s.ByStatus.Concat(s.ByTrust).Concat(s.ByCategory), c => Assert.Equal(0, c.Count));
    }

    // ------------------------------------------------------------------ SQL

    [Fact]
    public void Facet_counts_use_the_public_listing_rule_and_resolve_merges()
    {
        var sql = SourceFacetQueries.CountsSql;
        Assert.Contains("COUNT(DISTINCT a.Id) AS AppCount", sql, StringComparison.Ordinal);
        Assert.Contains("FROM VersionSources vs", sql, StringComparison.Ordinal);
        Assert.Contains("JOIN DownloadLinks l ON l.VersionId = vs.VersionId AND l.SourceId = vs.SourceId", sql, StringComparison.Ordinal);
        Assert.Contains(PublishedFilter.ListedUnderJoins("v.ApplicationId"), sql, StringComparison.Ordinal);
        Assert.Contains("JOIN Applications a ON a.Id = " + PublishedFilter.ListedUnder(), sql, StringComparison.Ordinal);
        Assert.Contains("WHERE " + PublishedFilter.Listing(""), sql, StringComparison.Ordinal);
        Assert.Contains("@grace", sql, StringComparison.Ordinal);
        Assert.EndsWith("GROUP BY vs.SourceId, a.Category", sql.TrimEnd(), StringComparison.Ordinal);
        // The API's listing rule only: the exports' extra freshness window for Offline sources is not applied here, so
        // the counts equal what /sources/{id}/apps lists.
        Assert.DoesNotContain("@offlineCutoff", sql, StringComparison.Ordinal);
    }

    [Fact]
    public void Directory_filters_are_parameters_and_the_category_is_an_id_list()
    {
        var p = new DynamicParameters();
        var q = SourcesQuery.Parse("active", "50%' OR 1=1 --", null, null, "unreviewed", "AppsDesc", "games");
        var sql = SourceQueries.Where(q, p, [3, 12]);
        Assert.StartsWith(PublishedFilter.Source("s"), sql, StringComparison.Ordinal);
        Assert.Contains(" AND s.Status = @status AND s.TrustState = @trust", sql, StringComparison.Ordinal);
        Assert.Contains("s.Name LIKE CONCAT('%', @like, '%')", sql, StringComparison.Ordinal);
        Assert.EndsWith(" AND s.Id IN @inCategory", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("1=1", sql, StringComparison.Ordinal);
        Assert.Equal("Active", p.Get<string>("status"));
        Assert.Equal("Unreviewed", p.Get<string>("trust"));
        Assert.Equal("50\\%' OR 1=1 --", p.Get<string>("like"));
        Assert.Equal([3L, 12L], p.Get<IReadOnlyCollection<long>>("inCategory"));

        var plain = SourceQueries.Where(SourcesQuery.Parse(null, null, null, null), new DynamicParameters(), null);
        Assert.Equal(PublishedFilter.Source("s"), plain);
    }

    [Fact]
    public void The_changed_sort_key_puts_sources_that_never_changed_last_with_a_fixed_date()
    {
        // The last change as the public answer shows it: unknown while it is earlier than the time the source was relisted.
        Assert.Equal(
            "COALESCE(CASE WHEN s.ListedSince IS NOT NULL AND s.LastChangedAt < s.ListedSince THEN NULL ELSE s.LastChangedAt END, "
            + "CAST('1000-01-01 00:00:00' AS DATETIME(6)))", SourceQueries.ChangedKeySql);
    }
}
