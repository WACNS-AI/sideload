using IPAHub.EndToEnd.Infrastructure;
using Microsoft.Playwright;

namespace IPAHub.EndToEnd;

/// <summary>
/// Phone layout of dialogs (docs/testing/mobile-audit-findings.md): at 360x640 with mobile emulation, every footer
/// button of a dialog is on screen and clickable, also while an on-screen keyboard is open. The keyboard is simulated
/// two ways while the Reason box (or the last text field) has focus:
/// <list type="bullet">
/// <item>overlay, as iOS Safari: the page keeps its size and only window.visualViewport shrinks to 55 % (a stand-in
/// visualViewport is installed before the page's scripts run);</item>
/// <item>resize, as Chrome on Android with interactive-widget=resizes-content: the viewport itself shrinks to 55 %.</item>
/// </list>
/// Runs only against a local dev server (SIDELOAD_E2E_BASE_URL on localhost); the admin dialogs also need
/// SIDELOAD_E2E_ADMIN_PASSWORD (and SIDELOAD_E2E_ADMIN_USER, default "owner") of a test account. Requests other than
/// GET/HEAD are aborted except the sign-in itself, and no dialog is ever submitted.
/// </summary>
[Collection(LiveSiteCollection.Name)]
public sealed class PhoneLayoutTests(BrowserFixture browser)
{
    private const int Width = 360;
    private const int Height = 640;
    private const int KeyboardHeight = Height * 55 / 100;

    private const string FakeVisualViewport = """
        (() => {
          const real = window.visualViewport, target = new EventTarget();
          let height = null;
          const fake = new Proxy(target, { get(o, k) {
            if (k === 'height') return height ?? (real ? real.height : innerHeight);
            if (k === 'width') return real ? real.width : innerWidth;
            if (k === 'offsetTop' || k === 'offsetLeft' || k === 'pageTop' || k === 'pageLeft') return 0;
            if (k === 'scale') return 1;
            const v = Reflect.get(o, k);
            return typeof v === 'function' ? v.bind(o) : v;
          } });
          Object.defineProperty(window, 'visualViewport', { get: () => fake, configurable: true });
          window.__e2eKeyboard = h => { height = h; target.dispatchEvent(new Event('resize')); };
        })();
        """;

    /// <summary>Footer buttons of the open dialog that are not fully inside the visible height or are covered.</summary>
    private const string HiddenFooterButtons = """
        visibleHeight => {
          const dialog = [...document.querySelectorAll('.modal.show .modal-dialog')].pop();
          if (!dialog) return ['no open dialog'];
          const buttons = [...dialog.querySelectorAll('.modal-footer button')].filter(b => b.offsetParent);
          if (!buttons.length) return ['dialog has no footer buttons'];
          const width = document.documentElement.clientWidth;
          return buttons.filter(b => {
            const r = b.getBoundingClientRect();
            if (r.top < 0 || r.bottom > visibleHeight + 1 || r.left < 0 || r.right > width + 1) return true;
            const before = b.style.pointerEvents;
            b.style.pointerEvents = 'auto'; // a disabled .btn has pointer-events: none
            const hit = document.elementFromPoint(r.left + r.width / 2, r.top + r.height / 2);
            b.style.pointerEvents = before;
            return !hit || !(hit === b || b.contains(hit));
          }).map(b => `"${b.textContent.trim()}" at ${Math.round(b.getBoundingClientRect().top)}-${Math.round(b.getBoundingClientRect().bottom)} (visible height ${visibleHeight})`);
        }
        """;

    private const string FocusReasonField = """
        () => {
          const dialog = [...document.querySelectorAll('.modal.show .modal-dialog')].pop();
          const fields = [...dialog.querySelectorAll('textarea, input[type=text], input[type=url], input[type=email], input:not([type])')]
            .filter(e => e.offsetParent && !e.readOnly);
          const label = e => (dialog.querySelector(`label[for="${e.id}"]`) || {}).textContent || '';
          const field = fields.find(e => /reason/i.test(e.name || '') || /reason/i.test(label(e))) || fields[fields.length - 1];
          if (!field) return false;
          field.focus();
          return true;
        }
        """;

    public static bool LocalServer => LiveSite.BaseUrl is { IsLoopback: true };
    private static string? AdminPassword => Environment.GetEnvironmentVariable("SIDELOAD_E2E_ADMIN_PASSWORD");
    private static string AdminUser => Environment.GetEnvironmentVariable("SIDELOAD_E2E_ADMIN_USER") is { Length: > 0 } u ? u : "owner";

