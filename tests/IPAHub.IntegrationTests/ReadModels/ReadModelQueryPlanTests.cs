using System.Diagnostics;
using Dapper;
using IPAHub.Domain;
using IPAHub.Infrastructure.Persistence;
using IPAHub.Infrastructure.ReadModels;
using IPAHub.IntegrationTests.Api;
using IPAHub.IntegrationTests.Infrastructure;
using Xunit.Abstractions;

namespace IPAHub.IntegrationTests.ReadModels;

/// <summary>Seeds a catalog large enough for MySQL to choose real plans (a 10-row table is always scanned and
/// sorted whatever the indexes) and checks with EXPLAIN that the hot public queries read an index in order and stop
/// after one page, for page 1 and for a cursor page.</summary>
public sealed class QueryPlanFixture : IAsyncLifetime
{
    public const int Apps = 20000;

    public MySqlFixture Db { get; } = new();
    public long BundleSample { get; private set; }
    /// <summary>A source listing only <see cref="SmallSourceApps"/> applications, all tagged <see cref="RareTag"/>.</summary>
    public long SmallSource { get; private set; }
    public const int SmallSourceApps = 5;
    public const string RareTag = "rareplantag";
    public double RefreshMs { get; private set; }
    public double SeedMs { get; private set; }
    /// <summary>An application published only through an application merged into it (its own listings come from the
    /// unpublished source).</summary>
    public long MergeOnlyTarget { get; private set; }
    /// <summary>Applications merged away (one hop, and a two-hop chain): never listed themselves.</summary>
    public IReadOnlyList<long> MergedAway { get; private set; } = [];

