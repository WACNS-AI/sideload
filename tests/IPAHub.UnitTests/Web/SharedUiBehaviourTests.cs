using System.Globalization;
using System.Text.Json.Nodes;
using IPAHub.Application.Publication.Custom;
using IPAHub.Contracts;
using Microsoft.Extensions.Primitives;

namespace IPAHub.UnitTests.Web;

/// <summary>
/// Behaviour of the shared UI library (wwwroot/js/ui.js), run for real under Node (<see cref="SiteScripts"/>): the
/// installer registry and the remembered installer, custom feed URLs against the server's own parser, the "Add to
/// installer" block with its dialog and row actions, copying with its fallbacks, labels, and the pure helpers the pages
/// share. Each scenario runs once per test run and several facts read its result.
/// </summary>
public sealed class SharedUiBehaviourTests
{
    private const string Origin = "https://sideload.test";
    private const string CopyFailed = "Copy failed. Select the text and copy it manually.";
    private const string Untested = "Link formats were checked in a browser. Opening the installer from this button has not been tested on an iPhone.";

    private static readonly Lazy<JsonNode> Installers = new(() => SiteScripts.Run("installers"));
    private static readonly Lazy<JsonNode> Copy = new(() => SiteScripts.Run("copy"));
    private static readonly Lazy<JsonNode> Network = new(() => SiteScripts.Run("feedNetwork"));
    private static readonly Lazy<JsonNode> Panel = new(() => SiteScripts.Run("feedPanel"));
    private static readonly Lazy<JsonNode> Quick = new(() => SiteScripts.Run("feedQuick"));
    private static readonly Lazy<JsonNode> Labels = new(() => SiteScripts.Run("labels"));
    private static readonly Lazy<JsonNode> BackForward = new(() => SiteScripts.Run("feedBackForward"));

    private static string? Str(JsonNode? n) => n?.GetValue<string>();

    private static bool Bool(JsonNode? n) => n!.GetValue<bool>();

    private static int Int(JsonNode? n) => n!.GetValue<int>();

    private static IEnumerable<string?> Strings(JsonNode? n) => n!.AsArray().Select(Str);

    private static string?[] StringArray(JsonNode? n) => Strings(n).ToArray();

    private static string Encoded(string url) => Uri.EscapeDataString(url);

    /* ---------- feed URLs ---------- */

    public sealed record FeedCase(string[]? Categories = null, long[]? Sources = null, int? Limit = null, int? UpdatedWithin = null,
        double? MinScore = null, bool? Verified = null, string Installer = "altstore", string? Sort = null)
    {
        public Dictionary<string, StringValues> Query()
        {
            var q = new Dictionary<string, StringValues>();
            if (Categories is not null) q["categories"] = string.Join(',', Categories);
            if (Sources is not null) q["sources"] = string.Join(',', Sources);
            if (Limit is { } l) q["limit"] = l.ToString(CultureInfo.InvariantCulture);
            if (UpdatedWithin is { } u) q["updatedWithin"] = u.ToString(CultureInfo.InvariantCulture);
            if (MinScore is { } m) q["minScore"] = m.ToString("0.#######", CultureInfo.InvariantCulture);
            if (Verified is { } v) q["verified"] = v ? "true" : "false";
            if (Sort is not null) q["sort"] = Sort;
            return q;
        }

        public object Client() => new
        {
            installer = Installer,
            filters = new { categories = Categories, sources = Sources, limit = Limit, updatedWithin = UpdatedWithin, minScore = MinScore, verified = Verified, sort = Sort },
        };

        public override string ToString() => Installer + "?" + string.Join('&', Query().Select(p => p.Key + "=" + p.Value));
    }

    public static readonly FeedCase[] ValidFeeds =
    [
        new(), // no filter at all
        new(Categories: ["games"]), new(Sources: [12]), new(Limit: 25), new(UpdatedWithin: 30), new(MinScore: 60), new(Verified: true), // each alone
        new(Categories: ["utilities", "apps", "games", "developer-tools", "emulators", "unknown"], Sources: [12, 3, 100], Limit: 25, UpdatedWithin: 30,
            MinScore: 60.5, Verified: true, Installer: "sidestore"),
        new(Categories: ["games", "apps", "games"], Sources: [15, 3, 15, 12, 3]), // unsorted, with duplicates
        new(Sources: [100, 20, 3]), // ascending by number, not by text
        new(Limit: 1000), new(Limit: 1), new(Limit: 999), new(Limit: 1000, Categories: ["apps"]),
        new(MinScore: 0), new(MinScore: 60.5), new(MinScore: 100), new(MinScore: 33.3333), new(MinScore: 0.0005), new(MinScore: 0.0015), new(MinScore: 99.9995),
        new(UpdatedWithin: 1), new(UpdatedWithin: 365),
        new(Verified: false), new(Verified: false, Sources: [7]),
        new(Sort: "name"), new(Sort: "score"), new(Sort: "updated"), new(Sort: "Name", Sources: [7], MinScore: 60, Limit: 25),
        new(Sources: Enumerable.Range(1, CustomRepoQuery.MaxSources).Select(i => (long)i).ToArray()),
        new(Sources: [9], Installer: "livecontainer"), new(Sources: [9], Installer: "feather"), new(Sources: [9], Installer: "esign"),
        new(Sources: [9], Installer: "ksign"), new(Sources: [9], Installer: "scarlet"),
    ];

    public static readonly FeedCase[] InvalidFeeds =
    [
        new(Sources: Enumerable.Range(1, CustomRepoQuery.MaxSources + 1).Select(i => (long)i).ToArray()),
        new(Limit: 0), new(Limit: 1001), new(Categories: ["games", "bogus"]), new(Sources: [3, 0]), new(Sources: [-4]),
        new(UpdatedWithin: 0), new(UpdatedWithin: 366), new(MinScore: 100.5), new(Sort: "created"),
        new(Installer: "nope"), new(Installer: "nope", Sources: [3]), new(Installer: "AltStore "),
    ];

    [NodeFact]
    public void Feed_urls_reproduce_the_servers_canonical_path_for_every_valid_filter()
    {
        var results = SiteScripts.Run("feedUrls", new { cases = ValidFeeds.Select(c => c.Client()).ToArray() }).AsArray();
        Assert.Equal(ValidFeeds.Length, results.Count);
        for (var i = 0; i < ValidFeeds.Length; i++)
        {
            var c = ValidFeeds[i];
            var parsed = CustomRepoQueryParser.Parse(c.Installer, c.Query());
            Assert.True(parsed.IsValid, $"{c}: the server rejects a case this table calls valid");
            var query = parsed.Query!;
            var r = results[i]!;

            Assert.True(query.CanonicalPath == Str(r["canonical"]), $"{c}: server {query.CanonicalPath}, client {Str(r["canonical"])}");
            Assert.True(Bool(r["normalized"]!["valid"]), $"{c}: client calls it invalid");

            // No filter is exactly the server's default request: the short URL. Anything else is the path form.
            var filtered = query.CanonicalPath != "limit=" + CustomRepoQuery.MaxLimit;
            Assert.True(filtered == Bool(r["filtered"]), $"{c}: isFiltered");
            var expected = filtered ? CustomExportService.SourceUrl(Origin, query) : $"{Origin}/custom/{c.Installer}.json";
            Assert.Equal(expected, Str(r["url"]));
            Assert.DoesNotContain("?", Str(r["url"]), StringComparison.Ordinal);

            // The URL the client builds is one the server parses back to the same request.
            if (filtered)
            {
                var segment = new Uri(Str(r["url"])!).AbsolutePath[$"/custom/{c.Installer}/".Length..^".json".Length];
                var again = CustomRepoQueryParser.ParsePath(c.Installer, segment);
                Assert.True(again.IsValid, $"{c}: the server rejects {segment}");
                Assert.Equal(query.CacheKey, again.Query!.CacheKey);
            }
        }
    }

    [NodeFact]
    public void Feed_urls_are_empty_for_everything_the_server_would_reject()
    {
        var results = SiteScripts.Run("feedUrls", new { cases = InvalidFeeds.Select(c => c.Client()).ToArray() }).AsArray();
        for (var i = 0; i < InvalidFeeds.Length; i++)
        {
            var c = InvalidFeeds[i];
            // The server trims and lowercases the installer in the URL; the client only ever uses the exact keys.
            var exactKey = c.Installer == c.Installer.Trim().ToLowerInvariant();
            Assert.False(exactKey && CustomRepoQueryParser.Parse(c.Installer, c.Query()).IsValid, $"{c}: the server accepts a case this table calls invalid");
            Assert.True(Str(results[i]!["url"]) == "", $"{c}: client offers {Str(results[i]!["url"])}");
        }

        // Invalid filters (not just an unknown installer) have no canonical form either.
        foreach (var i in Enumerable.Range(0, InvalidFeeds.Length).Where(i => InvalidFeeds[i].Installer == "altstore"))
        {
            Assert.Equal("", Str(results[i]!["canonical"]));
            Assert.False(Bool(results[i]!["normalized"]!["valid"]));
        }
    }

    [NodeFact]
    public void Feed_filters_given_as_text_are_normalized_like_the_servers_query_values()
    {
        var cases = new object[]
        {
            new { installer = "altstore", filters = new { categories = "Games, apps", sources = "12, 3,12", limit = "25", updatedWithin = "30", minScore = "60.50", verified = "true" } },
            new { installer = "altstore", filters = new { categories = new[] { "DeveloperTools", "developer-tools" }, sources = new object[] { "7", 7 } } },
            new { installer = "altstore", filters = new { limit = "", updatedWithin = (string?)null, minScore = "", verified = "yes" } },
            new { installer = "altstore", filters = new { minScore = "1e2" } },
            new { installer = "altstore", filters = new { limit = 2.5 } },
            new { installer = "altstore", filters = new { sources = new[] { "x" } } },
        };
        var r = SiteScripts.Run("feedUrls", new { cases }).AsArray();

        var server = CustomRepoQueryParser.Parse("altstore", new Dictionary<string, StringValues>
        {
            ["categories"] = "Games, apps", ["sources"] = "12, 3,12", ["limit"] = "25", ["updatedWithin"] = "30", ["minScore"] = "60.50", ["verified"] = "true",
        });
        Assert.Equal(server.Query!.CanonicalPath, Str(r[0]!["canonical"]));
        Assert.Equal(["apps", "games"], Strings(r[0]!["normalized"]!["categories"]));
        Assert.Equal([3, 12], r[0]!["normalized"]!["sources"]!.AsArray().Select(Int));
        Assert.Equal(25, Int(r[0]!["normalized"]!["limit"]));
        Assert.Equal(60.5, r[0]!["normalized"]!["minScore"]!.GetValue<double>());
        Assert.True(Bool(r[0]!["normalized"]!["verified"]));

        Assert.Equal("categories=developer-tools_limit=1000_sources=7", Str(r[1]!["canonical"]));
        Assert.Equal("limit=1000", Str(r[2]!["canonical"])); // empty values are "not set"; verified is only true for true
        Assert.False(Bool(r[2]!["filtered"]));
        foreach (var i in new[] { 3, 4, 5 }) Assert.Equal("", Str(r[i]!["url"]));
    }

