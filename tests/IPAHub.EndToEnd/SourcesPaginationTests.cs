using System.Text.Json;
using IPAHub.EndToEnd.Infrastructure;
using Microsoft.Playwright;

namespace IPAHub.EndToEnd;

/// <summary>
/// Paging of /sources (contract section 8, criteria 8 to 11): "Load more" appends each page once for every sort, focus
/// is never lost, a new filter starts again from the first page and supersedes the request in flight, and a later
/// page that fails keeps the rows already shown; the summary line follows every state (loading, counts, empty, error).
/// Live data; where the live list fits one page (or is empty) the tests assert that honest state: no "Load more", and
/// a summary that says how many sources there are. Failures are stubbed answers and named so.
/// </summary>
[Collection(LiveSiteCollection.Name)]
public sealed class SourcesPaginationTests(BrowserFixture browser)
{
    private const int MaxPages = 12;

    [LiveFact]
    public async Task Load_more_appends_every_page_once_for_every_sort_and_keeps_focus()
    {
        await using var s = await browser.OpenAsync();
        await s.GotoAsync("/sources");
        var sorts = await s.Page.Locator("#s-sort option").EvaluateAllAsync<string[]>("options => options.map(o => o.value)");
        // Name (the empty value), most apps, fewest apps, recently changed.
        Assert.Equal(new[] { "", "AppsAsc", "AppsDesc", "ChangedDesc" }, sorts.Order(StringComparer.Ordinal).ToArray());

        foreach (var sort in sorts)
        {
            var label = sort.Length == 0 ? "sort by name" : "sort " + sort;
            var before = (await s.ApiResponsesAsync("/sources")).Count;
            // A fresh visit, not a return: nothing of an earlier view is restored.
            await s.Page.EvaluateAsync("() => { try { window.sessionStorage.clear(); } catch (e) { } }");
            await s.GotoAsync(sort.Length == 0 ? "/sources" : "/sources?sort=" + sort);
            var expected = new List<string>();
            var more = s.Page.Locator("#load-more");

            for (var page = 1; page <= MaxPages; page++)
            {
                var answers = (await s.ApiResponsesAsync("/sources")).Skip(before).ToList();
                Assert.True(answers.Count == page, $"{label}: {answers.Count} /api/v1/sources answers after {page} page(s)");
                expected.AddRange(SourcesPage.Ids(answers[^1].Body));

                // The rows are the API's items, page after page, in order: nothing skipped, nothing repeated.
                var rows = await SourcesPage.RowIdsAsync(s);
                Assert.True(expected.SequenceEqual(rows), $"{label}, page {page}: rows [{string.Join(',', rows)}] differ from the API's items [{string.Join(',', expected)}]");
                Assert.True(rows.Distinct().Count() == rows.Length, $"{label}, page {page}: a source is shown twice");

                var hasNext = answers[^1].Body.GetProperty("nextCursor").ValueKind == JsonValueKind.String;
                Assert.True(await more.IsVisibleAsync() == hasNext, $"{label}, page {page}: 'Load more' is {(hasNext ? "missing" : "shown after the last page")}");
                if (!hasNext) break;

                // Keyboard use: the button has focus when it is pressed. Afterwards focus is still on it, or, when it
                // went away with the last page, inside the first row that was added.
                var loaded = rows.Length;
                await more.FocusAsync();
                await s.ActAndWaitForApiAsync("/sources", () => s.Page.Keyboard.PressAsync("Enter"), url => !string.IsNullOrEmpty(Dom.Query(url)["cursor"]));
                var focus = await s.Page.EvaluateAsync<string>("""
                    index => {
                      const active = document.activeElement;
                      if (active && active.id === 'load-more') return 'button';
                      const firstNew = document.querySelectorAll('#source-list article.source-card[data-source-id]')[index];
                      return firstNew && firstNew.contains(active) ? 'first new row' : 'lost';
                    }
                    """, loaded);
                Assert.True(focus != "lost", $"{label}, after page {page + 1}: focus is on {await Dom.ActiveElementAsync(s.Page)}, expected 'Load more' or the first new row");
            }

            // Summary: loaded and matching, both from the API. After the last page they are equal.
            var summary = await SourcesPage.SummaryAsync(s);
            var totals = await s.ApiResponseAsync("/sources/summary");
            if (expected.Count == 0)
            {
                Assert.Equal(SourcesPage.EmptyUnfiltered + ".", summary);
            }
            else if (totals is { } t)
            {
                var matching = t.GetProperty("matching").GetInt64();
                SourcesPage.AssertLoadedSummary(summary, expected.Count, matching);
                if (!await more.IsVisibleAsync())
                    Assert.True(expected.Count == matching, $"{label}: all pages loaded give {expected.Count} sources, /sources/summary says {matching}");
            }
        }
        Problems.AssertNone("/sources paging", await Problems.RuntimeAsync(s));
    }

