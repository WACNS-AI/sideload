using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using IPAHub.EndToEnd.Infrastructure;
using Microsoft.Playwright;

namespace IPAHub.EndToEnd;

/// <summary>
/// The builder's state lives in its URL (contract sections 2 and 6; section 8, criterion 7): a deep link preselects
/// installer, sources and categories, ids the catalog does not have are dropped with a visible note, the address bar
/// follows every option without adding history entries, a selection made on /sources arrives intact, and Preview
/// shows what the feed holds. Feeds are stubbed except in the one test that compares the preview with the real
/// X-Entries header. Needs two sources in the live catalog; with fewer the tests assert the empty directory or skip.
/// <para>
/// The contract names <c>#custom-count</c> without giving it a wording, so the count line is only asserted for a
/// filtered feed (for the unfiltered one a page may point at the ready-made repository and send no request), and only
/// its leading sentence: the shared sentences of contract 4.2 with the number of the feed's X-Entries header. A page
/// may add to it, for example that a feed as long as its limit holds the most recently updated apps only.
/// </para>
/// </summary>
[Collection(LiveSiteCollection.Name)]
public sealed class BuilderDeepLinkTests(BrowserFixture browser)
{
    private const string UnknownSourceId = "999999999";

    [LiveFact]
    public async Task Deep_link_preselects_installer_sources_and_category_drops_an_unknown_source_with_a_note_and_survives_a_reload()
    {
        await using var s = await browser.OpenAsync();
        if (await TwoSourcesAsync(s) is not var (a, b)) return;
        var ids = $"{a.Id.ToString(CultureInfo.InvariantCulture)},{b.Id.ToString(CultureInfo.InvariantCulture)}";

        // Written descending and with an id no catalog has: the page sorts, drops and says so.
        await s.GotoAsync($"/builder?sources={b.Id},{UnknownSourceId},{a.Id}&categories=games&installer=sidestore");
        var hasGames = await s.Page.Locator("#category-options input[name=categories][value=games]").CountAsync() == 1;

        await AssertSelectionAsync(s, "sidestore", [a, b], hasGames ? ["games"] : [], "after opening the deep link");
        var note = s.Page.Locator("#builder-note");
        await Assertions.Expect(note).ToBeVisibleAsync();
        Assert.NotEqual("", (await note.InnerTextAsync()).Trim());

        // The address bar is the cleaned state: ascending ids, the unknown one gone, nothing else added.
        await Dom.WaitForQueryAsync(s.Page, q => q["sources"] == ids && q["installer"] == "sidestore",
            $"the address bar to carry sources={ids} and installer=sidestore");
        Assert.DoesNotContain(UnknownSourceId, s.Page.Url, StringComparison.Ordinal);
        Assert.Equal(hasGames ? "games" : "", Dom.Param(s.Page, "categories"));
        Assert.Equal("/builder", new Uri(s.Page.Url).AbsolutePath);

        // The feed URL is the path form of exactly that selection.
        var feed = $"{LiveSite.Origin}/custom/sidestore/{(hasGames ? "categories=games_" : "")}limit=1000_sources={ids}.json";
        await Assertions.Expect(s.Page.Locator("input#custom-url")).ToHaveValueAsync(feed);
        Assert.Equal(feed, await s.Page.Locator("a#custom-open").GetAttributeAsync("href"));

        // Reload: the URL is the state.
        var cleaned = Dom.PathAndQuery(s.Page.Url);
        await s.Page.ReloadAsync(new PageReloadOptions { WaitUntil = WaitUntilState.NetworkIdle });
        await s.SettleAsync();
        Assert.Equal(cleaned, Dom.PathAndQuery(s.Page.Url));
        await AssertSelectionAsync(s, "sidestore", [a, b], hasGames ? ["games"] : [], "after a reload");
        await Assertions.Expect(s.Page.Locator("input#custom-url")).ToHaveValueAsync(feed);

        // No request of the page was refused (a 400 for the unknown id would be listed here).
        Problems.AssertNone("/builder deep link", await Problems.RuntimeAsync(s));
    }

