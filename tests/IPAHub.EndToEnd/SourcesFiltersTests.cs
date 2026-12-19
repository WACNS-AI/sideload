using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using IPAHub.EndToEnd.Infrastructure;
using Microsoft.Playwright;

namespace IPAHub.EndToEnd;

/// <summary>
/// /sources keeps its whole filter state in the URL (contract sections 2 and 8, criteria 1 to 6): a pasted URL is
/// normalized before any request, unknown values are dropped rather than sent, every explicit action is one history
/// entry, one tap clears everything, the status chips show the counts of /sources/summary, and coming back from a
/// source restores filters, loaded rows and scroll position. Live data; on a catalog without sources, and where a
/// filter leaves no row, each test asserts the honest empty state instead. Those paths do not occur on a well-filled
/// catalog, so the history and category tests run a second time on stubbed sources (<c>…_with_stubbed_…</c>): none
/// of them active, without published apps, or none at all. Playwright's Chromium runs without the back-forward
/// cache, so the "return" test covers the path where the page is loaded again and restores itself from sessionStorage.
/// </summary>
[Collection(LiveSiteCollection.Name)]
public sealed class SourcesFiltersTests(BrowserFixture browser)
{
    [LiveFact]
    public async Task Pasted_url_in_other_casing_with_a_legacy_sort_is_normalized_and_only_canonical_values_reach_the_api()
    {
        await using var s = await browser.OpenAsync();
        await s.GotoAsync("/sources?status=active&trust=publisherverified&sort=EntriesDesc&category=GAMES");

        var expected = new SourceFilters(Status: "Active", Trust: "PublisherVerified", Category: "games", Sort: "AppsDesc");
        await AssertStateAsync(s, expected, "after pasting the URL");

        // Every request of the page, the first one included, carried the canonical spelling: nothing was answered 400.
        Assert.NotEmpty(s.ApiRequests("/sources"));
        foreach (var request in s.ApiRequests("/sources").Concat(s.ApiRequests("/sources/summary")))
            SourcesPage.AssertCanonicalRequest(request);
        Assert.DoesNotContain(s.FailedRequests, r => r.Contains("-> 400", StringComparison.Ordinal));
        Problems.AssertNone("/sources with a pasted URL", await Problems.RuntimeAsync(s));
    }

    [LiveFact]
    public async Task Unknown_values_and_a_150_character_search_are_dropped_from_the_url_and_never_produce_a_400()
    {
        await using var s = await browser.OpenAsync();
        var longSearch = new string('z', 150);
        await s.GotoAsync("/sources?status=bogus&trust=nobody&category=not-a-category&sort=Sideways&q=" + longSearch);

        // q is cut to the 100 characters the API accepts; the unknown values are gone from the address bar.
        var expected = new SourceFilters(Q: new string('z', 100));
        await AssertStateAsync(s, expected, "after pasting unknown values");
        Assert.Equal(100, (await s.Page.Locator("#s-q").InputValueAsync()).Length);

        Assert.NotEmpty(s.ApiRequests("/sources"));
        foreach (var request in s.ApiRequests("/sources").Concat(s.ApiRequests("/sources/summary")))
            SourcesPage.AssertCanonicalRequest(request);
        Assert.DoesNotContain(s.FailedRequests, r => r.Contains("-> 400", StringComparison.Ordinal));
        Problems.AssertNone("/sources with unknown filter values", await Problems.RuntimeAsync(s));
    }

    [LiveFact]
    public async Task Each_explicit_action_adds_one_history_entry_and_back_and_forward_step_through_them_including_a_typed_search()
    {
        await using var s = await browser.OpenAsync();
        await AssertHistoryStepsAsync(s);
    }