    public async Task InitializeAsync()
    {
        await Db.InitializeAsync();
        if (!MySqlFixture.Available) return;
        var seed = new ApiSeed(Db);
        var sources = new List<long>();
        for (var i = 0; i < 5; i++) sources.Add(await seed.SourceAsync($"Plan source {i}", RightsState.Permitted, score: 50 + i * 10));
        var unpublished = await seed.SourceAsync("Plan unpublished", RightsState.Unknown, score: 99);

        var sw = Stopwatch.StartNew();
        await using var c = await Db.Db.OpenAsync(CancellationToken.None);
        await c.ExecuteAsync("SET SESSION cte_max_recursion_depth = 1000000");
        await c.ExecuteAsync("""
            INSERT INTO Applications (CanonicalBundleId, Name, Description, Category, CreatedAt, UpdatedAt)
            WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < @apps)
            SELECT CONCAT('com.plan.app', i), CONCAT('Plan app ', i), CONCAT('Seeded application number ', i),
                   ELT(1 + i % 5, 'Games', 'Apps', 'Emulators', 'Utilities', 'DeveloperTools'),
                   UTC_TIMESTAMP(6) - INTERVAL i MINUTE, UTC_TIMESTAMP(6) - INTERVAL i MINUTE
            FROM n
            """, new { apps = Apps }, commandTimeout: 600);
        await c.ExecuteAsync("""
            INSERT INTO Variants (ApplicationId, VariantKey, Label, CreatedAt, UpdatedAt)
            SELECT Id, 'default', Name, CreatedAt, CreatedAt FROM Applications WHERE CanonicalBundleId LIKE 'com.plan.%'
            """, commandTimeout: 600);
        // Two versions per variant: one with a release date, one without (UpdateKey = FirstSeenAt).
        await c.ExecuteAsync("""
            INSERT INTO Versions (VariantId, VersionRaw, BuildRaw, ReleaseDate, FirstSeenAt, LastSeenAt)
            SELECT v.Id, '1.0', '', UTC_TIMESTAMP(6) - INTERVAL (v.Id % 7919) MINUTE, UTC_TIMESTAMP(6) - INTERVAL 30 DAY, UTC_TIMESTAMP(6)
            FROM Variants v JOIN Applications a ON a.Id = v.ApplicationId WHERE a.CanonicalBundleId LIKE 'com.plan.%'
            UNION ALL
            SELECT v.Id, '2.0', '', NULL, UTC_TIMESTAMP(6) - INTERVAL (v.Id % 6151) MINUTE, UTC_TIMESTAMP(6)
            FROM Variants v JOIN Applications a ON a.Id = v.ApplicationId WHERE a.CanonicalBundleId LIKE 'com.plan.%'
            """, commandTimeout: 600);
        // Every tenth application is listed only by an unpublished source.
        await c.ExecuteAsync("""
            INSERT INTO VersionSources (VersionId, SourceId, FirstSeenAt, LastSeenAt, Eligibility)
            SELECT ver.Id, CASE WHEN a.Id % 10 = 0 THEN @unpublished ELSE ELT(1 + a.Id % 5, @s0, @s1, @s2, @s3, @s4) END,
                   ver.FirstSeenAt, ver.LastSeenAt, CASE WHEN a.Id % 10 = 0 THEN 'PendingReview' ELSE 'Eligible' END
            FROM Versions ver JOIN Variants v ON v.Id = ver.VariantId JOIN Applications a ON a.Id = v.ApplicationId
            WHERE a.CanonicalBundleId LIKE 'com.plan.%'
            """, new { unpublished, s0 = sources[0], s1 = sources[1], s2 = sources[2], s3 = sources[3], s4 = sources[4] }, commandTimeout: 600);
        await c.ExecuteAsync("""
            INSERT INTO DownloadLinks (VersionId, SourceId, Url, UrlHash, State, RightsState, FirstSeenAt, LastSeenAt)
            SELECT vs.VersionId, vs.SourceId, CONCAT('https://dl.example.com/plan/', vs.VersionId, '.ipa'),
                   SHA2(CONCAT('https://dl.example.com/plan/', vs.VersionId, '.ipa'), 256), 'Available', 'Permitted', vs.FirstSeenAt, vs.LastSeenAt
            FROM VersionSources vs JOIN Versions ver ON ver.Id = vs.VersionId
            """, commandTimeout: 600);
        // A few merges, as an operator makes them: one hop into a published app, a two-hop chain, and a merge into an
        // app whose own listings are all unpublished (published only through the merge). Plans must stay cheap with
        // merges present, not only in a catalog without any.
        var first = await c.ExecuteScalarAsync<long>("SELECT MIN(Id) FROM Applications WHERE CanonicalBundleId LIKE 'com.plan.%'");
        long Pick(int offset, int mod10) => Enumerable.Range(0, 10).Select(k => first + offset + k).First(id => id % 10 == mod10);
        var (a, b) = (Pick(100, 1), Pick(100, 4));
        var (chainStart, chainMiddle, chainEnd) = (Pick(200, 2), Pick(200, 3), Pick(200, 4));
        var (mergeOnly, merged) = (Pick(300, 0), Pick(300, 9));
        foreach (var (from, into) in new[] { (a, b), (chainStart, chainMiddle), (chainMiddle, chainEnd), (merged, mergeOnly) })
            await c.ExecuteAsync("UPDATE Applications SET MergedIntoId = @into WHERE Id = @from", new { from, into });
        MergeOnlyTarget = mergeOnly;
        MergedAway = [a, chainStart, chainMiddle, merged];
        await c.ExecuteAsync("UPDATE CatalogState SET Revision = Revision + 1 WHERE Id = 1");
        foreach (var table in new[] { "Applications", "Variants", "Versions", "VersionSources", "DownloadLinks", "Sources" })
            await c.ExecuteAsync($"ANALYZE TABLE {table}");
        SeedMs = sw.Elapsed.TotalMilliseconds;
        BundleSample = await c.ExecuteScalarAsync<long>("SELECT Id FROM Applications WHERE CanonicalBundleId = 'com.plan.app4242'");
        SmallSource = await seed.SourceAsync("Plan small source", RightsState.Permitted, score: 65);
        await seed.ObserveAsync(SmallSource, Enumerable.Range(0, SmallSourceApps)
            .Select(i => ApiSeed.Listing($"com.plansmall.app{i}", $"Small app {i}", tags: ["RarePlanTag"])).ToArray());

        using var h = new ReadModelHarness(Db);
        sw.Restart();
        await h.Projection.RefreshAsync(CancellationToken.None);
        RefreshMs = sw.Elapsed.TotalMilliseconds;
        await c.ExecuteAsync("ANALYZE TABLE PublicAppStats");
    }