    [LiveFact]
    public async Task Toggling_options_rewrites_the_address_bar_without_adding_history_entries()
    {
        await using var s = await browser.OpenAsync();
        if (await TwoSourcesAsync(s) is not var (a, b)) return;
        var ids = $"{a.Id.ToString(CultureInfo.InvariantCulture)},{b.Id.ToString(CultureInfo.InvariantCulture)}";
        await s.GotoAsync($"/builder?sources={ids}&installer=sidestore");
        await AssertSelectionAsync(s, "sidestore", [a, b], [], "after opening the link");
        var history = await Dom.HistoryLengthAsync(s.Page);

        await s.Page.Locator("#b-verified").CheckAsync();
        await Dom.WaitForQueryAsync(s.Page, q => q["verified"] == "true", "verified=true in the address bar");
        await s.Page.Locator("#b-updated").SelectOptionAsync("30");
        await Dom.WaitForQueryAsync(s.Page, q => q["updatedWithin"] == "30", "updatedWithin=30 in the address bar");
        await s.Page.Locator("#b-score").SelectOptionAsync("60");
        await Dom.WaitForQueryAsync(s.Page, q => q["minScore"] == "60", "minScore=60 in the address bar");
        await s.Page.Locator("#b-limit").FillAsync("25");
        await Dom.WaitForQueryAsync(s.Page, q => q["limit"] == "25", "limit=25 in the address bar");
        await s.Page.Locator("#b-sort").SelectOptionAsync("name");
        await Dom.WaitForQueryAsync(s.Page, q => q["sort"] == "name", "sort=name in the address bar");
        await s.Page.Locator("#b-installer").SelectOptionAsync("livecontainer");
        await Dom.WaitForQueryAsync(s.Page, q => q["installer"] == "livecontainer", "installer=livecontainer in the address bar");
        await Dom.ToggleWithKeyboardAsync(s.Page.Locator($"#source-options input[name=sources][value=\"{b.Id}\"]"));
        await Dom.WaitForQueryAsync(s.Page, q => q["sources"] == a.Id.ToString(CultureInfo.InvariantCulture), "only the first source left in the address bar");

        // Everything is in the feed URL, in the server's canonical order, and still on the same history entry.
        await Assertions.Expect(s.Page.Locator("input#custom-url")).ToHaveValueAsync(
            $"{LiveSite.Origin}/custom/livecontainer/limit=25_minScore=60_sort=name_sources={a.Id}_updatedWithin=30_verified=true.json");
        Assert.Equal(history, await Dom.HistoryLengthAsync(s.Page));

        // Unchecking and resetting take things out of the URL again (defaults are not written).
        await s.Page.Locator("#b-verified").UncheckAsync();
        await Dom.WaitForQueryAsync(s.Page, q => q["verified"] is null, "verified gone from the address bar");
        await s.Page.Locator("button#reset-builder").ClickAsync();
        await Dom.WaitForQueryAsync(s.Page, q => q["sources"] is null && q["limit"] is null && q["updatedWithin"] is null && q["minScore"] is null && q["categories"] is null && q["sort"] is null,
            "no filter left in the address bar after Reset");
        Assert.Equal(0, await s.Page.Locator("#source-options input[name=sources]:checked").CountAsync());
        var installer = await s.Page.Locator("#b-installer").InputValueAsync();
        await Assertions.Expect(s.Page.Locator("input#custom-url")).ToHaveValueAsync(Feeds.Unfiltered(installer));
        Assert.Equal(history, await Dom.HistoryLengthAsync(s.Page));

        Problems.AssertNone("/builder option changes", await Problems.RuntimeAsync(s));
    }