    /// <summary>The same steps where the first filter already leaves no row: every later step, the typed search
    /// included, runs on the filtered empty state.</summary>
    [LiveFact]
    public async Task Each_explicit_action_is_one_history_entry_also_when_a_filter_leaves_no_row_with_stubbed_sources_none_of_them_active()
    {
        await using var s = await browser.OpenAsync();
        var catalog = StubCatalog.Ordinary(6);
        for (var i = 0; i < 6; i++) catalog.WithStatus(i, i % 2 == 0 ? "Degraded" : "Offline");
        await catalog.InstallAsync(s);

        await AssertHistoryStepsAsync(s);

        // The steps really ran on empty lists: the Active chip left no row, and the search word was the fixed one.
        var active = await s.ApiResponseAsync("/sources", url => Dom.Query(url)["status"] == "Active" && string.IsNullOrEmpty(Dom.Query(url)["q"]));
        Assert.True(active is { } page && SourcesPage.Ids(page).Length == 0, "The stubbed catalog answered status=Active with rows");
        Assert.Contains(s.ApiRequests("/sources"), url => Dom.Query(url)["q"] == FallbackSearchWord);
    }

    private static async Task AssertHistoryStepsAsync(PageSession s)
    {
        await s.GotoAsync("/sources");
        var first = await s.ApiResponseAsync("/sources") ?? throw new Xunit.Sdk.XunitException("/sources did not load /api/v1/sources.");
        if (first.GetProperty("items").GetArrayLength() == 0)
        {
            await SourcesPage.AssertShowsAsync(s, first, filtered: false, "empty catalog");
            return;
        }
        var start = await Dom.HistoryLengthAsync(s.Page);
        var states = new List<SourceFilters> { new() };

        // 1. A status chip.
        await s.ActAndWaitForApiAsync("/sources", () => SourcesPage.Chip(s, "Active").ClickAsync());
        states.Add(states[^1] with { Status = "Active" });
        await AssertStepAsync(s, states[^1], start + 1, "after choosing the Active chip");

        // 2. A select in the filter panel: the review level most sources have, so the list is not empty by accident.
        var totals = await s.ApiResponseAsync("/sources/summary") ?? throw new Xunit.Sdk.XunitException("/sources did not load /api/v1/sources/summary.");
        var trust = totals.GetProperty("byTrust").EnumerateArray().OrderByDescending(f => f.GetProperty("count").GetInt32())
            .Select(f => f.GetProperty("key").GetString()!).First();
        await SourcesPage.OpenFiltersAsync(s);
        await s.ActAndWaitForApiAsync("/sources", () => s.Page.Locator("#s-trust").SelectOptionAsync(trust));
        states.Add(states[^1] with { Trust = trust });
        await AssertStepAsync(s, states[^1], start + 2, "after choosing a review level");

        // 3. A typed search: several keystrokes, one history entry (pushed on the first keystroke, replaced while typing).
        // The word is taken from the first row, so it matches something; the two filters above may have left no row
        // (no active source, for one), and then any word does: the steps below run on the filtered empty state.
        var titles = s.Page.Locator(SourcesPage.Rows + " .source-card-title a");
        var word = await titles.CountAsync() > 0 ? SearchWord((await titles.First.InnerTextAsync()).Trim()) : FallbackSearchWord;
        await s.ActAndWaitForApiAsync("/sources", async () =>
        {
            await s.Page.Locator("#s-q").FocusAsync();
            await s.Page.Keyboard.TypeAsync(word, new KeyboardTypeOptions { Delay = 40 });
        }, url => Dom.Query(url)["q"] == word);
        states.Add(states[^1] with { Q = word });
        await AssertStepAsync(s, states[^1], start + 3, $"after typing '{word}'");

        // 4. The sort select.
        await s.ActAndWaitForApiAsync("/sources", () => s.Page.Locator("#s-sort").SelectOptionAsync("ChangedDesc"));
        states.Add(states[^1] with { Sort = "ChangedDesc" });
        await AssertStepAsync(s, states[^1], start + 4, "after choosing a sort");

        // Back: one step per action, the search included; the history does not grow while going back.
        for (var i = states.Count - 2; i >= 0; i--)
        {
            await s.Page.GoBackAsync();
            await AssertStepAsync(s, states[i], start + 4, $"after Back to step {i}");
        }
        // Forward re-applies each one.
        for (var i = 1; i < states.Count; i++)
        {
            await s.Page.GoForwardAsync();
            await AssertStepAsync(s, states[i], start + 4, $"after Forward to step {i}");
        }

        foreach (var request in s.ApiRequests("/sources").Concat(s.ApiRequests("/sources/summary")))
            SourcesPage.AssertCanonicalRequest(request);
        Problems.AssertNone("/sources history", await Problems.RuntimeAsync(s));
    }

