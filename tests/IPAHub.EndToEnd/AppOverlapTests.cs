using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using IPAHub.EndToEnd.Infrastructure;
using Microsoft.Playwright;

namespace IPAHub.EndToEnd;

/// <summary>
/// An app that several sources list (contract 1.4 and section 6, /app/{id}): the page says which sources list it before
/// the version history, keeps the chosen variant in the URL, marks at most one link per version as the one Sideload's
/// feeds use, and compares hashes only when there is something to compare. It never calls a source a "mirror" and
/// never calls anything safe. The tests use the first live app with <c>sourceCount</c> above 1 and are skipped, with
/// that reason, when the catalog has none.
/// </summary>
[Collection(LiveSiteCollection.Name)]
public sealed class AppOverlapTests(BrowserFixture browser)
{
    private const string NoOverlap = "No published app is listed by more than one source (looked at the first 1,000 apps): the overlap view has nothing to show.";
    private static readonly string[] Agreements = ["unknown", "claimed-same", "claimed-differ", "observed-same", "observed-differ"];
    private static long? _appId;
    private static bool _searched;

    [LiveFact]
    public async Task Sources_come_before_versions_and_each_version_marks_at_most_one_preferred_link()
    {
        await using var s = await browser.OpenAsync();
        var id = await OverlapAppAsync(s);
        await s.GotoAsync("/app/" + id);
        var problems = new List<string>();

        // The sources section precedes the version history, and a summary link near the top leads to it.
        var order = await s.Page.EvaluateAsync<string>("""
            () => {
              const sources = document.getElementById('provenance'), versions = document.getElementById('versions');
              if (!sources || !versions) return 'missing';
              return sources.compareDocumentPosition(versions) & Node.DOCUMENT_POSITION_FOLLOWING ? 'sources first' : 'versions first';
            }
            """);
        if (order != "sources first") problems.Add($"#provenance and ul#versions: {order}, expected the sources section before the versions");

        var listed = await s.ApiResponseAsync($"/apps/{id}/sources") ?? throw new Xunit.Sdk.XunitException("The app page did not load its sources.");
        var sourceIds = listed.EnumerateArray().Select(r => r.GetProperty("sourceId").GetInt64().ToString(CultureInfo.InvariantCulture)).ToList();
        Assert.True(sourceIds.Count > 1, $"App {id} has sourceCount > 1 in /apps but {sourceIds.Count} row(s) in /apps/{id}/sources");

        var summary = s.Page.Locator("a#app-sources-summary");
        await Assertions.Expect(summary).ToBeVisibleAsync();
        if (Normalize(await summary.InnerTextAsync()).Length == 0) problems.Add("a#app-sources-summary has no text");
        var inPage = await summary.EvaluateAsync<bool>("""
            a => {
              const hash = a.getAttribute('href') || '';
              return hash.charAt(0) === '#' && hash.length > 1 && !!document.getElementById(hash.slice(1));
            }
            """);
        if (!inPage) problems.Add("a#app-sources-summary is not a link to a section of the page");

        // One row per source of the API answer, each with the compact add action.
        var rows = await s.Page.Locator("#provenance li[data-source-id]").EvaluateAllAsync<string[]>("rows => rows.map(r => r.getAttribute('data-source-id'))");
        if (!rows.Order(StringComparer.Ordinal).SequenceEqual(sourceIds.Order(StringComparer.Ordinal)))
            problems.Add($"#provenance rows [{string.Join(',', rows)}] are not the sources of the API answer [{string.Join(',', sourceIds)}]");
        if (await s.Page.Locator("#provenance li[data-source-id] .feed-quick").CountAsync() == 0)
            problems.Add("No source row offers the feed action (.feed-quick)");

        // Versions: the DOM mirrors the API answer of the selected variant, link by link.
        var versions = await s.ApiResponseAsync($"/apps/{id}/versions") ?? throw new Xunit.Sdk.XunitException("The app page did not load its versions.");
        var items = versions.GetProperty("items").EnumerateArray().ToList();
        var shown = s.Page.Locator("ul#versions > li:not(.state-item)");
        Assert.Equal(items.Count, await shown.CountAsync());
        for (var i = 0; i < items.Count; i++)
        {
            var version = "version " + items[i].GetProperty("version").GetString();
            var downloads = items[i].GetProperty("downloads").EnumerateArray().ToList();
            var li = shown.Nth(i);

            var links = await li.Locator("li.download[data-source-id]").EvaluateAllAsync<string[]>("ls => ls.map(l => l.getAttribute('data-source-id'))");
            var expectedLinks = downloads.Select(d => d.GetProperty("sourceId").GetInt64().ToString(CultureInfo.InvariantCulture)).ToArray();
            if (!links.SequenceEqual(expectedLinks))
                problems.Add($"{version}: links from sources [{string.Join(',', links)}], the API lists [{string.Join(',', expectedLinks)}] in that order");

            // At most one preferred link, and only where the API says so (it is the first link then).
            var preferredInApi = downloads.Count(d => d.TryGetProperty("preferred", out var p) && p.ValueKind == JsonValueKind.True);
            var preferred = li.Locator(".dl-preferred");
            var preferredShown = await preferred.CountAsync();
            if (preferredShown > 1) problems.Add($"{version}: {preferredShown} links are marked preferred");
            if (preferredInApi > 1) problems.Add($"{version}: the API marks {preferredInApi} links preferred");
            if (preferredShown != Math.Min(preferredInApi, 1)) problems.Add($"{version}: {preferredShown} preferred mark(s) shown, the API has {preferredInApi}");
            if (preferredShown == 1)
            {
                if (!Normalize(await preferred.First.InnerTextAsync()).Contains("Preferred by Sideload's feeds", StringComparison.Ordinal)
                    && !Normalize(await preferred.First.InnerTextAsync()).Contains("Preferred by Sideload’s feeds", StringComparison.Ordinal))
                    problems.Add($"{version}: the preferred mark reads '{Normalize(await preferred.First.InnerTextAsync())}'");
                if (await li.Locator("li.download[data-source-id]").First.Locator(".dl-preferred").CountAsync() != 1)
                    problems.Add($"{version}: the preferred link is not the first link");
            }

            // A hash comparison only when at least two links carry a hash; its value follows the API's hashes.
            var withHash = downloads.Count(d => d.GetProperty("sha256").ValueKind == JsonValueKind.String);
            var agreement = li.Locator("[data-agreement]");
            var agreementShown = await agreement.CountAsync();
            if (agreementShown > 1) problems.Add($"{version}: {agreementShown} hash comparisons");
            if (agreementShown > 0 && withHash < 2) problems.Add($"{version}: a hash comparison is shown although {withHash} link(s) carry a hash");
            if (agreementShown == 1)
            {
                var value = await agreement.First.GetAttributeAsync("data-agreement") ?? "";
                if (!Agreements.Contains(value)) problems.Add($"{version}: data-agreement='{value}' is not one of {string.Join(", ", Agreements)}");
                else if (value != ExpectedAgreement(downloads)) problems.Add($"{version}: data-agreement='{value}', the API's hashes give '{ExpectedAgreement(downloads)}'");
            }
        }

        problems.AddRange(await Problems.RuntimeAsync(s));
        Problems.AssertNone($"/app/{id}", problems);
    }