    [LiveFact]
    public async Task Selecting_two_rows_on_sources_leads_to_the_builder_with_both_sources_checked()
    {
        await using var s = await browser.OpenAsync();
        await s.GotoAsync("/sources");
        var rowIds = await SourcesPage.RowIdsAsync(s);
        if (rowIds.Length == 0)
        {
            await LiveData.AssertEmptyDirectoryAsync(s);
            return;
        }
        if (rowIds.Length < 2) throw LiveSkip.Because("The live catalog has one source; selecting two needs two.");

        var bar = s.Page.Locator("#selection-bar");
        await Assertions.Expect(bar).ToBeHiddenAsync();
        var picked = new List<LiveData.LiveSource>();
        foreach (var index in new[] { 1, 0 })
        {
            var row = s.Page.Locator(SourcesPage.Rows).Nth(index);
            picked.Add(new LiveData.LiveSource(long.Parse(rowIds[index], CultureInfo.InvariantCulture),
                Normalize(await row.Locator(".source-card-title a").InnerTextAsync()), null, 0));
            await Dom.ToggleWithKeyboardAsync(row.Locator("input.src-select[type=checkbox]"));
        }
        var ordered = picked.OrderBy(p => p.Id).ToList();
        var ids = string.Join(',', ordered.Select(p => p.Id.ToString(CultureInfo.InvariantCulture)));

        await Assertions.Expect(bar).ToBeVisibleAsync();
        Assert.Equal("2", Dom.Digits(await s.Page.Locator("#selection-count").InnerTextAsync()));
        var build = new Uri(LiveSite.BaseUrl!, await s.Page.Locator("a#selection-build").GetAttributeAsync("href") ?? "");
        Assert.Equal("/builder", build.AbsolutePath);
        Assert.Equal(ids, Dom.Query(build)["sources"]);
        // Selecting is not a filter: the list's own URL is unchanged and nothing was requested for it.
        Assert.Equal("", new Uri(s.Page.Url).Query);

        await s.Page.Locator("a#selection-build").ClickAsync();
        await s.Page.WaitForURLAsync(u => new Uri(u).AbsolutePath == "/builder");
        await s.SettleAsync();
        Assert.Equal(ids, Dom.Param(s.Page, "sources"));
        await AssertSelectionAsync(s, await s.Page.Locator("#b-installer").InputValueAsync(), ordered, [], "after 'Build' on /sources");
        await Assertions.Expect(s.Page.Locator("#builder-note")).ToBeHiddenAsync();

        // Back on /sources the selection is still there (sessionStorage), and one tap clears it.
        await s.Page.GoBackAsync();
        await s.Page.WaitForURLAsync(u => new Uri(u).AbsolutePath == "/sources");
        await s.SettleAsync();
        Assert.True(await Dom.EventuallyAsync(async () => await s.Page.Locator(SourcesPage.Rows + " input.src-select:checked").CountAsync() == 2),
            "After Back from the builder the two rows are no longer selected");
        await Assertions.Expect(bar).ToBeVisibleAsync();
        await s.Page.Locator("button#selection-clear").ClickAsync();
        await Assertions.Expect(bar).ToBeHiddenAsync();
        Assert.Equal(0, await s.Page.Locator(SourcesPage.Rows + " input.src-select:checked").CountAsync());

        Problems.AssertNone("/sources selection to /builder", await Problems.RuntimeAsync(s));
    }

