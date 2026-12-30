using Dapper;
using IPAHub.Contracts;
using IPAHub.Domain;
using IPAHub.Infrastructure.ReadModels;
using IPAHub.IntegrationTests.Api;
using IPAHub.IntegrationTests.Infrastructure;
using static IPAHub.IntegrationTests.Api.ApiSeed;

namespace IPAHub.IntegrationTests.ReadModels;

/// <summary>Behaviour of the public read models against MySQL: projection-backed sorts, summaries aggregated in SQL,
/// screenshots of unpublished sources, bundle-ID search and the per-revision caches.</summary>
public sealed class ReadModelQueryTests(MySqlFixture db) : IClassFixture<MySqlFixture>
{
    private readonly ApiSeed _seed = new(db);

    private static async Task<long[]> Ids(CatalogQueries q, string query) =>
        (await q.ListAppsAsync(Parse(query), CancellationToken.None)).Items.Select(a => a.Id).ToArray();

    private static AppListQuery Parse(string query)
    {
        var d = query.Split('&', StringSplitOptions.RemoveEmptyEntries).Select(kv => kv.Split('=', 2)).ToDictionary(kv => kv[0], kv => kv[1]);
        return AppListQuery.Parse(q: d.GetValueOrDefault("q"), category: d.GetValueOrDefault("category"), source: d.GetValueOrDefault("source"), minScore: d.GetValueOrDefault("minScore"),
            sort: d.GetValueOrDefault("sort"), order: d.GetValueOrDefault("order"), limit: d.GetValueOrDefault("limit"), cursor: d.GetValueOrDefault("cursor"));
    }

    [MySqlFact]
    public async Task Default_sort_and_updated_time_ignore_activity_of_unpublished_sources()
    {
        using var h = new ReadModelHarness(db);
        var t = Token();
        var good = await _seed.SourceAsync($"Good {t}", RightsState.Permitted);
        var bad = await _seed.SourceAsync($"Bad {t}", RightsState.Unknown);
        var now = DateTimeOffset.UtcNow;
        var older = $"com.{t}.older";
        var newer = $"com.{t}.newer";
        await _seed.ObserveAsync(good,
            Listing(older, $"{t} Older", versions: Version(older, "1.0", now.AddDays(-10))),
            Listing(newer, $"{t} Newer", versions: Version(newer, "1.0", now.AddDays(-5))));
        // The unapproved source adds a brand-new version to the older app: Applications.UpdatedAt moves, nothing published does.
        await _seed.ObserveAsync(bad, Listing(older, $"{t} Older", versions: Version(older, "9.0", now, host: "bad.example.com")));
        var olderId = await _seed.AppIdAsync(older);
        var newerId = await _seed.AppIdAsync(newer);

        // Before the projection covers them (live keys) and after a refresh (projection index): the same answer.
        foreach (var refresh in new[] { false, true })
        {
            if (refresh) await h.Projection.RefreshAsync(CancellationToken.None);
            var page = await h.Catalog.ListAppsAsync(Parse($"source={good}"), CancellationToken.None);
            Assert.Equal([newerId, olderId], page.Items.Select(a => a.Id));
            var o = page.Items.Single(a => a.Id == olderId);
            Assert.Equal("1.0", o.LatestVersion);
            Assert.Equal(now.AddDays(-10).UtcDateTime, o.UpdatedAt.UtcDateTime, TimeSpan.FromMilliseconds(1));
            var detail = await h.Catalog.GetAppAsync(olderId, CancellationToken.None);
            Assert.Equal(now.AddDays(-10).UtcDateTime, detail!.UpdatedAt.UtcDateTime, TimeSpan.FromMilliseconds(1));
        }
    }