    /* ---------- builder URL parameters ---------- */

    [NodeFact]
    public void Builder_parameters_are_read_with_invalid_values_dropped_and_named()
    {
        var manySources = string.Join(',', Enumerable.Range(1, 60));
        var queries = new[]
        {
            "installer=sidestore&categories=games,apps&sources=15,3&limit=25&updatedWithin=30&minScore=60.5&verified=true&sort=name",
            "",
            "installer=nope&categories=games,bogus&sources=3,x,0&limit=0&updatedWithin=999&minScore=abc&verified=maybe&sort=shoes",
            "installer=SideStore&limit=1000&verified=1&categories=GAMES&sort=updated",
            "sources=" + manySources,
            "limit=1001",
            "verified=false&minScore=0&limit=&sources=",
            "categories=games,",
        };
        var r = SiteScripts.Run("feedParams", new { queries, states = Array.Empty<object>() });
        var parsed = r["parsed"]!.AsArray();

        var full = parsed[0]!;
        Assert.Equal("sidestore", Str(full["installer"]));
        Assert.Equal(["apps", "games"], Strings(full["filters"]!["categories"]));
        Assert.Equal([3, 15], full["filters"]!["sources"]!.AsArray().Select(Int));
        Assert.Equal(25, Int(full["filters"]!["limit"]));
        Assert.Equal(30, Int(full["filters"]!["updatedWithin"]));
        Assert.Equal(60.5, full["filters"]!["minScore"]!.GetValue<double>());
        Assert.True(Bool(full["filters"]!["verified"]));
        Assert.Equal("name", Str(full["filters"]!["sort"]));
        Assert.True(Bool(full["filters"]!["valid"]));
        Assert.Empty(full["dropped"]!.AsArray());

        var none = parsed[1]!;
        Assert.Null(none["installer"]);
        Assert.Empty(none["filters"]!["categories"]!.AsArray());
        Assert.Empty(none["filters"]!["sources"]!.AsArray());
        Assert.Null(none["filters"]!["limit"]);
        Assert.Null(none["filters"]!["updatedWithin"]);
        Assert.Null(none["filters"]!["minScore"]);
        Assert.False(Bool(none["filters"]!["verified"]));
        Assert.Empty(none["dropped"]!.AsArray());

        // Every bad value is dropped and its parameter named; the good part of a list is kept and the result is usable.
        var bad = parsed[2]!;
        Assert.Null(bad["installer"]);
        Assert.Equal(["games"], Strings(bad["filters"]!["categories"]));
        Assert.Equal([3], bad["filters"]!["sources"]!.AsArray().Select(Int));
        Assert.Null(bad["filters"]!["limit"]);
        Assert.Null(bad["filters"]!["updatedWithin"]);
        Assert.Null(bad["filters"]!["minScore"]);
        Assert.False(Bool(bad["filters"]!["verified"]));
        Assert.Null(bad["filters"]!["sort"]);
        Assert.True(Bool(bad["filters"]!["valid"]));
        Assert.Equal(["installer", "categories", "sources", "limit", "updatedWithin", "minScore", "verified", "sort"], Strings(bad["dropped"]));

        // Case does not matter; the default limit reads as "not set".
        Assert.Equal("sidestore", Str(parsed[3]!["installer"]));
        Assert.Null(parsed[3]!["filters"]!["limit"]);
        Assert.Null(parsed[3]!["filters"]!["sort"]);
        Assert.True(Bool(parsed[3]!["filters"]!["verified"]));
        Assert.Equal(["games"], Strings(parsed[3]!["filters"]!["categories"]));
        Assert.Empty(parsed[3]!["dropped"]!.AsArray());

        // More sources than the server accepts: the first 50 are kept, and the page is told.
        Assert.Equal(Enumerable.Range(1, CustomRepoQuery.MaxSources), parsed[4]!["filters"]!["sources"]!.AsArray().Select(Int));
        Assert.True(Bool(parsed[4]!["filters"]!["valid"]));
        Assert.Equal(["sources"], Strings(parsed[4]!["dropped"]));

        Assert.Equal(["limit"], Strings(parsed[5]!["dropped"]));
        Assert.Empty(parsed[6]!["dropped"]!.AsArray()); // false and empty values are simply "not set"
        Assert.Equal(0, parsed[6]!["filters"]!["minScore"]!.GetValue<double>());
        Assert.Equal(["games"], Strings(parsed[7]!["filters"]!["categories"]));
        Assert.Equal(["categories"], Strings(parsed[7]!["dropped"]));

        // A query string and the page's own address work as input too.
        Assert.Equal(["games"], Strings(r["fromString"]!["filters"]!["categories"]));
        Assert.True(Bool(r["fromString"]!["filters"]!["verified"]));
        Assert.Equal("ksign", Str(r["fromPage"]!["installer"]));
        Assert.Equal(7, Int(r["fromPage"]!["filters"]!["limit"]));
    }

    [NodeFact]
    public void Builder_state_round_trips_through_its_url_parameters()
    {
        var states = new object[]
        {
            new { installer = "sidestore", filters = new { sources = new[] { 15, 12 }, categories = new[] { "games" } } },
            new { installer = (string?)null, filters = new { } },
            new { installer = "altstore", filters = new { } },
            new { installer = "ksign", filters = new { categories = new[] { "utilities", "apps" }, sources = new[] { 9, 2 }, limit = 25, updatedWithin = 90, minScore = 0, verified = true, sort = "score" } },
            new { installer = "nope", filters = new { limit = 1000, minScore = 60.5, verified = false, sort = "updated" } },
        };
        var trips = SiteScripts.Run("feedParams", new { queries = Array.Empty<string>(), states })["trips"]!.AsArray();

        Assert.Equal("/builder?installer=sidestore&categories=games&sources=12,15", Str(trips[0]!["href"]));
        Assert.Equal("/builder", Str(trips[1]!["href"]));
        Assert.Equal("/builder?installer=altstore", Str(trips[2]!["href"]));
        Assert.Equal("/builder?installer=ksign&categories=apps,utilities&sources=2,9&limit=25&updatedWithin=90&minScore=0&verified=true&sort=score", Str(trips[3]!["href"]));
        Assert.Equal("/builder?minScore=60.5", Str(trips[4]!["href"])); // unknown installer, default limit, default sort and verified=false are left out

        // Plain strings, in the order installer, categories, sources, limit, updatedWithin, minScore, verified, sort.
        Assert.Equal("""{"installer":"ksign","categories":"apps,utilities","sources":"2,9","limit":"25","updatedWithin":"90","minScore":"0","verified":"true","sort":"score"}""",
            trips[3]!["params"]!.ToJsonString());
        Assert.Equal("{}", trips[1]!["params"]!.ToJsonString());

        foreach (var t in trips)
        {
            Assert.Empty(t!["back"]!["dropped"]!.AsArray());
            Assert.Equal(t["back"]!.ToJsonString(), t["backFromHref"]!.ToJsonString());
        }

        var back = trips[3]!["back"]!;
        Assert.Equal("ksign", Str(back["installer"]));
        Assert.Equal("""{"categories":["apps","utilities"],"sources":[2,9],"limit":25,"updatedWithin":90,"minScore":0,"verified":true,"sort":"score","valid":true}""",
            back["filters"]!.ToJsonString());
    }

    /* ---------- installers ---------- */

    [NodeFact]
    public void Installer_registry_is_the_servers_list_in_order_with_the_documented_link_schemes()
    {
        var all = Installers.Value["all"]!.AsArray();
        Assert.Equal(InstallerKeys.All, all.Select(e => Str(e!["key"])));
        Assert.Equal(["AltStore", "SideStore", "LiveContainer", "Feather", "ESign", "KSign", "Scarlet"], all.Select(e => Str(e!["label"])));
        Assert.Equal(["altstore://source?url=", "sidestore://source?url=", "livecontainer://source?url=", "feather://source/", null, "ksign://source/", null],
            all.Select(e => Str(e!["scheme"])));
        Assert.Equal([false, false, false, true, false, true, false], all.Select(e => Bool(e!["pathBased"])));
        // Nothing was tried on a device, and the registry says so for every installer.
        Assert.All(all, e => Assert.Equal("untested", Str(e!["handoff"])));

        var get = Installers.Value["get"]!;
        Assert.Equal("Feather", Str(get["known"]!["label"]));
        Assert.Null(get["unknown"]);
        Assert.Null(get["inherited"]); // "constructor" is not an installer
        Assert.Equal("SideStore", Str(Installers.Value["label"]!["known"]));
        Assert.Equal("", Str(Installers.Value["label"]!["unknown"]));
    }

    [NodeFact]
    public void Remembered_installer_is_stored_offered_first_and_announced_to_the_page()
    {
        var m = Installers.Value["memory"]!;
        Assert.Null(m["before"]);
        Assert.Equal(InstallerKeys.All, Strings(m["orderedBefore"]));
        Assert.False(Bool(m["rememberUnknown"]));
        Assert.False(Bool(m["rememberLabel"])); // the key, not the display name
        Assert.Equal("{}", m["storedAfterUnknown"]!.ToJsonString());

        Assert.True(Bool(m["remember"]));
        Assert.Equal("sidestore", Str(m["stored"])); // localStorage "ih-installer" holds the bare key
        Assert.Equal("sidestore", Str(m["preferred"]));
        Assert.Equal(["sidestore", "altstore", "livecontainer", "feather", "esign", "ksign", "scarlet"], Strings(m["ordered"]));
        Assert.Equal("ksign", Str(m["preferredSecond"]));

        Assert.Null(m["afterForget"]!["preferred"]);
        Assert.Equal("{}", m["afterForget"]!["stored"]!.ToJsonString());
        // 'ih:installer' on document: once per remembered key, and null for forget. A refused key fires nothing.
        Assert.Equal(["sidestore", "ksign", null], Strings(m["events"]));
    }