    [LiveFact]
    public async Task Preview_shows_the_entry_count_of_x_entries_and_a_json_excerpt()
    {
        // Real feed: the page's own count check (HEAD) and preview (GET), and one GET by the test.
        await using var s = await browser.OpenAsync(new SessionOptions { RealFeeds = true });
        await s.GotoAsync("/builder?installer=altstore&limit=5");
        var url = await s.Page.Locator("input#custom-url").InputValueAsync();
        Assert.Equal(LiveSite.Origin + "/custom/altstore/limit=5.json", url);

        var head = await s.FeedGetAsync(url);
        var shown = await CountLineAsync(s);
        if (head.Status == 503)
        {
            // Before the first publication there is nothing to preview, and the page says so.
            Assert.Equal("No catalog has been published yet.", shown);
            return;
        }
        Assert.True(head.Status == 200, $"GET {url} -> {head.Status}");
        Assert.True(head.Headers.TryGetValue("x-entries", out var header), $"GET {url} has no X-Entries header");
        var body = await head.TextAsync();
        var entries = int.Parse(header!, CultureInfo.InvariantCulture);
        Assert.InRange(entries, 0, 5);
        // On a catalog with five apps or more the feed is as long as its limit, and the page may say so after the count.
        AssertCountLine(shown, entries);

        await s.Page.Locator("button#custom-preview-btn").ClickAsync();
        var preview = s.Page.Locator("#custom-preview");
        var pre = s.Page.Locator("pre#custom-preview-json");
        await Assertions.Expect(preview).ToBeVisibleAsync();
        Assert.True(await Dom.EventuallyAsync(async () => (await pre.InnerTextAsync()).Trim().Length > 0, 20_000), "The preview stayed empty");
        await s.SettleAsync();

        // The excerpt is the feed's JSON: complete (it parses, and its apps array has X-Entries items), or its first
        // 4000 characters (a prefix of the document, whatever the indentation), or said to be truncated.
        var text = (await pre.EvaluateAsync<string>("p => p.textContent")).Trim();
        Assert.True(text.StartsWith('{') || text.StartsWith('['), "The preview does not start like a JSON document: " + text[..Math.Min(40, text.Length)]);
        JsonDocument? parsed = null;
        try { parsed = JsonDocument.Parse(text); }
        catch (JsonException) { /* an excerpt */ }
        using (parsed)
        {
            if (parsed is null)
            {
                Assert.InRange(text.Length, 1, 4100);
                // Compared without whitespace, as the browser itself re-serializes the document.
                var compact = await s.Page.EvaluateAsync<string>("b => JSON.stringify(JSON.parse(b)).replace(/\\s+/g, '')", body);
                var excerpt = Regex.Replace(text, @"\s+", "").TrimEnd('…', '.');
                var marked = Normalize(await preview.InnerTextAsync()).Contains("truncated", StringComparison.OrdinalIgnoreCase);
                Assert.True(marked || compact.StartsWith(excerpt, StringComparison.Ordinal),
                    "The preview is neither the start of the feed's JSON nor marked as truncated: …" + text[^Math.Min(80, text.Length)..]);
            }
            else if (parsed.RootElement.ValueKind == JsonValueKind.Object && parsed.RootElement.TryGetProperty("apps", out var apps))
            {
                Assert.Equal(entries, apps.GetArrayLength());
            }
        }
        // The feed was fetched once for the preview; the page did not fetch it to count it.
        Assert.Single(s.Requests, r => r.Method == "GET" && r.Url.AbsolutePath.StartsWith("/custom/", StringComparison.Ordinal));
        Problems.AssertNone("/builder preview", await Problems.RuntimeAsync(s));
    }