    [LocalServerFact]
    public async Task Report_dialog_keeps_its_buttons_on_screen_on_a_phone()
    {
        var (context, page) = await OpenPhoneAsync();
        await using var _ = context;
        await page.GotoAsync("/explore", new() { WaitUntil = WaitUntilState.NetworkIdle });
        // Links are absolute (http://host/app/12). The dev server needs at least one published app to report from.
        var app = page.Locator("main a[href*='/app/']").First;
        Assert.True(await app.CountAsync() > 0, "no published app on /explore: seed the dev server with at least one app");
        var href = await app.GetAttributeAsync("href");
        await page.GotoAsync(href!, new() { WaitUntil = WaitUntilState.NetworkIdle });
        var pageWidth = await page.EvaluateAsync<int>("() => document.scrollingElement.scrollWidth");
        Assert.True(pageWidth <= Width, $"the app page is {pageWidth} px wide on a {Width} px screen");

        var problems = await CheckDialogAsync(page, "app page: Report a problem",
            () => page.GetByRole(AriaRole.Button, new() { Name = "Report a problem", Exact = true }).ClickAsync());
        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    [AdminLocalServerFact]
    public async Task Admin_dialogs_keep_their_buttons_on_screen_on_a_phone()
    {
        var (context, page) = await OpenPhoneAsync();
        await using var _ = context;
        await page.GotoAsync("/admin/index.html", new() { WaitUntil = WaitUntilState.NetworkIdle });
        await page.GetByLabel("User name").FillAsync(AdminUser);
        await page.GetByLabel("Password", new() { Exact = true }).FillAsync(AdminPassword!);
        await page.Locator("form.ih-login button[type=submit]").ClickAsync();
        await page.Locator("#ih-nav a").First.WaitForAsync(new() { State = WaitForSelectorState.Attached });

        var problems = new List<string>();
        foreach (var (path, button) in new[]
                 {
                     ("/admin/sources.html", "Add source"),
                     ("/admin/users.html", "Create user"),
                     ("/admin/users.html", "Create API key"),
                     ("/admin/notifications.html", "Add channel"),
                     ("/admin/proxies.html", "Add proxies"),
                     ("/admin/telegram.html", "Add channel"),
                     ("/admin/publications.html", "Generate now"),
                 })
        {
            await page.GotoAsync(path, new() { WaitUntil = WaitUntilState.NetworkIdle });
            problems.AddRange(await CheckDialogAsync(page, $"{path}: {button}",
                () => page.GetByRole(AriaRole.Button, new() { Name = button, Exact = true }).ClickAsync()));
        }

        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    private async Task<(IBrowserContext Context, IPage Page)> OpenPhoneAsync()
    {
        var context = await browser.Browser.NewContextAsync(new BrowserNewContextOptions
        {
            BaseURL = LiveSite.BaseUrl!.ToString(),
            ViewportSize = new ViewportSize { Width = Width, Height = Height },
            IsMobile = true,
            HasTouch = true,
            DeviceScaleFactor = 2,
            Locale = "en-US",
        });
        context.SetDefaultTimeout(20_000);
        await context.AddInitScriptAsync(FakeVisualViewport);
        // Read-only apart from signing in: nothing a dialog could send reaches the server.
        await context.RouteAsync("**/*", route =>
            route.Request.Method is "GET" or "HEAD" || new Uri(route.Request.Url).AbsolutePath == "/api/v1/auth/login"
                ? route.ContinueAsync()
                : route.AbortAsync("blockedbyclient"));
        return (context, await context.NewPageAsync());
    }

    /// <summary>Opens a dialog and checks its footer as shown, with an overlaying keyboard and with a resizing keyboard.</summary>
    private static async Task<List<string>> CheckDialogAsync(IPage page, string name, Func<Task> open)
    {
        var problems = new List<string>();
        await open();
        var dialog = page.Locator(".modal.show .modal-dialog").Last;
        await dialog.WaitForAsync();
        await page.WaitForTimeoutAsync(400); // the fade-in transition

        problems.AddRange((await page.EvaluateAsync<string[]>(HiddenFooterButtons, Height)).Select(p => $"{name}, as opened: {p}"));
        foreach (var button in await dialog.Locator(".modal-footer button:enabled").AllAsync())
            await button.ClickAsync(new LocatorClickOptions { Trial = true, Timeout = 3_000 });

        if (await page.EvaluateAsync<bool>(FocusReasonField))
        {
            await page.EvaluateAsync("h => window.__e2eKeyboard(h)", KeyboardHeight);
            await page.WaitForTimeoutAsync(300);
            problems.AddRange((await page.EvaluateAsync<string[]>(HiddenFooterButtons, KeyboardHeight)).Select(p => $"{name}, keyboard over the page: {p}"));
            await page.EvaluateAsync("() => window.__e2eKeyboard(null)");

            await page.SetViewportSizeAsync(Width, KeyboardHeight);
            await page.WaitForTimeoutAsync(300);
            problems.AddRange((await page.EvaluateAsync<string[]>(HiddenFooterButtons, KeyboardHeight)).Select(p => $"{name}, page resized by the keyboard: {p}"));
            foreach (var button in await dialog.Locator(".modal-footer button:enabled").AllAsync())
                await button.ClickAsync(new LocatorClickOptions { Trial = true, Timeout = 3_000 });
            await page.SetViewportSizeAsync(Width, Height);
        }

        await dialog.Locator("[data-bs-dismiss=modal]").Last.ClickAsync();
        await dialog.WaitForAsync(new() { State = WaitForSelectorState.Hidden });
        return problems;
    }
}

/// <summary>A fact that runs only against a dev server on this machine (SIDELOAD_E2E_BASE_URL on localhost).</summary>
public sealed class LocalServerFactAttribute : FactAttribute
{
    public LocalServerFactAttribute()
    {
        if (!PhoneLayoutTests.LocalServer) Skip = LiveSite.BaseUrlVariable + " does not point at a local dev server.";
    }
}

/// <summary>A local-server fact that also needs a test admin account (SIDELOAD_E2E_ADMIN_PASSWORD).</summary>
public sealed class AdminLocalServerFactAttribute : FactAttribute
{
    public AdminLocalServerFactAttribute()
    {
        if (!PhoneLayoutTests.LocalServer) Skip = LiveSite.BaseUrlVariable + " does not point at a local dev server.";
        else if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SIDELOAD_E2E_ADMIN_PASSWORD")))
            Skip = "SIDELOAD_E2E_ADMIN_PASSWORD is not set.";
    }
}
