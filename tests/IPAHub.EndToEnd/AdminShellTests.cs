using IPAHub.EndToEnd.Infrastructure;

namespace IPAHub.EndToEnd;

/// <summary>The admin UI signed out: the sign-in form renders and no admin navigation is shown. The form is never
/// filled in or submitted (the read-only guard would abort the POST anyway).</summary>
[Collection(LiveSiteCollection.Name)]
public sealed class AdminShellTests(BrowserFixture browser)
{
    [LiveFact]
    public async Task Admin_login_renders_and_navigation_is_hidden_when_signed_out()
    {
        await using var s = await browser.OpenAsync();
        var response = await s.GotoAsync("/admin");
        Assert.Equal(200, response.Status);
        Assert.EndsWith("/admin/index.html", s.Page.Url, StringComparison.Ordinal);

        var form = s.Page.Locator("form.ih-login");
        await form.WaitForAsync();
        Assert.Equal("Sign in to Sideload admin", (await form.Locator("h1").InnerTextAsync()).Trim());
        Assert.Equal(1, await s.Page.GetByLabel("User name").CountAsync());
        Assert.Equal(1, await s.Page.GetByLabel("Password", new() { Exact = true }).CountAsync());
        Assert.Equal("password", await s.Page.GetByLabel("Password", new() { Exact = true }).GetAttributeAsync("type"));

        Assert.False(await s.Page.Locator("#ih-sidebar").IsVisibleAsync(), "admin sidebar is visible while signed out");
        Assert.Equal(0, await s.Page.Locator("#ih-nav a").CountAsync());
        Assert.False(await s.Page.Locator("#ih-page").IsVisibleAsync(), "admin page content is visible while signed out");
        Assert.Equal("", (await s.Page.Locator("#ih-user").InnerTextAsync()).Trim());

        // Signed out, GET /api/v1/auth/me answers 401 by design: that is how the page knows to show the sign-in form.
        static bool AuthProbe(string e) => e.Contains("/api/v1/auth/me", StringComparison.Ordinal) && e.Contains("401", StringComparison.Ordinal);
        var problems = await Problems.RuntimeAsync(s, ignoreConsole: e => e.Contains("status of 401", StringComparison.Ordinal), ignoreRequest: AuthProbe);
        problems.AddRange(await PublicPagesTests.DocumentProblemsAsync(s));
        problems.AddRange(Problems.Prefixed("accessibility", await s.SeriousAccessibilityViolationsAsync()));
        Problems.AssertNone("/admin", problems);
    }
}
