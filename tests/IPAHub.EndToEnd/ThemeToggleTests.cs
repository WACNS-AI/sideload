using IPAHub.EndToEnd.Infrastructure;
using Microsoft.Playwright;

namespace IPAHub.EndToEnd;

/// <summary>The header theme toggle cycles system → light → dark and the choice persists across reloads and pages
/// (localStorage "ih-theme", applied before first paint by theme-init.js). Purely client-side: nothing is sent.</summary>
[Collection(LiveSiteCollection.Name)]
public sealed class ThemeToggleTests(BrowserFixture browser)
{
    [LiveFact]
    public async Task Theme_toggle_switches_and_persists()
    {
        await using var s = await browser.OpenAsync(ColorScheme.Light);
        await s.GotoAsync("/");
        var toggle = s.Page.Locator("header .theme-toggle");

        Assert.Equal("system", await Pref(s.Page));
        Assert.Equal("light", await s.Page.GetAttributeAsync("html", "data-bs-theme"));
        var initialLabel = await toggle.GetAttributeAsync("aria-label");
        Assert.Contains("system", initialLabel ?? "", StringComparison.Ordinal);

        await toggle.ClickAsync();
        Assert.Equal("light", await Pref(s.Page));
        Assert.Equal("light", await s.Page.GetAttributeAsync("html", "data-theme"));

        await toggle.ClickAsync();
        Assert.Equal("dark", await Pref(s.Page));
        Assert.Equal("dark", await s.Page.GetAttributeAsync("html", "data-theme"));
        Assert.Equal("dark", await s.Page.GetAttributeAsync("html", "data-bs-theme"));
        Assert.Equal("dark", await s.Page.EvaluateAsync<string>("() => localStorage.getItem('ih-theme')"));
        Assert.StartsWith("Theme: dark", await toggle.GetAttributeAsync("aria-label") ?? "", StringComparison.Ordinal);
        var darkBackground = await BodyBackground(s.Page);

        // Persists across a reload and onto another page, applied before the page scripts run.
        await s.Page.ReloadAsync(new PageReloadOptions { WaitUntil = WaitUntilState.NetworkIdle });
        Assert.Equal("dark", await Pref(s.Page));
        Assert.Equal("dark", await s.Page.GetAttributeAsync("html", "data-bs-theme"));
        await s.GotoAsync("/about");
        Assert.Equal("dark", await Pref(s.Page));
        Assert.StartsWith("Theme: dark", await s.Page.Locator("header .theme-toggle").GetAttributeAsync("aria-label") ?? "", StringComparison.Ordinal);

        // Back to system: follows the (light) device preference again, and the colours really changed.
        await s.Page.Locator("header .theme-toggle").ClickAsync();
        Assert.Equal("system", await Pref(s.Page));
        Assert.Equal("light", await s.Page.GetAttributeAsync("html", "data-bs-theme"));
        await PageSession.StyleSettlesAsync(s.Page,
            $"() => getComputedStyle(document.body).backgroundColor !== '{darkBackground}'");
        Assert.NotEqual(darkBackground, await BodyBackground(s.Page));

        Problems.AssertNone("theme toggle", await Problems.RuntimeAsync(s));
    }

    private static async Task<string> Pref(IPage page) => await page.GetAttributeAsync("html", "data-theme-pref") ?? "";

    private static Task<string> BodyBackground(IPage page) =>
        page.EvaluateAsync<string>("() => getComputedStyle(document.body).backgroundColor");
}
