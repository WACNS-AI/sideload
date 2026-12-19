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
/// <item>console errors, uncaught page errors, unhandled promise rejections, failed or 4xx/5xx same-origin requests,
/// CSP violations (via the <c>securitypolicyviolation</c> event), every same-origin request and the JSON bodies of
/// /api/v1 responses are collected for assertions;</item>
/// <item>/custom feeds are answered by a stub unless the session was opened with <see cref="SessionOptions.RealFeeds"/>
/// (the endpoint allows 30 requests a minute per network, and each page-side feed check is one HEAD); real feed
/// requests draw from <see cref="FeedBudget"/>;</item>
/// <item>chosen GET /api/v1 paths can be answered with fixture JSON (<see cref="StubApiAsync(Func{Uri, StubAnswer})"/>).
/// Stubs only ever answer GET (and HEAD for feeds): a write still reaches the guard and is aborted.</item>
/// </list>
/// </summary>
public sealed class PageSession : IAsyncDisposable
{
    private const string Probes = """
        (() => {
          window.__e2eCsp = [];
          window.__e2eRejections = [];
          document.addEventListener('securitypolicyviolation', e => {
            window.__e2eCsp.push(e.violatedDirective + ' blocked ' + (e.blockedURI || '(inline)')
              + ' at ' + (e.sourceFile || '?') + ':' + e.lineNumber);
          });
          window.addEventListener('unhandledrejection', e => {
            const r = e.reason;
            window.__e2eRejections.push(r && r.message ? (r.name || 'Error') + ': ' + r.message : String(r));
          });
        })();
        """;

    private const string OverflowProbe = """
        () => {
          const d = document.documentElement;
          if (d.scrollWidth <= d.clientWidth) return null;
          const over = el => {
            const r = el.getBoundingClientRect();
            return r.width > 0 && r.height > 0 && r.right > d.clientWidth + 0.5;
          };
          const name = el => el.tagName.toLowerCase() + (el.id ? '#' + el.id : '')
            + (typeof el.className === 'string' && el.className.trim() ? '.' + el.className.trim().split(/\s+/).join('.') : '');
          const offenders = [];
          for (const el of document.body.querySelectorAll('*')) {
            if (!over(el) || Array.from(el.children).some(over)) continue;
            offenders.push(name(el) + ' (right edge ' + Math.round(el.getBoundingClientRect().right) + ')');
            if (offenders.length >= 6) break;
          }
          return 'scrollWidth ' + d.scrollWidth + ' > clientWidth ' + d.clientWidth
            + (offenders.length ? '; reaching past the edge: ' + offenders.join(', ') : '');
        }
        """;

    private readonly ConcurrentQueue<string> _consoleErrors = new();
    private readonly ConcurrentQueue<string> _pageErrors = new();
    private readonly ConcurrentQueue<string> _failedRequests = new();
    private readonly ConcurrentQueue<string> _abortedRequests = new();
    private readonly ConcurrentQueue<string> _blockedWrites = new();
    private readonly ConcurrentQueue<string> _refusedFeedRequests = new();
    private readonly ConcurrentQueue<SeenRequest> _requests = new();
    private readonly ConcurrentQueue<Task<(string Url, string Body)>> _apiBodies = new();
    private readonly ConcurrentDictionary<IRequest, byte> _inFlight = new();
    private long _lastActivity = Environment.TickCount64;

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
    /// tests assert the document status themselves). A stubbed 4xx/5xx answer is listed here too.</summary>
    public IReadOnlyCollection<string> FailedRequests => _failedRequests;
    /// <summary>Same-origin requests the page itself cancelled (an AbortController, or a navigation), as "METHOD url".</summary>
    public IReadOnlyCollection<string> AbortedRequests => _abortedRequests;
    /// <summary>Real /custom requests the session refused because <see cref="FeedBudget"/> was used up. Must be empty.</summary>
    public IReadOnlyCollection<string> RefusedFeedRequests => _refusedFeedRequests;
    /// <summary>Every same-origin request the page started, in order (stubbed ones included).</summary>
    public IReadOnlyCollection<SeenRequest> Requests => _requests;