    /// <summary>The API side of criterion 8, read-only: walking every sort in small pages yields each source exactly
    /// once (ties and null sort keys included), and a cursor is only valid for the sort that issued it.</summary>
    [LiveFact]
    public async Task Api_pages_of_every_sort_have_no_duplicates_or_omissions_and_a_cursor_of_another_sort_gets_400()
    {
        await using var s = await browser.OpenAsync();
        var total = (await s.ApiGetAsync("/sources/summary")).Body.GetProperty("total").GetInt64();
        string? nameCursor = null;

        foreach (var sort in new[] { "Name", "AppsDesc", "AppsAsc", "ChangedDesc", "EntriesDesc", "EntriesAsc" })
        {
            var ids = new List<long>();
            string? cursor = null;
            for (var page = 0; page < 40; page++)
            {
                var answer = await s.ApiGetAsync($"/sources?sort={sort}&limit=25" + (cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(cursor)));
                Assert.True(answer.Status == 200, $"GET {answer.Url.PathAndQuery} -> {answer.Status}");
                ids.AddRange(answer.Body.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetInt64()));
                var next = answer.Body.GetProperty("nextCursor");
                cursor = next.ValueKind == JsonValueKind.String ? next.GetString() : null;
                if (page == 0 && sort == "Name") nameCursor = cursor;
                if (cursor is null) break;
            }
            Assert.True(cursor is null, $"sort={sort}: more than 40 pages of 25");
            Assert.True(ids.Distinct().Count() == ids.Count, $"sort={sort}: a source appears on two pages");
            Assert.True(ids.Count == total, $"sort={sort}: the pages hold {ids.Count} sources, /sources/summary says {total}");
        }