    [LiveFact]
    public async Task Clear_filters_empties_the_url_from_the_panel_and_from_the_empty_state()
    {
        await using var s = await browser.OpenAsync();
        // A search nothing matches, with every other filter set: the filtered empty state, unless the catalog is empty.
        const string filtered = "/sources?q=zzqx-no-such-source-zzqx&status=Offline&trust=Unreviewed&category=emulators";
        await s.GotoAsync(filtered);
        var expected = new SourceFilters(Q: "zzqx-no-such-source-zzqx", Status: "Offline", Trust: "Unreviewed", Category: "emulators");
        await AssertStateAsync(s, expected, "after opening the filtered URL");
        Assert.Equal(0, await s.Page.Locator(SourcesPage.Rows).CountAsync());

        // From the empty state: one tap.
        var clearInState = s.Page.Locator("#source-list .state-box").Locator("button, a")
            .Filter(new LocatorFilterOptions { HasTextRegex = new Regex("clear", RegexOptions.IgnoreCase) });
        Assert.True(await clearInState.CountAsync() == 1,
            "The 'No sources match these filters' state must offer exactly one control that clears the filters.");
        await s.ActAndWaitForApiAsync("/sources", () => clearInState.ClickAsync());
        await AssertStateAsync(s, new SourceFilters(), "after clearing from the empty state");
        Assert.Equal("", new Uri(s.Page.Url).Query);

        // From the panel: one tap.
        await s.GotoAsync(filtered);
        await AssertStateAsync(s, expected, "after opening the filtered URL again");
        await SourcesPage.OpenFiltersAsync(s);
        await s.ActAndWaitForApiAsync("/sources", () => s.Page.Locator("#clear-filters").ClickAsync());
        await AssertStateAsync(s, new SourceFilters(), "after Clear filters in the panel");
        Assert.Equal("", new Uri(s.Page.Url).Query);

        Problems.AssertNone("/sources clear filters", await Problems.RuntimeAsync(s));
    }

    [LiveFact]
    public async Task Status_chip_counts_are_the_by_status_counts_of_the_summary_answer()
    {
        await using var s = await browser.OpenAsync();
        await s.GotoAsync("/sources");
        var totals = await s.ApiResponseAsync("/sources/summary") ?? throw new Xunit.Sdk.XunitException("/sources did not load /api/v1/sources/summary.");
        var byStatus = totals.GetProperty("byStatus").EnumerateArray()
            .ToDictionary(f => f.GetProperty("key").GetString()!, f => f.GetProperty("count").GetInt32());
        Assert.Equal(SourcesPage.Statuses.Order(), byStatus.Keys.Order());

        // Four chips: all, and one per status. The "all" chip is the selected one on an unfiltered page.
        var chips = await s.Page.Locator("#status-chips button.chip[data-status]")
            .EvaluateAllAsync<string[]>("chips => chips.map(c => c.getAttribute('data-status'))");
        Assert.Equal(new[] { "", "Active", "Degraded", "Offline" }, chips);
        await Assertions.Expect(SourcesPage.Chip(s, "")).ToHaveAttributeAsync("aria-pressed", "true");

        foreach (var status in SourcesPage.Statuses)
        {
            var shown = (await SourcesPage.Chip(s, status).Locator(".chip-count").InnerTextAsync()).Trim();
            Assert.True(Dom.Digits(shown) == byStatus[status].ToString(CultureInfo.InvariantCulture),
                $"The {status} chip shows '{shown}', /sources/summary says {byStatus[status]}");
            await Assertions.Expect(SourcesPage.Chip(s, status)).ToHaveAttributeAsync("aria-pressed", "false");
        }
        Problems.AssertNone("/sources chips", await Problems.RuntimeAsync(s));
    }

    [LiveFact]
    public async Task Category_filter_sends_the_category_and_every_row_comes_from_that_answer()
    {
        await using var s = await browser.OpenAsync();
        await AssertCategoryFilterAsync(s);
    }