    [LiveFact]
    public async Task Variant_choice_stays_in_the_url_across_reload_and_back()
    {
        await using var s = await browser.OpenAsync();
        var id = await OverlapAppAsync(s);
        await s.GotoAsync("/app/" + id);
        var app = await s.ApiResponseAsync("/apps/" + id) ?? throw new Xunit.Sdk.XunitException("The app page did not load the app.");
        var variants = app.GetProperty("variants").EnumerateArray().Select(v => v.GetProperty("id").GetInt64().ToString(CultureInfo.InvariantCulture)).ToList();
        Assert.NotEmpty(variants);
        var initial = await PressedVariantAsync(s);
        Assert.Contains(initial, variants);

        if (variants.Count == 1)
        {
            // One variant: its id in the URL is accepted and kept.
            await s.GotoAsync($"/app/{id}?variant={variants[0]}");
            Assert.Equal(variants[0], Dom.Param(s.Page, "variant"));
            Assert.Equal(variants[0], await PressedVariantAsync(s));
            await s.Page.ReloadAsync(new PageReloadOptions { WaitUntil = WaitUntilState.NetworkIdle });
            await s.SettleAsync();
            Assert.Equal(variants[0], Dom.Param(s.Page, "variant"));
            Assert.Equal(variants[0], await PressedVariantAsync(s));
            Problems.AssertNone($"/app/{id}?variant=", await Problems.RuntimeAsync(s));
            return;
        }

        // Choose another variant: the URL names it and the versions of that variant are requested.
        var other = variants.First(v => v != initial);
        var history = await Dom.HistoryLengthAsync(s.Page);
        var answer = await s.ActAndWaitForApiAsync($"/apps/{id}/versions", () => Variant(s, other).ClickAsync(), url => Dom.Query(url)["variant"] == other);
        Assert.Equal(200, answer.Status);
        await AssertVariantAsync(s, other, "after choosing another variant");
        Assert.Equal(history + 1, await Dom.HistoryLengthAsync(s.Page));

        // Reload keeps it.
        await s.Page.ReloadAsync(new PageReloadOptions { WaitUntil = WaitUntilState.NetworkIdle });
        await s.SettleAsync();
        await AssertVariantAsync(s, other, "after a reload");
        Assert.Equal(other, Dom.Query(s.ApiRequests($"/apps/{id}/versions")[^1])["variant"]);
        var titlesOfOther = await VersionTitlesAsync(s);

        // Choose the first one again, then Back: the other variant is selected again, with its versions.
        await s.ActAndWaitForApiAsync($"/apps/{id}/versions", () => Variant(s, initial).ClickAsync(), url => Dom.Query(url)["variant"] == initial);
        await AssertVariantAsync(s, initial, "after choosing the first variant again");
        await s.Page.GoBackAsync();
        await AssertVariantAsync(s, other, "after Back");
        await Task.Delay(200);
        await s.SettleAsync();
        // Its versions are shown again (from a new request for that variant, or from what the page kept).
        var titles = await VersionTitlesAsync(s);
        Assert.True(await Dom.EventuallyAsync(async () => (titles = await VersionTitlesAsync(s)).SequenceEqual(titlesOfOther)),
            $"After Back the versions are [{string.Join(" | ", titles)}], expected those of variant {other}: [{string.Join(" | ", titlesOfOther)}]");
        await s.Page.GoForwardAsync();
        await AssertVariantAsync(s, initial, "after Forward");

        Problems.AssertNone($"/app/{id} variants", await Problems.RuntimeAsync(s));
    }

