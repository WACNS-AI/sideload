using System.Collections.Specialized;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Playwright;

namespace IPAHub.EndToEnd.Infrastructure;

/// <summary>Small helpers for reading a page: URL state, history, digits, polling.</summary>
public static class Dom
{
    /// <summary>
    /// Presses Escape in the open dialog and waits until it has closed. Bootstrap handles the key on the dialog and
    /// ignores it until the dialog has finished opening, which is also when it moves focus into the dialog. So the key
    /// is sent once focus is inside: pressed straight after the click that opens the dialog, it was now and then lost
    /// and the dialog stayed open.
    /// </summary>
    public static async Task CloseDialogWithEscapeAsync(IPage page)
    {
        await page.WaitForFunctionAsync(
            "() => { const m = document.querySelector('.modal.show'); return !!m && m.contains(document.activeElement); }",
            null, new PageWaitForFunctionOptions { Timeout = 5_000 });
        await page.Keyboard.PressAsync("Escape");
        await Assertions.Expect(page.Locator(".modal.show")).ToHaveCountAsync(0);
    }

    public static string Digits(string text) => new(text.Where(char.IsAsciiDigit).ToArray());

    /// <summary>Removes thousands separators between digits ("1,234" → "1234"), so a formatted count compares as a number.</summary>
    public static string PlainNumbers(string text) => Regex.Replace(text, @"(?<=\d)[,.\u00a0\u202f](?=\d{3}(\D|$))", "");

    /// <summary>The decoded query parameters of a URL (a missing parameter reads as null).</summary>
    public static NameValueCollection Query(string url) => System.Web.HttpUtility.ParseQueryString(new Uri(url).Query);

    public static NameValueCollection Query(Uri url) => System.Web.HttpUtility.ParseQueryString(url.Query);

    /// <summary>A query parameter of the page's current URL, "" when absent.</summary>
    public static string Param(IPage page, string name) => Query(page.Url)[name] ?? "";

    public static string PathAndQuery(string url) => new Uri(url).PathAndQuery;

    public static Task<int> HistoryLengthAsync(IPage page) => page.EvaluateAsync<int>("() => window.history.length");

    public static Task<double> ScrollYAsync(IPage page) => page.EvaluateAsync<double>("() => window.scrollY");

    /// <summary>Polls <paramref name="condition"/> until it holds or the time is up. Returns whether it held.</summary>
    public static async Task<bool> EventuallyAsync(Func<Task<bool>> condition, int timeoutMs = 6_000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (true)
        {
            if (await condition()) return true;
            if (Environment.TickCount64 >= deadline) return false;
            await Task.Delay(100);
        }
    }

    /// <summary>Waits until the address bar's query satisfies <paramref name="predicate"/>; fails naming what was expected.</summary>
    public static async Task WaitForQueryAsync(IPage page, Func<NameValueCollection, bool> predicate, string expectation)
    {
        var ok = await EventuallyAsync(() => Task.FromResult(predicate(Query(page.Url))));
        Assert.True(ok, $"Expected {expectation}; the address bar shows {PathAndQuery(page.Url)}");
    }

    /// <summary>Focuses a checkbox and presses Space: a real user action that works however the box is styled.</summary>
    public static async Task ToggleWithKeyboardAsync(ILocator checkbox)
    {
        await checkbox.FocusAsync();
        await checkbox.PressAsync("Space");
    }

    /// <summary>The trimmed text of the element the page has focus on, with its tag and id, for failure messages.</summary>
    public static Task<string> ActiveElementAsync(IPage page) => page.EvaluateAsync<string>("""
        () => {
          const a = document.activeElement;
          if (!a) return '(nothing)';
          return a.tagName.toLowerCase() + (a.id ? '#' + a.id : '') + ' "' + (a.textContent || a.value || '').trim().slice(0, 60) + '"';
        }
        """);
}

/// <summary>The filter state of /sources as its URL carries it (contract section 2); "" means not set.</summary>
public sealed record SourceFilters(string Q = "", string Status = "", string Trust = "", string Category = "", string Sort = "")
{
    public bool AnyFilter => Q.Length > 0 || Status.Length > 0 || Trust.Length > 0 || Category.Length > 0;

    public bool Matches(NameValueCollection query) =>
        (query["q"] ?? "") == Q && (query["status"] ?? "") == Status && (query["trust"] ?? "") == Trust
        && (query["category"] ?? "") == Category && (query["sort"] ?? "") == Sort;

    public override string ToString() => $"q='{Q}' status='{Status}' trust='{Trust}' category='{Category}' sort='{Sort}'";
}

/// <summary>The stable hooks of /sources (contract section 6) and the assertions several test classes share.</summary>
public static class SourcesPage
{
    public const string Rows = "#source-list article.source-card[data-source-id]";
    public const string EmptyUnfiltered = "No sources found";
    public const string EmptyFiltered = "No sources match these filters";

    public static readonly string[] Statuses = ["Active", "Degraded", "Offline"];
    public static readonly string[] Trusts = ["PublisherVerified", "CommunityReviewed", "Unreviewed"];
    public static readonly string[] CategorySlugs = ["games", "apps", "emulators", "utilities", "developer-tools", "unknown"];
    /// <summary>Sort values the page may send: "Name" is the API's default and the page leaves it out.</summary>
    public static readonly string[] Sorts = ["Name", "AppsDesc", "AppsAsc", "ChangedDesc"];

    public static async Task<string[]> RowIdsAsync(PageSession s) =>
        await s.Page.Locator(Rows).EvaluateAllAsync<string[]>("rows => rows.map(r => r.getAttribute('data-source-id'))");

    public static async Task<string> SummaryAsync(PageSession s) => (await s.Page.Locator("#result-summary").InnerTextAsync()).Trim();