        // A cursor issued for one sort is refused for another (needs a catalog with more than 25 sources).
        if (nameCursor is not null)
        {
            var foreign = await s.ApiGetAsync("/sources?sort=AppsDesc&limit=25&cursor=" + Uri.EscapeDataString(nameCursor));
            Assert.Equal(400, foreign.Status);
        }
        // An unknown category is refused too, with the parameter named (contract 1.1).
        var unknown = await s.Context.APIRequest.GetAsync("/api/v1/sources?category=not-a-category");
        Assert.Equal(400, unknown.Status);
        using var problem = JsonDocument.Parse(await unknown.TextAsync());
        Assert.Equal("category", problem.RootElement.GetProperty("parameter").GetString());
        Assert.Empty(s.BlockedWrites);
    }

    [LiveFact]
    public async Task Changing_a_filter_mid_list_starts_again_from_the_first_page()
    {
        await using var s = await browser.OpenAsync();
        await s.GotoAsync("/sources");
        var first = await s.ApiResponseAsync("/sources") ?? throw new Xunit.Sdk.XunitException("/sources did not load /api/v1/sources.");
        var more = s.Page.Locator("#load-more");
        if (first.GetProperty("nextCursor").ValueKind != JsonValueKind.String)
        {
            // One page (or none): there is no "mid-list". The page must not offer a button that would load nothing.
            Assert.False(await more.IsVisibleAsync(), "'Load more' is shown although the API reported no further page");
            await SourcesPage.AssertShowsAsync(s, first, filtered: false, "single page");
            return;
        }

        await s.ActAndWaitForApiAsync("/sources", () => more.ClickAsync(), url => !string.IsNullOrEmpty(Dom.Query(url)["cursor"]));
        var loaded = (await SourcesPage.RowIdsAsync(s)).Length;
        Assert.True(loaded > SourcesPage.Ids(first).Length, "'Load more' did not add rows");

        // A new sort: the request carries no cursor and the list is that answer's first page, not an addition.
        var answer = await s.ActAndWaitForApiAsync("/sources", () => s.Page.Locator("#s-sort").SelectOptionAsync("AppsDesc"),
            url => Dom.Query(url)["sort"] == "AppsDesc");
        Assert.True(string.IsNullOrEmpty(Dom.Query(answer.Url)["cursor"]), $"The request after a sort change still carried a cursor: {answer.Url.PathAndQuery}");
        await SourcesPage.AssertShowsAsync(s, answer.Body, filtered: false, "after changing the sort mid-list");
        var totals = await s.ApiResponseAsync("/sources/summary");
        if (totals is { } t)
            SourcesPage.AssertLoadedSummary(await SourcesPage.SummaryAsync(s), SourcesPage.Ids(answer.Body).Length, t.GetProperty("matching").GetInt64());

        // The same for a status chip.
        await s.ActAndWaitForApiAsync("/sources", () => more.ClickAsync(), url => !string.IsNullOrEmpty(Dom.Query(url)["cursor"]));
        var chip = await s.ActAndWaitForApiAsync("/sources", () => SourcesPage.Chip(s, "Active").ClickAsync(), url => Dom.Query(url)["status"] == "Active");
        Assert.True(string.IsNullOrEmpty(Dom.Query(chip.Url)["cursor"]), $"The request after a filter change still carried a cursor: {chip.Url.PathAndQuery}");
        await SourcesPage.AssertShowsAsync(s, chip.Body, filtered: true, "after choosing a chip mid-list");

        Problems.AssertNone("/sources filter change mid-list", await Problems.RuntimeAsync(s));
    }

    [LiveFact]
    public async Task A_newer_filter_supersedes_the_request_in_flight()
    {
        await using var s = await browser.OpenAsync();
        await s.GotoAsync("/sources");
        // Hold every Degraded list request for two seconds before it goes to the site.
        await s.StubApiAsync(url => url.AbsolutePath == "/api/v1/sources" && Dom.Query(url)["status"] == "Degraded" ? StubAnswer.DelayedLive(2_000) : null);

        await SourcesPage.Chip(s, "Degraded").ClickAsync();
        var held = await Dom.EventuallyAsync(() => Task.FromResult(s.ApiRequests("/sources").Any(u => Dom.Query(u)["status"] == "Degraded")));
        Assert.True(held, "Choosing the Degraded chip sent no /api/v1/sources request");

        // While it is held, the user changes their mind.
        var answer = await s.ActAndWaitForApiAsync("/sources", () => SourcesPage.Chip(s, "Active").ClickAsync(), url => Dom.Query(url)["status"] == "Active");
        // Let the held request's two seconds pass: its answer, if it still arrives, must not replace the newer one.
        await Task.Delay(2_600);
        await s.SettleAsync();

        Assert.Equal("Active", Dom.Param(s.Page, "status"));
        await Assertions.Expect(SourcesPage.Chip(s, "Active")).ToHaveAttributeAsync("aria-pressed", "true");
        await SourcesPage.AssertShowsAsync(s, answer.Body, filtered: true, "after superseding the Degraded request");
        Assert.True(s.AbortedRequests.Any(r => r.StartsWith("GET ", StringComparison.Ordinal) && r.Contains("/api/v1/sources?", StringComparison.Ordinal)
                && r.Contains("status=Degraded", StringComparison.Ordinal)),
            "The superseded /api/v1/sources?status=Degraded request was not aborted. Aborted: " + string.Join("; ", s.AbortedRequests));
        Assert.Empty(s.PageErrors);
        Assert.Empty(s.BlockedWrites);
    }

    [LiveFact]
    public async Task Summary_reads_loading_while_the_first_page_is_on_its_way_and_then_the_counts()
    {
        await using var s = await browser.OpenAsync();
        // Hold the first page for two seconds before it goes to the site, so the loading state can be read.
        await s.StubApiAsync(url => url.AbsolutePath == "/api/v1/sources" && string.IsNullOrEmpty(Dom.Query(url)["cursor"]) ? StubAnswer.DelayedLive(2_000) : null);
        await s.Page.GotoAsync("/sources", new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });

        await Assertions.Expect(s.Page.Locator("#result-summary")).ToHaveTextAsync("Loading sources…");
        await Assertions.Expect(s.Page.Locator("#source-list")).ToHaveAttributeAsync("aria-busy", "true");
        Assert.Equal(0, await s.Page.Locator(SourcesPage.Rows).CountAsync());

        // Then the list and its counts replace it.
        await Assertions.Expect(s.Page.Locator("#result-summary")).Not.ToHaveTextAsync("Loading sources…", new LocatorAssertionsToHaveTextOptions { Timeout = 15_000 });
        await s.SettleAsync();
        var answer = await s.ApiResponseAsync("/sources") ?? throw new Xunit.Sdk.XunitException("/sources did not load /api/v1/sources.");
        await SourcesPage.AssertShowsAsync(s, answer, filtered: false, "after loading");
        var totals = await s.ApiResponseAsync("/sources/summary");
        if (SourcesPage.Ids(answer).Length > 0 && totals is { } t)
            SourcesPage.AssertLoadedSummary(await SourcesPage.SummaryAsync(s), SourcesPage.Ids(answer).Length, t.GetProperty("matching").GetInt64());
        Problems.AssertNone("/sources loading state", await Problems.RuntimeAsync(s));
    }

    [LiveFact]
    public async Task First_page_that_fails_with_a_stubbed_500_says_sources_could_not_be_loaded_and_try_again_recovers()
    {
        await using var s = await browser.OpenAsync();
        var failing = true;
        await s.StubApiAsync(url => failing && url.AbsolutePath == "/api/v1/sources"
            ? StubAnswer.Problem(500, "Server error", "Stubbed failure of the first page.")
            : null);
        await s.GotoAsync("/sources");

        // An error state in the list, the same in the summary line, and nothing that looks like a result.
        Assert.Equal("Sources could not be loaded.", await SourcesPage.SummaryAsync(s));
        var error = s.Page.Locator("#source-list .state-error");
        await Assertions.Expect(error).ToBeVisibleAsync();
        Assert.Equal(0, await s.Page.Locator(SourcesPage.Rows).CountAsync());
        await Assertions.Expect(s.Page.Locator("#load-more")).ToBeHiddenAsync();
        await Assertions.Expect(s.Page.Locator("#source-list")).ToHaveAttributeAsync("aria-busy", "false");

        // A server error can be retried: once the stub lets requests through, "Try again" loads the list.
        failing = false;
        var retry = error.Locator("button");
        await Assertions.Expect(retry).ToBeVisibleAsync();
        var answer = await s.ActAndWaitForApiAsync("/sources", () => retry.ClickAsync());
        Assert.Equal(200, answer.Status);
        await SourcesPage.AssertShowsAsync(s, answer.Body, filtered: false, "after Try again");
        Assert.NotEqual("Sources could not be loaded.", await SourcesPage.SummaryAsync(s));

        // The stubbed 500 is logged by Chromium as a console error and listed as a failed request; nothing else may be.
        Assert.Empty(s.PageErrors);
        Assert.Empty(await s.UnhandledRejectionsAsync());
        Assert.All(s.FailedRequests, r => Assert.Contains("-> 500", r, StringComparison.Ordinal));
        Assert.Empty(s.BlockedWrites);
    }

    [LiveFact]
    public async Task A_later_page_that_fails_with_a_stubbed_500_keeps_the_loaded_rows_and_shows_a_toast()
    {
        await using var s = await browser.OpenAsync();
        await s.GotoAsync("/sources");
        var first = await s.ApiResponseAsync("/sources") ?? throw new Xunit.Sdk.XunitException("/sources did not load /api/v1/sources.");
        var more = s.Page.Locator("#load-more");
        if (first.GetProperty("nextCursor").ValueKind != JsonValueKind.String)
        {
            Assert.False(await more.IsVisibleAsync(), "'Load more' is shown although the API reported no further page");
            await SourcesPage.AssertShowsAsync(s, first, filtered: false, "single page");
            return;
        }
        var rows = await SourcesPage.RowIdsAsync(s);
        var summary = await SourcesPage.SummaryAsync(s);

        // Stubbed failure: every request for a later page answers 500 (the first page was the site's own answer).
        await s.StubApiAsync(url => url.AbsolutePath == "/api/v1/sources" && !string.IsNullOrEmpty(Dom.Query(url)["cursor"])
            ? StubAnswer.Problem(500, "Server error", "Stubbed failure of a later page.")
            : null);
        await more.FocusAsync();
        await s.Page.RunAndWaitForResponseAsync(() => s.Page.Keyboard.PressAsync("Enter"),
            r => r.Status == 500 && new Uri(r.Url).AbsolutePath == "/api/v1/sources");

        // A toast says it failed; the rows, the summary and the button are as they were, and focus is not lost.
        var toast = s.Page.Locator("#toast-region .ih-toast");
        await Assertions.Expect(toast.First).ToBeVisibleAsync();
        Assert.NotEqual("", (await toast.First.InnerTextAsync()).Trim());
        Assert.Equal(rows, await SourcesPage.RowIdsAsync(s));
        Assert.Equal(summary, await SourcesPage.SummaryAsync(s));
        await Assertions.Expect(more).ToBeVisibleAsync();
        await Assertions.Expect(more).ToBeEnabledAsync();
        Assert.Equal(0, await s.Page.Locator("#source-list .state-error").CountAsync());
        Assert.True(await s.Page.EvaluateAsync<bool>("() => document.activeElement && document.activeElement.id === 'load-more'"),
            $"After the failed page focus is on {await Dom.ActiveElementAsync(s.Page)}, expected 'Load more'");

        // The stubbed 500 is logged by Chromium as a console error and listed as a failed request; nothing else may be.
        Assert.Empty(s.PageErrors);
        Assert.All(s.FailedRequests, r => Assert.Contains("-> 500", r, StringComparison.Ordinal));
        Assert.Empty(s.BlockedWrites);
    }
}
