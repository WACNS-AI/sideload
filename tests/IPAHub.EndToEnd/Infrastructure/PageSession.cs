using System.Collections.Concurrent;
using System.Text.Json;
using Deque.AxeCore.Playwright;
using Microsoft.Playwright;

namespace IPAHub.EndToEnd.Infrastructure;

/// <summary>
/// A fresh browser context and page wired for read-only testing:
/// <list type="bullet">
/// <item>every request that is not GET or HEAD is aborted before it leaves the browser and recorded, so a test can
/// never submit a form, sign in or change anything on the live site;</item>
/// <item>console errors, uncaught page errors, failed or 4xx/5xx same-origin requests, CSP violations (via the
/// <c>securitypolicyviolation</c> event) and the JSON bodies of /api/v1 responses are collected for assertions.</item>
/// </list>
/// </summary>
public sealed class PageSession : IAsyncDisposable
{
    private const string CspProbe = """
        (() => {
          window.__e2eCsp = [];
          document.addEventListener('securitypolicyviolation', e => {
            window.__e2eCsp.push(e.violatedDirective + ' blocked ' + (e.blockedURI || '(inline)')
              + ' at ' + (e.sourceFile || '?') + ':' + e.lineNumber);
          });
        })();
        """;

    private readonly ConcurrentQueue<string> _consoleErrors = new();
    private readonly ConcurrentQueue<string> _pageErrors = new();
    private readonly ConcurrentQueue<string> _failedRequests = new();
    private readonly ConcurrentQueue<string> _blockedWrites = new();
    private readonly ConcurrentQueue<Task<(string Url, string Body)>> _apiBodies = new();

    private PageSession(IBrowserContext context, IPage page)
    {
        Context = context;
        Page = page;
    }

    public IBrowserContext Context { get; }
    public IPage Page { get; }

    /// <summary>Requests that were not GET/HEAD and were stopped by the guard. Must always be empty.</summary>
    public IReadOnlyCollection<string> BlockedWrites => _blockedWrites;
    public IReadOnlyCollection<string> ConsoleErrors => _consoleErrors;
    public IReadOnlyCollection<string> PageErrors => _pageErrors;
    /// <summary>Same-origin sub-requests that failed at the network level or answered 4xx/5xx (navigations excluded:
    /// tests assert the document status themselves).</summary>
    public IReadOnlyCollection<string> FailedRequests => _failedRequests;

    internal static async Task<PageSession> OpenAsync(IBrowser browser, ColorScheme colorScheme)
    {
        var context = await browser.NewContextAsync(new BrowserNewContextOptions
        {
            BaseURL = LiveSite.BaseUrl!.ToString(),
            ColorScheme = colorScheme,
            Locale = "en-US",
            ViewportSize = new ViewportSize { Width = 1280, Height = 900 },
        });
        context.SetDefaultTimeout(20_000);
        context.SetDefaultNavigationTimeout(30_000);
        await context.AddInitScriptAsync(CspProbe);
        var page = await context.NewPageAsync();
        var session = new PageSession(context, page);
        await context.RouteAsync("**/*", session.GuardAsync);
        page.Console += (_, msg) =>
        {
            if (msg.Type == "error") session._consoleErrors.Enqueue(msg.Text + Location(msg.Location));
        };
        page.PageError += (_, error) => session._pageErrors.Enqueue(error);
        page.RequestFailed += (_, req) =>
        {
            // ERR_ABORTED is the page cancelling its own request (an AbortController on a superseded search, or a
            // navigation): not a server failure. Requests stopped by the guard are reported as BlockedWrites.
            var failure = req.Failure ?? "";
            if (!LiveSite.IsSameOrigin(req.Url) || failure.Contains("ERR_ABORTED", StringComparison.Ordinal)
                || failure.Contains("ERR_BLOCKED_BY_CLIENT", StringComparison.Ordinal)) return;
            session._failedRequests.Enqueue($"{req.Method} {req.Url} failed: {failure}");
        };
        page.Response += (_, resp) =>
        {
            if (!LiveSite.IsSameOrigin(resp.Url)) return;
            if (resp.Status >= 400 && !resp.Request.IsNavigationRequest)
                session._failedRequests.Enqueue($"{resp.Request.Method} {resp.Url} -> {resp.Status}");
            if (resp.Status == 200 && resp.Url.Contains("/api/v1/", StringComparison.Ordinal))
                session._apiBodies.Enqueue(ReadBodyAsync(resp));
        };
        return session;
    }

    private async Task GuardAsync(IRoute route)
    {
        var method = route.Request.Method;
        if (method is "GET" or "HEAD")
        {
            await route.ContinueAsync();
            return;
        }
        _blockedWrites.Enqueue($"{method} {route.Request.Url}");
        await route.AbortAsync("blockedbyclient");
    }

    private static async Task<(string Url, string Body)> ReadBodyAsync(IResponse resp)
    {
        try { return (resp.Url, await resp.TextAsync()); }
        catch (PlaywrightException) { return (resp.Url, ""); } // body gone after a navigation
    }

    private static string Location(string? location) => string.IsNullOrEmpty(location) ? "" : " (" + location + ")";

    /// <summary>Navigates and waits until the network is idle and no element in the page is still aria-busy.</summary>
    public async Task<IResponse> GotoAsync(string path)
    {
        var response = await Page.GotoAsync(path, new PageGotoOptions { WaitUntil = WaitUntilState.NetworkIdle })
            ?? throw new InvalidOperationException($"No response for {path}.");
        await SettleAsync();
        return response;
    }

    /// <summary>Waits for the page's own scripts to finish rendering: no [aria-busy="true"] left and the network idle.</summary>
    public async Task SettleAsync()
    {
        await Page.WaitForLoadStateAsync(LoadState.NetworkIdle);
        await Page.WaitForFunctionAsync("() => !document.querySelector('[aria-busy=\"true\"]')", null,
            new PageWaitForFunctionOptions { Timeout = 15_000 });
    }

    /// <summary>CSP violations reported by the page since it loaded.</summary>
    public async Task<IReadOnlyList<string>> CspViolationsAsync() =>
        await Page.EvaluateAsync<string[]>("() => window.__e2eCsp || []");

    /// <summary>The most recent 200 JSON body the page received from an /api/v1 path (path relative to /api/v1, no query).</summary>
    public async Task<JsonElement?> ApiResponseAsync(string apiPath)
    {
        JsonElement? found = null;
        foreach (var task in _apiBodies)
        {
            var (url, body) = await task;
            var path = new Uri(url).AbsolutePath;
            if (!string.Equals(path, "/api/v1" + apiPath, StringComparison.Ordinal) || body.Length == 0) continue;
            found = JsonDocument.Parse(body).RootElement.Clone();
        }
        return found;
    }

    /// <summary>axe-core violations of serious or critical impact on the current page, one line per affected node.</summary>
    public async Task<IReadOnlyList<string>> SeriousAccessibilityViolationsAsync()
    {
        var result = await Page.RunAxe();
        return result.Violations
            .Where(v => v.Impact is "serious" or "critical")
            .SelectMany(v => v.Nodes.Select(n => $"[{v.Impact}] {v.Id}: {v.Help} at {n.Target} ({Truncate(n.Html)})"))
            .ToList();
    }

    private static string Truncate(string? s) => s is null ? "" : s.Length <= 160 ? s : s[..160] + "…";

    public async ValueTask DisposeAsync() => await Context.DisposeAsync();
}