    public Task DisposeAsync() => Db.DisposeAsync();
}

public sealed class ReadModelQueryPlanTests(QueryPlanFixture fixture, ITestOutputHelper output) : IClassFixture<QueryPlanFixture>
{
    private sealed record PlanRow(string? Table, string? Type, string? Key, long? Rows, string? Extra);

    private async Task<List<PlanRow>> ExplainAsync(string sql, DynamicParameters p, string label)
    {
        await using var c = await fixture.Db.Db.OpenAsync(CancellationToken.None);
        var rows = (await c.QueryAsync("EXPLAIN " + sql, p)).Cast<IDictionary<string, object?>>()
            .Select(r => new PlanRow(r["table"] as string, r["type"] as string, r["key"] as string, r["rows"] is null ? null : Convert.ToInt64(r["rows"]),
                r["Extra"] as string))
            .ToList();
        output.WriteLine($"EXPLAIN {label}:");
        foreach (var r in rows) output.WriteLine($"  table={r.Table} type={r.Type} key={r.Key} rows={r.Rows} extra={r.Extra}");
        var analyzed = await c.ExecuteScalarAsync<string>("EXPLAIN ANALYZE " + sql, p);
        output.WriteLine(analyzed);
        return rows;
    }

    /// <summary>Rows the storage engine read for <paramref name="sql"/> (sum of the session Handler_read_* counters,
    /// less the cost of reading the counters).</summary>
    private async Task<long> RowsReadAsync(string sql, DynamicParameters p)
    {
        await using var c = await fixture.Db.Db.OpenAsync(CancellationToken.None);
        async Task<long> Counters() =>
            (await c.QueryAsync<(string Name, string Value)>("SHOW SESSION STATUS LIKE 'Handler_read%'")).Sum(r => long.Parse(r.Value));
        var t0 = await Counters();
        var t1 = await Counters();
        await c.QueryAsync(sql, p);
        var t2 = await Counters();
        return t2 - t1 - (t1 - t0);
    }

    private static DynamicParameters Params(int limit)
    {
        var p = new DynamicParameters();
        p.Add("grace", PublishedFilter.Grace(DateTimeOffset.UtcNow, new CatalogOptions()));
        p.Add("take", limit + 1);
        return p;
    }

    [MySqlFact]
    public async Task Updates_walk_the_update_key_index_backwards_for_page_one_and_cursor_pages()
    {
        output.WriteLine($"Seeded {QueryPlanFixture.Apps} applications ({QueryPlanFixture.Apps * 2} versions) in {fixture.SeedMs:F0} ms; projection refresh {fixture.RefreshMs:F0} ms.");
        var cursor = PageCursor.Of(UpdatesQuery.CursorSort, DateTime.UtcNow.AddHours(-30), 5000).Encode();
        foreach (var (label, query) in new[]
                 {
                     ("updates page 1", UpdatesQuery.Parse(null, null, null, "8")),
                     ("updates cursor page", UpdatesQuery.Parse(null, null, cursor, "50")),
                     ("updates category+days", UpdatesQuery.Parse("games", "7", null, "50")),
                 })
        {
            var p = Params(query.Limit);
            var plan = await ExplainAsync(CatalogQueries.BuildUpdatesSql(query, p, DateTimeOffset.UtcNow), p, label);
            var ver = plan.First(r => r.Table == "ver");
            Assert.Equal("IX_Versions_UpdateKey", ver.Key);
            Assert.DoesNotContain("filesort", ver.Extra ?? "", StringComparison.OrdinalIgnoreCase);
        }
    }

