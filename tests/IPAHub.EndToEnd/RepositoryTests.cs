using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using IPAHub.EndToEnd.Infrastructure;
using Microsoft.Playwright;

namespace IPAHub.EndToEnd;

/// <summary>The builder composes /custom URLs that answer JSON, its repository list matches the API, and the main
/// static repository /repo.json is valid AltStore-style JSON. Only GET requests are made.
/// <para>
/// Request budget: /custom allows 30 requests a minute per network. The page's own feed checks (one HEAD per shown
/// URL) are stubbed in this class; the tests' own requests are the only real ones: one GET per installer, once, and
/// one GET of a filtered feed. Installer handoff on an iPhone is not covered by this suite: add links are read, never
/// clicked (tests ending in <c>_browser_check_only</c>).
/// </para></summary>
[Collection(LiveSiteCollection.Name)]
public sealed class RepositoryTests(BrowserFixture browser)
{
    [LiveFact]
    public async Task Install_and_builder_add_links_are_the_installers_scheme_plus_the_encoded_url_browser_check_only()
    {
        await using var s = await browser.OpenAsync();
        await s.GotoAsync("/install");
        var sideStore = s.Page.Locator("#install-sidestore");
        var publishedUrl = await s.Page.Locator("#install-sidestore .repo-url-slot input").InputValueAsync();
        Assert.Equal(1, await s.Page.Locator("#install-sidestore .repo-url-slot input").CountAsync());
        Assert.Equal("sidestore://source?url=" + Uri.EscapeDataString(publishedUrl),
            await sideStore.GetByRole(AriaRole.Link, new() { Name = "Add to SideStore" }).GetAttributeAsync("href"));
        Assert.Equal(0, await s.Page.Locator("#install-esign .repo-url-slot a").CountAsync());
        Assert.Equal(0, await s.Page.Locator("#install-scarlet .repo-url-slot a").CountAsync());

        await s.GotoAsync("/builder?installer=livecontainer");
        await s.Page.Locator("#b-limit").FillAsync("25");
        await Assertions.Expect(s.Page.Locator("#custom-url")).ToHaveValueAsync(new Regex("limit=25"));
        var customUrl = await s.Page.Locator("#custom-url").InputValueAsync();
        Assert.Equal(LiveSite.Origin + "/custom/livecontainer/limit=25.json", customUrl);
        Assert.Equal(1, await s.Page.Locator("#custom-add a").CountAsync());
        Assert.Equal("livecontainer://source?url=" + Uri.EscapeDataString(customUrl),
            await s.Page.Locator("#custom-add a").GetAttributeAsync("href"));

        // The unfiltered link keeps its form: scheme + the percent-encoded /custom/{installer}.json URL.
        await s.Page.Locator("#b-limit").FillAsync("");
        await s.Page.Locator("#b-installer").SelectOptionAsync("sidestore");
        await Assertions.Expect(s.Page.Locator("#custom-url")).ToHaveValueAsync(Feeds.Unfiltered("sidestore"));
        Assert.Equal("sidestore://source?url=" + Uri.EscapeDataString(Feeds.Unfiltered("sidestore")),
            await s.Page.Locator("#custom-add a").GetAttributeAsync("href"));

        // ESign has no add link; neither has an invalid form (a limit above 1000), which has no URL at all.
        await s.Page.Locator("#b-installer").SelectOptionAsync("esign");
        await Assertions.Expect(s.Page.Locator("#custom-url")).ToHaveValueAsync(Feeds.Unfiltered("esign"));
        Assert.Equal(0, await s.Page.Locator("#custom-add a").CountAsync());
        await s.Page.Locator("#b-installer").SelectOptionAsync("livecontainer");
        await Assertions.Expect(s.Page.Locator("#custom-add a")).ToHaveCountAsync(1);
        await s.Page.Locator("#b-limit").FillAsync("1001");
        await Assertions.Expect(s.Page.Locator("#custom-add a")).ToHaveCountAsync(0);
        Assert.Empty(s.BlockedWrites);
    }

    [LiveFact]
    public async Task Builder_produces_custom_urls_that_answer_json_for_every_installer()
    {
        await using var s = await browser.OpenAsync();
        await s.GotoAsync("/builder");
        var field = s.Page.Locator("#custom-url");
        var select = s.Page.Locator("#builder-form select[name=installer]");
        var installers = await select.Locator("option").EvaluateAllAsync<string[]>("os => os.map(o => o.value)");
        Assert.Equal(InstallerInfo.All.Select(i => i.Key), installers);

        // The one loop over installers against the real endpoint: one GET each, by the test.
        foreach (var installer in installers)
        {
            // Selecting an option only recomputes the URL in the page; the form is never submitted.
            await select.SelectOptionAsync(installer);
            var url = Feeds.Unfiltered(installer);
            await Assertions.Expect(field).ToHaveValueAsync(url);
            Assert.Equal(url, await s.Page.Locator("#custom-open").GetAttributeAsync("href"));
            Assert.Equal(InstallerInfo.Get(installer).HasAddLink ? 1 : 0, await s.Page.Locator("#custom-add a").CountAsync());

            var response = await s.FeedGetAsync(url);
            Assert.True(response.Status == 200, $"GET {url} -> {response.Status}");
            Assert.StartsWith("application/json", response.Headers["content-type"], StringComparison.Ordinal);
            using var doc = JsonDocument.Parse(await response.TextAsync());
            Assert.True(doc.RootElement.ValueKind is JsonValueKind.Object or JsonValueKind.Array, $"{url} is not a JSON object or array");
        }

        // The "Published repositories" list mirrors /api/v1/repositories.
        var repos = await s.ApiResponseAsync("/repositories") ?? throw new Xunit.Sdk.XunitException("Builder did not load /api/v1/repositories.");
        var cards = await s.Page.Locator("#repositories .repo-card").CountAsync();
        Assert.Equal(repos.GetArrayLength(), cards);
        if (cards == 0)
            Assert.Contains("No repositories published yet", await s.Page.Locator("#repositories").InnerTextAsync(), StringComparison.Ordinal);

        Problems.AssertNone("/builder", await Problems.RuntimeAsync(s));
    }