    [MySqlFact]
    public async Task Score_sort_and_min_score_follow_the_projection_after_a_revision_change()
    {
        using var h = new ReadModelHarness(db);
        var t = Token();
        var low = await _seed.SourceAsync($"Low {t}", RightsState.Permitted, score: 50m);
        var high = await _seed.SourceAsync($"High {t}", RightsState.Permitted, score: 90m);
        var unpublished = await _seed.SourceAsync($"Hidden {t}", RightsState.Unknown, score: 100m);
        var x = $"com.{t}.x";
        var y = $"com.{t}.y";
        await _seed.ObserveAsync(low, Listing(x, $"{t} X"));
        await _seed.ObserveAsync(high, Listing(y, $"{t} Y"));
        await _seed.ObserveAsync(unpublished, Listing(x, $"{t} X", versions: Version(x, "2.0", host: "hidden.example.com")));
        var xId = await _seed.AppIdAsync(x);
        var yId = await _seed.AppIdAsync(y);

        Assert.Equal([yId, xId], await Ids(h.Catalog, $"q={t}&sort=score"));
        Assert.Equal([xId, yId], await Ids(h.Catalog, $"q={t}&sort=score&order=asc"));
        Assert.Equal([yId], await Ids(h.Catalog, $"q={t}&minScore=60"));
        Assert.Equal([yId], await Ids(h.Catalog, $"q={t}&minScore=60&sort=name"));
        var refreshes = h.Projection.RefreshCount;
        Assert.True(refreshes >= 1);

        // No change: no further refresh. A score change with a revision bump re-orders.
        Assert.Equal([yId, xId], await Ids(h.Catalog, $"q={t}&sort=score"));
        Assert.Equal(refreshes, h.Projection.RefreshCount);
        await h.ExecuteAsync("UPDATE Sources SET QualityScore = 99 WHERE Id = @low", new { low });
        await h.BumpRevisionAsync();
        Assert.Equal([xId, yId], await Ids(h.Catalog, $"q={t}&sort=score"));
        Assert.Equal([xId], await Ids(h.Catalog, $"q={t}&minScore=95"));
        Assert.Equal(99, (await h.Catalog.ListAppsAsync(Parse($"q={t}&minScore=95"), CancellationToken.None)).Items.Single().QualityScore);

        // Keyset pages over the projection are complete and stable.
        var seen = new List<long>();
        string? cursor = null;
        do
        {
            var page = await h.Catalog.ListAppsAsync(Parse($"q={t}&sort=score&limit=1" + (cursor is null ? "" : "&cursor=" + cursor)), CancellationToken.None);
            seen.AddRange(page.Items.Select(a => a.Id));
            cursor = page.NextCursor;
        } while (cursor is not null && seen.Count < 10);

        Assert.Equal([xId, yId], seen);
    }

    [MySqlFact]
    public async Task A_lagging_projection_still_lists_every_published_app_exactly_once()
    {
        using var h = new ReadModelHarness(db, new ReadModelOptions { ProjectionMaxStaleSeconds = 3600 });
        var t = Token();
        var src = await _seed.SourceAsync($"Lag {t}", RightsState.Permitted, score: 70m);
        await _seed.ObserveAsync(src, Listing($"com.{t}.a", $"{t} A"));
        await h.Projection.RefreshAsync(CancellationToken.None);
        await _seed.ObserveAsync(src, Listing($"com.{t}.b", $"{t} B"), Listing($"com.{t}.c", $"{t} C"));

        // The projection is stale (revision moved) but fresh enough to be served; the new apps come from the live branch.
        foreach (var sort in new[] { "score", "updated" })
        {
            var ids = await Ids(h.Catalog, $"source={src}&sort={sort}&limit=200");
            Assert.Equal(3, ids.Length);
            Assert.Equal(3, ids.Distinct().Count());
        }
    }