    [LiveFact]
    public async Task Variant_id_the_app_does_not_have_is_removed_from_the_url_without_an_error_box()
    {
        await using var s = await browser.OpenAsync();
        var id = await OverlapAppAsync(s);
        foreach (var bad in new[] { "999999999", "not-a-number" })
        {
            await s.GotoAsync($"/app/{id}?variant={bad}");
            await Dom.WaitForQueryAsync(s.Page, q => q["variant"] is null, $"?variant={bad} to be removed from the address bar");
            Assert.Equal(0, await s.Page.Locator("main .state-error").CountAsync());
            Assert.Equal(0, await s.Page.Locator("main .alert-danger:visible").CountAsync());
            // The page fell back to its own choice of variant and shows that variant's versions.
            var pressed = await PressedVariantAsync(s);
            Assert.NotEqual("", pressed);
            Assert.NotEqual(bad, pressed);
            Assert.DoesNotContain(s.ApiRequests($"/apps/{id}/versions"), u => Dom.Query(u)["variant"] == bad);
            Assert.True(await s.Page.Locator("ul#versions > li").CountAsync() > 0, "The version list is empty");
        }
        // No request was refused: the unknown id never reached the API.
        Problems.AssertNone($"/app/{id}?variant=unknown", await Problems.RuntimeAsync(s));
    }

