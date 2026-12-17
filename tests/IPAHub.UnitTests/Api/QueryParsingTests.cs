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