    [NodeFact]
    public void Stored_value_that_is_not_an_installer_key_is_removed_and_ignored()
    {
        var junk = Installers.Value["junk"]!;
        Assert.Null(junk["preferred"]);
        Assert.Equal("""{"other":"kept"}""", junk["stored"]!.ToJsonString());
        Assert.Equal(InstallerKeys.All, Strings(junk["ordered"]));
    }

    [NodeFact]
    public void Storage_that_fails_behaves_as_nothing_remembered_and_never_throws()
    {
        foreach (var mode in new[] { "throw", "denied", "none" })
        {
            var r = Installers.Value[mode]!;
            Assert.True(r["error"] is null, $"{mode}: {Str(r["error"])}");
            Assert.Null(r["preferred"]);
            Assert.False(Bool(r["remember"]));
            Assert.Null(r["preferredAfter"]);
            Assert.Equal("altstore", Str(r["ordered"]));
            Assert.Equal([null], Strings(r["events"])); // only forget() reports; the failed remember() does not
        }

        // Storage that can be read but not written keeps what it had.
        var full = Installers.Value["full"]!;
        Assert.Null(full["error"]);
        Assert.Equal("feather", Str(full["preferred"]));
        Assert.False(Bool(full["remember"]));
        Assert.Equal("feather", Str(full["preferredAfter"]));
    }

    /* ---------- add links ---------- */

    [NodeFact]
    public void Add_links_keep_each_installers_scheme_and_refuse_what_cannot_be_handed_over()
    {
        const string url = "https://sideload.test/custom/sidestore/categories=apps,games_limit=1000.json";
        var refused = new[]
        {
            "javascript:alert(1)", "data:text/plain,x", "", "   ", "ftp://sideload.test/repo.json",
            "https://user:secret@sideload.test/custom/altstore.json", "https://user@sideload.test/custom/altstore.json",
        };
        var r = SiteScripts.Run("addLinks", new { installers = InstallerKeys.All, url, refused });
        var links = r["links"]!.AsArray().ToDictionary(l => Str(l!["key"])!, l => l!);
        var http = url.Replace("https://", "http://", StringComparison.Ordinal);

        foreach (var (key, label) in new[] { ("altstore", "AltStore"), ("sidestore", "SideStore"), ("livecontainer", "LiveContainer") })
        {
            Assert.Equal($"{key}://source?url={Encoded(url)}", Str(links[key]["https"]!["href"]));
            Assert.Equal($"{key}://source?url={Encoded(http)}", Str(links[key]["http"]!["href"]));
            Assert.Equal("Add to " + label, Str(links[key]["https"]!["text"]));
            Assert.Equal("btn btn-primary btn-sm", Str(links[key]["https"]!["cls"]));
        }

        // Feather and KSign take the raw URL after /source/, and only https.
        foreach (var (key, label) in new[] { ("feather", "Feather"), ("ksign", "KSign") })
        {
            Assert.Equal($"{key}://source/{url}", Str(links[key]["https"]!["href"]));
            Assert.Equal("Add to " + label, Str(links[key]["https"]!["text"]));
            Assert.Null(links[key]["http"]);
        }

        foreach (var key in new[] { "esign", "scarlet" })
        {
            Assert.Null(links[key]["https"]);
            Assert.Null(links[key]["http"]);
        }

        // ui.repositoryAddLink is the same link.
        foreach (var key in InstallerKeys.All) Assert.Equal(links[key]["https"]?.ToJsonString(), links[key]["legacy"]?.ToJsonString());

        Assert.All(r["refused"]!.AsArray(), ok => Assert.True(Bool(ok)));
        Assert.Null(r["unknownInstaller"]);
        Assert.Null(r["inheritedName"]);

        Assert.Equal("btn btn-link", Str(r["custom"]!["cls"]));
        Assert.Equal("Add to SideStore (published apps from Example Repo)", Str(r["custom"]!["text"]));
        Assert.Equal(" (published apps from Example Repo)", Str(r["custom"]!["hidden"])); // visually hidden
        // Following an add link remembers that installer.
        Assert.Equal("sidestore", Str(r["click"]!["stored"]));
        Assert.Equal(["sidestore"], Strings(r["click"]!["events"]));
    }

    /* ---------- copy ---------- */

    private static void AssertCopied(JsonNode r)
    {
        Assert.Null(r["threw"]);
        Assert.True(Bool(r["result"]));
        Assert.Equal("""[{"kind":"success","text":"Copied to clipboard"}]""", r["toasts"]!.ToJsonString());
        Assert.Equal(0, Int(r["buffersLeft"]));
    }

    private static void AssertCopyFailed(JsonNode r)
    {
        Assert.Null(r["threw"]);
        Assert.False(Bool(r["result"]));
        Assert.Equal(CopyFailed, Str(r["toasts"]!.AsArray().Single()!["text"]));
        Assert.Equal("error", Str(r["toasts"]![0]!["kind"]));
        Assert.Equal(CopyFailed, Str(r["live"])); // announced to screen readers as well
        Assert.Equal(0, Int(r["buffersLeft"]));
    }

    [NodeFact]
    public void Copy_uses_the_clipboard_api_first_and_confirms_it()
    {
        var r = Copy.Value["clipboardApi"]!;
        AssertCopied(r);
        Assert.Equal(["some text"], Strings(r["written"]));
        Assert.Empty(r["exec"]!.AsArray()); // the legacy path is not touched
        Assert.Equal("#elsewhere", Str(r["active"])); // focus stays where it was
    }

    [NodeTheory]
    [InlineData("rejectedThenLegacy")]
    [InlineData("throwsThenLegacy")]
    [InlineData("absentThenLegacy")]
    public void Copy_falls_back_to_the_legacy_path_with_a_field_ios_can_copy_from(string scenario)
    {
        var r = Copy.Value[scenario]!;
        AssertCopied(r);
        var exec = r["exec"]!.AsArray().Single()!;
        Assert.Equal("copy", Str(exec["command"]));
        Assert.Equal("TEXTAREA", Str(exec["tag"]));
        Assert.Equal("some text", Str(exec["value"]));
        Assert.False(Bool(exec["readonly"])); // iOS does not select text in a read-only field
        Assert.False(Bool(exec["hidden"])); // rendered: moved off screen by .copy-buffer, not display: none
        Assert.Equal("copy-buffer", Str(exec["cls"]));
        Assert.Equal("[0,9]", exec["selection"]!.ToJsonString()); // setSelectionRange over the whole text
        Assert.Equal("#elsewhere", Str(r["active"])); // focus returns to where it was
    }

    [NodeTheory]
    [InlineData("bothFail", true)]
    [InlineData("legacyThrows", true)]
    [InlineData("nothingAvailable", false)]
    public void Copy_that_fails_resolves_false_says_so_and_selects_the_field_for_manual_copying(string scenario, bool legacyTried)
    {
        var r = Copy.Value[scenario]!;
        AssertCopyFailed(r);
        Assert.Equal(legacyTried ? 1 : 0, r["exec"]!.AsArray().Count);
        Assert.Equal("#field", Str(r["active"]));
        Assert.Equal("[0,43]", r["fieldSelection"]!.ToJsonString()); // the whole URL is selected
    }

    [NodeFact]
    public void Copy_without_a_field_still_fails_quietly_and_inside_a_dialog_keeps_its_buffer_in_the_dialog()
    {
        var bare = Copy.Value["failWithoutInput"]!;
        AssertCopyFailed(bare);
        Assert.Equal("#elsewhere", Str(bare["active"]));

        // No Clipboard API (or one that throws at once): the legacy copy happens while the click is still being handled,
        // which some browsers require. After an asynchronous refusal it can only happen afterwards.
        Assert.Equal([1, 1, 0], Copy.Value["legacyRanBeforeReturn"]!.AsArray().Select(Int));

        // Bootstrap's focus trap would pull focus out of a buffer placed outside the open dialog.
        var dialog = Copy.Value["legacyInsideDialog"]!;
        AssertCopied(dialog);
        Assert.True(Bool(dialog["exec"]![0]!["insideModal"]));
        Assert.Equal("#inside", Str(dialog["active"]));
    }

    [NodeFact]
    public void Copy_field_keeps_its_markup_says_copied_for_two_seconds_and_never_leaves_a_rejected_promise()
    {
        var c = Copy.Value;
        foreach (var name in new[] { "fieldCopiedDom", "fieldFailedDom" })
        {
            Assert.Equal("input-group", Str(c[name]!["cls"]));
            Assert.Equal(["INPUT", "BUTTON"], Strings(c[name]!["children"]));
            Assert.Equal("repo-url", Str(c[name]!["inputId"]));
            Assert.True(Bool(c[name]!["readonly"]));
        }

        var ok = c["fieldCopied"]!;
        Assert.Equal(["https://sideload.test/repo.json"], Strings(ok["written"]));
        // Before the click, after it, 1.999 s later, 2 s later.
        Assert.Equal([" Copy Repository URL", " Copied Repository URL", " Copied Repository URL", " Copy Repository URL"], Strings(ok["labels"]));

        var failed = c["fieldFailed"]!;
        Assert.Equal(CopyFailed, Str(failed["live"]));
        Assert.All(Strings(failed["labels"]), l => Assert.Equal(" Copy Repository URL", l));
        Assert.Equal("#repo-url", Str(failed["active"]));
        Assert.Equal("[0,31]", failed["inputSelection"]!.ToJsonString());

        // Across every case above: no promise was left rejected without a handler.
        Assert.Empty(c["unhandled"]!.AsArray());
    }

    /* ---------- what a feed contains ---------- */

    private static JsonNode Failure(string name)
    {
        var r = Network.Value[name]!;
        Assert.True(r["error"] is not null, $"{name}: expected a rejection, got {r.ToJsonString()}");
        return r["error"]!;
    }

    [NodeFact]
    public void Feed_info_reads_the_feeds_headers_with_one_head_request()
    {
        var r = Network.Value["infoHeaders"]!;
        Assert.Equal(["HEAD /custom/altstore.json"], Strings(r["requests"]));
        Assert.Equal(12, Int(r["ok"]!["entries"]));
        Assert.Equal("gen-7", Str(r["ok"]!["generation"]));
        Assert.Equal("2026-12-18T10:00:00.000Z", Str(r["ok"]!["lastModified"]));
        Assert.Equal(345, Int(r["ok"]!["bytes"]));

        // Headers the server did not send are unknown (null), never zero.
        var bare = Network.Value["infoBare"]!["ok"]!;
        foreach (var name in new[] { "entries", "generation", "lastModified", "bytes" }) Assert.Null(bare[name]);
    }