    [LiveFact]
    public async Task Stubbed_preview_lists_the_feeds_app_names_and_its_json()
    {
        await using var s = await browser.OpenAsync();
        // The catalog is stubbed as well: before a first publication (no ready-made repository) a page has no feed
        // to count, and the live site may be in that state.
        await StubCatalog.Ordinary().InstallAsync(s);
        await s.StubFeedsAsync(_ => StubAnswer.Feed(4));
        // A filtered feed, whose limit (1000) is not the stubbed number of entries.
        await s.GotoAsync("/builder?installer=altstore&updatedWithin=30");
        await Assertions.Expect(s.Page.Locator("input#custom-url")).ToHaveValueAsync(LiveSite.Origin + "/custom/altstore/limit=1000_updatedWithin=30.json");
        AssertCountLine(await CountLineAsync(s), 4);

        await s.Page.Locator("button#custom-preview-btn").ClickAsync();
        var pre = s.Page.Locator("pre#custom-preview-json");
        await Assertions.Expect(s.Page.Locator("#custom-preview")).ToBeVisibleAsync();
        await Assertions.Expect(pre).ToContainTextAsync("Stubbed feed (end-to-end test)");
        using var parsed = JsonDocument.Parse(await pre.EvaluateAsync<string>("p => p.textContent"));
        Assert.Equal(4, parsed.RootElement.GetProperty("apps").GetArrayLength());
        // Pretty-printed: one property per line.
        Assert.Contains('\n', await pre.EvaluateAsync<string>("p => p.textContent"));
        await Assertions.Expect(s.Page.Locator("#custom-preview")).ToContainTextAsync("Stubbed app 1");
        Problems.AssertNone("/builder stubbed preview", await Problems.RuntimeAsync(s));
    }

