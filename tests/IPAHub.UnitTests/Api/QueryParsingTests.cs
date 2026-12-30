using IPAHub.Domain;
using IPAHub.Infrastructure.ReadModels;

namespace IPAHub.UnitTests.Api;

public class QueryParamsTests
{
    [Theory]
    [InlineData(null, 50)]
    [InlineData("", 50)]
    [InlineData("1", 1)]
    [InlineData("200", 200)]
    [InlineData(" 25 ", 25)]
    public void Limit_defaults_and_accepts_range(string? raw, int expected) => Assert.Equal(expected, QueryParams.Limit(raw));

    [Theory]
    [InlineData("0")]
    [InlineData("201")]
    [InlineData("-1")]
    [InlineData("ten")]
    [InlineData("1.5")]
    [InlineData("99999999999")]
    public void Limit_out_of_range_or_malformed_is_rejected(string raw) =>
        Assert.Equal("limit", Assert.Throws<QueryValidationException>(() => QueryParams.Limit(raw)).Parameter);

    [Fact]
    public void Ids_must_be_positive_integers()
    {
        Assert.Equal(12, QueryParams.Id("12", "source"));
        Assert.Null(QueryParams.Id(null, "source"));
        Assert.Throws<QueryValidationException>(() => QueryParams.Id("0", "source"));
        Assert.Throws<QueryValidationException>(() => QueryParams.Id("-4", "source"));
        Assert.Throws<QueryValidationException>(() => QueryParams.Id("1e3", "source"));
    }

    [Fact]
    public void Doubles_and_bools()
    {
        Assert.Equal(70.5, QueryParams.Double("70.5", "minScore", 0, 100));
        Assert.Throws<QueryValidationException>(() => QueryParams.Double("NaN", "minScore", 0, 100));
        Assert.Throws<QueryValidationException>(() => QueryParams.Double("1e400", "minScore", 0, 100));
        Assert.Throws<QueryValidationException>(() => QueryParams.Double("100.1", "minScore", 0, 100));
        Assert.True(QueryParams.Bool("TRUE", "verified"));
        Assert.False(QueryParams.Bool("0", "verified"));
        Assert.Throws<QueryValidationException>(() => QueryParams.Bool("yes", "verified"));
    }

    [Fact]
    public void Enums_by_name_only()
    {
        Assert.Equal(ModificationType.OpenSource, QueryParams.Enum<ModificationType>("opensource", "modification"));
        Assert.Throws<QueryValidationException>(() => QueryParams.Enum<ModificationType>("2", "modification"));
        Assert.Throws<QueryValidationException>(() => QueryParams.Enum("Disabled", "status", PublishedFilter.SourceStatuses));
        Assert.Equal(SourceStatus.Offline, QueryParams.Enum("offline", "status", PublishedFilter.SourceStatuses));
    }

    [Theory]
    [InlineData("15", 150000)]
    [InlineData("15.4", 150400)]
    [InlineData("16.1.2", 160102)]
    [InlineData(" 9.3 ", 90300)]
    public void Os_versions_become_comparable_keys(string raw, int key) => Assert.Equal(key, QueryParams.OsVersion(raw, "minOS"));

    [Theory]
    [InlineData("15.")]
    [InlineData("iOS 15")]
    [InlineData("15.4.1.2")]
    [InlineData("0.1")]
    [InlineData("15.100")]
    [InlineData("-15")]
    public void Malformed_os_versions_are_rejected(string raw) => Assert.Throws<QueryValidationException>(() => QueryParams.OsVersion(raw, "minOS"));

    [Fact]
    public void Best_match_needs_a_search_and_has_one_direction()
    {
        var q = AppListQuery.Parse(q: "delta", sort: "relevance", category: "games");
        Assert.Equal((AppSort.Relevance, true), (q.Sort, q.Descending));
        Assert.Equal("sort", Assert.Throws<QueryValidationException>(() => AppListQuery.Parse(sort: "relevance")).Parameter);
        Assert.Equal("order", Assert.Throws<QueryValidationException>(() => AppListQuery.Parse(q: "delta", sort: "relevance", order: "asc")).Parameter);
        Assert.Equal(AppSort.Updated, AppListQuery.Parse(q: "delta").Sort); // the API's default order stays the update time
    }

