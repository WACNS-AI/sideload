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
    public double RefreshMs { get; private set; }
    public double SeedMs { get; private set; }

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
        await c.ExecuteAsync("UPDATE CatalogState SET Revision = Revision + 1 WHERE Id = 1");
        foreach (var table in new[] { "Applications", "Variants", "Versions", "VersionSources", "DownloadLinks", "Sources" })
            await c.ExecuteAsync($"ANALYZE TABLE {table}");
        SeedMs = sw.Elapsed.TotalMilliseconds;
        BundleSample = await c.ExecuteScalarAsync<long>("SELECT Id FROM Applications WHERE CanonicalBundleId = 'com.plan.app4242'");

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
        Assert.DoesNotContain(plan, r => r.Table == "a" && r.Type == "ALL");

        using var h = new ReadModelHarness(fixture.Db);
        var found = await h.Catalog.ListAppsAsync(query, CancellationToken.None);
        Assert.Equal(fixture.BundleSample, found.Items[0].Id);
    }
}