    [NodeFact]
    public void Feed_info_failures_are_api_errors_without_an_automatic_retry()
    {
        var notFound = Failure("infoNotFound");
        Assert.Equal("ApiError", Str(notFound["name"]));
        Assert.Equal(404, Int(notFound["status"]));
        Assert.Equal("Not found", Str(notFound["title"])); // a HEAD answer has no body: the default title

        var limited = Failure("infoRateLimited");
        Assert.Equal(429, Int(limited["status"]));
        Assert.Equal("Too many requests", Str(limited["title"]));
        Assert.Equal(7, Int(limited["retryAfter"]));
        Assert.Equal(["HEAD /custom/altstore.json"], Strings(Network.Value["infoRateLimited"]!["requests"])); // not repeated

        var network = Failure("infoNetwork");
        Assert.Equal(0, Int(network["status"]));
        Assert.Equal("Network error", Str(network["title"]));

        // Nothing answers for 20 seconds: a timeout, and the request is aborted.
        Assert.True(Bool(Network.Value["infoTimeoutWaitedForTimeout"])); // still waiting after 19.999 s
        var timeout = Failure("infoTimeout");
        Assert.Equal(0, Int(timeout["status"]));
        Assert.Equal("Request timed out", Str(timeout["title"]));
        Assert.Equal(["HEAD /custom/altstore.json (aborted)"], Strings(Network.Value["infoTimeout"]!["requests"]));

        // The caller's abort is passed through as an AbortError, not dressed up as a failure.
        Assert.Equal("AbortError", Str(Failure("infoAborted")["name"]));
        Assert.Equal(["HEAD /custom/altstore.json (aborted)"], Strings(Network.Value["infoAborted"]!["requests"]));

        // Only feeds of this site are requested.
        foreach (var name in new[] { "infoOtherOrigin", "infoNotAUrl" })
        {
            Assert.Equal(400, Int(Failure(name)["status"]));
            Assert.Empty(Network.Value[name]!["requests"]!.AsArray());
        }
    }

    [NodeFact]
    public void Feed_info_reads_the_reason_of_a_503_with_one_get_because_a_head_answer_has_no_body()
    {
        var none = Failure("infoNoPublication");
        Assert.Equal(503, Int(none["status"]));
        Assert.Equal("No publication yet", Str(none["title"]));
        Assert.Equal("The first catalog has not been published.", Str(none["detail"]));
        Assert.Equal(["HEAD /custom/altstore.json", "GET /custom/altstore.json"], Strings(Network.Value["infoNoPublication"]!["requests"]));

        // The catalog was published between the two requests: the GET's headers answer, and its body is not downloaded.
        var recovered = Network.Value["infoRecovers"]!;
        Assert.Equal(4, Int(recovered["ok"]!["entries"]));
        Assert.Equal("gen-8", Str(recovered["ok"]!["generation"]));
        Assert.Equal(["HEAD /custom/altstore.json", "GET /custom/altstore.json (aborted)"], Strings(recovered["requests"]));
    }

    /// <summary>
    /// The server sends Retry-After with the 503 of a snapshot it could not read (CustomRepoEndpoints.RetryAfterSeconds)
    /// and not with "No publication yet". That header is on the HEAD answer too, so the reason is known without a body:
    /// asking again at once would only double the load on a server that asked for a wait, and the use of the rate limit.
    /// </summary>
    [NodeFact]
    public void Feed_info_sends_nothing_more_after_a_503_that_names_a_retry_time()
    {
        var unavailable = Failure("infoUnavailable");
        Assert.Equal(503, Int(unavailable["status"]));
        Assert.Equal("Temporarily unavailable", Str(unavailable["title"]));
        Assert.Equal(5, Int(unavailable["retryAfter"]));
        Assert.Equal(["HEAD /custom/altstore.json"], Strings(Network.Value["infoUnavailable"]!["requests"]));

        // Not even when the GET would have been answered, and not for a wait of 0 seconds (0 is a stated time, not "none").
        foreach (var (name, seconds) in new[] { ("infoRetryLater", 5), ("infoRetryNow", 0) })
        {
            var error = Failure(name);
            Assert.Equal("ApiError", Str(error["name"]));
            Assert.Equal(503, Int(error["status"]));
            Assert.Equal(seconds, Int(error["retryAfter"]));
            Assert.Equal(["HEAD /custom/altstore.json"], Strings(Network.Value[name]!["requests"]));
        }

        // The block shows the same thing with that one request; before the first publication it needs the second one.
        Assert.Equal("Could not check this feed right now.", Str(Panel.Value["unavailable"]!["count"]!["text"]));
        Assert.Equal(["HEAD /custom/sidestore/limit=1000_sources=12.json"], Strings(Panel.Value["unavailable"]!["requests"]));
        Assert.Equal(
            ["HEAD /custom/sidestore/limit=1000_sources=12.json", "GET /custom/sidestore/limit=1000_sources=12.json"],
            Strings(Panel.Value["noPublication"]!["requests"]));
    }

    [NodeFact]
    public void Feed_preview_reports_entries_size_names_and_a_bounded_excerpt()
    {
        var apps = Network.Value["previewApps"]!;
        Assert.Equal(["GET /custom/altstore.json"], Strings(apps["requests"]));
        Assert.Equal(25, Int(apps["ok"]!["entries"])); // no X-Entries: the length of the apps array
        Assert.Equal(Int(apps["expected"]!["bytes"]), Int(apps["ok"]!["bytes"])); // UTF-8 bytes, not characters
        var names = StringArray(apps["ok"]!["names"]);
        Assert.Equal(20, names.Length); // the first 20 names that are text
        Assert.Equal("Café ☕ 😀", names[0]);
        Assert.Equal("App 4", names[1]); // { name: 5 } and an entry without a name are skipped
        Assert.Equal("App 22", names[^1]);
        Assert.Equal(Str(apps["expected"]!["excerpt"]), Str(apps["ok"]!["excerpt"])); // pretty-printed with two spaces
        Assert.False(Bool(apps["ok"]!["truncated"]));

        // The server's own numbers win over what the body suggests.
        var headers = Network.Value["previewHeaders"]!["ok"]!;
        Assert.Equal(7, Int(headers["entries"]));
        Assert.Equal(99, Int(headers["bytes"]));

        var big = Network.Value["previewLong"]!["ok"]!;
        Assert.Equal(400, Int(big["entries"]));
        Assert.Equal(20, big["names"]!.AsArray().Count);
        Assert.Equal(4000, Int(big["excerptLength"]));
        Assert.True(Bool(big["excerptIsPrefix"]));
        Assert.True(Bool(big["truncated"]));

        // A format without an apps array: no names, and the entry count stays unknown rather than 0.
        var scarlet = Network.Value["previewNoApps"]!["ok"]!;
        Assert.Null(scarlet["entries"]);
        Assert.Empty(scarlet["names"]!.AsArray());
        Assert.Contains("\"repoName\": \"Sideload\"", Str(scarlet["excerpt"]), StringComparison.Ordinal);

        var text = Network.Value["previewNotJson"]!["ok"]!;
        Assert.Equal("plain text", Str(text["excerpt"]));
        Assert.Equal(10, Int(text["bytes"]));
    }

    [NodeFact]
    public void Feed_preview_failures_carry_the_problem_details()
    {
        var invalid = Failure("previewInvalid");
        Assert.Equal("ApiError", Str(invalid["name"]));
        Assert.Equal(400, Int(invalid["status"]));
        Assert.Equal("Invalid custom repository filter", Str(invalid["title"]));
        Assert.Equal("Must be a whole number from 1 to 1000.", Str(invalid["errors"]!["limit"]![0]));

        var none = Failure("previewNoPublication");
        Assert.Equal("No publication yet", Str(none["title"]));
        Assert.Single(Network.Value["previewNoPublication"]!["requests"]!.AsArray());
    }

    /* ---------- the "Add to installer" block ---------- */

    [NodeFact]
    public void Feed_panel_has_every_documented_hook_and_text()
    {
        var p = Panel.Value["first"]!;
        Assert.Equal("feed-panel", Str(Panel.Value["cls"]));
        Assert.Equal("sf-panel", Str(p["id"])); // ids come from idPrefix
        Assert.Equal("Adds a feed with published apps from Example Repo to your installer. It does not install an app.", Str(p["scope"]));

        Assert.Equal("Installer", Str(p["installerLabel"])); // a visible <label for> the select
        Assert.Equal(InstallerKeys.All, Strings(p["options"]));
        Assert.Equal(["AltStore", "SideStore", "LiveContainer", "Feather", "ESign", "KSign", "Scarlet"], Strings(p["optionLabels"]));
        Assert.Equal("altstore", Str(p["installer"])); // nothing remembered: the first installer
        Assert.Equal("{}", Panel.Value["firstStored"]!.ToJsonString()); // showing the block stores nothing

        const string url = Origin + "/custom/altstore/limit=1000_sources=12.json";
        Assert.Equal(url, Str(p["url"]));
        Assert.True(Bool(p["urlReadonly"]));
        Assert.Equal("sf-url", Str(p["urlId"]));
        Assert.Equal(" Copy feed URL", Str(p["copy"]));

        Assert.Equal("altstore://source?url=" + Encoded(url), Str(p["add"]!["href"]));
        Assert.Equal("Add to AltStore (published apps from Example Repo)", Str(p["add"]!["text"]));
        Assert.Contains("btn-primary", Str(p["add"]!["cls"]), StringComparison.Ordinal);
        Assert.True(Bool(p["addIsFirstAction"]));
        Assert.Null(p["noLink"]);

        Assert.Equal("Nothing opened? Copy the URL and add it in AltStore. Steps for AltStore", Str(p["help"]));
        Assert.Equal("/install#install-altstore", Str(p["helpLink"]!["href"]));
        Assert.Equal(Untested, Str(p["untested"]!["text"]));
        Assert.False(Bool(p["untested"]!["hidden"]));

        Assert.Equal(url, Str(p["json"]!["href"]));
        Assert.StartsWith("Open feed JSON", Str(p["json"]!["text"]), StringComparison.Ordinal);
        Assert.Equal("_blank", Str(p["json"]!["target"]));
        Assert.Equal("noopener noreferrer nofollow", Str(p["json"]!["rel"]));
        Assert.Equal("Customize in builder", Str(p["builder"]!["text"]));
        Assert.Equal("/builder?installer=altstore&sources=12", Str(p["builder"]!["href"]));

        // The count line is a polite live region: "Checking…" first, then what the feed's X-Entries says.
        Assert.Equal("Checking this feed…", Str(Panel.Value["checking"]!["text"]));
        Assert.Equal("polite", Str(p["count"]!["live"]));
        Assert.Equal("This feed contains 3 app entries.", Str(p["count"]!["text"]));
    }