    [Fact]
    public void Only_the_first_page_of_a_plain_app_list_is_cached()
    {
        Assert.True(CatalogQueries.IsCachedAppList(AppListQuery.Parse()));
        Assert.True(CatalogQueries.IsCachedAppList(AppListQuery.Parse(category: "games", sort: "name", limit: "24")));
        var first = AppListQuery.Parse(sort: "name");
        AppListQuery[] live =
        [
            AppListQuery.Parse(q: "delta"), AppListQuery.Parse(tag: "arcade"), AppListQuery.Parse(source: "7"), AppListQuery.Parse(modification: "modified"),
            AppListQuery.Parse(minOS: "15"), AppListQuery.Parse(updatedWithin: "7"), AppListQuery.Parse(minScore: "50"), AppListQuery.Parse(verified: "true"),
            AppListQuery.Parse(limit: "51"), AppListQuery.Parse(sort: "name", cursor: PageCursor.Of(first.CursorSort, "a", 1).Encode()),
        ];
        Assert.All(live, q => Assert.False(CatalogQueries.IsCachedAppList(q)));
    }

    [Fact]
    public void Like_text_escapes_wildcards() => Assert.Equal("50\\%\\_off\\\\", QueryParams.LikeText(" 50%_off\\ ", "q"));
}

public class AppListQueryTests
{
    [Fact]
    public void Defaults()
    {
        var q = AppListQuery.Parse();
        Assert.Equal(AppSort.Updated, q.Sort);
        Assert.True(q.Descending);
        Assert.Equal(50, q.Limit);
        Assert.Null(q.Search);
        Assert.Equal("apps:updated:desc", q.CursorSort);
        Assert.Equal(AppSort.Name, AppListQuery.Parse(sort: "name").Sort);
        Assert.False(AppListQuery.Parse(sort: "name").Descending); // names ascend by default
        Assert.True(AppListQuery.Parse(sort: "name", order: "desc").Descending);
    }

    [Fact]
    public void Category_slugs_map_to_enum()
    {
        Assert.Equal(AppCategory.DeveloperTools, AppListQuery.Parse(category: "developer-tools").Category);
        Assert.Equal(AppCategory.Unknown, AppListQuery.Parse(category: "unknown").Category);
        Assert.Equal("category", Assert.Throws<QueryValidationException>(() => AppListQuery.Parse(category: "DeveloperTools ")).Parameter);
        Assert.Throws<QueryValidationException>(() => AppListQuery.Parse(category: "warez"));
    }

    [Fact]
    public void Search_mode_requires_q_and_forbids_sort()
    {
        Assert.Throws<QueryValidationException>(() => AppListQuery.Parse(searchRequired: true));
        Assert.Throws<QueryValidationException>(() => AppListQuery.Parse(q: "delta", sort: "name", searchRequired: true));
        var s = AppListQuery.Parse(q: "delta", searchRequired: true);
        Assert.Equal(AppSort.Relevance, s.Sort);
        Assert.Equal("search", s.CursorSort);
    }

    [Fact]
    public void Cursor_is_bound_to_sort_and_order()
    {
        var c = PageCursor.Of("apps:name:asc", "abc", 3).Encode();
        Assert.Equal(3, AppListQuery.Parse(sort: "name", cursor: c).Cursor!.Id);
        Assert.Throws<QueryValidationException>(() => AppListQuery.Parse(sort: "name", order: "desc", cursor: c));
        Assert.Throws<QueryValidationException>(() => AppListQuery.Parse(cursor: c));
    }

    [Fact]
    public void Versions_cursor_is_bound_to_app_and_variant()
    {
        var c = PageCursor.Of(VersionsQuery.CursorSortFor(5, null), DateTime.UtcNow, 9).Encode();
        Assert.NotNull(VersionsQuery.Parse(5, null, c, null).Cursor);
        Assert.Throws<QueryValidationException>(() => VersionsQuery.Parse(6, null, c, null));
        Assert.Throws<QueryValidationException>(() => VersionsQuery.Parse(5, "7", c, null));
    }

    [Fact]
    public void Updates_and_sources_queries_validate()
    {
        Assert.Equal(7, UpdatesQuery.Parse(null, "7", null, null).Days);
        Assert.Throws<QueryValidationException>(() => UpdatesQuery.Parse(null, "400", null, null));
        Assert.Throws<QueryValidationException>(() => SourcesQuery.Parse("PendingApproval", null, null, null));
        Assert.Equal(SourceStatus.Degraded, SourcesQuery.Parse("degraded", null, null, null).Status);
    }
}

/// <summary>The filters and orders of /sources and /sources/summary (<see cref="SourcesQuery"/>).</summary>
public class SourcesQueryTests
{
    [Theory]
    [InlineData(null, SourceSort.Name, "sources:name")]
    [InlineData("Name", SourceSort.Name, "sources:name")]
    [InlineData("EntriesDesc", SourceSort.EntriesDesc, "sources:entriesdesc")]
    [InlineData("EntriesAsc", SourceSort.EntriesAsc, "sources:entriesasc")]
    [InlineData("ChangedDesc", SourceSort.ChangedDesc, "sources:changeddesc")]
    [InlineData("AppsDesc", SourceSort.AppsDesc, "sources:appsdesc")]
    [InlineData("AppsAsc", SourceSort.AppsAsc, "sources:appsasc")]
    [InlineData("appsdesc", SourceSort.AppsDesc, "sources:appsdesc")]
    [InlineData(" changeddesc ", SourceSort.ChangedDesc, "sources:changeddesc")]
    public void Every_sort_is_accepted_by_name_and_has_its_own_cursor_namespace(string? raw, SourceSort sort, string cursorSort)
    {
        var q = SourcesQuery.Parse(null, null, null, null, sort: raw);
        Assert.Equal(sort, q.Sort);
        Assert.Equal(cursorSort, q.CursorSort);
    }

