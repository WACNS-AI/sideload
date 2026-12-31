using System.Text.Json.Nodes;
using IPAHub.Infrastructure.ReadModels;

namespace IPAHub.UnitTests.Web;

/// <summary>
/// Behaviour of the public site's scripts, run for real under Node (<see cref="SiteScripts"/>): client-side filter rules
/// against the API's own parsers on shared cases, list-safe loading/empty/error states, focus after "Load more",
/// Explore with filters from the URL, the status page's announcements across refreshes, and honest empty states.
/// </summary>
public sealed class SiteScriptBehaviourTests
{
    private static string? Str(JsonNode? n) => n?.GetValue<string>();

    private static bool ApiAcceptsSearch(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return true; // no search
        try
        {
            SearchTerms.Parse(text);
            return true;
        }
        catch (QueryValidationException)
        {
            return false;
        }
    }

    public static readonly string[] SearchCases =
    [
        "", "   ", "a", "ab", "abc", " abc ", "the", "the and", "of in to", "go", "go to", "abc def", "ok go", "www", "com", "about",
        "com.example.app", "COM.Example.App", "a.b", "a-b.c", "x.y z", "www.example.com", "-abc", "+abc*", "\"quoted\"", "c++",
        "日本", "日本語", "café", "naïve", "e\u0301te", "über", "ab_c", "a_b", "__", "123", "12", "a1b", "!!!", "...",
        "\U0001D49C\U0001D49C\U0001D49C", "emoji 😀", "😀😀", "x😀y", new string('a', 200), new string('a', 201), "a b c d", "Ab",
    ];

    [NodeFact]
    public void Search_text_is_judged_exactly_as_the_api_judges_it()
    {
        var results = SiteScripts.Run("search", new { cases = SearchCases }).AsArray();
        Assert.Equal(SearchCases.Length, results.Count);
        for (var i = 0; i < SearchCases.Length; i++)
        {
            var problem = Str(results[i]);
            Assert.True(ApiAcceptsSearch(SearchCases[i]) == (problem is null),
                $"\"{SearchCases[i]}\": API accepts={ApiAcceptsSearch(SearchCases[i])}, client problem={problem ?? "none"}");
        }
    }

    public sealed record FilterCase(string? Q = null, string? MinOS = null, string? Tag = null, string? UpdatedWithin = null, string? MinScore = null,
        string? Category = null);

    public static readonly FilterCase[] FilterCases =
    [
        new(), new(Q: "hello", MinOS: "16.4", Tag: "arcade", UpdatedWithin: "30", MinScore: "60"),
        new(MinOS: "0"), new(MinOS: "00"), new(MinOS: "0.5"), new(MinOS: "abc"), new(MinOS: "100"), new(MinOS: "1.2.3.4"),
        new(MinOS: "15."), new(MinOS: ".5"), new(MinOS: "1"), new(MinOS: "01"), new(MinOS: "15"), new(MinOS: "16.1.2"), new(MinOS: "99.99.99"),
        new(MinOS: " 15 "), new(MinOS: "15.04"), new(MinOS: "-1"),
        new(Tag: new string('t', 64)), new(Tag: new string('t', 65)), new(Tag: " " + new string('t', 64) + " "), new(Tag: "Arcade"),
        new(UpdatedWithin: "0"), new(UpdatedWithin: "1"), new(UpdatedWithin: "3650"), new(UpdatedWithin: "3651"), new(UpdatedWithin: "-7"),
        new(UpdatedWithin: "+7"), new(UpdatedWithin: " 7 "), new(UpdatedWithin: "7.5"), new(UpdatedWithin: "abc"), new(UpdatedWithin: "99999999999"),
        new(MinScore: "0"), new(MinScore: "100"), new(MinScore: "100.5"), new(MinScore: "-1"), new(MinScore: "-0"), new(MinScore: "60.5"),
        new(MinScore: "5."), new(MinScore: ".5"), new(MinScore: "."), new(MinScore: "1e2"), new(MinScore: "abc"), new(MinScore: "+60"),
        new(Q: "a"), new(Q: "the"), new(Q: "com.example.app"),
        new(Category: "games"), new(Category: "Games"), new(Category: "developer-tools"), new(Category: "DeveloperTools"), new(Category: "unknown"),
        new(Category: "bogus"), new(Category: " apps "), new(Category: "game"),
    ];

    private static string? ApiRejects(FilterCase c)
    {
        try
        {
            AppListQuery.Parse(q: c.Q, category: c.Category, tag: c.Tag, minOS: c.MinOS, updatedWithin: c.UpdatedWithin, minScore: c.MinScore);
            return null;
        }
        catch (QueryValidationException e)
        {
            return e.Parameter;
        }
    }