    /// <summary>
    /// A beta that a source lists next to the regular build has the same label and the same build type. The page names
    /// the two differently (the stated channel is added), on the variant buttons, in "Variant shown" and in each
    /// source's list of variants, and it never calls the unlabelled one stable. Stubbed data: two variants of the
    /// stubbed app are given one label and one build type.
    /// </summary>
    [LiveFact]
    public async Task Variants_with_stubbed_equal_names_and_build_types_are_told_apart_by_the_stated_channel()
    {
        await using var s = await browser.OpenAsync();
        var catalog = StubCatalog.Ordinary();
        var appPath = "/api/v1/apps/" + StubCatalog.AppId.ToString(CultureInfo.InvariantCulture);
        await s.StubApiAsync(url =>
        {
            var answer = catalog.Answer(url);
            if (answer is null || (url.AbsolutePath != appPath && url.AbsolutePath != appPath + "/variants")) return answer;
            var body = System.Text.Json.Nodes.JsonNode.Parse(answer.Body)!;
            var variants = body is System.Text.Json.Nodes.JsonArray list ? list : body["variants"]!.AsArray();
            foreach (var variant in variants)
            {
                var id = variant!["id"]!.GetValue<long>();
                if (id is not (StubCatalog.VerifiedVariantId or StubCatalog.BetaVariantId)) continue;
                variant["label"] = "Stubbed Player";
                variant["modification"] = "Original";
            }
            return StubAnswer.Json(body);
        });

        var regular = StubCatalog.VerifiedVariantId.ToString(CultureInfo.InvariantCulture);
        var beta = StubCatalog.BetaVariantId.ToString(CultureInfo.InvariantCulture);
        await s.GotoAsync("/app/" + StubCatalog.AppId.ToString(CultureInfo.InvariantCulture) + "?variant=" + regular);
        static async Task<string> TextAsync(ILocator locator) => (await locator.InnerTextAsync()).Trim();
        Task<string> LabelAsync(string id) => TextAsync(Variant(s, id).Locator(".variant-label"));
        Assert.Equal("Stubbed Player (Original)", await LabelAsync(regular));
        Assert.Equal("Stubbed Player (Original, Beta)", await LabelAsync(beta));
        Assert.Equal("Stubbed variant", await LabelAsync(StubCatalog.UnknownVariantId.ToString(CultureInfo.InvariantCulture)));

        var shown = s.Page.Locator("#versions-variant");
        Assert.Equal("Variant shown: Stubbed Player (Original)", await TextAsync(shown));
        await Variant(s, beta).ClickAsync();
        await s.SettleAsync();
        Assert.Equal("Variant shown: Stubbed Player (Original, Beta)", await TextAsync(shown));

        // The second stubbed source lists both; its row names two different variants.
        var lists = await s.Page.Locator("#provenance li[data-source-id]").AllInnerTextsAsync();
        Assert.Contains(lists, t => t.Contains("Stubbed Player (Original), Stubbed Player (Original, Beta)", StringComparison.Ordinal));
        Assert.DoesNotMatch(@"(?i)\bstable\b", await TextAsync(s.Page.Locator("#variants")));

        Problems.AssertNone("/app (stubbed equal variant names)", await Problems.RuntimeAsync(s));
    }

    [LiveFact]
    public async Task Page_text_calls_no_source_a_mirror_and_nothing_safe()
    {
        await using var s = await browser.OpenAsync();
        var id = await OverlapAppAsync(s);
        await s.GotoAsync("/app/" + id);

        // Sideload's own words only: text the publishers wrote (description, change notes, names) is taken out first.
        var text = await s.Page.EvaluateAsync<string>("""
            () => {
              const main = document.querySelector('main').cloneNode(true);
              main.querySelectorAll('#app-header, #app-description, #screenshots-section, .changelog, .description, .variant-label, script, style')
                .forEach(n => n.remove());
              return main.textContent.replace(/\s+/g, ' ');
            }
            """);
        var sources = await s.ApiResponseAsync($"/apps/{id}/sources") ?? throw new Xunit.Sdk.XunitException("The app page did not load its sources.");
        foreach (var name in sources.EnumerateArray().Select(r => r.GetProperty("sourceName").GetString() ?? "").Where(n => n.Length > 0).OrderByDescending(n => n.Length))
            text = text.Replace(name, " ", StringComparison.OrdinalIgnoreCase);
        // Hosts of download links ("Get from mirror.example.org") are the publishers' too.
        text = Regex.Replace(text, @"\b[a-z0-9-]+(\.[a-z0-9-]+)+\b", " ", RegexOptions.IgnoreCase);

        Assert.DoesNotMatch(@"(?i)\bmirror", text);
        // The same phrases the static copy test rejects in the site's HTML and scripts.
        Assert.DoesNotMatch(@"(?i)\b(is|are|100%|guaranteed)\s+safe\b|\bsafe to (install|download|use)\b|\bmalware[- ]free\b|\bvirus[- ]free\b", text);
        // "Publisher verified" is explained as provenance wherever the page shows the label.
        if (text.Contains("ublisher verified", StringComparison.Ordinal) || text.Contains("ublisher-verified", StringComparison.Ordinal))
            Assert.Matches(@"(?i)not a security review|provenance", text);
        Assert.Empty(s.BlockedWrites);
    }

