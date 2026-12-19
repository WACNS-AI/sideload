using System.Globalization;
using System.Text.Json.Nodes;

namespace IPAHub.EndToEnd.Infrastructure;

/// <summary>
/// What a stub answers. <see cref="PassThrough"/> lets the request go on to the site after <see cref="DelayMs"/>
/// (used to hold a request in flight while the page changes its mind).
/// </summary>
public sealed record StubAnswer(int Status, string Body = "", string ContentType = "application/json; charset=utf-8",
    IReadOnlyDictionary<string, string>? Headers = null, int DelayMs = 0, bool PassThrough = false)
{
    public static StubAnswer Json(string json) => new(200, json);

    public static StubAnswer Json(JsonNode node) => new(200, node.ToJsonString());

    /// <summary>The site's RFC 9457 problem shape: <c>parameter</c> as PublicApiFilters.BadRequest writes it for
    /// /api/v1, <c>errors</c> (parameter name → messages) as the /custom validation problem writes it.</summary>
    public static StubAnswer Problem(int status, string title, string? detail = null, string? parameter = null,
        IReadOnlyDictionary<string, string[]>? errors = null)
    {
        var body = new JsonObject { ["type"] = "about:blank", ["title"] = title, ["status"] = status };
        if (detail is not null) body["detail"] = detail;
        if (parameter is not null) body["parameter"] = parameter;
        if (errors is not null)
        {
            var map = new JsonObject();
            foreach (var (key, messages) in errors) map[key] = new JsonArray(messages.Select(m => (JsonNode)m).ToArray());
            body["errors"] = map;
        }
        return new StubAnswer(status, body.ToJsonString(), "application/problem+json");
    }

    /// <summary>A stubbed /custom answer: an AltStore-style document with <paramref name="entries"/> apps and the
    /// headers the real endpoint sends (X-Entries, X-Generation, Last-Modified, Access-Control-Expose-Headers).</summary>
    public static StubAnswer Feed(int entries)
    {
        var apps = new JsonArray();
        for (var i = 1; i <= entries; i++)
            apps.Add(new JsonObject
            {
                ["name"] = "Stubbed app " + i.ToString(CultureInfo.InvariantCulture),
                ["bundleIdentifier"] = "test.stub.app" + i.ToString(CultureInfo.InvariantCulture),
            });
        var body = new JsonObject
        {
            ["name"] = "Stubbed feed (end-to-end test)",
            ["identifier"] = "test.stub.feed",
            ["apps"] = apps,
        };
        return new StubAnswer(200, body.ToJsonString(), Headers: new Dictionary<string, string>
        {
            ["X-Entries"] = entries.ToString(CultureInfo.InvariantCulture),
            ["X-Generation"] = "stubbed-generation",
            ["Last-Modified"] = "Fri, 18 Dec 2026 12:00:00 GMT",
            ["Access-Control-Expose-Headers"] = "X-Entries, X-Generation",
        });
    }

    /// <summary>Holds the request for <paramref name="delayMs"/>, then lets it go to the site.</summary>
    public static StubAnswer DelayedLive(int delayMs) => new(0, DelayMs: delayMs, PassThrough: true);
}

/// <summary>
/// The suite's allowance of real /custom requests. The endpoint allows 30 a minute per client network; the whole suite
/// stays under 20, counted here across the page (requests no stub answered) and the tests' own requests.
/// </summary>
public static class FeedBudget
{
    public const int Limit = 19;
    private static int _spent;

    public static int Spent => Volatile.Read(ref _spent);

    public static bool TrySpend() => Interlocked.Increment(ref _spent) <= Limit;

    public static void Spend(string url)
    {
        if (!TrySpend())
            throw new Xunit.Sdk.XunitException($"The suite's budget of {Limit} real /custom requests is used up; {url} was not requested. " +
                "Stub the feed (PageSession.StubFeedsAsync) in tests that do not assert a real feed answer.");
    }
}

/// <summary>Scripts for <see cref="SessionOptions.InitScripts"/>: they run in every document before the page's own scripts.</summary>
public static class InitScripts
{
    /// <summary>Any access to <c>localStorage</c> throws, as in a browser with site data blocked.</summary>
    public const string LocalStorageThrows = """
        (() => {
          const denied = () => { throw new DOMException('The operation is insecure.', 'SecurityError'); };
          Object.defineProperty(window, 'localStorage', { configurable: true, get: denied });
        })();
        """;