    internal static async Task<PageSession> OpenAsync(IBrowser browser, SessionOptions options)
    {
        var context = await browser.NewContextAsync(new BrowserNewContextOptions
        {
            BaseURL = LiveSite.BaseUrl!.ToString(),
            ColorScheme = options.ColorScheme,
            Locale = "en-US",
            ViewportSize = new ViewportSize { Width = options.Width, Height = options.Height },
            Permissions = options.Permissions.Count > 0 ? options.Permissions : null,
            // Bootstrap and the site cut their transitions and animations to almost nothing for this preference, so a
            // dialog or a scroll is in its final place within a frame. Not at once: shared/css/tokens.css gives every
            // element transition-duration .01ms, so a style read in the same task as the change (a focus, a theme
            // switch) still returns the old value. Read such a style after PageSession.StyleSettlesAsync.
            ReducedMotion = ReducedMotion.Reduce,
        });
        context.SetDefaultTimeout(20_000);
        context.SetDefaultNavigationTimeout(30_000);
        await context.AddInitScriptAsync(Probes);
        foreach (var script in options.InitScripts) await context.AddInitScriptAsync(script);
        var page = await context.NewPageAsync();
        var session = new PageSession(context, page);
        await context.RouteAsync("**/*", session.GuardAsync);
        if (!options.RealFeeds) await session.StubFeedsAsync();
        page.Console += (_, msg) =>
        {
            if (msg.Type == "error") session._consoleErrors.Enqueue(msg.Text + Location(msg.Location));
        };
        page.PageError += (_, error) => session._pageErrors.Enqueue(error);
        page.Request += (_, req) =>
        {
            session.Touch();
            session._inFlight[req] = 0;
            if (LiveSite.IsSameOrigin(req.Url)) session._requests.Enqueue(new SeenRequest(req.Method, new Uri(req.Url)));
        };
        page.RequestFinished += (_, req) =>
        {
            session.Touch();
            session._inFlight.TryRemove(req, out byte ignored);
        };
        page.RequestFailed += (_, req) =>
        {
            session.Touch();
            session._inFlight.TryRemove(req, out byte ignored);
            // ERR_ABORTED is the page cancelling its own request (an AbortController on a superseded search, or a
            // navigation): not a server failure. Requests stopped by the guard are reported as BlockedWrites.
            var failure = req.Failure ?? "";
            if (!LiveSite.IsSameOrigin(req.Url) || failure.Contains("ERR_BLOCKED_BY_CLIENT", StringComparison.Ordinal)) return;
            if (failure.Contains("ERR_ABORTED", StringComparison.Ordinal))
            {
                session._abortedRequests.Enqueue($"{req.Method} {req.Url}");
                return;
            }
            session._failedRequests.Enqueue($"{req.Method} {req.Url} failed: {failure}");
        };
        page.Response += (_, resp) =>
        {
            if (!LiveSite.IsSameOrigin(resp.Url)) return;
            if (resp.Status >= 400 && !resp.Request.IsNavigationRequest)
                session._failedRequests.Enqueue($"{resp.Request.Method} {resp.Url} -> {resp.Status}");
            if (resp.Status == 200 && resp.Request.Method == "GET" && resp.Url.Contains("/api/v1/", StringComparison.Ordinal))
                session._apiBodies.Enqueue(ReadBodyAsync(resp));
        };
        return session;
    }

    private void Touch() => Interlocked.Exchange(ref _lastActivity, Environment.TickCount64);

    private async Task GuardAsync(IRoute route)
    {
        var request = route.Request;
        var method = request.Method;
        // Recorded before anything else, so a refused request is reported even if the page has gone meanwhile.
        var write = method is not ("GET" or "HEAD");
        // A feed request that no stub answered goes to the real, rate-limited endpoint: it is counted, and refused
        // once the suite's budget is spent, so a mistake in a test cannot lock the test network out of /custom.
        var overBudget = !write && IsFeed(request.Url) && !FeedBudget.TrySpend();
        if (write) _blockedWrites.Enqueue($"{method} {request.Url}");
        if (overBudget) _refusedFeedRequests.Enqueue($"{method} {request.Url}");
        try
        {
            if (write || overBudget) await route.AbortAsync("blockedbyclient");
            else await route.ContinueAsync();
        }
        catch (PlaywrightException)
        {
            // The page cancelled the request (or navigated away) before the guard answered: nothing was sent.
        }
    }