    [MySqlTheory]
    [InlineData("score", "IX_PublicAppStats_Score")]
    [InlineData("updated", "IX_PublicAppStats_Updated")]
    public async Task Score_and_update_sorts_walk_the_projection_index(string sort, string index)
    {
        await using (var c = await fixture.Db.Db.OpenAsync(CancellationToken.None))
        {
            var state = await PublicAppProjection.ReadStateAsync(c, null, CancellationToken.None);
            Assert.True(state.MaxApplicationId >= QueryPlanFixture.Apps);
        }

        var first = AppListQuery.Parse(sort: sort);
        var key = sort == "score" ? PageCursor.Of(first.CursorSort, 70m, 9000) : PageCursor.Of(first.CursorSort, DateTime.UtcNow.AddHours(-40), 9000);
        foreach (var (label, query) in new[]
                 {
                     ($"apps sort={sort} page 1", first),
                     ($"apps sort={sort} cursor page", AppListQuery.Parse(sort: sort, cursor: key.Encode())),
                     ($"apps sort={sort} category+minScore", AppListQuery.Parse(sort: sort, category: "games", minScore: "60")),
                 })
        {
            var p = Params(query.Limit);
            var plan = await ExplainAsync(CatalogQueries.BuildAppListSql(query, p, DateTimeOffset.UtcNow, QueryPlanFixture.Apps + 10L), p, label);
            var st = plan.First(r => r.Table == "st");
            Assert.Equal(index, st.Key);
            Assert.DoesNotContain("filesort", st.Extra ?? "", StringComparison.OrdinalIgnoreCase);
        }

        // And the answer is right: the projection order equals the live order.
        using var h = new ReadModelHarness(fixture.Db);
        var page = await h.Catalog.ListAppsAsync(AppListQuery.Parse(sort: sort, limit: "20"), CancellationToken.None);
        Assert.Equal(20, page.Items.Count);
        if (sort == "score") Assert.All(page.Items, a => Assert.Equal(90, a.QualityScore));
        else Assert.Equal(page.Items.OrderByDescending(a => a.UpdatedAt).ThenByDescending(a => a.Id).Select(a => a.Id), page.Items.Select(a => a.Id));
    }