    /// <summary>
    /// The source directory starts every read with the per-source counts, an aggregate over all published listings.
    /// After a catalog change a reader gets the counts computed before it, at once, and the new ones as soon as they
    /// are ready; with the limit at 0 it waits for them, as every reader did before.
    /// </summary>
    [MySqlFact]
    public async Task Source_counts_are_served_from_the_previous_computation_while_the_next_one_runs()
    {
        using var h = new ReadModelHarness(db, new ReadModelOptions { ProjectionMaxStaleSeconds = 0, SourceCountsMaxStaleSeconds = 600 });
        var facets = new SourceFacetQueries(h.Catalog, h.Cache, Microsoft.Extensions.Options.Options.Create(h.Options));
        var t = Token();
        var src = await _seed.SourceAsync($"Counts {t}", RightsState.Permitted, score: 70m);
        await _seed.ObserveAsync(src, Listing($"com.{t}.a", $"{t} A"));

        var first = await facets.GetAsync(CancellationToken.None);
        Assert.Equal(1, first.AppCount(src));
        Assert.Same(first, await facets.GetAsync(CancellationToken.None));

        await _seed.ObserveAsync(src, Listing($"com.{t}.a", $"{t} A"), Listing($"com.{t}.b", $"{t} B"));
        // The revision moved. The reader is not held up: it gets the object that was there.
        Assert.Same(first, await facets.GetAsync(CancellationToken.None));
        // The computation it started finishes on its own, and later readers see the new count.
        var deadline = DateTime.UtcNow.AddSeconds(30);
        SourceFacets latest;
        while ((latest = await facets.GetAsync(CancellationToken.None)).AppCount(src) != 2 && DateTime.UtcNow < deadline) await Task.Delay(50);
        Assert.Equal(2, latest.AppCount(src));

        // Limit 0: read-your-writes.
        using var strict = new ReadModelHarness(db, new ReadModelOptions { ProjectionMaxStaleSeconds = 0, SourceCountsMaxStaleSeconds = 0 });
        var waiting = new SourceFacetQueries(strict.Catalog, strict.Cache, Microsoft.Extensions.Options.Options.Create(strict.Options));
        Assert.Equal(2, (await waiting.GetAsync(CancellationToken.None)).AppCount(src));
        await _seed.ObserveAsync(src, Listing($"com.{t}.a", $"{t} A"), Listing($"com.{t}.b", $"{t} B"), Listing($"com.{t}.c", $"{t} C"));
        Assert.Equal(3, (await waiting.GetAsync(CancellationToken.None)).AppCount(src));
    }

    [MySqlFact]
    public async Task List_summaries_are_aggregated_from_published_listings()
    {
        using var h = new ReadModelHarness(db);
        var t = Token();
        var verified = await _seed.SourceAsync($"Verified {t}", RightsState.Permitted, trust: TrustState.PublisherVerified, score: 80m);
        var plain = await _seed.SourceAsync($"Plain {t}", RightsState.Permitted, score: 60m);
        var hidden = await _seed.SourceAsync($"Hidden {t}", RightsState.Unknown, score: 100m);
        var bundle = $"com.{t}.summary";
        var day = new DateTimeOffset(DateTime.UtcNow.Date.AddDays(-3), TimeSpan.Zero);
        var history = Enumerable.Range(1, 30).Select(i => Version(bundle, $"1.{i}", day.AddDays(-40 + i))).ToList();
        // Two versions released at the same instant: version ordering decides (1.10 > 1.9), as in the exports.
        await _seed.ObserveAsync(verified, Listing(bundle, $"{t} Summary", versions: [.. history, Version(bundle, "2.9", day), Version(bundle, "2.10", day)]));
        await _seed.ObserveAsync(plain, Listing(bundle, $"{t} Summary", variantKey: "tweaked", modification: ModificationType.Modified,
            versions: Version(bundle, "1.0-mod", day.AddDays(-50))));
        await _seed.ObserveAsync(hidden, Listing(bundle, $"{t} Summary", versions: Version(bundle, "3.0", DateTimeOffset.UtcNow, host: "hidden.example.com")));
        var id = await _seed.AppIdAsync(bundle);
        await h.ExecuteAsync(
            "UPDATE Variants SET ProvenanceState = 'Verified' WHERE ApplicationId = @id AND VariantKey = 'default'", new { id });

        var s = (await h.Catalog.ListAppsAsync(Parse($"q={t}"), CancellationToken.None)).Items.Single();
        Assert.Equal("2.10", s.LatestVersion);
        Assert.Equal(day, s.LatestReleaseDate!.Value);
        Assert.Equal(2, s.VariantCount);
        Assert.Equal(2, s.SourceCount);
        Assert.True(s.Verified);
        Assert.Equal(80, s.QualityScore);
        Assert.Equal(day, s.UpdatedAt);
    }