    /// <summary>The same test where no category has a source: a catalog without sources, and three sources that list
    /// no published app (rows without a filter, none in any category).</summary>
    [LiveTheory]
    [InlineData(0)]
    [InlineData(3)]
    public async Task Category_without_sources_gives_the_filtered_empty_state_with_stubbed_sources_without_published_apps(int sources)
    {
        await using var s = await browser.OpenAsync();
        var catalog = StubCatalog.Ordinary(sources);
        for (var i = 0; i < sources; i++) catalog.WithPublishedApps(i, 0);
        await catalog.InstallAsync(s);

        await AssertCategoryFilterAsync(s);

        // The unfiltered list was what the catalog holds, and the category request was sent and answered with nothing.
        var unfiltered = await s.ApiResponseAsync("/sources", url => string.IsNullOrEmpty(Dom.Query(url)["category"]));
        Assert.True(unfiltered is { } all && SourcesPage.Ids(all).Length == sources, $"The stubbed catalog did not answer the unfiltered list with its {sources} sources");
        var filtered = await s.ApiResponseAsync("/sources", url => !string.IsNullOrEmpty(Dom.Query(url)["category"]));
        Assert.True(filtered is { } none && SourcesPage.Ids(none).Length == 0, "No category request was answered with an empty page");
        Assert.Contains(SourcesPage.EmptyFiltered, await s.Page.Locator("#source-list .state-box").InnerTextAsync(), StringComparison.Ordinal);
    }

    private static async Task AssertCategoryFilterAsync(PageSession s)
    {
        await s.GotoAsync("/sources");
        var totals = await s.ApiResponseAsync("/sources/summary") ?? throw new Xunit.Sdk.XunitException("/sources did not load /api/v1/sources/summary.");
        // The category with the most sources.
        var slug = totals.GetProperty("byCategory").EnumerateArray().OrderByDescending(f => f.GetProperty("count").GetInt32())
            .Select(f => f.GetProperty("key").GetString()!).First();
        var count = totals.GetProperty("byCategory").EnumerateArray().First(f => f.GetProperty("key").GetString() == slug).GetProperty("count").GetInt32();

        if (count == 0)
        {
            // No category has a source (an empty catalog, or sources without published apps). A page need not offer
            // such a category in its select, so the filter is set the way a pasted link sets it: the control shows
            // it, the request carries it, and the answer is the filtered empty state.
            await s.GotoAsync("/sources?category=" + slug);
            await AssertStateAsync(s, new SourceFilters(Category: slug), $"after opening the category {slug}, which no source has");
            var sent = await s.ApiResponseAsync("/sources", url => Dom.Query(url)["category"] == slug)
                ?? throw new Xunit.Sdk.XunitException($"/sources?category={slug} did not load /api/v1/sources with that category.");
            Assert.True(SourcesPage.Ids(sent).Length == 0,
                $"/sources/summary counts no source in the category {slug}, but /sources?category={slug} returned {SourcesPage.Ids(sent).Length}");
            await SourcesPage.AssertShowsAsync(s, sent, filtered: true, "category without sources");
            foreach (var request in s.ApiRequests("/sources").Concat(s.ApiRequests("/sources/summary")))
                SourcesPage.AssertCanonicalRequest(request);
            Problems.AssertNone("/sources category without sources", await Problems.RuntimeAsync(s));
            return;
        }

        await SourcesPage.OpenFiltersAsync(s);
        var answer = await s.ActAndWaitForApiAsync("/sources", () => s.Page.Locator("#s-category").SelectOptionAsync(slug),
            url => Dom.Query(url)["category"] == slug);

        Assert.Equal(200, answer.Status);
        await AssertStateAsync(s, new SourceFilters(Category: slug), $"after choosing the category {slug}");
        await SourcesPage.AssertShowsAsync(s, answer.Body, filtered: true, "category filter");
        Assert.NotEmpty(SourcesPage.Ids(answer.Body));
        // The summary line's total is the matching count of the summary request that carried the same category.
        var filteredTotals = await s.ApiResponseAsync("/sources/summary", url => Dom.Query(url)["category"] == slug);
        if (SourcesPage.Ids(answer.Body).Length > 0 && filteredTotals is { } t)
            SourcesPage.AssertLoadedSummary(await SourcesPage.SummaryAsync(s), SourcesPage.Ids(answer.Body).Length, t.GetProperty("matching").GetInt64());
        Problems.AssertNone("/sources category filter", await Problems.RuntimeAsync(s));
    }