    [NodeFact]
    public void Feed_panel_follows_the_chosen_installer_and_remembers_it()
    {
        var side = Panel.Value["sidestore"]!;
        const string url = Origin + "/custom/sidestore/limit=1000_sources=12.json";
        Assert.Equal("sidestore", Str(side["installer"]));
        Assert.Equal(url, Str(side["url"]));
        Assert.Equal("sidestore://source?url=" + Encoded(url), Str(side["add"]!["href"]));
        Assert.Equal("Nothing opened? Copy the URL and add it in SideStore. Steps for SideStore", Str(side["help"]));
        Assert.Equal("/install#install-sidestore", Str(side["helpLink"]!["href"]));
        Assert.Equal(url, Str(side["json"]!["href"]));
        Assert.Equal("/builder?installer=sidestore&sources=12", Str(side["builder"]!["href"]));
        Assert.Equal("sidestore", Str(Panel.Value["sidestoreStored"]));

        Assert.Equal("feather://source/" + Origin + "/custom/feather/limit=1000_sources=12.json", Str(Panel.Value["feather"]!["add"]!["href"]));

        // Each change is remembered and announced once, and the feed is checked once per change.
        Assert.Equal(["sidestore", "feather", "esign", "scarlet"], Strings(Panel.Value["events"]));
        Assert.Equal(
            new[] { "altstore", "sidestore", "feather", "esign", "scarlet" }.Select(k => $"HEAD /custom/{k}/limit=1000_sources=12.json"),
            Strings(Panel.Value["requests"]));

        // An installer remembered by another control on the page moves this block too; forgetting leaves it alone.
        Assert.Equal("ksign", Str(Panel.Value["followed"]!["installer"]));
        Assert.StartsWith("ksign://source/", Str(Panel.Value["followed"]!["add"]!["href"]), StringComparison.Ordinal);
        Assert.Equal("ksign", Str(Panel.Value["afterForget"]));
    }

    [NodeTheory]
    [InlineData("esign", "ESign")]
    [InlineData("scarlet", "Scarlet")]
    public void Feed_panel_says_why_an_installer_has_no_add_link(string key, string label)
    {
        var p = Panel.Value[key]!;
        Assert.Null(p["add"]); // no a[data-feed-add] at all
        Assert.Equal($"{label} has no add link. Copy the URL and add it in {label}.", Str(p["noLink"]));
        Assert.Equal($"{Origin}/custom/{key}/limit=1000_sources=12.json", Str(p["url"])); // the URL is still there to copy
        Assert.Equal($"/install#install-{key}", Str(p["helpLink"]!["href"]));
        Assert.DoesNotContain("Nothing opened?", Str(p["help"]), StringComparison.Ordinal);
        Assert.True(Bool(p["untested"]!["hidden"])); // the note is about the button, and there is none
    }

    [NodeFact]
    public void Feed_panel_explains_a_missing_add_link_when_the_site_is_not_served_over_https()
    {
        // Feather and KSign read a raw https URL; on a plain-http host there is no link to offer, and the reason is not
        // "this installer has no add link".
        var feather = Panel.Value["plainHttp"]!["feather"]!;
        Assert.Null(feather["add"]);
        Assert.Equal("An add link for Feather needs an https address. Copy the URL and add it in Feather.", Str(feather["noLink"]));
        Assert.Equal("http://sideload.test/custom/feather/limit=1000_sources=12.json", Str(feather["url"]));
        Assert.True(Bool(feather["untested"]!["hidden"]));

        var altstore = Panel.Value["plainHttp"]!["altstore"]!;
        Assert.Equal("altstore://source?url=" + Encoded("http://sideload.test/custom/altstore/limit=1000_sources=12.json"), Str(altstore["add"]!["href"]));
        Assert.Null(altstore["noLink"]);
    }

    [NodeFact]
    public void Feed_panel_count_line_says_what_the_feed_contains_or_that_it_could_not_be_checked()
    {
        string? Text(string name) => Str(Panel.Value[name]!["count"]!["text"]);
        string? AddClass(string name) => Str(Panel.Value[name]!["add"]!["cls"]);

        Assert.Equal("This feed contains 1 app entry.", Text("one"));
        Assert.Equal("This feed contains 1000 app entries.", Text("many"));

        // The harness panel is limited to one source, so the line also says why such a feed can be empty.
        Assert.Equal("This feed is currently empty. Some installers reject an empty feed. A feed carries one link per version, "
                     + "so a version that another source also lists can appear under that source instead. "
                     + "A source that has been offline for a long time is left out of feeds.", Text("empty"));
        // Not for a source the caller knows lists no apps, and not for a feed without a source filter.
        Assert.Equal("This feed is currently empty. Some installers reject an empty feed.", Text("emptyNoApps"));
        Assert.Equal("This feed is currently empty. Some installers reject an empty feed.", Text("emptyNoSources"));
        var note = Panel.Value["emptyNote"]!;
        Assert.Equal("", Str(note["none"]));
        Assert.Equal("", Str(note["nul"]));
        Assert.Equal("", Str(note["category"]));
        Assert.Equal("", Str(note["invalid"]));
        Assert.StartsWith(" A feed carries one link per version,", Str(note["source"]), StringComparison.Ordinal);
        Assert.Contains("btn-outline-primary", AddClass("empty"), StringComparison.Ordinal); // no longer the primary action
        Assert.DoesNotMatch(@"\bbtn-primary\b", AddClass("empty")!);
        Assert.Matches(@"\bbtn-primary\b", AddClass("many")!);

        // No X-Entries header: the count is unknown, so nothing is claimed (the line is hidden), never "0".
        Assert.Equal("", Text("unknown"));
        Assert.True(Bool(Panel.Value["unknown"]!["count"]!["hidden"]));

        foreach (var name in new[] { "network", "rateLimited", "serverError", "unavailable" })
            Assert.Equal("Could not check this feed right now.", Text(name));
        Assert.Equal("No catalog has been published yet.", Text("noPublication"));
        Assert.Single(Panel.Value["rateLimited"]!["requests"]!.AsArray()); // a 429 is not retried

        // A check overtaken by an installer change is aborted and never shown as a failure.
        var overtaken = Panel.Value["overtaken"]!;
        Assert.Equal("Checking this feed…", Str(overtaken["whileWaiting"]!["text"]));
        Assert.Equal("This feed contains 5 app entries.", Str(overtaken["count"]!["text"]));
        Assert.Equal(
            ["HEAD /custom/altstore/limit=1000_sources=12.json (aborted)", "HEAD /custom/livecontainer/limit=1000_sources=12.json"],
            Strings(overtaken["requests"]));
    }

    [NodeFact]
    public void Feed_panel_starts_with_the_remembered_installer_and_an_explicit_one_wins_without_being_stored()
    {
        Assert.Equal("livecontainer", Str(Panel.Value["remembered"]!["installer"]));

        var o = Panel.Value["override"]!;
        Assert.Equal("ksign", Str(o["installer"]));
        Assert.Equal("livecontainer", Str(o["stored"])); // e.g. ?installer= on the builder: shown, not remembered
        Assert.Equal("ksign", Str(o["storedAfterAddClick"])); // using the Add link is a choice
        Assert.Single(o["requests"]!.AsArray()); // and the click does not check the feed again

        // Storage that refuses: the block works, nothing is remembered.
        var n = Panel.Value["noStorage"]!;
        Assert.Equal("sidestore", Str(n["installer"]));
        Assert.StartsWith("sidestore://source?url=", Str(n["add"]!["href"]), StringComparison.Ordinal);
        Assert.Null(n["preferred"]);
    }

    [NodeFact]
    public void Feed_panel_options_leave_out_the_builder_link_and_the_count_and_invalid_filters_offer_no_url()
    {
        var plain = Panel.Value["plain"]!;
        Assert.Null(plain["builder"]);
        Assert.Null(plain["count"]);
        Assert.Empty(plain["requests"]!.AsArray()); // count: false makes no request
        Assert.Equal(Origin + "/custom/altstore.json", Str(plain["url"])); // no filter: the short URL
        Assert.Equal("all-url", Str(plain["urlId"]));

        var invalid = Panel.Value["invalid"]!;
        Assert.Equal("", Str(invalid["url"]));
        Assert.Null(invalid["add"]);
        Assert.Null(invalid["noLink"]); // AltStore has an add link; the filters are the problem
        Assert.False(string.IsNullOrWhiteSpace(Str(invalid["invalidText"])));
        Assert.Null(invalid["json"]!["href"]);
        Assert.True(Bool(invalid["copyDisabled"]));
        Assert.Empty(invalid["requests"]!.AsArray());
    }

    [NodeFact]
    public void Feed_panel_copy_button_copies_the_url_and_on_failure_selects_the_field()
    {
        var ok = Panel.Value["copied"]!;
        Assert.Equal([Origin + "/custom/altstore/limit=1000_sources=12.json"], Strings(ok["written"]));
        Assert.Equal(" Copied feed URL", Str(ok["button"]));
        Assert.Equal("Copied to clipboard", Str(ok["toasts"]![0]!["text"]));

        var failed = Panel.Value["copyFailed"]!;
        Assert.Equal("#sf-url", Str(failed["active"]));
        Assert.Equal("[0,64]", failed["selection"]!.ToJsonString());
        Assert.Equal(CopyFailed, Str(failed["toasts"]![0]!["text"]));
        Assert.Equal(CopyFailed, Str(failed["live"]));
    }