    [MySqlFact]
    public async Task Screenshots_from_sources_that_do_not_publish_the_app_are_not_shown()
    {
        using var h = new ReadModelHarness(db);
        var t = Token();
        var bad = await _seed.SourceAsync($"Unapproved {t}", RightsState.Unknown);
        var good = await _seed.SourceAsync($"Approved {t}", RightsState.Permitted);
        var bundle = $"com.{t}.shots";
        // The unapproved source lists the app first and stores its screenshots; the permitted source then takes the
        // display metadata over (a publishable source replaces a provider that is not, CatalogWriter's display
        // precedence) and stores its own set in their place.
        await _seed.ObserveAsync(bad, Listing(bundle, $"{t} Shots") with { Screenshots = [$"https://evil.example.com/{t}.png"] });
        await _seed.ObserveAsync(good, Listing(bundle, $"{t} Shots") with { Screenshots = [$"https://good.example.com/{t}.png"] });
        var id = await _seed.AppIdAsync(bundle);

        var detail = await h.Catalog.GetAppAsync(id, CancellationToken.None);
        Assert.NotNull(detail);
        Assert.Equal([$"https://good.example.com/{t}.png"], detail.Screenshots);

        // A screenshot stored from the publishing source is shown; one stored from the source that does not publish the
        // app (rows written before the display precedence existed) is not.
        await h.ExecuteAsync("""
            INSERT INTO Screenshots (ApplicationId, Url, SortOrder, SourceId) VALUES (@id, @goodUrl, 5, @good), (@id, @badUrl, 6, @bad)
            """, new { id, goodUrl = $"https://good.example.com/{t}-2.png", good, badUrl = $"https://evil.example.com/{t}-2.png", bad });
        Assert.Equal([$"https://good.example.com/{t}.png", $"https://good.example.com/{t}-2.png"],
            (await h.Catalog.GetAppAsync(id, CancellationToken.None))!.Screenshots);
    }

    [MySqlFact]
    public async Task A_bundle_shaped_search_finds_the_exact_bundle_first_and_word_matches_too()
    {
        using var h = new ReadModelHarness(db);
        var t = Token();
        var src = await _seed.SourceAsync($"Search {t}", RightsState.Permitted);
        var exact = $"com.{t}.client";
        await _seed.ObserveAsync(src,
            Listing(exact, "Plain Name"),
            Listing($"org.other.{t}x", $"{t} client companion"),
            Listing($"org.unrelated.{t}y", "Nothing Here"));
        var exactId = await _seed.AppIdAsync(exact);
        var wordsId = await _seed.AppIdAsync($"org.other.{t}x");

        var found = await h.Catalog.ListAppsAsync(AppListQuery.Parse(q: exact, searchRequired: true), CancellationToken.None);
        Assert.Equal([exactId, wordsId], found.Items.Select(a => a.Id));

        // The filtered list offers the same order, with every filter and across pages.
        var first = await h.Catalog.ListAppsAsync(Parse($"q={exact}&sort=relevance&source={src}&limit=1"), CancellationToken.None);
        Assert.Equal([exactId], first.Items.Select(a => a.Id));
        var second = await h.Catalog.ListAppsAsync(Parse($"q={exact}&sort=relevance&source={src}&limit=1&cursor={first.NextCursor}"), CancellationToken.None);
        Assert.Equal([wordsId], second.Items.Select(a => a.Id));
        Assert.Null(second.NextCursor);
    }

    [MySqlFact]
    public async Task The_first_page_of_a_plain_app_list_is_cached_until_the_catalog_changes()
    {
        using var h = new ReadModelHarness(db);
        var t = Token();
        var src = await _seed.SourceAsync($"List {t}", RightsState.Permitted);
        await _seed.ObserveAsync(src, Listing($"com.{t}.a", $"{t} A", versions: Version($"com.{t}.a", "1.0", DateTimeOffset.UtcNow.AddDays(2))));
        var id = await _seed.AppIdAsync($"com.{t}.a");
        async Task<bool> ListsAsync(string query) => (await h.Catalog.ListAppsAsync(Parse(query), CancellationToken.None)).Items.Any(a => a.Id == id);

        Assert.True(await ListsAsync("limit=24"));
        Assert.True(await ListsAsync("limit=24&category=games"));
        Assert.False(await ListsAsync("limit=24&category=emulators")); // each category has its own answer

        // Hidden without a revision bump: the cached first page stands (the TTL bounds this), a filtered one is read live.
        await h.ExecuteAsync("UPDATE Sources SET RightsState = 'Unknown' WHERE Id = @src", new { src });
        Assert.True(await ListsAsync("limit=24"));
        Assert.False(await ListsAsync($"limit=24&source={src}"));

        // What every real change does: the next answer is new.
        await h.BumpRevisionAsync();
        Assert.False(await ListsAsync("limit=24"));
        Assert.False(await ListsAsync("limit=24&category=games"));
    }