    public static ILocator Chip(PageSession s, string status) => s.Page.Locator($"#status-chips button.chip[data-status=\"{status}\"]");

    public static string[] Ids(JsonElement page) =>
        page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetInt64().ToString(CultureInfo.InvariantCulture)).ToArray();

    /// <summary>Opens the collapsible filter panel when it is collapsed (phones), so its selects can be used.</summary>
    public static async Task OpenFiltersAsync(PageSession s)
    {
        var toggle = s.Page.Locator("button.filter-toggle[aria-controls=filters-panel]");
        if (await s.Page.Locator("#s-trust").IsVisibleAsync() || !await toggle.IsVisibleAsync()) return;
        await toggle.ClickAsync();
        await Assertions.Expect(s.Page.Locator("#s-trust")).ToBeVisibleAsync();
    }

    /// <summary>"Showing {loaded} of {matching} sources." ("source" when matching is 1); without a total,
    /// "Showing {loaded} sources." optionally followed by " More available.".</summary>
    public static void AssertLoadedSummary(string summary, int loaded, long? matching)
    {
        var text = Dom.PlainNumbers(summary.Trim());
        if (matching is { } m)
            Assert.Equal($"Showing {loaded} of {m} {(m == 1 ? "source" : "sources")}.", text);
        else
            Assert.Matches($@"^Showing {loaded} sources?\.( More available\.)?$", text);
    }

    /// <summary>
    /// The list shows exactly the items of <paramref name="answer"/> (a first page), in order; or, when that answer is
    /// empty, the honest empty state: "No sources match these filters" for a filtered view, "No sources found" when the
    /// catalog itself has none, each with the same sentence in the summary line and no figure.
    /// </summary>
    public static async Task AssertShowsAsync(PageSession s, JsonElement answer, bool filtered, string step)
    {
        var ids = Ids(answer);
        var summary = await SummaryAsync(s);
        if (ids.Length == 0)
        {
            var title = filtered ? EmptyFiltered : EmptyUnfiltered;
            Assert.Equal(0, await s.Page.Locator(Rows).CountAsync());
            Assert.Contains(title, await s.Page.Locator("#source-list .state-box").InnerTextAsync(), StringComparison.Ordinal);
            Assert.True(summary == title + ".", $"{step}: the summary reads '{summary}', expected '{title}.'");
            return;
        }
        var rows = await RowIdsAsync(s);
        Assert.True(ids.SequenceEqual(rows), $"{step}: rows [{string.Join(',', rows)}] are not the items of the API answer [{string.Join(',', ids)}]");
        Assert.StartsWith("Showing " + ids.Length.ToString(CultureInfo.InvariantCulture) + " ", Dom.PlainNumbers(summary), StringComparison.Ordinal);
    }

    /// <summary>Every filter value the page sent to the API is spelled the way the API accepts it (never a 400).</summary>
    public static void AssertCanonicalRequest(Uri request)
    {
        var q = Dom.Query(request);
        void OneOf(string name, string[] allowed)
        {
            var value = q[name];
            Assert.True(string.IsNullOrEmpty(value) || allowed.Contains(value, StringComparer.Ordinal),
                $"The page sent {name}={value} to the API ({request.PathAndQuery}); the API accepts {string.Join(", ", allowed)}");
        }
        OneOf("status", Statuses);
        OneOf("trust", Trusts);
        OneOf("category", CategorySlugs);
        OneOf("sort", Sorts);
        Assert.True((q["q"] ?? "").Length <= 100, $"The page sent a search text of {(q["q"] ?? "").Length} characters ({request.AbsolutePath}); the API accepts 100");
    }
}

/// <summary>Read-only lookups in the live catalog by the test itself (never through the page).</summary>
public static class LiveData
{
    public sealed record LiveSource(long Id, string Name, int? PublishedApps, int EntryCount);

    /// <summary>The first sources of the directory, by name. Empty when the catalog has no public source.</summary>
    public static async Task<IReadOnlyList<LiveSource>> SourcesAsync(PageSession s, int limit = 50)
    {
        var answer = await s.ApiGetAsync("/sources?limit=" + limit.ToString(CultureInfo.InvariantCulture));
        return answer.Body.GetProperty("items").EnumerateArray().Select(i => new LiveSource(
            i.GetProperty("id").GetInt64(),
            i.GetProperty("name").GetString() ?? "",
            i.TryGetProperty("publishedAppCount", out var n) && n.ValueKind == JsonValueKind.Number ? n.GetInt32() : null,
            i.GetProperty("entryCount").GetInt32())).ToList();
    }

    /// <summary>A source that lists published apps (so its feed has entries), else any source, else null.</summary>
    public static async Task<LiveSource?> SourceWithAppsAsync(PageSession s)
    {
        var sources = await SourcesAsync(s);
        return sources.FirstOrDefault(x => x.PublishedApps > 0) ?? sources.FirstOrDefault(x => x.PublishedApps is null && x.EntryCount > 0)
            ?? (sources.Count > 0 ? sources[0] : null);
    }

    /// <summary>On a catalog without sources there is nothing to open: the directory must say so honestly.</summary>
    public static async Task AssertEmptyDirectoryAsync(PageSession s)
    {
        await s.GotoAsync("/sources");
        Assert.Equal(0, await s.Page.Locator(SourcesPage.Rows).CountAsync());
        Assert.Contains(SourcesPage.EmptyUnfiltered, await s.Page.Locator("#source-list .state-box").InnerTextAsync(), StringComparison.Ordinal);
        Assert.Equal(SourcesPage.EmptyUnfiltered + ".", await SourcesPage.SummaryAsync(s));
        Assert.Empty(s.BlockedWrites);
    }
}
