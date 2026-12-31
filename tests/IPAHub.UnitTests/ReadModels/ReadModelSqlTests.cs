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
        Assert.Contains($"SELECT m1.Id FROM Applications m1 WHERE {CatalogQueries.WordMatch("m1", 2)} UNION SELECT m2.Id FROM Applications m2 WHERE m2.CanonicalBundleId = @bundle", sql);
        Assert.DoesNotContain(" OR a.CanonicalBundleId", sql);
        Assert.Equal("+spotify* +client*", p.Get<string>("terms"));
        Assert.Equal("(^|[^[:alnum:]_])spotify", p.Get<string>("nameTerm0"));
        Assert.Equal("(^|[^[:alnum:]_])client", p.Get<string>("nameTerm1"));
        Assert.Equal("com.spotify.client", p.Get<string>("bundle"));
    }

    [Fact]
    public void Exact_bundle_search_also_reads_the_targets_of_merged_applications_from_the_bundle_index()
    {
        // Bundle ID only (no FULLTEXT word) and bundle ID with words: both read their candidates as a union.
        foreach (var q in new[] { "mq.zx.a1", "com.spotify.client" })
        {
            var (sql, p) = AppList(AppListQuery.Parse(q: q, searchRequired: true));
            Assert.Contains("SELECT m2.Id FROM Applications m2 WHERE m2.CanonicalBundleId = @bundle UNION SELECT (CASE WHEN bm_o.MergedIntoId IS NULL", sql);
            Assert.Contains("FROM Applications m3 JOIN Applications bm_o ON bm_o.Id = m3.Id", sql);
            Assert.Contains("WHERE m3.CanonicalBundleId = @bundle AND m3.MergedIntoId IS NOT NULL AND m3.UnlistedOnly = 0) m JOIN Applications a ON a.Id = m.Id", sql);
            Assert.DoesNotContain(" OR a.CanonicalBundleId", sql);
            Assert.Equal(q, p.Get<string>("bundle"));
        }

        var (bundleOnly, _) = AppList(AppListQuery.Parse(q: "mq.zx.a1", searchRequired: true));
        Assert.DoesNotContain("MATCH(", bundleOnly);
        // The exact-match boost of the relevance sort uses the same rule as the filter.
        Assert.Contains($"CASE WHEN {CatalogQueries.BundleMatch("a")} THEN 1000000000000", bundleOnly);
    }

    [Fact]
    public void Single_kind_search_filters_directly()
    {
        var (words, _) = AppList(AppListQuery.Parse(q: "spotify", searchRequired: true));
        Assert.Contains("AND MATCH(a.Name, a.CanonicalBundleId, a.Description) AGAINST (@terms IN BOOLEAN MODE)", words);
        // A word of a description that may not be shown finds nothing: the name or bundle ID must hold every word then.
        Assert.Contains(" AND " + CatalogQueries.WordMatch("a", 1), words);
        Assert.Contains($"CASE WHEN {CatalogQueries.DisplayPublishable("a")} THEN MATCH(a.Name, a.CanonicalBundleId, a.Description)", words);
        Assert.DoesNotContain("UNION SELECT", words);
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
            // The own arm's join order is left to the optimizer (only merge chains, read from the merge index, are fixed).
            var own = sql[..sql.IndexOf(PublishedFilter.MergeTargets, StringComparison.Ordinal)];
            Assert.DoesNotContain("st STRAIGHT_JOIN", own);
            Assert.DoesNotContain("Applications a STRAIGHT_JOIN", own);
            Assert.DoesNotContain(PublishedFilter.MergedListing("a"), own);
        }
    }

    [Theory]
    [InlineData("score")]
    [InlineData("updated")]
    [InlineData("name")]
    [InlineData("created")]
    public void Merge_targets_are_a_separate_arm_so_the_own_arm_stays_a_semi_join_or_an_index_walk(string sort)
    {
        var (sql, _) = AppList(AppListQuery.Parse(sort: sort, source: "7"));
        // Own arm: the pre-merge predicate, one EXISTS that MySQL can turn into a semi-join from the source.
        Assert.Contains(PublishedFilter.OwnPublished("a", "pa_", "pa_s.Id = @sourceId"), sql);
        Assert.DoesNotContain(PublishedFilter.AppPublished("a", "pa_", "pa_s.Id = @sourceId"), sql);
        // Merge arm: driven from the merge targets, never overlapping the own arm.
        Assert.Contains($"FROM {PublishedFilter.MergeTargets} STRAIGHT_JOIN Applications a ON a.Id = mt.Id WHERE " +
                        PublishedFilter.MergeOnlyPublished("a", "pa_", "pa_s.Id = @sourceId"), sql);
        Assert.Contains(" UNION ALL (SELECT a.Id, ", sql);
        Assert.EndsWith("LIMIT @take", sql);
    }

    [Fact]
    public void The_own_arm_of_a_name_list_carries_its_cursor_order_and_limit()
    {
        var first = AppListQuery.Parse(sort: "name");
        var cursor = PageCursor.Of(first.CursorSort, "Mango", 42).Encode();
        var (sql, p) = AppList(AppListQuery.Parse(sort: "name", cursor: cursor));
        Assert.Contains("AND (a.Name > @ck OR (a.Name = @ck AND a.Id > @cid)) ORDER BY a.Name ASC, a.Id ASC LIMIT @take) UNION ALL", sql);
        Assert.Contains(") x WHERE (x.SortKey > @ck OR (x.SortKey = @ck AND x.Id > @cid)) ORDER BY x.SortKey ASC, x.Id ASC LIMIT @take", sql);
        Assert.Equal("Mango", p.Get<string>("ck"));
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
        Assert.Contains("COALESCE((SELECT st.Score FROM PublicAppStats st WHERE st.ApplicationId = a.Id), GREATEST(COALESCE((SELECT MAX(sc_s.QualityScore)", byName);
        // The live score counts the listings of merged applications too (same definition as the projection).
        Assert.Contains("FROM Applications sc_m1 STRAIGHT_JOIN Variants sc_var", byName);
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
        // A merged application's versions are listed under the application it is merged into.
        Assert.Contains($"STRAIGHT_JOIN Applications a ON a.Id = {PublishedFilter.ListedUnder("lu_")}", sql);
        Assert.Contains("STRAIGHT_JOIN Applications lu_o ON lu_o.Id = v.ApplicationId", sql);
    }

    [Fact]
    public void Listed_under_resolves_a_merge_chain_like_the_reader()
    {
        var joins = PublishedFilter.ListedUnderJoins("v.ApplicationId");
        Assert.StartsWith("JOIN Applications lu_o ON lu_o.Id = v.ApplicationId LEFT JOIN Applications lu_t1 ON lu_t1.Id = lu_o.MergedIntoId", joins);
        Assert.Contains($"lu_t{IPAHub.Infrastructure.Persistence.ApplicationMerges.MaxDepth} ON", joins);
        Assert.DoesNotContain($"lu_t{IPAHub.Infrastructure.Persistence.ApplicationMerges.MaxDepth + 1}", joins);
        Assert.Equal("(CASE WHEN lu_o.MergedIntoId IS NULL THEN lu_o.Id WHEN lu_t1.MergedIntoId IS NULL THEN lu_t1.Id " +
                     "WHEN lu_t2.MergedIntoId IS NULL THEN lu_t2.Id WHEN lu_t3.MergedIntoId IS NULL THEN lu_t3.Id END)", PublishedFilter.ListedUnder());
    }

    [Fact]
    public void Merge_arms_are_driven_from_the_merge_index()
    {
        var merged = PublishedFilter.MergedListing("a");
        Assert.StartsWith("(EXISTS (SELECT 1 FROM Applications pa_m1 STRAIGHT_JOIN Variants pa_var ON pa_var.ApplicationId = pa_m1.Id", merged);
        Assert.Contains("STRAIGHT_JOIN DownloadLinks pa_l ON pa_l.VersionId = pa_ver.Id AND pa_l.SourceId = pa_vs.SourceId WHERE pa_m1.MergedIntoId = a.Id", merged);
        Assert.DoesNotContain(" JOIN Sources pa_s ON pa_s.Id = pa_vs.SourceId JOIN", merged.Replace("STRAIGHT_JOIN", "SJ", StringComparison.Ordinal));
        // Own OR merged is the full predicate; own AND NOT own-only is the disjoint merge arm.
        Assert.Equal($"a.MergedIntoId IS NULL AND ({PublishedFilter.OwnListing("a")} OR {merged[1..^1]})", PublishedFilter.AppPublished("a"));
        Assert.Equal($"a.MergedIntoId IS NULL AND NOT {PublishedFilter.OwnListing("a")} AND {merged}", PublishedFilter.MergeOnlyPublished("a"));
    }

    [Fact]
    public void Summary_aggregates_in_sql_with_the_verified_rule_from_the_policy()
    {
        Assert.Contains("GROUP BY v.ApplicationId, v.Id, s.Id", CatalogQueries.SummarySql);
        Assert.Contains("WHERE v.ApplicationId IN @owners", CatalogQueries.SummarySql);
        Assert.Contains("WHERE v.ApplicationId IN @owners", CatalogQueries.LatestCandidatesSql);
        // The latest version is chosen by the rule of the exports, never by the newest release time.
        Assert.DoesNotContain("UpdateKey", CatalogQueries.LatestCandidatesSql);
        Assert.Contains("OVER (PARTITION BY p.OwnerId, p.Official) AS TopVersionLead", CatalogQueries.LatestCandidatesSql);
        Assert.Contains("WHERE c.Official = c.AnyOfficial AND (c.VersionLead IS NULL OR c.VersionLead = c.TopVersionLead)", CatalogQueries.LatestCandidatesSql);
        Assert.Contains("(s.TrustState, v.ProvenanceState) IN (('PublisherVerified','Verified'))", CatalogQueries.SummarySql);
    }

    [Fact]
    public void Every_anonymous_keyset_read_carries_the_database_time_limit()
    {
        var limit = $"MAX_EXECUTION_TIME({CatalogQueries.MaxExecutionMilliseconds.ToString(System.Globalization.CultureInfo.InvariantCulture)})";
        Assert.Contains(limit, CatalogQueries.IndexWalkHint);
        Assert.Contains(limit, CatalogQueries.TimeLimitHint);
        foreach (var q in new[]
                 {
                     AppListQuery.Parse(), AppListQuery.Parse(minOS: "1"), AppListQuery.Parse(sort: "name", updatedWithin: "1"),
                     AppListQuery.Parse(source: "7"), AppListQuery.Parse(q: "spotify"), AppListQuery.Parse(tag: "arcade", sort: "created"),
                 })
        {
            var (sql, _) = AppList(q);
            Assert.StartsWith("SELECT /*+ " + limit, sql);
            // One hint comment per statement: MySQL ignores a second one.
            Assert.Single(System.Text.RegularExpressions.Regex.Matches(sql, @"/\*\+"));
        }

        var p = new DynamicParameters();
        Assert.StartsWith("\nSELECT " + CatalogQueries.IndexWalkHint, "\n" + CatalogQueries.BuildUpdatesSql(UpdatesQuery.Parse(null, "3", null, "51"), p, Now).TrimStart());
    }
}
