using Dapper;
using IPAHub.Infrastructure.ReadModels;

namespace IPAHub.UnitTests.ReadModels;

/// <summary>Shape of the generated read-model SQL (the query plans themselves are checked against MySQL in
/// IPAHub.IntegrationTests/ReadModels).</summary>
public class ReadModelSqlTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);

    private static (string Sql, DynamicParameters P) AppList(AppListQuery q, long statsMaxId = 100)
    {
        var p = new DynamicParameters();
        return (CatalogQueries.BuildAppListSql(q, p, Now, statsMaxId), p);
    }

    [Fact]
    public void Bundle_and_words_search_reads_matches_as_a_union_instead_of_an_or()
    {
        var (sql, p) = AppList(AppListQuery.Parse(q: "com.spotify.client", searchRequired: true));
        Assert.Contains("AGAINST (@terms IN BOOLEAN MODE) UNION SELECT m2.Id FROM Applications m2 WHERE m2.CanonicalBundleId = @bundle", sql);
        Assert.DoesNotContain(" OR a.CanonicalBundleId", sql);
        Assert.Equal("+spotify* +client*", p.Get<string>("terms"));
        Assert.Equal("com.spotify.client", p.Get<string>("bundle"));
    }

    [Fact]
    public void Single_kind_search_filters_directly()
    {
        var (words, _) = AppList(AppListQuery.Parse(q: "spotify", searchRequired: true));
        Assert.Contains("AND MATCH(a.Name, a.CanonicalBundleId, a.Description) AGAINST (@terms IN BOOLEAN MODE)", words);
        Assert.DoesNotContain("UNION", words);
    }

    [Theory]
    [InlineData("score", "st.Score")]
    [InlineData("updated", "st.PublishedUpdatedAt")]
    [InlineData(null, "st.PublishedUpdatedAt")]
    public void Score_and_update_sorts_walk_the_projection_and_add_new_apps_live(string? sort, string column)
    {
        var (sql, p) = AppList(AppListQuery.Parse(sort: sort, limit: "10"), statsMaxId: 1234);
        Assert.Contains($"(SELECT a.Id, {column} AS SortKey FROM PublicAppStats st STRAIGHT_JOIN Applications a", sql);
        Assert.Contains($"ORDER BY {column} DESC, st.ApplicationId DESC LIMIT @take) UNION ALL", sql);
        Assert.Contains("WHERE st.ApplicationId <= @statsMaxId", sql);
        Assert.Contains("WHERE a.Id > @statsMaxId", sql);
        Assert.Equal(1234L, p.Get<long>("statsMaxId"));
        // Never the ingestion timestamp: Applications.UpdatedAt also moves for unpublished sources.
        Assert.DoesNotContain("a.UpdatedAt", sql);
    }

    [Fact]
    public void Selective_filters_leave_the_join_order_to_the_optimizer()
    {
        var (browse, _) = AppList(AppListQuery.Parse(category: "games", minScore: "50"));
        Assert.StartsWith("SELECT " + CatalogQueries.IndexWalkHint, browse);
        Assert.Contains("STRAIGHT_JOIN", browse);
        foreach (var q in new[]
                 {
                     AppListQuery.Parse(source: "7"), AppListQuery.Parse(tag: "arcade"), AppListQuery.Parse(verified: "true"),
                     AppListQuery.Parse(modification: "modified"), AppListQuery.Parse(q: "spotify"), AppListQuery.Parse(sort: "name", source: "7"),
                 })
        {
            var (sql, _) = AppList(q);
            Assert.DoesNotContain("semijoin", sql);
            Assert.DoesNotContain("STRAIGHT_JOIN", sql);
        }
    }

    [Fact]
    public void Cheap_conditions_come_before_the_published_exists()
    {
        var (sql, _) = AppList(AppListQuery.Parse(category: "games", minScore: "50", updatedWithin: "7"));
        Assert.True(sql.IndexOf("a.Category = @category", StringComparison.Ordinal) < sql.IndexOf("EXISTS", StringComparison.Ordinal));
        Assert.Contains("WHERE st.ApplicationId <= @statsMaxId AND st.Score >= @minScore AND st.PublishedUpdatedAt >= @since AND a.Category", sql);
    }

    [Fact]
    public void A_projection_cursor_is_a_range_on_the_projection_index()
    {
        var first = AppListQuery.Parse(sort: "score");
        var cursor = PageCursor.Of(first.CursorSort, 75.5m, 42).Encode();
        var (sql, p) = AppList(AppListQuery.Parse(sort: "score", cursor: cursor));
        Assert.Contains("AND (st.Score < @ck OR (st.Score = @ck AND st.ApplicationId < @cid))", sql);
        Assert.Equal(75.5m, p.Get<decimal>("ck"));
        Assert.Equal(42L, p.Get<long>("cid"));
    }

    [Fact]
    public void Min_score_uses_the_projection_with_a_live_fallback()
    {
        var (byUpdate, _) = AppList(AppListQuery.Parse(minScore: "80"));
        Assert.Contains("AND st.Score >= @minScore", byUpdate);
        var (byName, p) = AppList(AppListQuery.Parse(minScore: "80", sort: "name"));
        Assert.Contains("COALESCE((SELECT st.Score FROM PublicAppStats st WHERE st.ApplicationId = a.Id), COALESCE((SELECT MAX(sc_s.QualityScore)", byName);
        Assert.Equal(80m, p.Get<decimal>("minScore"));
        Assert.True(CatalogQueries.UsesProjection(AppListQuery.Parse(minScore: "80", sort: "name")));
        Assert.False(CatalogQueries.UsesProjection(AppListQuery.Parse(sort: "name")));
    }

    [Fact]
    public void Updates_walk_the_update_key_index()
    {
        var p = new DynamicParameters();
        var cursor = PageCursor.Of(UpdatesQuery.CursorSort, new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc), 9).Encode();
        var sql = CatalogQueries.BuildUpdatesSql(UpdatesQuery.Parse(null, "30", cursor, "8"), p, Now);
        Assert.Contains("FROM Versions ver\nSTRAIGHT_JOIN Variants v", sql.ReplaceLineEndings("\n"));
        Assert.Contains("AND ver.UpdateKey >= @since", sql);
        Assert.Contains("AND ver.UpdateKey <= @ck AND (ver.UpdateKey < @ck OR ver.Id < @cid)", sql);
        Assert.EndsWith("ORDER BY ver.UpdateKey DESC, ver.Id DESC LIMIT @take", sql);
        Assert.DoesNotContain("COALESCE(ver.ReleaseDate", sql);
    }

    [Fact]
    public void Summary_aggregates_in_sql_with_the_verified_rule_from_the_policy()
    {
        Assert.Contains("GROUP BY v.ApplicationId", CatalogQueries.SummarySql);
        Assert.Contains("(s.TrustState, v.ProvenanceState) IN (('PublisherVerified','Verified'))", CatalogQueries.SummarySql);
    }
}
