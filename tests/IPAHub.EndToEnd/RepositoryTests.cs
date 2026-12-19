using System.Text.Json;
using IPAHub.EndToEnd.Infrastructure;

namespace IPAHub.EndToEnd;

/// <summary>The builder composes /custom URLs that answer JSON, its repository list matches the API, and the main
/// static repository /repo.json is valid AltStore-style JSON. Only GET requests are made.</summary>
[Collection(LiveSiteCollection.Name)]
public sealed class RepositoryTests(BrowserFixture browser)
{
    [LiveFact]
    public async Task Install_and_builder_offer_installer_specific_add_links()
    {
        await using var s = await browser.OpenAsync();
        await s.GotoAsync("/install");
        var sideStore = s.Page.Locator("#install-sidestore");
        var publishedUrl = await sideStore.Locator("input").InputValueAsync();
        Assert.Equal("sidestore://source?url=" + Uri.EscapeDataString(publishedUrl),
            await sideStore.GetByRole(Microsoft.Playwright.AriaRole.Link, new() { Name = "Add to SideStore" }).GetAttributeAsync("href"));
        Assert.Equal(0, await s.Page.Locator("#install-esign .repo-url-slot a").CountAsync());

        await s.GotoAsync("/builder?installer=livecontainer");
        await s.Page.Locator("#b-limit").FillAsync("25");
        var customUrl = await s.Page.Locator("#custom-url").InputValueAsync();
        Assert.Contains("limit=25", customUrl, StringComparison.Ordinal);
        Assert.Equal("livecontainer://source?url=" + Uri.EscapeDataString(customUrl),
            await s.Page.Locator("#custom-add a").GetAttributeAsync("href"));

        await s.Page.Locator("#b-limit").FillAsync("1001");
        Assert.Equal(0, await s.Page.Locator("#custom-add a").CountAsync());
    }

    [LiveFact]
    public async Task Builder_produces_custom_urls_that_answer_json_for_every_installer()
    {
        await using var s = await browser.OpenAsync();
        await s.GotoAsync("/builder");
        var field = s.Page.Locator("#custom-url");
        var installers = await s.Page.Locator("#builder-form select[name=installer] option").EvaluateAllAsync<string[]>("os => os.map(o => o.value)");
        Assert.NotEmpty(installers);

        foreach (var installer in installers)
        {
            // Selecting an option only recomputes the URL in the page; the form is never submitted.
            await s.Page.Locator("#builder-form select[name=installer]").SelectOptionAsync(installer);
            var url = await field.InputValueAsync();
            Assert.Equal(LiveSite.Url($"/custom/{installer}.json").ToString(), url);
            Assert.Equal(url, await s.Page.Locator("#custom-open").GetAttributeAsync("href"));

            var response = await s.Context.APIRequest.GetAsync(url);
            Assert.True(response.Status == 200, $"GET {url} -> {response.Status}");
            Assert.StartsWith("application/json", response.Headers["content-type"], StringComparison.Ordinal);
            using var doc = JsonDocument.Parse(await response.TextAsync());
            Assert.True(doc.RootElement.ValueKind is JsonValueKind.Object or JsonValueKind.Array, $"{url} is not a JSON object or array");
        }

        // A filtered URL (a category the API offers) is also accepted by the server.
        var category = s.Page.Locator("#category-options input[name=categories]").First;
        if (await category.CountAsync() > 0)
        {
            await category.CheckAsync();
            var url = await field.InputValueAsync();
            Assert.Contains("categories=", url, StringComparison.Ordinal);
            var response = await s.Context.APIRequest.GetAsync(url);
            Assert.True(response.Status == 200, $"GET {url} -> {response.Status}");
            JsonDocument.Parse(await response.TextAsync()).Dispose();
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