    [Theory]
    [InlineData("Apps")]
    [InlineData("ChangedAsc")]
    [InlineData("3")]
    [InlineData("AppsDesc,Name")]
    public void An_unknown_sort_is_rejected(string raw) =>
        Assert.Equal("sort", Assert.Throws<QueryValidationException>(() => SourcesQuery.Parse(null, null, null, null, sort: raw)).Parameter);

    [Fact]
    public void A_cursor_belongs_to_one_sort()
    {
        var sorts = Enum.GetValues<SourceSort>();
        Assert.Equal(sorts.Length, sorts.Select(s => SourcesQuery.Parse(null, null, null, null, sort: s.ToString()).CursorSort).Distinct().Count());
        foreach (var sort in sorts)
        {
            var cursor = PageCursor.Of(SourcesQuery.Parse(null, null, null, null, sort: sort.ToString()).CursorSort, 3L, 9).Encode();
            Assert.Equal(9, SourcesQuery.Parse(null, null, cursor, null, sort: sort.ToString()).Cursor!.Id);
            foreach (var other in sorts.Where(o => o != sort))
                Assert.Equal("cursor",
                    Assert.Throws<QueryValidationException>(() => SourcesQuery.Parse(null, null, cursor, null, sort: other.ToString())).Parameter);
        }
    }

    [Theory]
    [InlineData("games", AppCategory.Games)]
    [InlineData("apps", AppCategory.Apps)]
    [InlineData("emulators", AppCategory.Emulators)]
    [InlineData("utilities", AppCategory.Utilities)]
    [InlineData("developer-tools", AppCategory.DeveloperTools)]
    [InlineData("unknown", AppCategory.Unknown)]
    [InlineData(" Games ", AppCategory.Games)]
    public void Category_is_a_slug(string raw, AppCategory expected)
    {
        Assert.Equal(expected, SourcesQuery.Parse(null, null, null, null, category: raw).Category);
        Assert.Equal(expected, SourcesQuery.ParseFilters(null, null, null, raw).Category);
    }

    [Theory]
    [InlineData("warez")]
    [InlineData("DeveloperTools")]
    [InlineData("games,apps")]
    [InlineData("1")]
    public void An_unknown_category_is_rejected(string raw)
    {
        Assert.Equal("category", Assert.Throws<QueryValidationException>(() => SourcesQuery.Parse(null, null, null, null, category: raw)).Parameter);
        Assert.Equal("category", Assert.Throws<QueryValidationException>(() => SourcesQuery.ParseFilters(null, null, null, raw)).Parameter);
    }

    [Fact]
    public void No_category_means_no_filter_and_the_old_call_shape_still_parses()
    {
        Assert.Null(SourcesQuery.Parse(null, null, null, null).Category);
        Assert.Null(SourcesQuery.Parse(null, null, null, null, category: " ").Category);
        var q = SourcesQuery.Parse("active", "repo", null, "10", "publisherverified", "EntriesDesc");
        Assert.Equal((SourceStatus.Active, "repo", 10, TrustState.PublisherVerified, SourceSort.EntriesDesc), (q.Status, q.LikeText, q.Limit, q.Trust, q.Sort));
    }

    [Fact]
    public void Summary_filters_validate_like_the_list()
    {
        var q = SourcesQuery.ParseFilters("offline", " 50%_off ", "communityreviewed", "developer-tools");
        Assert.Equal((SourceStatus.Offline, "50\\%\\_off", TrustState.CommunityReviewed, AppCategory.DeveloperTools), (q.Status, q.LikeText, q.Trust, q.Category));
        Assert.Null(q.Cursor);
        Assert.Equal("status", Assert.Throws<QueryValidationException>(() => SourcesQuery.ParseFilters("Disabled", null, null, null)).Parameter);
        Assert.Equal("trust", Assert.Throws<QueryValidationException>(() => SourcesQuery.ParseFilters(null, null, "trusted", null)).Parameter);
        Assert.Equal("q", Assert.Throws<QueryValidationException>(() => SourcesQuery.ParseFilters(null, new string('x', 101), null, null)).Parameter);
    }
}