    /* ---------- helpers ---------- */

    /// <summary>The id of the first live app with more than one source; skips the test when there is none.</summary>
    private static async Task<string> OverlapAppAsync(PageSession s)
    {
        if (!_searched)
        {
            string? cursor = null;
            for (var page = 0; page < 5 && _appId is null; page++)
            {
                var answer = await s.ApiGetAsync("/apps?limit=200" + (cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(cursor)));
                foreach (var app in answer.Body.GetProperty("items").EnumerateArray())
                {
                    if (app.GetProperty("sourceCount").GetInt32() <= 1) continue;
                    _appId = app.GetProperty("id").GetInt64();
                    break;
                }
                var next = answer.Body.GetProperty("nextCursor");
                if (next.ValueKind != JsonValueKind.String) break;
                cursor = next.GetString();
            }
            _searched = true;
        }
        return _appId?.ToString(CultureInfo.InvariantCulture) ?? throw LiveSkip.Because(NoOverlap);
    }

    private static ILocator Variant(PageSession s, string variantId) =>
        s.Page.Locator($"#variants button.variant-option[data-variant=\"{variantId}\"]");

    private static async Task<string> PressedVariantAsync(PageSession s)
    {
        var pressed = await s.Page.Locator("#variants button.variant-option[aria-pressed=true]")
            .EvaluateAllAsync<string[]>("buttons => buttons.map(b => b.getAttribute('data-variant'))");
        Assert.True(pressed.Length == 1, $"{pressed.Length} variant buttons are pressed, expected exactly one");
        return pressed[0];
    }

    private static async Task<string[]> VersionTitlesAsync(PageSession s) =>
        await s.Page.Locator("ul#versions .version-title").EvaluateAllAsync<string[]>("titles => titles.map(t => t.textContent.trim())");

    private static async Task AssertVariantAsync(PageSession s, string variantId, string step)
    {
        await Dom.WaitForQueryAsync(s.Page, q => q["variant"] == variantId, $"{step}: ?variant={variantId} in the address bar");
        var ok = await Dom.EventuallyAsync(async () => await Variant(s, variantId).GetAttributeAsync("aria-pressed") == "true");
        Assert.True(ok, $"{step}: variant {variantId} is not the pressed one");
        Assert.Equal(variantId, await PressedVariantAsync(s));
    }

    /// <summary>ui.hashAgreement (contract 4.5): "unknown" with fewer than two links or any link without a hash;
    /// "observed-…" only when every hash was observed by Sideload, else "claimed-…"; hashes compare without case.</summary>
    private static string ExpectedAgreement(IReadOnlyList<JsonElement> downloads)
    {
        if (downloads.Count < 2 || downloads.Any(d => d.GetProperty("sha256").ValueKind != JsonValueKind.String)) return "unknown";
        var same = downloads.Select(d => d.GetProperty("sha256").GetString()!.ToLowerInvariant()).Distinct().Count() == 1;
        var observed = downloads.All(d => d.GetProperty("sha256Observed").GetBoolean());
        return (observed ? "observed-" : "claimed-") + (same ? "same" : "differ");
    }

    private static string Normalize(string text) => Regex.Replace(text, @"\s+", " ").Trim();
}