    [NodeFact]
    public void Feed_dialog_is_built_on_first_show_labelled_and_returns_focus_to_its_opener()
    {
        var r = SiteScripts.Run("feedDialog");
        Assert.Equal(0, Int(r["before"]!["modals"])); // nothing in the page until it is shown
        Assert.Equal(0, Int(r["before"]!["requests"]));
        Assert.Equal(["show"], Strings(r["before"]!["keys"]));

        var open = r["open"]!;
        Assert.Equal(1, Int(open["modals"]));
        Assert.Equal("dialog", Str(open["role"]));
        Assert.Equal("Add to your installer", Str(open["title"])); // aria-labelledby points at the title
        Assert.Equal("H2", Str(open["titleTag"]));
        Assert.True(Bool(open["fullscreen"])); // modal-fullscreen-sm-down
        Assert.Contains("feed-dialog", Str(open["cls"]), StringComparison.Ordinal); // site.css sizes its footer button
        Assert.Equal("Close", Str(open["closeLabel"]));
        Assert.Equal(1, Int(open["shown"]));
        Assert.True(Bool(open["focusInside"]));
        Assert.Equal(1, Int(open["requests"]));

        // The same block as ui.feeds.panel, with the remembered installer.
        var panel = open["panel"]!;
        Assert.Equal("dlg-panel", Str(panel["id"]));
        Assert.Equal("Adds a feed with published games to your installer. It does not install an app.", Str(panel["scope"]));
        Assert.Equal("sidestore", Str(panel["installer"]));
        Assert.Equal(Origin + "/custom/sidestore/categories=games_limit=1000.json", Str(panel["url"]));
        Assert.Equal("This feed contains 9 app entries.", Str(panel["count"]!["text"]));
        Assert.Equal("Nothing opened? Copy the URL and add it in SideStore. Steps for SideStore", Str(panel["help"]));
        Assert.Equal(Untested, Str(panel["untested"]!["text"]));
        Assert.Equal("/builder?installer=sidestore&categories=games", Str(panel["builder"]!["href"]));

        Assert.Equal("#opener", Str(r["closed"]!["active"])); // focus goes back to the button that opened it
        Assert.Equal(1, Int(r["closed"]!["requests"])); // closed: an installer change elsewhere checks nothing

        // Shown again: the same dialog, now with the installer remembered meanwhile, checked once more.
        var again = r["reopened"]!;
        Assert.Equal(1, Int(again["modals"]));
        Assert.Equal(1, Int(again["built"]));
        Assert.Equal(2, Int(again["shown"]));
        Assert.Equal("altstore", Str(again["installer"]));
        Assert.Equal(
            ["HEAD /custom/sidestore/categories=games_limit=1000.json", "HEAD /custom/altstore/categories=games_limit=1000.json"],
            Strings(again["requests"]));

        Assert.Equal("#second-opener", Str(r["namedOpener"]!["active"])); // show(element): for browsers that do not focus a clicked button
        Assert.Equal("body", Str(r["openerGone"]!["active"])); // the opener left the page: nothing to return to, no error

        // A dialog does not outlive the control that opens it: disposed and out of the document.
        Assert.Equal(0, Int(r["openerGone"]!["modals"]));
        Assert.Equal([1], r["openerGone"]!["disposed"]!.AsArray().Select(Int));
        // The same object asked again from another control: a new dialog, shown and checked as the first time.
        var rebuilt = r["shownAgain"]!;
        Assert.Equal(1, Int(rebuilt["modals"]));
        Assert.False(Bool(rebuilt["sameElement"]));
        Assert.Equal(2, Int(rebuilt["built"]));
        Assert.Equal([4, 1], rebuilt["shown"]!.AsArray().Select(Int)); // the disposed Modal is not used again
        Assert.Equal("dlg-panel", Str(rebuilt["panel"]!["id"]));
        Assert.Equal("altstore", Str(rebuilt["panel"]!["installer"]));
        Assert.Equal("This feed contains 9 app entries.", Str(rebuilt["panel"]!["count"]!["text"]));
        Assert.Equal(5, Int(rebuilt["requests"])); // one check per show
    }

    /// <summary>
    /// A dialog's ids come from idPrefix, and a list page builds its rows again (filter, sort, back) with the same
    /// prefixes. A dialog left in the document by the old row would give the new one's labels and title the same ids:
    /// "for" and aria-labelledby name the first element with an id, which is the old, hidden one (WCAG 1.3.1, 4.1.2).
    /// </summary>
    [NodeFact]
    public void Feed_dialog_of_a_rebuilt_row_replaces_the_old_one_so_ids_stay_unique_and_labels_name_what_is_shown()
    {
        var r = SiteScripts.Run("feedDialogRows");
        string[] labels = ["Installer: select", "Feed URL: input"];

        var rebuilt = r["rebuilt"]!;
        Assert.Equal(1, Int(rebuilt["modals"]));
        Assert.Equal(1, Int(rebuilt["panels"]));
        Assert.Equal(1, Int(rebuilt["shown"]));
        Assert.Empty(rebuilt["duplicateIds"]!.AsArray());
        Assert.Equal(labels, Strings(rebuilt["labels"])); // each label names the control in the dialog on screen
        Assert.True(Bool(rebuilt["titleInside"]));       // and aria-labelledby its own title
        Assert.Equal(Origin + "/custom/altstore/limit=1000_sources=12.json", Str(rebuilt["url"]));
        Assert.Equal(2, Int(rebuilt["built"]));
        Assert.Equal([1, 0], rebuilt["disposed"]!.AsArray().Select(Int)); // the old Modal was disposed, not only detached

        // Two controls in the page with one idPrefix: the dialog belongs to the one opened last, and each builds anew.
        var same = r["samePrefix"]!;
        Assert.Equal(1, Int(same["modals"]));
        Assert.Empty(same["duplicateIds"]!.AsArray());
        Assert.Equal(labels, Strings(same["labels"]));
        Assert.Equal(Origin + "/custom/sidestore/categories=apps_limit=1000.json", Str(same["url"]));
        var back = r["samePrefixBack"]!;
        Assert.Equal(1, Int(back["modals"]));
        Assert.Empty(back["duplicateIds"]!.AsArray());
        Assert.Equal(labels, Strings(back["labels"]));
        Assert.Equal(Origin + "/custom/sidestore/categories=games_limit=1000.json", Str(back["url"]));

        // Asked for while the other is still on screen (only a script can do that: a modal covers the page): the Modal
        // in use is not disposed under Bootstrap. It goes when it has closed, and the page is consistent again.
        var whileOpen = r["whileOpen"]!;
        Assert.Equal(2, Int(whileOpen["shown"]));
        Assert.Equal([0, 0], whileOpen["disposed"]!.AsArray().Select(Int).TakeLast(2));
        var after = r["afterFirstCloses"]!;
        Assert.Equal(1, Int(after["modals"]));
        Assert.Equal(1, Int(after["shown"]));
        Assert.Empty(after["duplicateIds"]!.AsArray());
        Assert.Equal(labels, Strings(after["labels"]));
        Assert.Equal([1, 0], after["disposed"]!.AsArray().Select(Int).TakeLast(2));
        Assert.Equal(1, Int(r["end"]!["modals"])); // closed with its opener in the page: kept
    }

    [NodeFact]
    public void Feed_dialog_does_not_stay_in_the_page_after_the_row_that_opens_it_is_gone()
    {
        var r = SiteScripts.Run("feedDialogRows");

        // Closed while its row is there: kept for the next time, and focus is back on the row's button.
        var kept = r["closedWithRow"]!;
        Assert.Equal(1, Int(kept["modals"]));
        Assert.Equal(0, Int(kept["shown"]));
        Assert.Equal("button:Add feed: Repo 12", Str(kept["active"]));

        // The row is removed. The next installer change removes its dialog instead of keeping a hidden block in step.
        var changed = r["afterInstallerChange"]!;
        Assert.Equal(0, Int(changed["modals"]));
        Assert.Equal(0, Int(changed["panels"]));
        Assert.Equal([1, 1], changed["disposed"]!.AsArray().Select(Int));
        Assert.Equal(0, Int(r["requestsForGoneRow"]));

        // Without an installer change, building another row's dialog does the same.
        var other = r["otherRow"]!;
        Assert.Equal(1, Int(other["modals"]));
        Assert.Equal(1, Int(other["panels"]));
        Assert.Equal(Origin + "/custom/sidestore/limit=1000_sources=16.json", Str(other["url"]));
        Assert.Equal([1, 1, 1, 0], other["disposed"]!.AsArray().Select(Int));

        // The row goes while its dialog is open: the dialog stays usable until it closes, then it is removed.
        var open = r["removedWhileOpen"]!;
        Assert.Equal(1, Int(open["shown"]));
        Assert.Equal(0, Int(open["disposed"]!.AsArray().Select(Int).Last()));
        var closed = r["removedThenClosed"]!;
        Assert.Equal(0, Int(closed["modals"]));
        Assert.Equal(0, Int(closed["panels"]));
        Assert.Equal("body", Str(closed["active"]));
        Assert.All(closed["disposed"]!.AsArray().Select(Int), n => Assert.Equal(1, n)); // each exactly once
    }

    /// <summary>
    /// Bootstrap's script may fail to load. The button must not throw, must not leave a half-built dialog that trips the
    /// next tap, and must not ask the server for a feed nobody will see.
    /// </summary>
    [NodeFact]
    public void Feed_dialog_without_bootstrap_builds_and_requests_nothing_and_says_so()
    {
        const string failed = "This dialog could not be opened. Reload the page and try again.";
        var r = SiteScripts.Run("feedDialogNoBootstrap");
        Assert.Empty(r["errors"]!.AsArray()); // show(), show(opener) and a row's button: nothing thrown

        var direct = r["direct"]!;
        Assert.Equal(0, Int(direct["modals"]));
        Assert.Equal(0, Int(direct["panels"]));
        Assert.Empty(direct["requests"]!.AsArray());
        var toast = Assert.Single(direct["toasts"]!.AsArray());
        Assert.Equal("error", Str(toast!["kind"]));
        Assert.Equal(failed, Str(toast["text"]));
        Assert.Equal(failed, Str(direct["live"])); // announced to screen readers too
        Assert.Equal("#opener", Str(direct["active"])); // focus stays where it was

        // Every further attempt is the same: no dialog, no request.
        var again = r["again"]!;
        Assert.Equal(0, Int(again["modals"]));
        Assert.Equal(0, Int(again["panels"]));
        Assert.Empty(again["requests"]!.AsArray());
        Assert.Equal(3, again["toasts"]!.AsArray().Count);
        Assert.All(again["toasts"]!.AsArray(), t => Assert.Equal(failed, Str(t!["text"])));

        // Nothing was left half-built: once Bootstrap is there, the same object opens its dialog and checks the feed once.
        var later = r["later"]!;
        Assert.Equal(1, Int(later["modals"]));
        Assert.Equal(1, Int(later["panels"]));
        Assert.Equal(["HEAD /custom/altstore.json"], Strings(later["requests"]));
        Assert.Equal([1], later["shown"]!.AsArray().Select(Int));
        Assert.Equal("in the dialog", Str(later["active"]));
    }