    [LiveTheory]
    [InlineData(5, 5)]
    [InlineData(1, 1)]
    [InlineData(25, 0)]
    public async Task Count_line_leads_with_the_x_entries_of_a_filtered_feed_also_when_the_feed_is_as_long_as_its_limit_with_stubbed_feed_and_catalog(int limit, int entries)
    {
        await using var s = await browser.OpenAsync();
        await StubCatalog.Ordinary().InstallAsync(s);
        await s.StubFeedsAsync(_ => StubAnswer.Feed(entries));
        await s.GotoAsync("/builder?installer=altstore&limit=" + limit.ToString(CultureInfo.InvariantCulture));
        var url = $"{LiveSite.Origin}/custom/altstore/limit={limit.ToString(CultureInfo.InvariantCulture)}.json";
        await Assertions.Expect(s.Page.Locator("input#custom-url")).ToHaveValueAsync(url);

        AssertCountLine(await CountLineAsync(s), entries);

        // The page asked about the feed it shows, and did not download it to count it.
        var feedRequests = s.Requests.Where(r => r.Url.AbsolutePath.StartsWith("/custom/", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(feedRequests);
        Assert.All(feedRequests, r =>
        {
            Assert.Equal("HEAD", r.Method);
            Assert.Equal(url, r.Url.AbsoluteUri);
        });
        Problems.AssertNone("/builder stubbed count", await Problems.RuntimeAsync(s));
    }

    [LiveFact]
    public async Task Stubbed_400_shows_the_message_for_the_refused_parameter()
    {
        const string message = "Stubbed refusal: 'sources' lists a source that is not approved.";
        await using var s = await browser.OpenAsync();
        // The shape of the real endpoint's validation problem: a title and one message list per parameter, no detail.
        await s.StubFeedsAsync(_ => StubAnswer.Problem(400, "Invalid custom repository filter",
            errors: new Dictionary<string, string[]> { ["sources"] = [message] }));
        await s.GotoAsync("/builder?installer=altstore");

        await s.Page.Locator("button#custom-preview-btn").ClickAsync();

        var shown = await Dom.EventuallyAsync(async () =>
            (await s.Page.Locator("main").InnerTextAsync()).Contains(message, StringComparison.Ordinal)
            || (await s.Page.Locator("#toast-region").InnerTextAsync()).Contains(message, StringComparison.Ordinal), 10_000);
        Assert.True(shown, "The parameter message of the 400 answer is not shown anywhere on the page");
        // The URL field is still there to copy; nothing was thrown. (Chromium logs the stubbed 400 in the console.)
        Assert.Equal(Feeds.Unfiltered("altstore"), await s.Page.Locator("input#custom-url").InputValueAsync());
        Assert.Empty(s.PageErrors);
        Assert.Empty(await s.UnhandledRejectionsAsync());
        Assert.Empty(s.BlockedWrites);
    }

    /* ---------- helpers ---------- */

    /// <summary>Two live sources, lower id first. Null after asserting the empty directory (no source) or skipping
    /// (one source).</summary>
    private static async Task<(LiveData.LiveSource, LiveData.LiveSource)?> TwoSourcesAsync(PageSession s)
    {
        var sources = await LiveData.SourcesAsync(s);
        if (sources.Count == 0)
        {
            await LiveData.AssertEmptyDirectoryAsync(s);
            return null;
        }
        if (sources.Count < 2) throw LiveSkip.Because("The live catalog has one source; the builder deep link needs two.");
        var pair = sources.Take(2).OrderBy(x => x.Id).ToList();
        return (pair[0], pair[1]);
    }

    /// <summary>Installer, checked sources and categories, the selection summary (it names every selected source) and
    /// the "n of 50 selected" count.</summary>
    private static async Task AssertSelectionAsync(PageSession s, string installer, IReadOnlyList<LiveData.LiveSource> sources,
        IReadOnlyList<string> categories, string step)
    {
        await Assertions.Expect(s.Page.Locator("#b-installer")).ToHaveValueAsync(installer);
        var expected = sources.Select(x => x.Id.ToString(CultureInfo.InvariantCulture)).Order(StringComparer.Ordinal).ToArray();
        string[] actual = [];
        var ok = await Dom.EventuallyAsync(async () =>
        {
            actual = await s.Page.Locator("#source-options input[name=sources]:checked").EvaluateAllAsync<string[]>("boxes => boxes.map(b => b.value).sort()");
            return actual.SequenceEqual(expected);
        });
        Assert.True(ok, $"{step}: checked sources are [{string.Join(',', actual)}], expected [{string.Join(',', expected)}]");
        Assert.Equal(categories.Order(StringComparer.Ordinal),
            await s.Page.Locator("#category-options input[name=categories]:checked").EvaluateAllAsync<string[]>("boxes => boxes.map(b => b.value).sort()"));

        var summary = Normalize(await s.Page.Locator("#selection-summary").InnerTextAsync());
        foreach (var source in sources)
            Assert.True(summary.Contains(Normalize(source.Name), StringComparison.Ordinal), $"{step}: #selection-summary does not name '{source.Name}': {summary}");
        Assert.Contains(sources.Count.ToString(CultureInfo.InvariantCulture), await s.Page.Locator("#source-count").InnerTextAsync(), StringComparison.Ordinal);
    }

    /// <summary>The text of #custom-count once the page has checked the feed: waits while it is empty or reads
    /// "Checking this feed…" (the page sends its one HEAD a moment after the last change). Thousands separators are
    /// removed.</summary>
    private static async Task<string> CountLineAsync(PageSession s, int timeoutMs = 20_000)
    {
        var count = s.Page.Locator("#custom-count");
        var text = "";
        var settled = await Dom.EventuallyAsync(async () =>
        {
            text = Dom.PlainNumbers(Normalize(await count.InnerTextAsync()));
            return text.Length > 0 && !text.StartsWith("Checking", StringComparison.Ordinal);
        }, timeoutMs);
        Assert.True(settled, $"#custom-count did not get past checking the feed: it reads '{text}'");
        return text;
    }

    /// <summary>The count line of a filtered feed leads with the sentence for <paramref name="entries"/> (the feed's
    /// X-Entries). Only the leading sentence is asserted; see the class summary.</summary>
    private static void AssertCountLine(string shown, int entries)
    {
        if (entries == 0)
            Assert.StartsWith("This feed is currently empty. Some installers reject an empty feed.", shown, StringComparison.Ordinal);
        else
            Assert.Matches($@"^This feed contains {entries.ToString(CultureInfo.InvariantCulture)} app entr(y|ies)\.(\s|$)", shown);
    }

    private static string Normalize(string text) => Regex.Replace(text, @"\s+", " ").Trim();
}