    [NodeFact]
    public void App_filters_are_judged_exactly_as_the_api_judges_them()
    {
        var states = FilterCases.Select(c => new { q = c.Q, category = c.Category, minOS = c.MinOS, tag = c.Tag, updatedWithin = c.UpdatedWithin, minScore = c.MinScore }).ToArray();
        var results = SiteScripts.Run("filters", new { cases = states }).AsArray();
        Assert.Equal(FilterCases.Length, results.Count);
        for (var i = 0; i < FilterCases.Length; i++)
        {
            var client = Str(results[i]?["field"]);
            Assert.True(ApiRejects(FilterCases[i]) == client, $"{FilterCases[i]}: API rejects {ApiRejects(FilterCases[i]) ?? "nothing"}, client flags {client ?? "nothing"}");
            if (client is not null) Assert.False(string.IsNullOrWhiteSpace(Str(results[i]!["message"])));
        }
    }

    [NodeFact]
    public void Loading_empty_and_error_states_inside_a_list_are_list_items_and_only_retryable_errors_offer_try_again()
    {
        var r = SiteScripts.Run("states");
        foreach (var name in new[] { "skeletonInUl", "linesInOl", "emptyInUl", "serverErrorInUl", "networkErrorInOl", "validationErrorInUl" })
            Assert.True(r[name]!["childTags"]!.AsArray().Select(Str).SequenceEqual(["LI"]), $"{name}: {r[name]!["childTags"]!.ToJsonString()}");
        foreach (var name in new[] { "rateLimitedInDiv", "notFoundInDiv", "emptyInDiv" })
            Assert.True(r[name]!["childTags"]!.AsArray().Select(Str).SequenceEqual(["DIV"]), $"{name}: {r[name]!["childTags"]!.ToJsonString()}");

        Assert.Equal("Nothing here", Str(r["emptyInUl"]!["title"]));
        Assert.Equal("Server error", Str(r["serverErrorInUl"]!["title"]));
        Assert.True(r["serverErrorInUl"]!["hasRetry"]!.GetValue<bool>());
        Assert.True(r["networkErrorInOl"]!["hasRetry"]!.GetValue<bool>());
        Assert.True(r["rateLimitedInDiv"]!["hasRetry"]!.GetValue<bool>());
        Assert.False(r["validationErrorInUl"]!["hasRetry"]!.GetValue<bool>()); // a 400 would only fail again
        Assert.False(r["notFoundInDiv"]!["hasRetry"]!.GetValue<bool>());
    }

    [NodeFact]
    public void Focus_after_load_more_stays_on_the_button_or_moves_to_the_new_items_never_to_body()
    {
        var r = SiteScripts.Run("loadMoreFocus");
        Assert.Equal("#load-more", Str(r["moreRemainKeepsButton"]!["active"]));
        Assert.Equal("a:Second", Str(r["lastPageMovesToFirstNewLink"]!["active"]));
        Assert.Equal("#bare", Str(r["lastPageWithoutLinksFocusesTheItem"]!["active"]));
        Assert.Equal("-1", Str(r["lastPageWithoutLinksFocusesTheItem"]!["tabindex"]));
        // No new item (or one no longer in the page): the fallback given as a selector takes focus.
        Assert.Equal("#result-summary", Str(r["lastPageWithNothingNewFocusesFallback"]!["active"]));
        Assert.Equal("-1", Str(r["lastPageWithNothingNewFocusesFallback"]!["tabindex"]));
        Assert.Equal("#result-summary", Str(r["detachedItemFallsBack"]!["active"]));
        // The user was elsewhere: focus is not taken from them.
        Assert.Equal("#elsewhere", Str(r["buttonWithoutFocusLeavesFocusAlone"]!["active"]));
    }

    [NodeFact]
    public void Explore_load_more_keeps_keyboard_focus_through_the_last_page()
    {
        var r = SiteScripts.Run("exploreLoadMore");
        var steps = r["steps"]!.AsArray();
        Assert.Equal("#load-more", Str(steps[0]!["active"]));
        Assert.False(steps[0]!["buttonHidden"]!.GetValue<bool>());
        Assert.Equal("c1", Str(steps[0]!["cursorSent"]));
        Assert.Equal("a:Delta", Str(steps[1]!["active"])); // the first app of the last page
        Assert.True(steps[1]!["buttonHidden"]!.GetValue<bool>());
        Assert.Equal("c2", Str(steps[1]!["cursorSent"]));
        Assert.Equal("Showing 4 apps.", Str(r["announcements"]!.AsArray().Last()));
    }