    private static bool IsFeed(string url) =>
        LiveSite.IsSameOrigin(url) && new Uri(url).AbsolutePath.StartsWith("/custom/", StringComparison.Ordinal);

    private static bool IsApi(string url) =>
        LiveSite.IsSameOrigin(url) && new Uri(url).AbsolutePath.StartsWith("/api/v1/", StringComparison.Ordinal);

    private static bool IsApiPath(string url, string apiPath) =>
        LiveSite.IsSameOrigin(url) && string.Equals(new Uri(url).AbsolutePath, "/api/v1" + apiPath, StringComparison.Ordinal);

    private static async Task<(string Url, string Body)> ReadBodyAsync(IResponse resp)
    {
        try { return (resp.Url, await resp.TextAsync()); }
        catch (PlaywrightException) { return (resp.Url, ""); } // body gone after a navigation
    }

    private static string Location(string? location) => string.IsNullOrEmpty(location) ? "" : " (" + location + ")";

    /* ---------- navigation and waiting ---------- */

    /// <summary>Navigates and waits until the network is idle and no element in the page is still aria-busy.</summary>
    public async Task<IResponse> GotoAsync(string path)
    {
        var response = await Page.GotoAsync(path, new PageGotoOptions { WaitUntil = WaitUntilState.NetworkIdle })
            ?? throw new InvalidOperationException($"No response for {path}.");
        await SettleAsync();
        return response;
    }

    /// <summary>Waits for the page's own scripts to finish rendering: the network quiet (also after an in-page action
    /// such as a filter change, where the load state is long reached) and no [aria-busy="true"] left.</summary>
    public async Task SettleAsync()
    {
        await Page.WaitForLoadStateAsync(LoadState.NetworkIdle);
        await QuietAsync();
        await Page.WaitForFunctionAsync("() => !document.querySelector('[aria-busy=\"true\"]')", null,
            new PageWaitForFunctionOptions { Timeout = 15_000 });
    }

    /// <summary>
    /// Waits (at most 3 s) until <paramref name="condition"/>, a JavaScript function, returns true. For a style or a
    /// position read right after the change that causes it: under prefers-reduced-motion the site still runs a
    /// .01ms transition on every property, which ends with the next frame. Never throws: the assertion that follows
    /// reports the value it finds.
    /// </summary>
    public static async Task StyleSettlesAsync(IPage page, string condition)
    {
        try
        {
            await page.WaitForFunctionAsync(condition, null, new PageWaitForFunctionOptions { Timeout = 3_000, PollingInterval = 50 });
        }
        catch (TimeoutException)
        {
        }
    }