    /* ---------- row actions ---------- */

    [NodeFact]
    public void Feed_quick_offers_a_direct_link_only_for_a_remembered_installer_with_an_add_link()
    {
        var q = Quick.Value;
        foreach (var name in new[] { "nothingRemembered", "rememberedWithoutScheme", "notDirect", "noStorage" })
        {
            Assert.Equal("feed-quick", Str(q[name]!["cls"]));
            Assert.Equal(["button[more]"], Strings(q[name]!["children"]));
            Assert.Null(q[name]!["add"]);
            Assert.Equal("Add feed: Example Repo", Str(q[name]!["more"])); // ": Example Repo" is visually hidden
        }

        var direct = q["remembered"]!;
        Assert.Equal(["a[add]", "button[more]"], Strings(direct["children"]));
        Assert.Equal("Add to SideStore (Example Repo)", Str(direct["add"]!["text"]));
        Assert.Equal("sidestore://source?url=" + Encoded(Origin + "/custom/sidestore/limit=1000_sources=12.json"), Str(direct["add"]!["href"]));
        Assert.Equal("btn btn-primary btn-sm", Str(direct["add"]!["cls"]));
        Assert.Equal("More ways to add Example Repo", Str(direct["more"]));

        Assert.Equal("More", Str(q["noName"]!["more"]));
    }

    [NodeFact]
    public void Feed_quick_follows_the_remembered_installer_without_replacing_what_is_in_use()
    {
        var steps = Quick.Value["steps"]!.AsArray().ToDictionary(s => Str(s!["step"])!, s => s!);
        Assert.Equal(["button[more]"], Strings(steps["start"]["children"]));

        // 'ih:installer': every row in the page re-renders.
        Assert.Equal(["a[add]", "button[more]"], Strings(steps["altstore"]["children"]));
        Assert.Equal(["a[add]", "button[more]"], Strings(steps["altstore"]["other"]));
        Assert.StartsWith("altstore://source?url=", Str(steps["altstore"]["add"]!["href"]), StringComparison.Ordinal);

        // Following the link remembers the same installer; the link must not be swapped out under the click.
        Assert.True(Bool(steps["clicked"]["sameLink"]));

        Assert.Equal("Add to KSign (Example Repo)", Str(steps["ksign"]["add"]!["text"]));
        Assert.Equal(["button[more]"], Strings(steps["scarlet"]["children"])); // Scarlet has no add link
        Assert.Equal("Add feed: Example Repo", Str(steps["scarlet"]["more"]));
        Assert.Equal(["button[more]"], Strings(steps["forgotten"]["children"]));
        // The button is the same element throughout, so a dialog can return focus to it.
        Assert.All(steps.Values, s => Assert.True(Bool(s["sameButton"])));
        Assert.Equal(0, Int(Quick.Value["requestsBeforeDialog"])); // rows never check feeds by themselves
    }

    [NodeFact]
    public void Feed_quick_button_opens_the_dialog_for_its_feed_and_gets_focus_back()
    {
        var d = Quick.Value["dialog"]!;
        Assert.Equal(1, Int(d["modals"]));
        Assert.Equal("q12-dialog-panel", Str(d["panel"]!["id"]));
        Assert.Equal("Adds a feed with published apps from Example Repo to your installer. It does not install an app.", Str(d["panel"]!["scope"]));
        Assert.Equal(Origin + "/custom/sidestore/limit=1000_sources=12.json", Str(d["panel"]!["url"]));
        Assert.Equal(["HEAD /custom/sidestore/limit=1000_sources=12.json"], Strings(d["requests"]));
        // Choosing an installer in the dialog changes the row behind it.
        Assert.Equal("Add to LiveContainer (Example Repo)", Str(d["rowAfterChange"]!["add"]!["text"]));
        Assert.True(Bool(d["focusBackOnButton"])); // even though the click did not focus the button (Safari)
        Assert.Equal(1, Int(d["modalsAfterSecondOpen"])); // one dialog per row, reused
    }

    /// <summary>
    /// Sources with AltStore remembered, a source page where SideStore is chosen, then Back: the list comes back from
    /// the back-forward cache and heard no 'ih:installer'. Its rows kept "Add to AltStore" (following that link stored
    /// AltStore again and undid the choice) until the page was reloaded.
    /// </summary>
    [NodeFact]
    public void Feed_rows_and_blocks_follow_the_stored_installer_when_a_page_returns_from_the_back_forward_cache()
    {
        var r = BackForward.Value;
        Assert.Equal("Add to AltStore (Example Repo)", Str(r["start"]!["quick"]!["add"]!["text"]));
        Assert.Equal("altstore", Str(r["start"]!["panel"]));

        // Storage alone changes nothing in a live page, and neither does the pageshow that follows an ordinary load.
        foreach (var step in new[] { "untouched", "ordinaryShow" })
        {
            Assert.Equal("Add to AltStore (Example Repo)", Str(r[step]!["quick"]!["add"]!["text"]));
            Assert.Equal("altstore", Str(r[step]!["panel"]));
            Assert.Equal(Int(r["start"]!["requests"]), Int(r[step]!["requests"]));
        }

        // Restored from the cache: the row and the block show the installer that is stored now.
        Assert.Equal("Add to SideStore (Example Repo)", Str(r["restored"]!["quick"]!["add"]!["text"]));
        Assert.StartsWith("sidestore://source?url=", Str(r["restored"]!["quick"]!["add"]!["href"]), StringComparison.Ordinal);
        Assert.Equal("sidestore", Str(r["restored"]!["panel"]));
        Assert.Equal(Int(r["start"]!["requests"]) + 1, Int(r["restored"]!["requests"])); // the block checks its new feed once
        Assert.Equal(Int(r["restored"]!["requests"]), Int(r["restoredAgain"]!["requests"]));

        // Forgotten on the other page: the row offers no direct link; the block keeps the installer it shows.
        Assert.Equal(["button[more]"], Strings(r["forgotten"]!["quick"]!["children"]));
        Assert.Equal("Add feed: Example Repo", Str(r["forgotten"]!["quick"]!["more"]));
        Assert.Equal("sidestore", Str(r["forgotten"]!["panel"]));

        // Getting in step is reading only: nothing is stored and no 'ih:installer' is sent.
        Assert.Empty(r["events"]!.AsArray());
        Assert.Null(r["stored"]);
    }

    /* ---------- Sources page state ---------- */

    [NodeFact]
    public void Sources_state_is_read_from_a_url_in_the_apis_spelling_with_unknown_values_dropped()
    {
        var longQ = new string('a', 150);
        var queries = new[]
        {
            "q=%20repo%20&status=active&trust=publisherverified&category=GAMES&sort=appsdesc",
            "status=Degraded&trust=CommunityReviewed&category=developer-tools&sort=ChangedDesc",
            "status=broken&trust=verified&category=bogus&sort=random",
            "sort=EntriesDesc", "sort=entriesasc", "sort=Name", "sort=AppsAsc",
            "q=" + longQ,
            "",
            "status=OFFLINE&trust=UNREVIEWED&category=Unknown",
        };
        var stored = new[]
        {
            "/sources", "/sources?q=repo&status=Active", "https://evil.example/sources", "//evil.example/sources", "/sourcesX", "/source/5",
            "/sources#frag", "/sources?q=1#frag", "javascript:alert(1)", "", "/sources/../admin", " /sources",
        };
        var r = SiteScripts.Run("sourcesState", new { queries, stored });
        var read = r["read"]!.AsArray();

        Assert.Equal("""{"q":"repo","status":"Active","trust":"PublisherVerified","category":"games","sort":"AppsDesc"}""", read[0]!.ToJsonString());
        Assert.Equal("""{"q":"","status":"Degraded","trust":"CommunityReviewed","category":"developer-tools","sort":"ChangedDesc"}""", read[1]!.ToJsonString());
        Assert.Equal("""{"q":"","status":"","trust":"","category":"","sort":""}""", read[2]!.ToJsonString());
        Assert.Equal("AppsDesc", Str(read[3]!["sort"])); // links from before the sorts were renamed
        Assert.Equal("AppsAsc", Str(read[4]!["sort"]));
        Assert.Equal("", Str(read[5]!["sort"])); // by name is the default
        Assert.Equal("AppsAsc", Str(read[6]!["sort"]));
        Assert.Equal(new string('a', 100), Str(read[7]!["q"]));
        Assert.Equal("""{"q":"","status":"","trust":"","category":"","sort":""}""", read[8]!.ToJsonString());
        Assert.Equal("""{"q":"","status":"Offline","trust":"Unreviewed","category":"unknown","sort":""}""", read[9]!.ToJsonString());

        Assert.Equal("Active", Str(r["readPage"]!["status"])); // without an argument: the page's own address
        Assert.Equal("repo", Str(r["readPage"]!["q"]));
        Assert.Equal("Unreviewed", Str(r["readString"]!["trust"]));
    }

    [NodeFact]
    public void Sources_return_address_is_stored_only_on_the_list_and_only_a_list_address_is_ever_returned()
    {
        var stored = new[]
        {
            "/sources", "/sources?q=repo&status=Active", "https://evil.example/sources", "//evil.example/sources", "/sourcesX", "/source/5",
            "/sources#frag", "/sources?q=1#frag", "javascript:alert(1)", "", "/sources/../admin", " /sources",
        };
        var r = SiteScripts.Run("sourcesState", new { queries = Array.Empty<string>(), stored });

        Assert.Equal("/sources", Str(r["returnBefore"]));
        Assert.True(Bool(r["remember"]));
        Assert.Equal("/sources?q=repo&status=active", Str(r["stored"])); // sessionStorage "ih-sources-return"
        Assert.Equal("/sources?q=repo&status=active", Str(r["returnAfter"]));

        // Whatever ends up in storage, only /sources or /sources?… comes back out.
        var returns = StringArray(r["returns"]);
        Assert.Equal("/sources", returns[0]);
        Assert.Equal("/sources?q=repo&status=Active", returns[1]);
        for (var i = 2; i < stored.Length; i++) Assert.True(returns[i] == "/sources", $"stored \"{stored[i]}\" came back as {returns[i]}");

        Assert.False(Bool(r["elsewhere"]!["remember"])); // only the list page stores its address
        Assert.Equal("{}", r["elsewhere"]!["stored"]!.ToJsonString());
        Assert.True(Bool(r["bare"]!["remember"]));
        Assert.Equal("/sources", Str(r["bare"]!["stored"])); // /sources/ is stored as /sources

        foreach (var f in r["failing"]!.AsArray())
        {
            Assert.False(Bool(f!["remember"]));
            Assert.Equal("/sources", Str(f["returnHref"]));
        }
    }