    [MySqlFact]
    public async Task An_app_list_is_not_cached_while_its_order_lags_behind_the_catalog()
    {
        // A lagging order is served (ProjectionMaxStaleSeconds) and not refreshed again within the gap.
        using var h = new ReadModelHarness(db, new ReadModelOptions { ProjectionMinRefreshIntervalSeconds = 3600 });
        await h.Projection.RefreshAsync(CancellationToken.None);
        await h.BumpRevisionAsync();
        await h.Catalog.ListAppsAsync(Parse("limit=24"), CancellationToken.None);
        Assert.Equal(0, h.Cache.Count);
        await h.Projection.RefreshAsync(CancellationToken.None);
        await h.Catalog.ListAppsAsync(Parse("limit=24"), CancellationToken.None);
        Assert.Equal(1, h.Cache.Count);
    }

    [MySqlFact]
    public async Task Statistics_categories_tags_and_the_first_updates_page_are_cached_per_revision()
    {
        using var h = new ReadModelHarness(db);
        var t = Token();
        var src = await _seed.SourceAsync($"Cache {t}", RightsState.Permitted);
        var bundle = $"com.{t}.cached";
        await _seed.ObserveAsync(src, Listing(bundle, $"{t} Cached", AppCategory.Emulators, tags: [$"Tag{t}"],
            versions: Version(bundle, "1.0", DateTimeOffset.UtcNow.AddDays(1))));
        var id = await _seed.AppIdAsync(bundle);

        var stats = await h.Status.StatisticsAsync(CancellationToken.None);
        var emulators = (await h.Catalog.CategoriesAsync(CancellationToken.None)).Single(c => c.Slug == "emulators").AppCount;
        Assert.Contains(await h.Catalog.TagsAsync(CancellationToken.None), x => x.Slug == $"tag{t}");
        Assert.Contains((await h.Catalog.UpdatesAsync(UpdatesQuery.Parse(null, null, null, "50"), CancellationToken.None)).Items, u => u.AppId == id);

        // Hide the app without a revision bump: the cached answers stand (the TTL bounds this).
        await h.ExecuteAsync("UPDATE DownloadLinks SET State = 'Blocked' WHERE SourceId = @src", new { src });
        Assert.Equal(stats.Applications, (await h.Status.StatisticsAsync(CancellationToken.None)).Applications);
        Assert.Equal(emulators, (await h.Catalog.CategoriesAsync(CancellationToken.None)).Single(c => c.Slug == "emulators").AppCount);

        // A revision bump invalidates every entry.
        await h.BumpRevisionAsync();
        var after = await h.Status.StatisticsAsync(CancellationToken.None);
        Assert.Equal(stats.Applications - 1, after.Applications);
        Assert.Equal(stats.Versions - 1, after.Versions);
        Assert.Equal(stats.CatalogRevision + 1, after.CatalogRevision);
        Assert.Equal(emulators - 1, (await h.Catalog.CategoriesAsync(CancellationToken.None)).Single(c => c.Slug == "emulators").AppCount);
        Assert.DoesNotContain(await h.Catalog.TagsAsync(CancellationToken.None), x => x.Slug == $"tag{t}");
        Assert.DoesNotContain((await h.Catalog.UpdatesAsync(UpdatesQuery.Parse(null, null, null, "50"), CancellationToken.None)).Items, u => u.AppId == id);
    }

    [MySqlFact]
    public async Task Statistics_report_the_last_publication_live()
    {
        using var h = new ReadModelHarness(db);
        var before = await h.Status.StatisticsAsync(CancellationToken.None);
        var completed = new DateTime(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);
        await h.ExecuteAsync("""
            UPDATE Publications SET State = 'Superseded' WHERE State = 'Current';
            INSERT INTO Publications (CatalogRevision, State, Generation, EntryCount, TotalBytes, CreatedAt, CompletedAt)
            VALUES (1, 'Current', @gen, 0, 0, @completed, @completed);
            """, new { gen = "g-" + Token(), completed });
        // No revision bump: the cached counts are reused, the publication time is read live.
        var after = await h.Status.StatisticsAsync(CancellationToken.None);
        Assert.Equal(before.Applications, after.Applications);
        Assert.Equal(completed, after.LastPublicationAt!.Value.UtcDateTime);
    }
}