    /// <summary>Waits until no request of the page has been in flight for <paramref name="quietMs"/> (at most
    /// <paramref name="timeoutMs"/>; never throws: the assertions that follow say what is wrong).</summary>
    public async Task QuietAsync(int quietMs = 350, int timeoutMs = 10_000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (_inFlight.IsEmpty && Environment.TickCount64 - Interlocked.Read(ref _lastActivity) >= quietMs) return;
            await Task.Delay(50);
        }
    }

    /// <summary>Runs an action in the page (a click, a selection, typing) and waits for the GET of /api/v1{apiPath}
    /// it triggers, then for the page to settle. Returns that answer.</summary>
    public async Task<ApiAnswer> ActAndWaitForApiAsync(string apiPath, Func<Task> action, Func<Uri, bool>? where = null)
    {
        var response = await Page.RunAndWaitForResponseAsync(action,
            r => r.Request.Method == "GET" && IsApiPath(r.Url, apiPath) && (where is null || where(new Uri(r.Url))),
            new PageRunAndWaitForResponseOptions { Timeout = 20_000 });
        JsonElement? json = null;
        if (response.Status == 200)
        {
            var (_, body) = await ReadBodyAsync(response);
            if (body.Length > 0) json = JsonDocument.Parse(body).RootElement.Clone();
        }
        await SettleAsync();
        return new ApiAnswer(new Uri(response.Url), response.Status, json);
    }

    /* ---------- what the page did ---------- */

    /// <summary>CSP violations reported by the page since it loaded.</summary>
    public async Task<IReadOnlyList<string>> CspViolationsAsync() =>
        await Page.EvaluateAsync<string[]>("() => window.__e2eCsp || []");

    /// <summary>Promise rejections nobody handled, in the current document.</summary>
    public async Task<IReadOnlyList<string>> UnhandledRejectionsAsync() =>
        await Page.EvaluateAsync<string[]>("() => window.__e2eRejections || []");

    /// <summary>The GET requests the page sent to /api/v1{apiPath} (path relative to /api/v1, no query), in order.</summary>
    public IReadOnlyList<Uri> ApiRequests(string apiPath) =>
        _requests.Where(r => r.Method == "GET" && string.Equals(r.Url.AbsolutePath, "/api/v1" + apiPath, StringComparison.Ordinal))
            .Select(r => r.Url).ToList();

    /// <summary>The most recent 200 JSON body the page received from an /api/v1 path (path relative to /api/v1, no query).</summary>
    public Task<JsonElement?> ApiResponseAsync(string apiPath) => ApiResponseAsync(apiPath, _ => true);

    /// <summary>The most recent 200 JSON body from that path whose request URL satisfies <paramref name="where"/>.</summary>
    public async Task<JsonElement?> ApiResponseAsync(string apiPath, Func<Uri, bool> where)
    {
        JsonElement? found = null;
        foreach (var answer in await ApiResponsesAsync(apiPath))
            if (where(answer.Url)) found = answer.Json;
        return found;
    }

    /// <summary>All 200 JSON bodies the page received from that path, oldest first.</summary>
    public async Task<IReadOnlyList<ApiAnswer>> ApiResponsesAsync(string apiPath)
    {
        var list = new List<ApiAnswer>();
        foreach (var task in _apiBodies)
        {
            var (url, body) = await task;
            var uri = new Uri(url);
            if (!string.Equals(uri.AbsolutePath, "/api/v1" + apiPath, StringComparison.Ordinal) || body.Length == 0) continue;
            list.Add(new ApiAnswer(uri, 200, JsonDocument.Parse(body).RootElement.Clone()));
        }
        return list;
    }

    /* ---------- stubs (GET only; feeds also HEAD) ---------- */

    /// <summary>
    /// Answers chosen GET /api/v1/* requests of the page with fixture data: <paramref name="answer"/> gets the request
    /// URL and returns the answer, or null to pass: a stub registered later is asked first, and a request every stub
    /// passes on goes to the site. Other methods are never answered here, so the write guard still stops them.
    /// </summary>
    public Task StubApiAsync(Func<Uri, StubAnswer?> answer) =>
        Page.RouteAsync(IsApi, route => route.Request.Method == "GET"
            ? AnswerAsync(route, answer(new Uri(route.Request.Url)))
            : route.FallbackAsync());

    /// <summary>Answers the given GET paths (relative to /api/v1, without query) with the given JSON bodies.</summary>
    public Task StubApiAsync(IReadOnlyDictionary<string, string> jsonByPath) =>
        StubApiAsync(url => jsonByPath.TryGetValue(url.AbsolutePath["/api/v1".Length..], out var json) ? StubAnswer.Json(json) : null);

    /// <summary>
    /// Answers GET and HEAD of /custom/** in the page. Without an argument every feed is a small stubbed AltStore-style
    /// document with <c>X-Entries: 3</c>. <paramref name="answer"/> may return null to pass the request on to a stub
    /// registered earlier (every session without <see cref="SessionOptions.RealFeeds"/> has the default one); only in a
    /// RealFeeds session can a request reach the site, where it draws from <see cref="FeedBudget"/>.
    /// </summary>
    public Task StubFeedsAsync(Func<IRequest, StubAnswer?>? answer = null) =>
        Page.RouteAsync(IsFeed, route => route.Request.Method is "GET" or "HEAD"
            ? AnswerAsync(route, answer is null ? StubAnswer.Feed(3) : answer(route.Request))
            : route.FallbackAsync());

    private static async Task AnswerAsync(IRoute route, StubAnswer? answer)
    {
        try
        {
            if (answer is null)
            {
                await route.FallbackAsync();
                return;
            }
            if (answer.DelayMs > 0) await Task.Delay(answer.DelayMs);
            if (answer.PassThrough)
            {
                await route.FallbackAsync();
                return;
            }
            var headers = new Dictionary<string, string>(answer.Headers ?? new Dictionary<string, string>(), StringComparer.OrdinalIgnoreCase)
            {
                ["Cache-Control"] = "no-store",
            };
            var head = route.Request.Method == "HEAD";
            if (head)
                headers["Content-Length"] = System.Text.Encoding.UTF8.GetByteCount(answer.Body).ToString(System.Globalization.CultureInfo.InvariantCulture);
            await route.FulfillAsync(new RouteFulfillOptions
            {
                Status = answer.Status,
                ContentType = answer.ContentType,
                Headers = headers,
                Body = head ? "" : answer.Body,
            });
        }
        catch (PlaywrightException)
        {
            // The page cancelled the request or navigated away while the stub was answering.
        }
    }

    /* ---------- requests of the test itself (never through the page) ---------- */

    /// <summary>GET of a real /custom URL by the test. Counted against <see cref="FeedBudget"/>.</summary>
    public Task<IAPIResponse> FeedGetAsync(string url)
    {
        FeedBudget.Spend(url);
        return Context.APIRequest.GetAsync(url);
    }

    /// <summary>HEAD of a real /custom URL by the test. Counted against <see cref="FeedBudget"/>.</summary>
    public Task<IAPIResponse> FeedHeadAsync(string url)
    {
        FeedBudget.Spend(url);
        return Context.APIRequest.HeadAsync(url);
    }

    /// <summary>GET of an /api/v1 path by the test itself: status and, for a 200, the JSON.</summary>
    public async Task<ApiAnswer> ApiGetAsync(string pathAndQuery)
    {
        var response = await Context.APIRequest.GetAsync("/api/v1" + pathAndQuery);
        JsonElement? json = null;
        if (response.Status == 200) json = JsonDocument.Parse(await response.TextAsync()).RootElement.Clone();
        return new ApiAnswer(new Uri(response.Url), response.Status, json);
    }

    /* ---------- layout and accessibility ---------- */

    /// <summary>Null when the document does not scroll sideways (<c>documentElement.scrollWidth &lt;= clientWidth</c>),
    /// else the two widths and the innermost elements that reach past the right edge.</summary>
    public Task<string?> HorizontalOverflowAsync() => Page.EvaluateAsync<string?>(OverflowProbe);

    /// <summary>Asserts that the page has no horizontal scroll at the current viewport.</summary>
    public async Task AssertNoHorizontalOverflowAsync(string label)
    {
        var overflow = await HorizontalOverflowAsync();
        Assert.True(overflow is null, $"{label} scrolls sideways at {Page.ViewportSize?.Width} px: {overflow}");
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

/// <summary>A same-origin request the page started.</summary>
public sealed record SeenRequest(string Method, Uri Url);

/// <summary>An API answer: the request URL, the status and, for a 200 with a body, its JSON.</summary>
public sealed record ApiAnswer(Uri Url, int Status, JsonElement? Json)
{
    /// <summary>The JSON of a 200 answer; fails the test with the status otherwise.</summary>
    public JsonElement Body => Json ?? throw new Xunit.Sdk.XunitException($"GET {Url.PathAndQuery} -> {Status}, expected 200 with JSON.");
}