    /* ---------- sticky action bar ---------- */

    [NodeFact]
    public void Sticky_action_bar_room_follows_the_bars_real_height()
    {
        var r = SiteScripts.Run("stickyActions");
        Assert.Equal("""[["selection-bar"]]""", r["observed"]!.ToJsonString()); // the page's bar is watched from the start
        Assert.Equal("64px", Str(r["oneRow"]));
        Assert.Equal("113px", Str(r["wrapped"])); // buttons wrapped to a second row: rounded up, never short
        Assert.Equal("", Str(r["hidden"])); // a hidden bar: back to the stylesheet's default
        Assert.Equal("64px", Str(r["shownAgain"]));
        Assert.Equal(0, Int(r["pageWithoutBar"]));
        Assert.Equal("", Str(r["withoutObserver"]));
    }

    /* ---------- variants and hashes ---------- */

    private static object Variant(long id, bool verified = false, string modification = "Original", string? channel = null, long[]? sourceIds = null,
        string? released = null) =>
        new { id, verified, modification, channel, sourceIds, latestReleaseDate = released };

    [NodeFact]
    public void Pick_variant_takes_the_wanted_one_or_orders_by_verified_plain_sources_release_and_id()
    {
        object Case(object?[] variants, object? wanted = null) => new { variants, wanted };
        object[] picks =
        [
            Case([Variant(1, verified: true), Variant(2)], wanted: 2), // the wanted id wins over everything
            Case([Variant(1), Variant(2)], wanted: "2"), // as text, from a URL
            Case([Variant(1), Variant(2, verified: true)], wanted: 99), // unknown id: the default order
            Case([Variant(1, sourceIds: [1, 2, 3]), Variant(2, verified: true, modification: "Modified")]), // verified before anything else
            Case([Variant(1, modification: "Modified", sourceIds: [1, 2, 3]), Variant(2, modification: "OpenSource")]), // then not modified...
            Case([Variant(1, channel: "Beta", sourceIds: [1, 2, 3]), Variant(2)]), // ...and no channel
            Case([Variant(1, modification: "Unknown"), Variant(2, modification: "Modified", sourceIds: [1, 2])]), // "not stated" is not "Modified"
            Case([Variant(1, sourceIds: [1]), Variant(2, sourceIds: [1, 2]), Variant(3)]), // then listed by most sources
            Case([Variant(1, released: "2026-01-01T00:00:00Z"), Variant(2, released: "2026-06-01T00:00:00Z"), Variant(3)]), // then the newest release, none last
            Case([Variant(7), Variant(3), Variant(5)]), // then the lowest id
            Case([]),
        ];
        var hashes = Array.Empty<object>();
        var r = SiteScripts.Run("variants", new { picks, hashes });

        Assert.Equal([2, 2, 2, 2, 2, 2, 1, 2, 2, 3], r["picks"]!.AsArray().Take(10).Select(Int));
        Assert.Null(r["picks"]![10]); // an empty list has nothing to pick
        Assert.Null(r["notAList"]);
    }

    [NodeFact]
    public void Hash_agreement_distinguishes_claimed_from_observed_and_unknown_from_different()
    {
        object Link(string? sha256, bool observed = false) => new { sha256, sha256Observed = observed };
        const string a = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        const string b = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        object[][] hashes =
        [
            [], // no links
            [Link(a, true)], // one link: nothing to compare
            [Link(a), Link(null)], // a link without a hash
            [Link(a), Link("")],
            [Link(a), Link(a)],
            [Link(a), Link(a.ToUpperInvariant())], // case does not matter
            [Link(a), Link(b)],
            [Link(a, true), Link(a, true)],
            [Link(a, true), Link(b, true), Link(a, true)],
            [Link(a, true), Link(a)], // one hash is only claimed: the comparison is of claims
            [Link(a, true), Link(b)],
        ];
        var r = SiteScripts.Run("variants", new { picks = Array.Empty<object>(), hashes });
        Assert.Equal(
            ["unknown", "unknown", "unknown", "unknown", "claimed-same", "claimed-same", "claimed-differ", "observed-same", "observed-differ", "claimed-same", "claimed-differ"],
            Strings(r["hashes"]));
        Assert.Equal("unknown", Str(r["hashNotAList"]));
    }

    /* ---------- labels ---------- */

    [NodeFact]
    public void Status_badges_speak_about_fetching_with_an_icon_and_text()
    {
        var s = Labels.Value["status"]!.AsArray();
        Assert.Equal(["Fetch OK", "Fetch degraded", "Fetch offline", "Pending review", "Unknown"], s.Select(b => Str(b!["text"])));
        Assert.Equal(["circle-check", "circle-alert", "circle-x", "circle-help", "circle-help"], s.Select(b => Str(b!["icon"]))); // never colour alone
        Assert.Equal(
            ["ih-badge ih-badge-success", "ih-badge ih-badge-warning", "ih-badge ih-badge-error", "ih-badge ih-badge-neutral", "ih-badge ih-badge-neutral"],
            s.Select(b => Str(b!["cls"])));
    }

    [NodeFact]
    public void Verified_and_rights_badges_state_provenance_and_nothing_more()
    {
        const string note = "The publisher’s provenance was confirmed. This is not a security review of the app.";
        var verified = Labels.Value["verified"]!.AsArray();
        Assert.Equal(
            ["Publisher verified", "Publisher-verified source", "Publisher-verified build", "Publisher verified", "Publisher verified"],
            verified.Select(b => Str(b!["text"])));
        Assert.All(verified, b => Assert.Equal(note, Str(b!["title"])));

        Assert.Equal(["Publisher verified", "Community reviewed", "Unreviewed"], Labels.Value["trust"]!.AsArray().Select(b => Str(b!["text"])));

        var rights = Labels.Value["rights"]!.AsArray();
        Assert.Equal("Listing permitted", Str(rights[0]!["text"]));
        Assert.NotNull(Str(rights[0]!["icon"]));
        Assert.All(rights.Skip(1), Assert.Null); // any other state, or none: no badge

        // The legend says in visible text what the badges' titles say, so nothing depends on a tooltip.
        var legend = Labels.Value["legend"]!;
        Assert.Equal("DETAILS", Str(legend["tag"]));
        Assert.Equal("label-legend", Str(legend["id"]));
        Assert.Equal("label-legend", Str(legend["cls"]));
        Assert.False(Bool(legend["open"]));
        Assert.Equal("What do these labels mean?", Str(legend["summary"]));
        Assert.Equal(["Fetch status", "Publisher review", "Listing rights"], Strings(legend["terms"]));
        var text = Str(legend["text"])!;
        Assert.Contains(note, text, StringComparison.Ordinal);
        Assert.Contains("recent fetches of the feed succeeded", text, StringComparison.Ordinal);
        Assert.Contains("nothing about the apps", text, StringComparison.Ordinal);
        Assert.Contains("who confirmed where the feed comes from", text, StringComparison.Ordinal);
        Assert.Contains("recorded as permitted", text, StringComparison.Ordinal);
        Assert.Equal(["/transparency#rights"], Strings(legend["links"]));
        Assert.DoesNotMatch(@"(?i)\bsafe\b|\btrusted\b|\bsecure\b", text);
    }

    [NodeFact]
    public void Modification_and_channel_labels_never_invent_a_value()
    {
        Assert.Equal(
            ["Original", "Open source", "Modified", "Build type not stated", "Build type not stated", "Build type not stated", "Build type not stated"],
            Strings(Labels.Value["modification"]));
        Assert.Equal(["Beta", "Nightly", "Stable", null, null, null, null, null], Strings(Labels.Value["channel"]));
    }

    [NodeFact]
    public void Time_shows_the_given_text_for_a_missing_value_and_exact_time_is_empty_for_none()
    {
        var t = Labels.Value["time"]!;
        Assert.Equal("No successful fetch yet", Str(t["none"]!["text"]));
        Assert.Equal("SPAN", Str(t["none"]!["tag"]));
        Assert.Equal("Never updated", Str(t["nonePrefixed"]!["text"]));
        Assert.Equal("No successful fetch yet", Str(t["invalid"]!["text"]));
        // Without the third argument, as before.
        Assert.Equal("Updated unknown", Str(t["prefix"]!["text"]));
        Assert.Equal("Unknown", Str(t["bare"]!["text"]));

        Assert.Equal("TIME", Str(t["value"]!["tag"]));
        Assert.Equal(Str(t["iso"]), Str(t["value"]!["datetime"]));
        Assert.StartsWith("checked ", Str(t["value"]!["text"]), StringComparison.Ordinal); // then the relative time in the browser's language
        Assert.NotEqual("checked unknown", Str(t["value"]!["text"]));

        var exact = Labels.Value["exact"]!;
        Assert.Equal("", Str(exact["none"]));
        Assert.Equal("", Str(exact["invalid"]));
        Assert.False(string.IsNullOrWhiteSpace(Str(exact["value"]))); // the date and time in the browser's language
    }

    [NodeFact]
    public void App_card_options_hide_the_verified_badge_and_add_a_note()
    {
        var c = Labels.Value["cards"]!;
        Assert.Equal(["Publisher verified"], Strings(c["verified"]!["badges"]));
        Assert.Empty(c["verifiedHidden"]!["badges"]!.AsArray());
        Assert.Empty(c["unverified"]!["badges"]!.AsArray());
        Assert.Equal("Also in 2 other sources", StringArray(c["note"]!["meta"])[^1]);
        Assert.DoesNotContain("Also in 2 other sources", Strings(c["verified"]!["meta"]));
        Assert.Equal(c["verified"]!["meta"]!.AsArray().Count + 1, c["note"]!["meta"]!.AsArray().Count);
    }
}
