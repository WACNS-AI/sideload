using IPAHub.EndToEnd.Infrastructure;
using Microsoft.Playwright;

namespace IPAHub.EndToEnd;

/// <summary>
/// Every public clean URL (src/IPAHub.Host/Web/WebPages.cs, without the id routes) loads cleanly in a real browser:
/// HTTP 200, a title and a &lt;main&gt;, no console or page errors, no failed same-origin requests, no CSP violations,
/// no serious/critical axe-core violations, and a skip link that works from the keyboard. Each page is loaded once.
/// </summary>
[Collection(LiveSiteCollection.Name)]
public sealed class PublicPagesTests(BrowserFixture browser)
{
    public static TheoryData<string> Pages =>
    [
        "/", "/explore", "/games", "/apps", "/emulators", "/utilities", "/sources", "/updates", "/builder",
        "/install", "/status", "/api-docs", "/submit", "/about", "/transparency",
    ];

    [LiveTheory]
    [MemberData(nameof(Pages))]
    public async Task Page_loads_cleanly_and_is_accessible(string path)
    {
        await using var s = await browser.OpenAsync();
        var problems = new List<string>();

        var response = await s.GotoAsync(path);
        if (response.Status != 200) problems.Add($"HTTP {response.Status}, expected 200");
        if (!(response.Headers.TryGetValue("content-type", out var type) && type.StartsWith("text/html", StringComparison.Ordinal)))
            problems.Add($"Content-Type '{type}', expected text/html");

        problems.AddRange(await DocumentProblemsAsync(s));
        // Runtime problems (including CSP violations) are read before axe runs: axe is injected by the test.
        problems.AddRange(await Problems.RuntimeAsync(s));
        problems.AddRange(Problems.Prefixed("accessibility", await s.SeriousAccessibilityViolationsAsync()));
        problems.AddRange(await SkipLinkProblemsAsync(s.Page));

        Problems.AssertNone(path, problems);
    }

    [LiveFact]
    public async Task Unknown_path_answers_404_with_the_site_not_found_page()
    {
        await using var s = await browser.OpenAsync();
        var problems = new List<string>();

        var response = await s.GotoAsync("/e2e-no-such-page");
        if (response.Status != 404) problems.Add($"HTTP {response.Status}, expected 404");
        problems.AddRange(await DocumentProblemsAsync(s));
        var title = await s.Page.TitleAsync();
        if (!title.Contains("not found", StringComparison.OrdinalIgnoreCase)) problems.Add($"title '{title}' does not say not found");
        // Chromium logs the 404 document itself as a console error; anything else is a real problem.
        problems.AddRange(await Problems.RuntimeAsync(s, ignoreConsole: e => e.Contains("status of 404", StringComparison.Ordinal)));
        problems.AddRange(Problems.Prefixed("accessibility", await s.SeriousAccessibilityViolationsAsync()));
        problems.AddRange(await SkipLinkProblemsAsync(s.Page));

        Problems.AssertNone("/e2e-no-such-page", problems);
    }

    internal static async Task<IEnumerable<string>> DocumentProblemsAsync(PageSession s)
    {
        var problems = new List<string>();
        var title = (await s.Page.TitleAsync()).Trim();
        if (title.Length == 0) problems.Add("empty <title>");
        if (await s.Page.Locator("main").CountAsync() != 1) problems.Add("expected exactly one <main>");
        if (await s.Page.Locator("main h1").CountAsync() < 1) problems.Add("no <h1> inside <main>");
        if (await s.Page.GetAttributeAsync("html", "lang") is not { Length: > 0 }) problems.Add("<html> has no lang");
        return problems;
    }

    /// <summary>Tab from a fresh page lands on a visible skip link; Enter moves focus to &lt;main&gt;.</summary>
    internal static async Task<IEnumerable<string>> SkipLinkProblemsAsync(IPage page)
    {
        await page.EvaluateAsync("() => { document.activeElement?.blur(); window.scrollTo(0, 0); }");
        await page.Keyboard.PressAsync("Tab");
        var focused = await page.EvaluateAsync<string>(
            "() => { const a = document.activeElement; return a ? a.tagName + '|' + (a.className || '') + '|' + (a.getAttribute('href') || '') + '|' + a.textContent.trim() : ''; }");
        var parts = focused.Split('|');
        if (parts.Length < 4 || parts[0] != "A" || parts[2] != "#main" || !parts[1].Contains("skip-link", StringComparison.Ordinal))
            return [$"skip link: first Tab focused '{focused}', expected the 'Skip to main content' link"];

        // The link slides in from above the page; with reduced motion that still takes one frame.
        await PageSession.StyleSettlesAsync(page, "() => document.activeElement.getBoundingClientRect().top >= 0");
        var box = await page.Locator(":focus").BoundingBoxAsync();
        var problems = new List<string>();
        if (box is null || box.Width < 2 || box.Height < 2 || box.Y < 0)
            problems.Add("skip link: focused but not visible on screen");

        await page.Keyboard.PressAsync("Enter");
        await page.WaitForFunctionAsync("() => location.hash === '#main'", null, new PageWaitForFunctionOptions { Timeout = 5_000 });
        var active = await page.EvaluateAsync<string>("() => document.activeElement ? document.activeElement.tagName + '#' + document.activeElement.id : ''");
        if (active != "MAIN#main") problems.Add($"skip link: after Enter focus is on '{active}', expected MAIN#main");
        return problems;
    }
}
