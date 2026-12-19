using System.Text.Json;
using IPAHub.EndToEnd.Infrastructure;

namespace IPAHub.EndToEnd;

/// <summary>
/// "No fake results" (AGENTS.md): every number a page shows comes from the API response that page itself received,
/// and an empty catalog renders an honest empty state, not placeholder figures. Works for an empty or a full catalog.
/// </summary>
[Collection(LiveSiteCollection.Name)]
public sealed class CatalogHonestyTests(BrowserFixture browser)
{
    [LiveFact]
    public async Task Home_shows_the_statistics_the_api_returned()
    {
        await using var s = await browser.OpenAsync();
        await s.GotoAsync("/");
        var stats = await s.ApiResponseAsync("/statistics") ?? throw new Xunit.Sdk.XunitException("Home did not load /api/v1/statistics.");

        var tiles = await s.Page.Locator("#stats .stat-value").AllInnerTextsAsync();
        long[] expected = [Long(stats, "applications"), Long(stats, "versions"), Long(stats, "downloadLinks"), Long(stats, "activeSources")];
        Assert.Equal(expected.Select(n => n.ToString(System.Globalization.CultureInfo.InvariantCulture)), tiles.Select(Digits));
        var sub = await s.Page.Locator("#stats .stat-sub").AllInnerTextsAsync();
        Assert.Contains(sub, t => Digits(t) == Long(stats, "totalSources").ToString(System.Globalization.CultureInfo.InvariantCulture));

        var lastPublication = await s.Page.Locator("#last-publication").InnerTextAsync();
        if (stats.GetProperty("lastPublicationAt").ValueKind == JsonValueKind.Null)
            Assert.Contains("has not been published yet", lastPublication, StringComparison.Ordinal);
        else
            Assert.StartsWith("Catalog last published", lastPublication, StringComparison.Ordinal);

        var populated = stats.GetProperty("categories").EnumerateArray().Where(c => Long(c, "appCount") > 0).ToList();
        if (populated.Count == 0)
        {
            Assert.Contains("No categories yet", await s.Page.Locator("#category-list").InnerTextAsync(), StringComparison.Ordinal);
        }
        else
        {
            var counts = await s.Page.Locator("#category-list .category-count").AllInnerTextsAsync();
            Assert.Equal(populated.Select(c => Long(c, "appCount").ToString(System.Globalization.CultureInfo.InvariantCulture)), counts.Select(Digits));
        }

        var updates = await s.ApiResponseAsync("/updates") ?? throw new Xunit.Sdk.XunitException("Home did not load /api/v1/updates.");
        var items = updates.GetProperty("items").GetArrayLength();
        Assert.Equal(items, await s.Page.Locator("#recent .update-row").CountAsync());
        if (items == 0) Assert.Contains("No releases yet", await s.Page.Locator("#recent").InnerTextAsync(), StringComparison.Ordinal);
        Assert.Empty(s.BlockedWrites);
    }

    [LiveTheory]
    // Pages are loaded with no filter set, so an empty list must say the catalog itself is empty (explore.js showEmpty,
    // updates.js): "No apps match these filters" / "No releases in this period" are only for filtered views.
    [InlineData("/explore", "/apps", "#results", ".app-card:not(.skeleton-card)", "Nothing is published yet")]
    [InlineData("/games", "/apps", "#results", ".app-card:not(.skeleton-card)", "No games are published yet")]
    [InlineData("/updates", "/updates", "#feed", ".update-row", "No releases are published yet")]
    public async Task Lists_show_what_the_api_returned_or_an_honest_empty_state(string path, string api, string list, string item, string emptyTitle)
    {
        await using var s = await browser.OpenAsync();
        await s.GotoAsync(path);
        var page = await s.ApiResponseAsync(api) ?? throw new Xunit.Sdk.XunitException($"{path} did not load /api/v1{api}.");
        var count = page.GetProperty("items").GetArrayLength();
        var summary = await s.Page.Locator("#result-summary").InnerTextAsync();

        if (count == 0)
        {
            Assert.Contains(emptyTitle, await s.Page.Locator(list + " .state-box").InnerTextAsync(), StringComparison.Ordinal);
            Assert.StartsWith(emptyTitle, summary, StringComparison.Ordinal);
            Assert.Equal("", Digits(summary));
        }
        else
        {
            Assert.Equal(count, await s.Page.Locator($"{list} {item}").CountAsync());
            Assert.Equal(count.ToString(System.Globalization.CultureInfo.InvariantCulture), Digits(summary));
        }
        Assert.Empty(s.BlockedWrites);
    }

    /// <summary>
    /// /sources has two counts: the rows are the items of the /sources answer, and the total in the summary line is
    /// <c>matching</c> of the /sources/summary answer. Neither is computed in the page.
    /// </summary>
    [LiveFact]
    public async Task Sources_list_shows_the_rows_and_the_total_the_api_returned_or_an_honest_empty_state()
    {
        await using var s = await browser.OpenAsync();
        await s.GotoAsync("/sources");
        var page = await s.ApiResponseAsync("/sources") ?? throw new Xunit.Sdk.XunitException("/sources did not load /api/v1/sources.");
        var count = page.GetProperty("items").GetArrayLength();
        var totals = await s.ApiResponseAsync("/sources/summary");
        var summary = (await s.Page.Locator("#result-summary").InnerTextAsync()).Trim();

        if (count == 0)
        {
            // Unfiltered and empty: the catalog itself has no sources, and no figure is shown for it.
            Assert.Contains("No sources found", await s.Page.Locator("#source-list .state-box").InnerTextAsync(), StringComparison.Ordinal);
            Assert.StartsWith("No sources found", summary, StringComparison.Ordinal);
            Assert.Equal("", Digits(summary));
        }
        else
        {
            Assert.Equal(count, await s.Page.Locator("#source-list .source-card").CountAsync());
            SourcesPage.AssertLoadedSummary(summary, count, totals is { } t ? t.GetProperty("matching").GetInt64() : null);
        }
        Assert.Empty(s.BlockedWrites);
    }

    private static long Long(JsonElement e, string name) => e.GetProperty(name).GetInt64();

    private static string Digits(string text) => new(text.Where(char.IsAsciiDigit).ToArray());
}
