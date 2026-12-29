using System.Net;
using System.Text.Json;
using Dapper;
using IPAHub.Application.Normalization;
using IPAHub.Application.Ports;
using IPAHub.Contracts;
using IPAHub.Domain;
using IPAHub.IntegrationTests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using static IPAHub.IntegrationTests.Api.ApiSeed;

namespace IPAHub.IntegrationTests.Api;

/// <summary>
/// The sources directory of the discovery release against real MySQL through the real host: the app count and categories
/// of a source (which must equal what /sources/{id}/apps lists), the category filter, the ChangedDesc/AppsDesc/AppsAsc
/// sorts and /sources/summary. Tests share one database, so each filters by its own token. The per-source counts are
/// cached per catalog revision: every change made with plain SQL here bumps the revision, as the real writers do.
/// </summary>
[Collection(PublicApiCollection.Name)]
public sealed class DiscoverySourcesApiTests(MySqlFixture db) : IClassFixture<MySqlFixture>
{
    private readonly ApiSeed _seed = new(db);

    private async Task ExecAsync(string sql, object? args = null)
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        await c.ExecuteAsync(sql, args);
    }

    private Task BumpRevisionAsync() => ExecAsync("UPDATE CatalogState SET Revision = Revision + 1 WHERE Id = 1");

    /// <summary>Changes the listings (provenance rows or links) of one application at one source. The table and the
    /// assignment are fixed text of the test, the values are parameters.</summary>
    private Task SetListingAsync(string table, string assignment, long sourceId, long appId, object? value = null) =>
        ExecAsync($"""
            UPDATE {table} x JOIN Versions ver ON ver.Id = x.VersionId JOIN Variants v ON v.Id = ver.VariantId
            SET {assignment} WHERE x.SourceId = @sourceId AND v.ApplicationId = @appId
            """, new { sourceId, appId, value });

    /// <summary>Every page of a /sources list (the URL carries the filters and sort), following the cursors.</summary>
    private static async Task<List<SourceSummary>> AllPagesAsync(HttpClient client, string url, int limit)
    {
        var all = new List<SourceSummary>();
        string? cursor = null;
        for (var guard = 0; guard < 60; guard++)
        {
            var page = await GetAsync<Page<SourceSummary>>(client,
                $"{url}{(url.Contains('?') ? '&' : '?')}limit={limit}{(cursor is null ? "" : "&cursor=" + cursor)}");
            Assert.True(page.Items.Count <= limit);
            all.AddRange(page.Items);
            if (page.NextCursor is null) return all;
            Assert.Equal(limit, page.Items.Count); // a page before the last one is full
            cursor = page.NextCursor;
        }

        throw new Xunit.Sdk.XunitException("The list did not end.");
    }

    private static async Task<int> AppsOfAsync(HttpClient client, long sourceId) =>
        (await GetAsync<Page<AppSummary>>(client, $"/api/v1/sources/{sourceId}/apps?limit=200")).Items.Count;

    private static async Task AssertBadRequestAsync(HttpClient client, string url, string parameter)
    {
        var response = await client.GetAsync(url);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(parameter, problem.RootElement.GetProperty("parameter").GetString());
    }

    [MySqlFact]
    public async Task A_source_without_an_icon_shows_that_of_its_first_published_app_with_one()
    {
        using var factory = new HostFactory(db);
        using var client = factory.CreateClient();
        var t = Token();
        var id = await _seed.SourceAsync($"Icons {t}", RightsState.Permitted);
        var bundles = new[] { $"com.{t}.one", $"com.{t}.two", $"com.{t}.three" };
        foreach (var b in bundles) await _seed.ObserveAsync(id, Listing(b, $"{t} {b}"));
        await ExecAsync("UPDATE Applications SET IconUrl = NULL WHERE CanonicalBundleId = @b", new { b = bundles[0] });

        async Task AssertIconAsync(string? expected)
        {
            await BumpRevisionAsync();
            // The counts may be served one computation late: wait for the current ones.
            string? listed = null;
            for (var i = 0; i < 50; i++)
            {
                listed = Assert.Single((await GetAsync<Page<SourceSummary>>(client, $"/api/v1/sources?q={t}")).Items).IconUrl;
                if (listed == expected) break;
                await Task.Delay(100);
            }

            Assert.Equal(expected, listed);
            Assert.Equal(expected, (await GetAsync<SourceDetail>(client, $"/api/v1/sources/{id}")).Source.IconUrl);
        }

        await AssertIconAsync($"https://img.example.com/{bundles[1]}.png");

        // An app that is no longer published does not lend its icon.
        await SetListingAsync("DownloadLinks", "x.RetiredAt = UTC_TIMESTAMP(6)", id, await _seed.AppIdAsync(bundles[1]));
        await AssertIconAsync($"https://img.example.com/{bundles[2]}.png");

        // The source's own icon wins, and a newer one from the document replaces it; a fetch without one keeps it.
        var sources = factory.Services.GetRequiredService<ISourceRepository>();
        foreach (var (icon, expected) in new[] { ("https://a.example.com/1.png", "1"), ("https://a.example.com/2.png", "2"), (null, "2") })
        {
            var now = DateTimeOffset.UtcNow;
            await sources.ApplyFetchAsync(new SourceFetchUpdate(id, SourceStatus.Active, now, true, true, 0, now.AddHours(1), ActivityTier.Normal, null, null,
                null, null, null, null, null, null, icon),
                new FetchHistoryRecord(id, now, 5, 200, FetchOutcome.Changed, 10, null, null, null, 1, null), CancellationToken.None);
            await AssertIconAsync($"https://a.example.com/{expected}.png");
        }
    }

    [MySqlFact]
    public async Task A_source_named_after_its_host_takes_the_name_its_document_gives_and_any_other_name_stays()
    {
        using var factory = new HostFactory(db);
        using var client = factory.CreateClient();
        var id = await _seed.SourceAsync($"Named {Token()}", RightsState.Permitted);
        var sources = factory.Services.GetRequiredService<ISourceRepository>();
        var url = (await sources.GetAsync(id, CancellationToken.None))!.CanonicalUrl;

        async Task<string> NameAfterFetchAsync(string? documentName)
        {
            var now = DateTimeOffset.UtcNow;
            await sources.ApplyFetchAsync(new SourceFetchUpdate(id, SourceStatus.Active, now, true, true, 0, now.AddHours(1), ActivityTier.Normal, null, null,
                null, null, null, null, documentName, null, null),
                new FetchHistoryRecord(id, now, 5, 200, FetchOutcome.Changed, 10, null, null, null, 1, null), CancellationToken.None);
            return (await GetAsync<SourceDetail>(client, $"/api/v1/sources/{id}")).Source.Name;
        }

        Assert.StartsWith("Named ", await NameAfterFetchAsync("Own name"), StringComparison.Ordinal); // chosen by an administrator

        var host = new Uri(url).Host;
        await ExecAsync("UPDATE Sources SET Name = @host WHERE Id = @id", new { host, id });
        Assert.Equal(host, await NameAfterFetchAsync(null));
        Assert.Equal(host, await NameAfterFetchAsync("  "));
        Assert.Equal("Own name", await NameAfterFetchAsync(" Own name "));
        Assert.Equal("Own name", await NameAfterFetchAsync("Renamed upstream"));
    }

    [MySqlFact]
    public async Task An_app_moves_to_the_category_its_source_now_gives()
    {
        using var factory = new HostFactory(db);
        using var client = factory.CreateClient();
        var t = Token();
        var id = await _seed.SourceAsync($"Moves {t}", RightsState.Permitted);
        var bundle = $"com.{t}.game";
        async Task<string> CategoryAfterAsync(AppCategory category)
        {
            await _seed.ObserveAsync(id, Listing(bundle, $"{t} Game") with { Category = category });
            return Assert.Single((await GetAsync<Page<AppSummary>>(client, $"/api/v1/sources/{id}/apps")).Items).Category;
        }

        Assert.Equal("apps", await CategoryAfterAsync(AppCategory.Apps));
        Assert.Equal("games", await CategoryAfterAsync(AppCategory.Games));
    }

    [MySqlFact]
    public async Task A_stand_in_icon_disappears_with_its_providers_rights_even_while_the_counts_are_old()
    {
        using var factory = new HostFactory(db);
        using var client = factory.CreateClient();
        var t = Token();
        var provider = await _seed.SourceAsync($"Provider {t}", RightsState.Permitted);
        var id = await _seed.SourceAsync($"Lister {t}", RightsState.Permitted);
        var bundle = $"com.{t}.shared";
        await _seed.ObserveAsync(provider, Listing(bundle, $"{t} Shared"));
        await _seed.ObserveAsync(id, Listing(bundle, $"{t} Shared"));
        await BumpRevisionAsync();

        async Task<string?[]> IconsAsync() =>
        [
            Assert.Single((await GetAsync<Page<SourceSummary>>(client, $"/api/v1/sources?q=Lister {t}")).Items).IconUrl,
            Assert.Single((await GetAsync<Page<SourceSummary>>(client, $"/api/v1/sources?q=Lister {t}&sort=AppsDesc")).Items).IconUrl,
            (await GetAsync<SourceDetail>(client, $"/api/v1/sources/{id}")).Source.IconUrl,
        ];

        var icon = $"https://img.example.com/{bundle}.png";
        Assert.Equal([icon, icon, icon], await IconsAsync());

        // No revision bump: the counts read before are still the ones served.
        await ExecAsync("UPDATE Sources SET RightsState = 'Unknown' WHERE Id = @provider", new { provider });
        Assert.Equal([null, null, null], await IconsAsync());
    }

    [MySqlFact]
    public async Task A_source_that_was_never_fetched_says_so_and_lists_no_apps()
    {
        using var factory = new HostFactory(db);
        using var client = factory.CreateClient();
        var t = Token();
        var id = await _seed.SourceAsync($"Never fetched {t}", RightsState.Permitted);

        var listed = Assert.Single((await GetAsync<Page<SourceSummary>>(client, $"/api/v1/sources?q={t}")).Items);
        var detail = await GetAsync<SourceDetail>(client, $"/api/v1/sources/{id}");
        foreach (var s in new[] { listed, detail.Source })
        {
            Assert.Equal(id, s.Id);
            Assert.Null(s.LastSuccessAt);
            Assert.Null(s.LastFetchAt);
            Assert.Equal(0, s.ConsecutiveFailures);
            Assert.Equal("Permitted", s.Rights);
            Assert.Equal(0, s.PublishedAppCount);
            Assert.NotNull(s.Categories);
            Assert.Empty(s.Categories);
        }

        // The fields are written, not left out: a client can tell "never fetched" (null) from "field missing".
        using var raw = JsonDocument.Parse(await client.GetStringAsync($"/api/v1/sources?q={t}"));
        var json = raw.RootElement.GetProperty("items")[0];
        Assert.Equal(JsonValueKind.Null, json.GetProperty("lastFetchAt").ValueKind);
        Assert.Equal(JsonValueKind.Null, json.GetProperty("lastSuccessAt").ValueKind);
        Assert.Equal(0, json.GetProperty("consecutiveFailures").GetInt32());
        Assert.Equal("Permitted", json.GetProperty("rights").GetString());
        Assert.Equal(0, json.GetProperty("publishedAppCount").GetInt32());
        Assert.Equal(0, json.GetProperty("categories").GetArrayLength());
        Assert.Equal(0, await AppsOfAsync(client, id));

        // A failed attempt is an attempt: lastFetchAt is set while lastSuccessAt stays unknown.
        var attempted = new DateTime(2026, 12, 1, 8, 30, 0, DateTimeKind.Utc);
        await ExecAsync("UPDATE Sources SET LastFetchAt = @attempted, ConsecutiveFailures = 3 WHERE Id = @id", new { attempted, id });
        var failed = (await GetAsync<SourceDetail>(client, $"/api/v1/sources/{id}")).Source;
        Assert.Equal(new DateTimeOffset(attempted), failed.LastFetchAt);
        Assert.Null(failed.LastSuccessAt);
        Assert.Equal(3, failed.ConsecutiveFailures);
    }

    [MySqlFact]
    public async Task App_count_and_categories_equal_the_apps_the_source_lists()
    {
        using var factory = new HostFactory(db);
        using var client = factory.CreateClient();
        var t = Token();
        var id = await _seed.SourceAsync($"Two categories {t}", RightsState.Permitted);
        await _seed.ObserveAsync(id,
            Listing($"com.{t}.g1", $"{t} Game one", AppCategory.Games),
            Listing($"com.{t}.g2", $"{t} Game two", AppCategory.Games,
                versions: [Version($"com.{t}.g2", "1.0"), Version($"com.{t}.g2", "1.1"), Version($"com.{t}.g2", "1.2")]),
            // Two variants of one application are one application.
            Listing($"com.{t}.u1", $"{t} Utility", AppCategory.Utilities),
            Listing($"com.{t}.u1", $"{t} Utility Plus", AppCategory.Utilities, variantKey: "plus"),
            Listing($"com.{t}.d1", $"{t} Dev tool", AppCategory.DeveloperTools));

        var listed = Assert.Single((await GetAsync<Page<SourceSummary>>(client, $"/api/v1/sources?q={t}")).Items);
        var detail = (await GetAsync<SourceDetail>(client, $"/api/v1/sources/{id}")).Source;
        IReadOnlyList<SourceCategoryCount> expected =
        [
            new("games", "Games", 2), new("utilities", "Utilities", 1), new("developer-tools", "Developer tools", 1),
        ];
        foreach (var s in new[] { listed, detail })
        {
            Assert.Equal(4, s.PublishedAppCount);
            // Only categories with apps, in the display order of /categories, with their names.
            Assert.Equal(expected, s.Categories);
            Assert.Equal(s.PublishedAppCount, s.Categories!.Sum(c => c.AppCount));
        }

        Assert.Equal(listed.PublishedAppCount, await AppsOfAsync(client, id));
        foreach (var category in listed.Categories!)
            Assert.Equal(category.AppCount,
                (await GetAsync<Page<AppSummary>>(client, $"/api/v1/sources/{id}/apps?category={category.Slug}")).Items.Count);
        var order = (await GetAsync<List<CategoryDto>>(client, "/api/v1/categories")).Select(c => c.Slug).ToList();
        Assert.Equal(order.Where(slug => listed.Categories.Any(c => c.Slug == slug)), listed.Categories.Select(c => c.Slug));
    }

    [MySqlFact]
    public async Task A_listing_that_is_not_published_is_not_counted()
    {
        using var factory = new HostFactory(db);
        using var client = factory.CreateClient();
        var t = Token();
        var good = await _seed.SourceAsync($"Counted {t}", RightsState.Permitted);
        var unpermitted = await _seed.SourceAsync($"Unpermitted {t}", RightsState.Unknown);
        string Bundle(string name) => $"com.{t}.{name}";
        await _seed.ObserveAsync(good,
            Listing(Bundle("ok"), $"{t} Ok", AppCategory.Games),
            Listing(Bundle("excluded"), $"{t} Excluded", AppCategory.Apps),
            Listing(Bundle("gone"), $"{t} Gone", AppCategory.Emulators),
            Listing(Bundle("blocked"), $"{t} Blocked", AppCategory.Utilities),
            Listing(Bundle("retired"), $"{t} Retired", AppCategory.Utilities),
            Listing(Bundle("leaving"), $"{t} Leaving", AppCategory.DeveloperTools),
            Listing(Bundle("shared"), $"{t} Shared", AppCategory.Games));
        await _seed.ObserveAsync(unpermitted,
            Listing(Bundle("shared"), $"{t} Shared", AppCategory.Games, versions: Version(Bundle("shared"), "2.0", host: "bad.example.com")),
            Listing(Bundle("hidden"), $"{t} Hidden", AppCategory.Emulators, versions: Version(Bundle("hidden"), "1.0", host: "bad.example.com")));

        // Everything published so far: seven apps at the good source.
        Assert.Equal(7, Assert.Single((await GetAsync<Page<SourceSummary>>(client, $"/api/v1/sources?q={t}")).Items).PublishedAppCount);

        await SetListingAsync("VersionSources", "x.Eligibility = 'Excluded'", good, await _seed.AppIdAsync(Bundle("excluded")));
        await SetListingAsync("VersionSources", "x.AbsentSince = @value", good, await _seed.AppIdAsync(Bundle("gone")), DateTime.UtcNow.AddDays(-30));
        await SetListingAsync("DownloadLinks", "x.State = 'Blocked'", good, await _seed.AppIdAsync(Bundle("blocked")));
        await SetListingAsync("DownloadLinks", "x.RetiredAt = @value", good, await _seed.AppIdAsync(Bundle("retired")), DateTime.UtcNow);
        // Absent, but still inside the grace period: published, so counted.
        await SetListingAsync("VersionSources", "x.AbsentSince = @value", good, await _seed.AppIdAsync(Bundle("leaving")), DateTime.UtcNow.AddDays(-1));
        await BumpRevisionAsync();

        var source = Assert.Single((await GetAsync<Page<SourceSummary>>(client, $"/api/v1/sources?q={t}")).Items);
        Assert.Equal(good, source.Id); // the unpermitted source is not public at all
        Assert.Equal(3, source.PublishedAppCount);
        IReadOnlyList<SourceCategoryCount> expected = [new("games", "Games", 2), new("developer-tools", "Developer tools", 1)];
        Assert.Equal(expected, source.Categories);
        Assert.Equal(source.PublishedAppCount, await AppsOfAsync(client, good));
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/v1/sources/{unpermitted}")).StatusCode);

        // The category filter follows the same rule: no published emulator, utility or app is left at this source.
        foreach (var (category, count) in new[] { ("games", 1), ("developer-tools", 1), ("emulators", 0), ("utilities", 0), ("apps", 0) })
            Assert.Equal(count, (await GetAsync<Page<SourceSummary>>(client, $"/api/v1/sources?q={t}&category={category}")).Items.Count);
    }

    [MySqlFact]
    public async Task A_merged_application_counts_once_under_its_target_and_in_its_category()
    {
        using var factory = new HostFactory(db);
        using var client = factory.CreateClient();
        var t = Token();
        var both = await _seed.SourceAsync($"Lists both {t}", RightsState.Permitted);
        var mergedOnly = await _seed.SourceAsync($"Lists merged {t}", RightsState.Permitted);
        var (merged, target, other) = ($"com.{t}.merged", $"com.{t}.target", $"com.{t}.other");
        await _seed.ObserveAsync(both,
            Listing(merged, $"{t} Merged", AppCategory.Games),
            Listing(target, $"{t} Target", AppCategory.Utilities),
            Listing(other, $"{t} Other", AppCategory.Games));
        await _seed.ObserveAsync(mergedOnly, Listing(merged, $"{t} Merged", AppCategory.Games, versions: Version(merged, "2.0", host: "second.example.com")));
        var (mergedId, targetId) = (await _seed.AppIdAsync(merged), await _seed.AppIdAsync(target));
        await ExecAsync("UPDATE Applications SET MergedIntoId = @targetId WHERE Id = @mergedId", new { targetId, mergedId });
        await BumpRevisionAsync();

        var sources = (await GetAsync<Page<SourceSummary>>(client, $"/api/v1/sources?q={t}")).Items.ToDictionary(s => s.Id);
        // Three applications observed, two listed: the merged one and its target are one application, a utility.
        Assert.Equal(2, sources[both].PublishedAppCount);
        IReadOnlyList<SourceCategoryCount> gameAndUtility = [new("games", "Games", 1), new("utilities", "Utilities", 1)];
        IReadOnlyList<SourceCategoryCount> utility = [new("utilities", "Utilities", 1)];
        Assert.Equal(gameAndUtility, sources[both].Categories);
        Assert.Equal(1, sources[mergedOnly].PublishedAppCount);
        Assert.Equal(utility, sources[mergedOnly].Categories);
        foreach (var id in new[] { both, mergedOnly })
            Assert.Equal(sources[id].PublishedAppCount, await AppsOfAsync(client, id));
        Assert.Equal([targetId], (await GetAsync<Page<AppSummary>>(client, $"/api/v1/sources/{mergedOnly}/apps")).Items.Select(a => a.Id));

        // The category filter sees the target's category, not the merged application's own.
        Assert.Equal([both], (await GetAsync<Page<SourceSummary>>(client, $"/api/v1/sources?q={t}&category=games")).Items.Select(s => s.Id));
        Assert.Equal(new[] { both, mergedOnly }.Order(),
            (await GetAsync<Page<SourceSummary>>(client, $"/api/v1/sources?q={t}&category=utilities")).Items.Select(s => s.Id).Order());
    }

    private sealed record Seeded(string Token, long Games, long Utilities, long Mixed, long Empty, long Unpublished);

    /// <summary>
    /// Five public sources: <c>Games</c> (Active, publisher verified; one game), <c>Utilities</c> (Degraded, unreviewed;
    /// one utility), <c>Mixed</c> (Active, unreviewed; a game and a utility), <c>Empty</c> (Offline, community reviewed;
    /// nothing) and <c>Unpublished</c> (Active, unreviewed; an emulator whose only link is blocked).
    /// </summary>
    private async Task<Seeded> SeedDirectoryAsync()
    {
        var t = Token();
        var games = await _seed.SourceAsync($"Arcade {t}", RightsState.Permitted, SourceStatus.Active, TrustState.PublisherVerified);
        var utilities = await _seed.SourceAsync($"Toolbox {t}", RightsState.Permitted, SourceStatus.Degraded);
        var mixed = await _seed.SourceAsync($"Mixed {t}", RightsState.Permitted);
        var empty = await _seed.SourceAsync($"Empty {t}", RightsState.Permitted, SourceStatus.Offline, TrustState.CommunityReviewed);
        var unpublished = await _seed.SourceAsync($"Blocked {t}", RightsState.Permitted);
        await _seed.ObserveAsync(games, Listing($"com.{t}.game1", $"{t} Game one", AppCategory.Games));
        await _seed.ObserveAsync(utilities, Listing($"com.{t}.util1", $"{t} Utility one", AppCategory.Utilities));
        await _seed.ObserveAsync(mixed,
            Listing($"com.{t}.game2", $"{t} Game two", AppCategory.Games),
            Listing($"com.{t}.util2", $"{t} Utility two", AppCategory.Utilities));
        await _seed.ObserveAsync(unpublished, Listing($"com.{t}.emu1", $"{t} Emulator", AppCategory.Emulators));
        await ExecAsync("UPDATE DownloadLinks SET State = 'Blocked' WHERE SourceId = @unpublished", new { unpublished });
        await BumpRevisionAsync();
        return new Seeded(t, games, utilities, mixed, empty, unpublished);
    }

    [MySqlFact]
    public async Task Category_lists_only_sources_with_a_published_app_in_it_and_combines_with_the_other_filters()
    {
        using var factory = new HostFactory(db);
        using var client = factory.CreateClient();
        var d = await SeedDirectoryAsync();
        async Task<List<long>> IdsAsync(string filters) =>
            (await GetAsync<Page<SourceSummary>>(client, $"/api/v1/sources?q={d.Token}{filters}")).Items.Select(s => s.Id).Order().ToList();
        List<long> Ids(params long[] ids) => ids.Order().ToList();

        Assert.Equal(Ids(d.Games, d.Utilities, d.Mixed, d.Empty, d.Unpublished), await IdsAsync(""));
        Assert.Equal(Ids(d.Games, d.Mixed), await IdsAsync("&category=games"));
        Assert.Equal(Ids(d.Utilities, d.Mixed), await IdsAsync("&category=utilities"));
        Assert.Equal(Ids(d.Games, d.Mixed), await IdsAsync("&category=GAMES")); // slugs match without regard to case
        // A blocked link is not a published app: nobody lists an emulator. An empty set is an empty page, not an error.
        Assert.Empty(await IdsAsync("&category=emulators"));
        Assert.Empty(await IdsAsync("&category=unknown"));
        var none = await GetAsync<Page<SourceSummary>>(client, $"/api/v1/sources?q={d.Token}&category=emulators&sort=AppsDesc");
        Assert.Empty(none.Items);
        Assert.Null(none.NextCursor);

        // Combined with status, trust and text.
        Assert.Equal(Ids(d.Utilities), await IdsAsync("&category=utilities&status=Degraded"));
        Assert.Equal(Ids(d.Mixed), await IdsAsync("&category=utilities&status=Active"));
        Assert.Empty(await IdsAsync("&category=games&status=Offline"));
        Assert.Equal(Ids(d.Games), await IdsAsync("&category=games&trust=PublisherVerified"));
        Assert.Equal(Ids(d.Mixed), await IdsAsync("&category=games&trust=Unreviewed"));
        Assert.Empty(await IdsAsync("&category=utilities&trust=CommunityReviewed"));
        Assert.Equal(Ids(d.Mixed), await IdsAsync("&category=utilities&status=Active&trust=Unreviewed"));
        Assert.Equal(Ids(d.Mixed),
            (await GetAsync<Page<SourceSummary>>(client, $"/api/v1/sources?q=Mixed%20{d.Token}&category=games")).Items.Select(s => s.Id).ToList());
        Assert.Empty((await GetAsync<Page<SourceSummary>>(client, $"/api/v1/sources?q=Toolbox%20{d.Token}&category=games")).Items);

        // With every sort.
        foreach (var sort in new[] { "Name", "EntriesDesc", "EntriesAsc", "ChangedDesc", "AppsDesc", "AppsAsc" })
            Assert.Equal(Ids(d.Games, d.Mixed), (await AllPagesAsync(client, $"/api/v1/sources?q={d.Token}&category=games&sort={sort}", 1))
                .Select(s => s.Id).Order().ToList());

        // An unknown slug is a 400 that names the parameter, on the list and on the summary.
        foreach (var bad in new[] { "warez", "Games,Apps", "DeveloperTools", "1" })
        {
            await AssertBadRequestAsync(client, $"/api/v1/sources?category={Uri.EscapeDataString(bad)}", "category");
            await AssertBadRequestAsync(client, $"/api/v1/sources/summary?category={Uri.EscapeDataString(bad)}", "category");
        }
    }

    [MySqlFact]
    public async Task Changed_and_app_count_sorts_page_without_duplicates_or_omissions()
    {
        using var factory = new HostFactory(db);
        using var client = factory.CreateClient();
        var t = Token();
        // Ids ascend in creation order: two apps (a tie), none (a tie), one.
        var twoA = await _seed.SourceAsync($"Two a {t}", RightsState.Permitted);
        var twoB = await _seed.SourceAsync($"Two b {t}", RightsState.Permitted);
        var noneA = await _seed.SourceAsync($"None a {t}", RightsState.Permitted);
        var noneB = await _seed.SourceAsync($"None b {t}", RightsState.Permitted);
        var one = await _seed.SourceAsync($"One {t}", RightsState.Permitted);
        Assert.True(twoA < twoB && twoB < noneA && noneA < noneB && noneB < one);
        var n = 0;
        foreach (var (source, apps) in new[] { (twoA, 2), (twoB, 2), (one, 1) })
        {
            var listings = new List<NormalizedListing>();
            for (var i = 0; i < apps; i++)
            {
                n++;
                listings.Add(Listing($"com.{t}.app{n}", $"{t} App {n}"));
            }

            await _seed.ObserveAsync(source, [.. listings]);
        }

        // Last change: the same instant twice (a tie), never (null, a tie), and one newer.
        var changed = new DateTime(2026, 11, 20, 10, 0, 0, DateTimeKind.Utc).AddTicks(1230); // microseconds survive the cursor
        await ExecAsync("UPDATE Sources SET LastChangedAt = @changed WHERE Id IN @ids", new { changed, ids = new[] { twoA, twoB } });
        await ExecAsync("UPDATE Sources SET LastChangedAt = NULL WHERE Id IN @ids", new { ids = new[] { noneA, noneB } });
        await ExecAsync("UPDATE Sources SET LastChangedAt = @changed WHERE Id = @one", new { changed = changed.AddDays(3), one });
        await BumpRevisionAsync();

        var expected = new Dictionary<string, long[]>
        {
            ["AppsDesc"] = [twoA, twoB, one, noneA, noneB],
            ["AppsAsc"] = [noneA, noneB, one, twoA, twoB],
            ["ChangedDesc"] = [one, twoA, twoB, noneA, noneB],
        };
        var filter = $"/api/v1/sources?q={t}";
        var firstCursor = new Dictionary<string, string>();
        foreach (var (sort, order) in expected)
        {
            foreach (var limit in new[] { 1, 2, 5, 50 })
                Assert.Equal(order, (await AllPagesAsync(client, $"{filter}&sort={sort}", limit)).Select(s => s.Id).ToArray());
            // The spelling of the sort does not matter.
            Assert.Equal(order, (await AllPagesAsync(client, $"{filter}&sort={sort.ToLowerInvariant()}", 3)).Select(s => s.Id).ToArray());
            var first = await GetAsync<Page<SourceSummary>>(client, $"{filter}&sort={sort}&limit=1");
            Assert.NotNull(first.NextCursor);
            firstCursor[sort] = first.NextCursor!;
        }

        // The app-count order is the order of the count the rows show.
        var byApps = await AllPagesAsync(client, $"{filter}&sort=AppsDesc", 2);
        Assert.Equal(new int?[] { 2, 2, 1, 0, 0 }, byApps.Select(s => s.PublishedAppCount).ToArray());
        var byChange = await AllPagesAsync(client, $"{filter}&sort=ChangedDesc", 2);
        Assert.Equal(new DateTimeOffset?[] { new DateTimeOffset(changed.AddDays(3)), new DateTimeOffset(changed), new DateTimeOffset(changed), null, null },
            byChange.Select(s => s.LastChangedAt).ToArray());

        // A cursor belongs to its sort: any other sort answers 400 and names the cursor.
        var sorts = new[] { "Name", "EntriesDesc", "EntriesAsc", "ChangedDesc", "AppsDesc", "AppsAsc" };
        foreach (var (sort, cursor) in firstCursor)
        foreach (var other in sorts.Where(s => s != sort))
            await AssertBadRequestAsync(client, $"{filter}&sort={other}&cursor={cursor}", "cursor");
        await AssertBadRequestAsync(client, $"{filter}&cursor={firstCursor["AppsDesc"]}", "cursor"); // default sort: name
        await AssertBadRequestAsync(client, $"{filter}&sort=Apps", "sort");
        await AssertBadRequestAsync(client, $"{filter}&sort=AppsDesc&cursor=not-a-cursor", "cursor");
    }

    [MySqlFact]
    public async Task Summary_counts_the_directory_and_agrees_with_the_list()
    {
        using var factory = new HostFactory(db);
        using var client = factory.CreateClient();
        var d = await SeedDirectoryAsync();
        var slugs = (await GetAsync<List<CategoryDto>>(client, "/api/v1/categories")).Select(c => c.Slug).ToList();
        Task<SourcesSummaryDto> SummaryAsync(string filters) => GetAsync<SourcesSummaryDto>(client, $"/api/v1/sources/summary?q={d.Token}{filters}");
        static Dictionary<string, int> Map(IReadOnlyList<FacetCount> counts) => counts.ToDictionary(c => c.Key, c => c.Count);
        Dictionary<string, int> Categories(int games = 0, int utilities = 0) =>
            slugs.ToDictionary(s => s, s => s == "games" ? games : s == "utilities" ? utilities : 0);

        // Total is every public source of the directory, whatever the filters; matching is the filtered list.
        var everything = await AllPagesAsync(client, "/api/v1/sources", 200);
        var all = await SummaryAsync("");
        Assert.Equal(everything.Count, all.Total);
        Assert.True(all.Total >= 5);
        Assert.Equal(5, all.Matching);
        Assert.Equal(["Active", "Degraded", "Offline"], all.ByStatus.Select(c => c.Key).ToArray());
        Assert.Equal([3, 1, 1], all.ByStatus.Select(c => c.Count).ToArray());
        Assert.Equal(["PublisherVerified", "CommunityReviewed", "Unreviewed"], all.ByTrust.Select(c => c.Key).ToArray());
        Assert.Equal([1, 1, 3], all.ByTrust.Select(c => c.Count).ToArray());
        Assert.Equal(slugs, all.ByCategory.Select(c => c.Key).ToList()); // every category, in display order, zero counts included
        Assert.Equal(Categories(games: 2, utilities: 2), Map(all.ByCategory));
        Assert.Equal((await GetAsync<Page<SourceSummary>>(client, "/api/v1/sources?limit=1")).CatalogRevision, all.CatalogRevision);

        // No text filter: matching is the whole directory.
        var unfiltered = await GetAsync<SourcesSummaryDto>(client, "/api/v1/sources/summary");
        Assert.Equal(unfiltered.Total, unfiltered.Matching);
        Assert.Equal(all.Total, unfiltered.Total);
        Assert.Equal(unfiltered.Matching, unfiltered.ByStatus.Sum(c => c.Count));
        Assert.Equal(unfiltered.Matching, unfiltered.ByTrust.Sum(c => c.Count));

        // Each facet is counted with the other filters applied and its own left out.
        var games = await SummaryAsync("&category=games");
        Assert.Equal(all.Total, games.Total);
        Assert.Equal(2, games.Matching);
        Assert.Equal(new Dictionary<string, int> { ["Active"] = 2, ["Degraded"] = 0, ["Offline"] = 0 }, Map(games.ByStatus));
        Assert.Equal(new Dictionary<string, int> { ["PublisherVerified"] = 1, ["CommunityReviewed"] = 0, ["Unreviewed"] = 1 }, Map(games.ByTrust));
        Assert.Equal(Categories(games: 2, utilities: 2), Map(games.ByCategory));

        var activeUnreviewed = await SummaryAsync("&status=active&trust=unreviewed");
        Assert.Equal(2, activeUnreviewed.Matching); // Mixed and the source whose only link is blocked
        Assert.Equal(new Dictionary<string, int> { ["Active"] = 2, ["Degraded"] = 1, ["Offline"] = 0 }, Map(activeUnreviewed.ByStatus));
        Assert.Equal(new Dictionary<string, int> { ["PublisherVerified"] = 1, ["CommunityReviewed"] = 0, ["Unreviewed"] = 2 }, Map(activeUnreviewed.ByTrust));
        Assert.Equal(Categories(games: 1, utilities: 1), Map(activeUnreviewed.ByCategory));

        var nothing = await SummaryAsync("&status=Offline&category=utilities");
        Assert.Equal(0, nothing.Matching);
        Assert.Equal(new Dictionary<string, int> { ["Active"] = 1, ["Degraded"] = 1, ["Offline"] = 0 }, Map(nothing.ByStatus));
        Assert.Equal(new Dictionary<string, int> { ["PublisherVerified"] = 0, ["CommunityReviewed"] = 0, ["Unreviewed"] = 0 }, Map(nothing.ByTrust));
        Assert.Equal(Categories(), Map(nothing.ByCategory));

        // A text filter that matches nothing still answers every key, and keeps the total.
        var noMatch = await GetAsync<SourcesSummaryDto>(client, $"/api/v1/sources/summary?q=nomatch{d.Token}");
        Assert.Equal((all.Total, 0), (noMatch.Total, noMatch.Matching));
        Assert.Equal((3, 3, slugs.Count), (noMatch.ByStatus.Count, noMatch.ByTrust.Count, noMatch.ByCategory.Count));
        Assert.All(noMatch.ByStatus.Concat(noMatch.ByTrust).Concat(noMatch.ByCategory), c => Assert.Equal(0, c.Count));

        // For any combination, matching is the length of the paged list with the same filters.
        foreach (var filters in new[]
                 {
                     "", "&status=Active", "&status=Degraded", "&status=Offline", "&trust=PublisherVerified", "&trust=CommunityReviewed",
                     "&trust=Unreviewed", "&category=games", "&category=utilities", "&category=emulators", "&status=Active&trust=Unreviewed",
                     "&status=Active&category=games", "&trust=Unreviewed&category=utilities", "&status=Active&trust=Unreviewed&category=utilities",
                     "&status=Degraded&trust=PublisherVerified&category=games",
                 })
        {
            var summary = await SummaryAsync(filters);
            Assert.Equal((await AllPagesAsync(client, $"/api/v1/sources?q={d.Token}{filters}", 2)).Count, summary.Matching);
            Assert.Equal(all.Total, summary.Total);
        }

        // And every facet count is the length of the list after choosing that value.
        foreach (var count in games.ByStatus)
            Assert.Equal(count.Count, (await AllPagesAsync(client, $"/api/v1/sources?q={d.Token}&category=games&status={count.Key}", 2)).Count);
        foreach (var count in activeUnreviewed.ByCategory)
            Assert.Equal(count.Count,
                (await AllPagesAsync(client, $"/api/v1/sources?q={d.Token}&status=Active&trust=Unreviewed&category={count.Key}", 2)).Count);
        foreach (var count in games.ByTrust)
            Assert.Equal(count.Count, (await AllPagesAsync(client, $"/api/v1/sources?q={d.Token}&category=games&trust={count.Key}", 2)).Count);

        // The same validation as the list, and the same caching.
        await AssertBadRequestAsync(client, "/api/v1/sources/summary?status=Disabled", "status");
        await AssertBadRequestAsync(client, "/api/v1/sources/summary?trust=Trusted", "trust");
        await AssertBadRequestAsync(client, $"/api/v1/sources/summary?q={new string('x', 101)}", "q");
        var response = await client.GetAsync($"/api/v1/sources/summary?q={d.Token}");
        Assert.Equal("public, max-age=60", response.Headers.CacheControl?.ToString());
    }

    [MySqlFact]
    public async Task The_summary_route_is_described_and_does_not_shadow_a_source_id()
    {
        using var factory = new HostFactory(db);
        using var client = factory.CreateClient();
        using var openApi = JsonDocument.Parse(await client.GetStringAsync("/api/openapi/v1.json"));
        var paths = openApi.RootElement.GetProperty("paths");
        var summary = paths.GetProperty("/api/v1/sources/summary").GetProperty("get");
        Assert.Equal("PublicSourcesSummary", summary.GetProperty("operationId").GetString());
        Assert.Equal(["category", "q", "status", "trust"],
            summary.GetProperty("parameters").EnumerateArray().Select(p => p.GetProperty("name").GetString()!).Order(StringComparer.Ordinal).ToArray());
        var list = paths.GetProperty("/api/v1/sources").GetProperty("get").GetProperty("parameters").EnumerateArray()
            .Select(p => p.GetProperty("name").GetString()).ToList();
        Assert.Contains("category", list);
        Assert.Contains("sort", list);

        var id = await _seed.SourceAsync($"Routed {Token()}", RightsState.Permitted);
        Assert.Equal(id, (await GetAsync<SourceDetail>(client, $"/api/v1/sources/{id}")).Source.Id);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/v1/sources/summary/health")).StatusCode);
    }
}