    [LiveFact]
    public async Task Returning_from_a_source_restores_the_url_the_loaded_rows_and_the_scroll_position_and_the_back_link_returns_to_the_filtered_list()
    {
        await using var s = await browser.OpenAsync();
        await s.GotoAsync("/sources?status=Active&sort=AppsDesc");
        var first = await s.ApiResponseAsync("/sources") ?? throw new Xunit.Sdk.XunitException("/sources did not load /api/v1/sources.");
        if (first.GetProperty("items").GetArrayLength() == 0)
        {
            // No active source (or an empty catalog): nothing to open, and the page says so.
            await SourcesPage.AssertShowsAsync(s, first, filtered: true, "no active source");
            return;
        }

        // One "Load more" when the list has a second page, so the restored view is more than a first page.
        var more = s.Page.Locator("#load-more");
        if (await more.IsVisibleAsync()) await s.ActAndWaitForApiAsync("/sources", () => more.ClickAsync());
        var rows = await SourcesPage.RowIdsAsync(s);
        var listUrl = Dom.PathAndQuery(s.Page.Url);
        Assert.Equal("Active", Dom.Param(s.Page, "status"));
        Assert.Equal("AppsDesc", Dom.Param(s.Page, "sort"));

        // Scroll a late row to the middle of the screen and open it.
        var index = Math.Max(0, rows.Length - 2);
        var row = s.Page.Locator(SourcesPage.Rows).Nth(index);
        await row.EvaluateAsync("r => r.scrollIntoView({ block: 'center' })");
        var y = await Dom.ScrollYAsync(s.Page);
        await row.Locator(".source-card-title a").ClickAsync();
        await s.Page.WaitForURLAsync("**/source/" + rows[index]);
        await s.SettleAsync();

        // The source page's back link points at the filtered list, not at a bare /sources.
        var back = s.Page.Locator("a#source-back");
        var backHref = await back.GetAttributeAsync("href") ?? "";
        Assert.Equal(listUrl, Dom.PathAndQuery(new Uri(LiveSite.BaseUrl!, backHref).ToString()));

        // Browser Back: same URL, same number of rows without another tap, same place on the page.
        await s.Page.GoBackAsync();
        await s.Page.WaitForURLAsync(u => Dom.PathAndQuery(u) == listUrl);
        var restored = await Dom.EventuallyAsync(async () => await s.Page.Locator(SourcesPage.Rows).CountAsync() == rows.Length, 15_000);
        var rowsNow = await SourcesPage.RowIdsAsync(s);
        Assert.True(restored && rows.SequenceEqual(rowsNow), $"After Back the list shows {rowsNow.Length} rows, expected the {rows.Length} that were loaded before");
        var scrolled = await Dom.EventuallyAsync(async () => Math.Abs(await Dom.ScrollYAsync(s.Page) - y) <= 50, 10_000);
        Assert.True(scrolled, $"After Back the page is scrolled to {await Dom.ScrollYAsync(s.Page):0}, expected {y:0} within 50 px");
        await AssertControlsAsync(s, new SourceFilters(Status: "Active", Sort: "AppsDesc"), "after Back from a source");

        // The back link itself returns to the same filtered list.
        await s.SettleAsync();
        await s.Page.Locator(SourcesPage.Rows).Nth(index).Locator(".source-card-title a").ClickAsync();
        await s.Page.WaitForURLAsync("**/source/" + rows[index]);
        await s.SettleAsync();
        await s.Page.Locator("a#source-back").ClickAsync();
        await s.Page.WaitForURLAsync(u => Dom.PathAndQuery(u) == listUrl);
        await s.SettleAsync();
        await AssertControlsAsync(s, new SourceFilters(Status: "Active", Sort: "AppsDesc"), "after the source page's back link");

        Problems.AssertNone("/sources return from a source", await Problems.RuntimeAsync(s));
    }