    public sealed record ExploreCase(string Url, string? Preset = null, string? Popstate = null, string[]? Apps = null, ExploreStep[]? Steps = null);

    /// <summary>A change in the form: the search text and the order, each left alone when null.</summary>
    public sealed record ExploreStep(string? Q = null, string? Sort = null);

    private static JsonArray Explore(params ExploreCase[] cases) => SiteScripts.Run("explore", new { cases }).AsArray();

    [NodeFact]
    public void Explore_never_requests_filters_from_the_url_that_the_api_rejects()
    {
        var bad = new[]
        {
            ("/explore?minOS=0", "minOS", "Check the filters"),
            ("/explore?minOS=abc", "minOS", "Check the filters"),
            ("/explore?tag=" + new string('t', 65), "tag", "Check the filters"),
            ("/explore?updatedWithin=0", "updatedWithin", "Check the filters"),
            ("/explore?minScore=abc", "minScore", "Check the filters"),
            ("/explore?category=bogus", "category", "Check the filters"),
            ("/explore?q=a", "q", "Refine your search"),
            ("/explore?q=the", "q", "Refine your search"),
        };
        var results = Explore(bad.Select(b => new ExploreCase(b.Item1)).ToArray());
        for (var i = 0; i < bad.Length; i++)
        {
            var (url, field, title) = bad[i];
            var r = results[i]!;
            Assert.True(r["appsRequests"]!.AsArray().Count == 0, $"{url}: requested {r["appsRequests"]!.ToJsonString()}");
            Assert.Equal([field], r["invalid"]!.AsArray().Select(Str));
            Assert.Equal(title, Str(r["results"]!["title"]));
            Assert.StartsWith("Search not run. ", Str(r["summary"]));
            Assert.Equal(Str(r["summary"]), Str(r["announcements"]!.AsArray().Last()));
        }

        // Back/forward to a bad URL after a good one: the hint, not a request.
        var nav = Explore(new ExploreCase("/explore", Popstate: "?minOS=0"))[0]!;
        Assert.Single(nav["appsRequests"]!.AsArray());
        Assert.Equal(["minOS"], nav["invalid"]!.AsArray().Select(Str));
        Assert.Equal("Check the filters", Str(nav["results"]!["title"]));
    }

    [NodeFact]
    public void Explore_sends_valid_filters_and_is_honest_about_an_empty_catalog()
    {
        var results = Explore(
            new ExploreCase("/explore"),
            new ExploreCase("/games", Preset: "games"),
            new ExploreCase("/games?minOS=0", Preset: "games"),
            new ExploreCase("/explore?minOS=16.4&tag=arcade&updatedWithin=30&minScore=60&q=hello"),
            new ExploreCase("/explore?minOS=15", Apps: ["One"]));

        // No filter and nothing found: the catalog (or category) is empty, not "no match".
        Assert.Equal("Nothing is published yet", Str(results[0]!["results"]!["title"]));
        Assert.Contains("/status", results[0]!["results"]!["links"]!.ToJsonString(), StringComparison.Ordinal);
        Assert.Equal("No games are published yet", Str(results[1]!["results"]!["title"]));
        Assert.Equal("games", Str(results[1]!["appsRequests"]![0]!["category"]));

        // A category page (no category field) still checks the other filters from its URL.
        Assert.Empty(results[2]!["appsRequests"]!.AsArray());
        Assert.Equal(["minOS"], results[2]!["invalid"]!.AsArray().Select(Str));

        var filtered = results[3]!;
        var sent = filtered["appsRequests"]![0]!;
        Assert.Equal("16.4", Str(sent["minOS"]));
        Assert.Equal("arcade", Str(sent["tag"]));
        Assert.Equal("30", Str(sent["updatedWithin"]));
        Assert.Equal("60", Str(sent["minScore"]));
        Assert.Equal("hello", Str(sent["q"]));
        Assert.Equal("4", Str(filtered["filterCount"])); // the filters in the panel; the search is beside it
        Assert.Equal("No apps match these filters", Str(filtered["results"]!["title"]));
        Assert.Empty(filtered["invalid"]!.AsArray());

        Assert.Equal("Showing 1 app.", Str(results[4]!["summary"]));
        Assert.Equal(["ARTICLE"], results[4]!["results"]!["childTags"]!.AsArray().Select(Str));
    }