    [LiveFact]
    public async Task Filtered_builder_url_is_the_path_form_and_its_x_entries_header_is_the_number_of_apps_in_the_feed()
    {
        await using var s = await browser.OpenAsync();
        await s.GotoAsync("/builder?installer=altstore");
        var field = s.Page.Locator("#custom-url");
        await Assertions.Expect(field).ToHaveValueAsync(Feeds.Unfiltered("altstore"));

        // A category the API offers. (A catalog without categories has nothing to filter by: the builder says so.)
        var category = s.Page.Locator("#category-options input[name=categories]").First;
        if (await category.CountAsync() == 0)
        {
            Assert.Contains("No categories yet", await s.Page.Locator("#category-options").InnerTextAsync(), StringComparison.Ordinal);
            return;
        }
        var slug = await category.GetAttributeAsync("value");
        await category.CheckAsync();

        // Filters go in the path ({origin}/custom/{installer}/{name=value pairs}.json), never in a query string:
        // AltStore and SideStore identify a source by its URL without the query.
        var pattern = new Regex("^" + Regex.Escape(LiveSite.Origin + "/custom/altstore") + Feeds.PathFormPattern);
        await Assertions.Expect(field).ToHaveValueAsync(pattern);
        var url = await field.InputValueAsync();
        Assert.Equal($"{LiveSite.Origin}/custom/altstore/categories={slug}_limit=1000.json", url);
        Assert.DoesNotContain('?', url);
        Assert.Equal(url, await s.Page.Locator("#custom-open").GetAttributeAsync("href"));

        // The server accepts it, and X-Entries is the length of the apps array it wrote (AltStore keeps one entry per
        // bundle ID, so this is the exporter's count, not the catalog's).
        var response = await s.FeedGetAsync(url);
        Assert.True(response.Status == 200, $"GET {url} -> {response.Status}");
        Assert.StartsWith("application/json", response.Headers["content-type"], StringComparison.Ordinal);
        using var doc = JsonDocument.Parse(await response.TextAsync());
        var apps = doc.RootElement.GetProperty("apps").GetArrayLength();
        Assert.True(response.Headers.TryGetValue("x-entries", out var entries), $"GET {url} has no X-Entries header");
        Assert.Equal(apps.ToString(CultureInfo.InvariantCulture), entries);
        Assert.True(response.Headers.TryGetValue("x-generation", out var generation) && generation.Length > 0, $"GET {url} has no X-Generation header");

        Problems.AssertNone("/builder filtered URL", await Problems.RuntimeAsync(s));
    }

    [LiveFact]
    public async Task Repo_json_is_valid_json_with_an_apps_array()
    {
        await using var s = await browser.OpenAsync();
        var response = await s.Context.APIRequest.GetAsync("/repo.json");
        Assert.Equal(200, response.Status);
        Assert.StartsWith("application/json", response.Headers["content-type"], StringComparison.Ordinal);
        using var doc = JsonDocument.Parse(await response.TextAsync());
        var root = doc.RootElement;
        Assert.Equal(JsonValueKind.Object, root.ValueKind);
        Assert.True(root.TryGetProperty("apps", out var apps), "/repo.json has no 'apps' property");
        Assert.Equal(JsonValueKind.Array, apps.ValueKind);
        Assert.True(root.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String && name.GetString()!.Length > 0,
            "/repo.json has no name");
    }

    [LiveFact]
    public async Task Repositories_listed_by_the_api_all_answer_json()
    {
        await using var s = await browser.OpenAsync();
        var list = await s.Context.APIRequest.GetAsync("/api/v1/repositories");
        Assert.Equal(200, list.Status);
        using var doc = JsonDocument.Parse(await list.TextAsync());
        var failures = new List<string>();
        foreach (var repo in doc.RootElement.EnumerateArray())
        {
            var url = repo.GetProperty("url").GetString()!;
            // Only follow URLs on the site under test.
            if (!LiveSite.IsSameOrigin(url)) { failures.Add($"{url} is not on {LiveSite.BaseUrl}"); continue; }
            var r = await s.Context.APIRequest.GetAsync(url);
            if (r.Status != 200) { failures.Add($"{url} -> {r.Status}"); continue; }
            try { JsonDocument.Parse(await r.TextAsync()).Dispose(); }
            catch (JsonException e) { failures.Add($"{url} is not JSON: {e.Message}"); }
        }
        Assert.True(failures.Count == 0, string.Join("\n", failures));
    }
}