    /* ---------- shared assertions ---------- */

    /// <summary>The search text when no row is there to take a word from, or its name has none.</summary>
    private const string FallbackSearchWord = "repo";

    /// <summary>The first ASCII word of at least three letters or digits in a source name, cut to four characters and
    /// lower-cased: a search text that matches at least that source. "repo" when the name has no such word.</summary>
    private static string SearchWord(string name)
    {
        var match = Regex.Match(name, "[A-Za-z0-9]{3,}");
        return match.Success ? match.Value[..Math.Min(4, match.Value.Length)].ToLowerInvariant() : FallbackSearchWord;
    }

    /// <summary>One history step: the history length, then everything <see cref="AssertStateAsync"/> checks.</summary>
    private static async Task AssertStepAsync(PageSession s, SourceFilters expected, int historyLength, string step)
    {
        await AssertStateAsync(s, expected, step);
        var length = await Dom.HistoryLengthAsync(s.Page);
        Assert.True(length == historyLength, $"{step}: history.length is {length}, expected {historyLength} (one entry per explicit action)");
    }

    /// <summary>The address bar, the controls and the rendered list all show <paramref name="expected"/>, and the list
    /// is the API's answer for that filter set.</summary>
    private static async Task AssertStateAsync(PageSession s, SourceFilters expected, string step)
    {
        await Dom.WaitForQueryAsync(s.Page, expected.Matches, $"{step}: the address bar to carry {expected}");
        Assert.Equal("/sources", new Uri(s.Page.Url).AbsolutePath);
        await AssertControlsAsync(s, expected, step);

        // Give a history step's request the moment it needs to start, then wait for the page to finish.
        await Task.Delay(200);
        await s.SettleAsync();

        // The list is the answer to a first-page request for exactly this filter set: the most recent one (a page may
        // answer Back from what it already has, or ask again; either way no other filter set's rows may be shown).
        var answer = (await s.ApiResponsesAsync("/sources")).LastOrDefault(a => Sent(a.Url) == expected && string.IsNullOrEmpty(Dom.Query(a.Url)["cursor"]))
            ?? throw new Xunit.Sdk.XunitException($"{step}: no first-page /api/v1/sources request carried {expected}. Sent: "
                + string.Join("; ", s.ApiRequests("/sources").Select(u => u.Query)));
        await SourcesPage.AssertShowsAsync(s, answer.Body, expected.AnyFilter, step);
    }

    /// <summary>The filter set a /api/v1/sources request carried ("Name" is the API's default sort: the same as none).</summary>
    private static SourceFilters Sent(Uri request)
    {
        var sent = Dom.Query(request);
        var sort = sent["sort"] is null or "" or "Name" ? "" : sent["sort"]!;
        return new SourceFilters(sent["q"] ?? "", sent["status"] ?? "", sent["trust"] ?? "", sent["category"] ?? "", sort);
    }

    private static async Task AssertControlsAsync(PageSession s, SourceFilters expected, string step)
    {
        async Task ValueAsync(string selector, string value)
        {
            var ok = await Dom.EventuallyAsync(async () => await s.Page.Locator(selector).InputValueAsync() == value);
            Assert.True(ok, $"{step}: {selector} shows '{await s.Page.Locator(selector).InputValueAsync()}', expected '{value}'");
        }

        await ValueAsync("#s-q", expected.Q);
        await ValueAsync("#s-trust", expected.Trust);
        await ValueAsync("#s-category", expected.Category);
        await ValueAsync("#s-sort", expected.Sort);
        foreach (var status in new[] { "" }.Concat(SourcesPage.Statuses))
        {
            var pressed = await SourcesPage.Chip(s, status).GetAttributeAsync("aria-pressed");
            var want = status == expected.Status ? "true" : "false";
            Assert.True(pressed == want, $"{step}: the '{(status.Length == 0 ? "all" : status)}' chip has aria-pressed={pressed}, expected {want}");
        }
    }
}