    [NodeFact]
    public void Explore_orders_a_search_by_best_match_unless_another_order_was_chosen()
    {
        (ExploreCase Case, string Sort, string Url)[] cases =
        [
            (new("/explore"), "updated", "/explore"),
            (new("/explore?q=delta"), "relevance", "/explore?q=delta"),
            (new("/explore?q=delta&sort=updated"), "updated", "/explore?q=delta&sort=updated"),
            (new("/explore?sort=relevance"), "updated", "/explore?sort=relevance"), // nothing to match: never sent
            (new("/explore?sort=toString"), "updated", "/explore?sort=toString"),
            (new("/explore", Steps: [new(Q: "delta")]), "relevance", "/explore?q=delta"),
            (new("/explore", Steps: [new(Q: "delta"), new(Sort: "updated")]), "updated", "/explore?q=delta&sort=updated"),
            (new("/explore", Steps: [new(Q: "delta"), new(Q: "")]), "updated", "/explore"),
            (new("/explore?sort=name", Steps: [new(Q: "delta")]), "name", "/explore?q=delta&sort=name"),
            (new("/explore?q=delta", Popstate: "?"), "updated", "/explore"),
        ];
        var results = Explore(cases.Select(c => c.Case).ToArray());
        for (var i = 0; i < cases.Length; i++)
        {
            var r = results[i]!;
            Assert.Equal((i, cases[i].Sort), (i, Str(r["sort"])));
            Assert.Equal((i, cases[i].Sort), (i, Str(r["appsRequests"]!.AsArray().Last()!["sort"])));
            Assert.Equal((i, cases[i].Url), (i, Str(r["url"])!.TrimEnd('?')));
        }
    }

    [NodeFact]
    public void Status_page_announces_each_refresh_once_with_the_state_change_included()
    {
        object Step(string trigger, string? status = null, int? fail = null) => new { trigger, status, fail };
        var r = SiteScripts.Run("status", new
        {
            steps = new[]
            {
                Step("load", "ok"), Step("click", fail: 503), Step("click", fail: 500), Step("click", "ok"), Step("click", "ok"),
                Step("visible", "degraded"), Step("visible", "degraded"), Step("visible", fail: 503),
            },
        }).AsArray();

        void Expect(int i, string overall, bool stale, params string[] announced)
        {
            var s = r[i]!;
            Assert.Equal(overall, Str(s["overall"]));
            Assert.True(stale == s["stale"]!.GetValue<bool>(), $"step {i}: stale");
            Assert.Equal(stale, s["staleNote"]!.GetValue<bool>());
            Assert.Equal(announced, s["announcements"]!.AsArray().Select(Str));
            if (announced.Length > 0) Assert.Equal(announced[^1], Str(s["liveRegion"]));
            Assert.True(s["freshRequest"]!.GetValue<bool>(), $"step {i}: every status request bypasses the browser cache");
        }

        Expect(0, "Operational", false);
        Expect(1, "Outage", true, "Status could not be refreshed. Status changed: Outage.");
        Expect(2, "Status unknown", true, "Status could not be refreshed. Status changed: Status unknown.");
        Expect(3, "Operational", false, "Status refreshed. Status changed: Operational.");
        Expect(4, "Operational", false, "Status refreshed.");
        Expect(5, "Degraded", false, "Status changed: Degraded."); // automatic refresh: only the change
        Expect(6, "Degraded", false); // automatic refresh, nothing changed: silence
        Expect(7, "Outage", true, "Status changed: Outage.");
    }

    [NodeFact]
    public void Api_client_bypasses_the_browser_cache_only_for_fresh_requests_and_reports_503()
    {
        var r = SiteScripts.Run("apiFresh");
        var caches = r["fetches"]!.AsArray().Select(f => Str(f!["cache"])).ToArray();
        Assert.Equal(new string?[] { null, "no-cache", "no-cache" }, caches.AsEnumerable());
        Assert.Equal(503, r["error"]!["status"]!.GetValue<int>());
    }

    [NodeFact]
    public void Updates_feed_blames_filters_only_when_a_filter_is_set()
    {
        var r = SiteScripts.Run("updates", new { cases = new[] { new { url = "/updates" }, new { url = "/updates?days=7" } } }).AsArray();
        Assert.Equal("No releases are published yet", Str(r[0]!["feed"]!["title"]));
        Assert.Equal("No releases are published yet.", Str(r[0]!["summary"]));
        Assert.Contains("/sources", r[0]!["feed"]!["links"]!.ToJsonString(), StringComparison.Ordinal);
        Assert.Equal("No releases in this period", Str(r[1]!["feed"]!["title"]));
        Assert.Equal("No releases in this period.", Str(r[1]!["summary"]));
    }
}