    [MySqlTheory]
    [InlineData("updated")]
    [InlineData("score")]
    [InlineData("name")]
    public async Task Selective_filters_are_not_forced_into_a_whole_index_walk(string sort)
    {
        foreach (var (label, query) in new[]
                 {
                     ("browse", AppListQuery.Parse(sort: sort)),
                     ("small source", AppListQuery.Parse(sort: sort, source: fixture.SmallSource.ToString(System.Globalization.CultureInfo.InvariantCulture))),
                     ("rare tag", AppListQuery.Parse(sort: sort, tag: QueryPlanFixture.RareTag)),
                 })
        {
            var p = Params(query.Limit);
            var sql = CatalogQueries.BuildAppListSql(query, p, DateTimeOffset.UtcNow, QueryPlanFixture.Apps + 100L);
            var read = await RowsReadAsync(sql, p);
            // The forced walk is only the yardstick printed below; nothing is asserted about it. It runs without the
            // statement time limit of the real query: reading 160,000 to 640,000 rows takes longer than that limit
            // on a busy test server, and the test then failed on its own yardstick while the real query read 109 rows.
            var uncappedWalk = System.Text.RegularExpressions.Regex.Replace(CatalogQueries.IndexWalkHint, @"MAX_EXECUTION_TIME\(\d+\)\s*", "");
            Assert.DoesNotContain("MAX_EXECUTION_TIME", uncappedWalk, StringComparison.Ordinal);
            Assert.Contains("semijoin=off", uncappedWalk, StringComparison.Ordinal);
            var forced = sql.Contains("semijoin=off", StringComparison.Ordinal)
                ? read
                : await RowsReadAsync(sql.Replace(CatalogQueries.TimeLimitHint, uncappedWalk, StringComparison.Ordinal)
                    .Replace("PublicAppStats st JOIN", "PublicAppStats st STRAIGHT_JOIN", StringComparison.Ordinal), p);
            output.WriteLine($"sort={sort} {label}: {read} rows read (forced index walk: {forced})");
            Assert.True(read < 3000, $"sort={sort} {label}: {read} rows read");
        }

        using var h = new ReadModelHarness(fixture.Db);
        var small = await h.Catalog.ListAppsAsync(AppListQuery.Parse(sort: sort, source: fixture.SmallSource.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            CancellationToken.None);
        Assert.Equal(QueryPlanFixture.SmallSourceApps, small.Items.Count);
        var tagged = await h.Catalog.ListAppsAsync(AppListQuery.Parse(sort: sort, tag: QueryPlanFixture.RareTag), CancellationToken.None);
        Assert.Equal(QueryPlanFixture.SmallSourceApps, tagged.Items.Count);
    }

    [MySqlTheory]
    [InlineData("name")]
    [InlineData("score")]
    [InlineData("updated")]
    public async Task Merge_targets_are_listed_through_a_cheap_arm(string sort)
    {
        // A page that starts right at the merge-only target: it comes from the merge arm, merged-away apps never appear.
        using var h = new ReadModelHarness(fixture.Db);
        var detail = await h.Catalog.GetAppAsync(fixture.MergeOnlyTarget, CancellationToken.None);
        Assert.NotNull(detail);
        var first = AppListQuery.Parse(sort: sort, order: "asc");
        object key = sort switch
        {
            "name" => detail.Name,
            "score" => 90m,
            _ => detail.UpdatedAt.UtcDateTime,
        };
        var cursor = key switch
        {
            string n => PageCursor.Of(first.CursorSort, n, fixture.MergeOnlyTarget - 1),
            decimal m => PageCursor.Of(first.CursorSort, m, fixture.MergeOnlyTarget - 1),
            _ => PageCursor.Of(first.CursorSort, (DateTime)key, fixture.MergeOnlyTarget - 1),
        };
        var query = AppListQuery.Parse(sort: sort, order: "asc", cursor: cursor.Encode(), limit: "5");
        var page = await h.Catalog.ListAppsAsync(query, CancellationToken.None);
        Assert.Equal(fixture.MergeOnlyTarget, page.Items[0].Id);
        Assert.Equal(90, page.Items[0].QualityScore);

        var p = Params(query.Limit);
        var read = await RowsReadAsync(CatalogQueries.BuildAppListSql(query, p, DateTimeOffset.UtcNow, QueryPlanFixture.Apps + 100L), p);
        output.WriteLine($"sort={sort} page at the merge-only target: {read} rows read");
        Assert.True(read < 3000, $"sort={sort}: {read} rows read");

        foreach (var id in fixture.MergedAway) Assert.Null(await h.Catalog.GetAppAsync(id, CancellationToken.None));
        var browse = await h.Catalog.ListAppsAsync(AppListQuery.Parse(sort: sort, limit: "100"), CancellationToken.None);
        Assert.DoesNotContain(browse.Items, a => fixture.MergedAway.Contains(a.Id));
    }

    [MySqlFact]
    public async Task Sparse_filter_combinations_are_measured()
    {
        // Games apps all come from the score-50 source, so this matches nothing and reads the projection index to its end:
        // the worst case of a plain-browse walk. Reported, and bounded to the (covering) projection index.
        foreach (var sort in new[] { "updated", "score" })
        {
            var query = AppListQuery.Parse(sort: sort, category: "games", minScore: "60");
            var p = Params(query.Limit);
            var read = await RowsReadAsync(CatalogQueries.BuildAppListSql(query, p, DateTimeOffset.UtcNow, QueryPlanFixture.Apps + 100L), p);
            output.WriteLine($"sort={sort} category=games minScore=60 (no match): {read} rows read");
            Assert.True(read < 3 * QueryPlanFixture.Apps, $"{read} rows read");
        }
    }

    [MySqlFact]
    public async Task A_projection_batch_starts_from_the_variants_of_its_id_range()
    {
        output.WriteLine($"Projection refresh of {QueryPlanFixture.Apps} applications: {fixture.RefreshMs:F0} ms.");
        var p = Params(0);
        p.Add("lo", 5000);
        p.Add("hi", 10000);
        var plan = await ExplainAsync(PublicAppProjection.ComputeSql, p, "projection batch");
        var v = plan.First(r => r.Table == "v");
        Assert.Equal("range", v.Type);
        Assert.DoesNotContain(plan, r => r.Table is "vs" or "ver" or "l" && r.Type == "ALL");
    }

    [MySqlFact]
    public async Task A_bundle_shaped_search_uses_the_fulltext_and_bundle_indexes()
    {
        var query = AppListQuery.Parse(q: "com.plan.app4242", searchRequired: true);
        var p = Params(query.Limit);
        var plan = await ExplainAsync(CatalogQueries.BuildAppListSql(query, p, DateTimeOffset.UtcNow, 0), p, "search bundle+words");
        Assert.Equal("fulltext", plan.First(r => r.Table == "m1").Type);
        Assert.Equal("IX_Applications_Bundle", plan.First(r => r.Table == "m2").Key);
        // Merged applications with the bundle ID (their targets are found too): the bundle index, then primary keys.
        Assert.Equal("IX_Applications_Bundle", plan.First(r => r.Table == "m3").Key);
        Assert.DoesNotContain(plan, r => r.Table is "bm_o" or "bm_t1" or "bm_t2" or "bm_t3" && r.Type == "ALL");
        Assert.DoesNotContain(plan, r => r.Table == "a" && r.Type == "ALL");

        using var h = new ReadModelHarness(fixture.Db);
        var found = await h.Catalog.ListAppsAsync(query, CancellationToken.None);
        Assert.Equal(fixture.BundleSample, found.Items[0].Id);
    }

    /// <summary>
    /// The per-source app counts (<see cref="SourceFacets"/>) are one aggregate over every published listing, which the
    /// source directory's list, detail and summary all start with. It is measured here because it cannot be made a
    /// page-sized read: every listing is reached through indexes (no table but the few-row Sources is scanned), about
    /// six rows per listing, and the time is reported, not asserted (it was 1.2 to 1.3 s for the 40,005 listings of this
    /// fixture on the development server). That cost is why readers get the previous counts while the next ones are
    /// computed (ReadModelCache.GetOrStaleAsync) and why the statement carries no time limit: a limit below what a
    /// larger catalog needs would fail every computation, and with it every request for the directory.
    /// </summary>
    [MySqlFact]
    public async Task The_source_counts_aggregate_reads_each_listing_through_indexes_and_is_measured()
    {
        var p = Params(0);
        await using var c = await fixture.Db.Db.OpenAsync(CancellationToken.None);
        var listings = await c.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM VersionSources");
        var read = await RowsReadAsync(SourceFacetQueries.CountsSql, p);
        var sw = Stopwatch.StartNew();
        var rows = (await c.QueryAsync(SourceFacetQueries.CountsSql, p)).ToList();
        output.WriteLine($"Source counts over {listings} listings: {rows.Count} groups, {read} rows read, {sw.Elapsed.TotalMilliseconds:F0} ms.");

        var plan = await ExplainAsync(SourceFacetQueries.CountsSql, p, "source counts");
        Assert.DoesNotContain(plan, r => r.Table != "s" && r.Type == "ALL");
        Assert.True(read < 10 * listings, $"{read} rows read for {listings} listings");
        Assert.DoesNotContain("MAX_EXECUTION_TIME", SourceFacetQueries.CountsSql, StringComparison.Ordinal);
        Assert.NotEmpty(rows);
    }
}