    /// <summary>The Clipboard API rejects and the legacy <c>document.execCommand('copy')</c> reports failure.</summary>
    public const string CopyAlwaysFails = """
        (() => {
          const rejected = () => Promise.reject(new DOMException('Write permission denied.', 'NotAllowedError'));
          Object.defineProperty(Navigator.prototype, 'clipboard', {
            configurable: true,
            get() { return { writeText: rejected, write: rejected, readText: rejected, read: rejected }; }
          });
          Document.prototype.execCommand = function () { return false; };
        })();
        """;

    /// <summary>The Clipboard API is absent (as on a page that is not a secure context) and the legacy
    /// <c>document.execCommand('copy')</c> reports success; what it would have copied (the selected text of the focused
    /// field, or the document selection) is kept in <c>window.__e2eCopied</c>.</summary>
    public const string CopyThroughLegacyPathOnly = """
        (() => {
          Object.defineProperty(Navigator.prototype, 'clipboard', { configurable: true, get() { return undefined; } });
          window.__e2eCopied = null;
          const selectedText = el => {
            try {
              return el && typeof el.value === 'string' && el.selectionEnd > el.selectionStart
                ? el.value.substring(el.selectionStart, el.selectionEnd) : null;
            } catch (e) { return null; }
          };
          Document.prototype.execCommand = function (command) {
            if (String(command).toLowerCase() !== 'copy') return false;
            const fields = [document.activeElement].concat(Array.from(document.querySelectorAll('textarea, input')).reverse());
            let text = null;
            for (const field of fields) { text = selectedText(field); if (text !== null) break; }
            window.__e2eCopied = text !== null ? text : String(window.getSelection());
            return true;
          };
        })();
        """;
}

/// <summary>The seven installers of contract 4.1, in InstallerKeys.All order.</summary>
public sealed record InstallerInfo(string Key, string Label, string? Scheme, bool PathBased)
{
    public static readonly IReadOnlyList<InstallerInfo> All =
    [
        new("altstore", "AltStore", "altstore://source?url=", false),
        new("sidestore", "SideStore", "sidestore://source?url=", false),
        new("livecontainer", "LiveContainer", "livecontainer://source?url=", false),
        new("feather", "Feather", "feather://source/", true),
        new("esign", "ESign", null, false),
        new("ksign", "KSign", "ksign://source/", true),
        new("scarlet", "Scarlet", null, false),
    ];

    public static InstallerInfo Get(string key) => All.Single(i => i.Key == key);

    /// <summary>Whether <c>ui.feeds.addLink</c> makes a link for a feed on the site under test: the installer has a
    /// scheme, and Feather and KSign also need an https feed.</summary>
    public bool HasAddLink => Scheme is not null && (!PathBased || LiveSite.IsHttps);

    /// <summary>The deep link <c>ui.feeds.addLink</c> must produce: the scheme followed by the raw URL (Feather, KSign)
    /// or by <c>encodeURIComponent(url)</c>. Feed URLs only use characters that both encoders treat alike.</summary>
    public string? AddHref(string feedUrl) =>
        Scheme is null ? null : Scheme + (PathBased ? feedUrl : Uri.EscapeDataString(feedUrl));
}

/// <summary>Feed URLs as <c>ui.feeds.url</c> builds them (contract 4.2), mirroring CustomRepoQuery.CanonicalPath.</summary>
public static class Feeds
{
    public const string PathFormPattern = @"/[a-zA-Z0-9=,._-]+\.json$";

    /// <summary>{origin}/custom/{installer}.json</summary>
    public static string Unfiltered(string installer) => $"{LiveSite.Origin}/custom/{installer}.json";

    /// <summary>{origin}/custom/{installer}/limit=1000_sources={ids ascending}.json: the feed of some sources only.</summary>
    public static string OfSources(string installer, params long[] sourceIds) =>
        $"{LiveSite.Origin}/custom/{installer}/limit=1000_sources={string.Join(',', sourceIds.Order().Select(i => i.ToString(CultureInfo.InvariantCulture)))}.json";
}
