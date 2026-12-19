using System.Globalization;
using IPAHub.EndToEnd.Infrastructure;
using Microsoft.Playwright;

namespace IPAHub.EndToEnd;

/// <summary>
/// Phone layout (contract section 8, criteria 21 to 26) at 320x568, 360x740, 375x667 and 390x844, light and dark at
/// 390. The pages' API requests are answered with stubbed data (<see cref="StubCatalog"/>): long unbroken names,
/// 200-character names, 4000-character descriptions, 300-character URLs, a 100-character bundle ID, 64-character
/// hashes, no icons, sources that were never fetched, every status and trust value. Every test that uses the fixture
/// says so in its name. The HTML, CSS and scripts are the site's own; only GET /api/v1 answers and /custom feeds are
/// stubbed, and nothing is written.
/// </summary>
[Collection(LiveSiteCollection.Name)]
public sealed class DiscoveryPhoneLayoutTests(BrowserFixture browser)
{
    private static readonly string AppPath = "/app/" + StubCatalog.AppId.ToString(CultureInfo.InvariantCulture);

    public static TheoryData<int, int, string> Viewports => new()
    {
        { 320, 568, "light" }, { 360, 740, "light" }, { 375, 667, "light" }, { 390, 844, "light" }, { 390, 844, "dark" },
    };

    public static TheoryData<string> Themes => ["light", "dark"];

    public static TheoryData<int, int> SmallAndLargePhone => new() { { 320, 568 }, { 390, 844 } };

    [LiveTheory]
    [MemberData(nameof(Viewports))]
    public async Task Pages_do_not_scroll_sideways_with_stubbed_long_strings(int width, int height, string theme)
    {
        await using var s = await browser.OpenAsync(width, height, Scheme(theme));
        var catalog = StubCatalog.WithLongStrings(60);
        await catalog.InstallAsync(s);
        var ids = catalog.SourceIds;
        var problems = new List<string>();

        async Task CheckAsync(string what)
        {
            if (await s.HorizontalOverflowAsync() is { } overflow) problems.Add($"{what}: {overflow}");
        }

        // /sources: the list, then with the filter panel open and a row selected (the selection bar shows).
        await s.GotoAsync("/sources");
        Assert.Equal(ids.Count, await s.Page.Locator(SourcesPage.Rows).CountAsync());
        await CheckAsync("/sources");
        await SourcesPage.OpenFiltersAsync(s);
        await Dom.ToggleWithKeyboardAsync(s.Page.Locator(SourcesPage.Rows + " input.src-select").First);
        await Assertions.Expect(s.Page.Locator("#selection-bar")).ToBeVisibleAsync();
        await CheckAsync("/sources with filters open and a row selected");
        // ...and with the feed dialog of a row open.
        await s.Page.Locator(SourcesPage.Rows + " .feed-quick button[data-feed-more]").First.ClickAsync();
        await Assertions.Expect(s.Page.Locator(".modal.show .feed-panel")).ToBeVisibleAsync();
        await CheckAsync("/sources feed dialog");
        if (await DialogOutsideViewportAsync(s) is { } outside) problems.Add("/sources feed dialog: " + outside);
        await Dom.CloseDialogWithEscapeAsync(s.Page);

        // /source/{id}: a 60-character unbroken name (never fetched) and a 200-character name.
        foreach (var id in ids.Take(2))
        {
            await s.GotoAsync("/source/" + id.ToString(CultureInfo.InvariantCulture));
            await Assertions.Expect(s.Page.Locator("#source-header")).ToContainTextAsync(catalog.SourceName(id)[..40]);
            await Assertions.Expect(s.Page.Locator("#source-feed .feed-panel")).ToBeVisibleAsync();
            await CheckAsync("/source/" + id.ToString(CultureInfo.InvariantCulture));
        }

        // /builder: empty, then with 50 sources, every filter and the preview.
        await s.GotoAsync("/builder");
        Assert.Equal(ids.Count, await s.Page.Locator("#source-options input[name=sources]").CountAsync());
        await CheckAsync("/builder");
        await s.GotoAsync("/builder?installer=livecontainer&categories=games,developer-tools&limit=999&updatedWithin=30&minScore=60&verified=true&sources="
            + string.Join(',', ids.Take(50).Select(i => i.ToString(CultureInfo.InvariantCulture))));
        Assert.Equal(50, await s.Page.Locator("#source-options input[name=sources]:checked").CountAsync());
        await CheckAsync("/builder with 50 sources selected");
        await s.Page.Locator("button#bar-preview").ClickAsync();
        await Assertions.Expect(s.Page.Locator("pre#custom-preview-json")).ToContainTextAsync("Stubbed feed");
        await CheckAsync("/builder with 50 sources selected and the preview open");

        // /install: every repository URL is 300 characters long.
        await s.GotoAsync("/install");
        Assert.Equal(300, (await s.Page.Locator("#install-sidestore .repo-url-slot input").InputValueAsync()).Length);
        await CheckAsync("/install");

        // /app/{id}: long name, bundle ID, description, versions, hashes and source names; then another variant.
        await s.GotoAsync(AppPath);
        await Assertions.Expect(s.Page.Locator("#app-header")).ToContainTextAsync(LongStrings.Name60);
        Assert.True(await s.Page.Locator("ul#versions li.download").CountAsync() > 0, "The stubbed versions were not rendered");
        await CheckAsync(AppPath);
        await s.GotoAsync(AppPath + "?variant=" + StubCatalog.BetaVariantId.ToString(CultureInfo.InvariantCulture));
        await CheckAsync(AppPath + " (second variant)");

        problems.AddRange(Problems.Prefixed("page error", s.PageErrors));
        problems.AddRange(Problems.Prefixed("write attempted", s.BlockedWrites));
        Problems.AssertNone($"{width}x{height} {theme}", problems);
    }

    [LiveTheory]
    [MemberData(nameof(Themes))]
    public async Task Pages_pass_axe_at_390px_with_stubbed_long_strings(string theme)
    {
        await using var s = await browser.OpenAsync(390, 844, Scheme(theme));
        var catalog = StubCatalog.WithLongStrings();
        await catalog.InstallAsync(s);
        var problems = new List<string>();
        var sourcePath = "/source/" + catalog.SourceIds[0].ToString(CultureInfo.InvariantCulture);

        foreach (var path in new[] { "/sources", sourcePath, "/builder", "/install", AppPath })
        {
            await s.GotoAsync(path);
            problems.AddRange(Problems.Prefixed($"{path} accessibility", await s.SeriousAccessibilityViolationsAsync()));
        }
        // The dialog is a page state of its own.
        await s.GotoAsync("/sources");
        await s.Page.Locator(SourcesPage.Rows + " .feed-quick button[data-feed-more]").First.ClickAsync();
        await Assertions.Expect(s.Page.Locator(".modal.show .feed-panel")).ToBeVisibleAsync();
        problems.AddRange(Problems.Prefixed("/sources feed dialog accessibility", await s.SeriousAccessibilityViolationsAsync()));

        problems.AddRange(Problems.Prefixed("page error", s.PageErrors));
        Problems.AssertNone($"axe at 390 px, {theme}", problems);
    }

    [LiveFact]
    public async Task Four_source_rows_fit_between_header_and_bottom_navigation_at_390x844_with_stubbed_ordinary_names()
    {
        await using var s = await browser.OpenAsync(390, 844);
        await StubCatalog.Ordinary(12).InstallAsync(s);
        await s.GotoAsync("/sources");
        Assert.Equal(12, await s.Page.Locator(SourcesPage.Rows).CountAsync());

        // Filters are collapsed on a phone, and the first row is on screen without scrolling.
        await Assertions.Expect(s.Page.Locator("button.filter-toggle[aria-controls=filters-panel]")).ToBeVisibleAsync();
        await Assertions.Expect(s.Page.Locator("#s-trust")).ToBeHiddenAsync();
        var firstTitle = await s.Page.EvaluateAsync<double[]>("""
            () => {
              const title = document.querySelector('#source-list article.source-card .source-card-title a').getBoundingClientRect();
              const header = document.querySelector('.site-header').getBoundingClientRect();
              const nav = document.querySelector('.bottom-nav').getBoundingClientRect();
              return [window.scrollY, title.top, title.bottom, header.bottom, nav.top];
            }
            """);
        Assert.Equal(0, firstTitle[0]);
        Assert.True(firstTitle[1] >= firstTitle[3] && firstTitle[2] <= firstTitle[4],
            $"With filters collapsed the first row's name is at {firstTitle[1]:0}-{firstTitle[2]:0} px; the space between header and bottom navigation is {firstTitle[3]:0}-{firstTitle[4]:0} px");

        // Rows of ordinary sources: at most 172 px high, 8 px apart.
        var boxes = await s.Page.Locator(SourcesPage.Rows).EvaluateAllAsync<double[][]>(
            "rows => rows.map(r => { const b = r.getBoundingClientRect(); return [b.top + window.scrollY, b.height]; })");
        for (var i = 0; i < boxes.Length; i++)
        {
            Assert.True(boxes[i][1] <= 172.5, $"Row {i + 1} is {boxes[i][1]:0.#} px high, at most 172 px allowed");
            if (i == 0) continue;
            var gap = boxes[i][0] - (boxes[i - 1][0] + boxes[i - 1][1]);
            Assert.True(gap <= 8.5, $"The gap above row {i + 1} is {gap:0.#} px, at most 8 px allowed");
        }

        // With the first row just under the sticky header, four rows are completely visible above the bottom navigation.
        var fit = await s.Page.EvaluateAsync<double[]>("""
            async () => {
              const rows = Array.from(document.querySelectorAll('#source-list article.source-card[data-source-id]'));
              const header = document.querySelector('.site-header');
              const sticky = ['sticky', 'fixed'].includes(getComputedStyle(header).position);
              const headerBottom = sticky ? header.getBoundingClientRect().height : 0;
              window.scrollTo(0, rows[0].getBoundingClientRect().top + window.scrollY - headerBottom - 4);
              await new Promise(done => requestAnimationFrame(() => requestAnimationFrame(done)));
              const top = sticky ? header.getBoundingClientRect().bottom : 0;
              const bottom = document.querySelector('.bottom-nav').getBoundingClientRect().top;
              return [top, bottom, rows[0].getBoundingClientRect().top, rows[3].getBoundingClientRect().bottom];
            }
            """);
        Assert.True(fit[2] >= fit[0] - 0.5 && fit[2] <= fit[0] + 8,
            $"Could not put the first row just under the header: row top {fit[2]:0.#}, header bottom {fit[0]:0.#}");
        Assert.True(fit[3] <= fit[1] + 0.5,
            $"The fourth row ends at {fit[3]:0.#} px, below the top of the bottom navigation at {fit[1]:0.#} px: four rows do not fit");
        Assert.Empty(s.PageErrors);
        Assert.Empty(s.BlockedWrites);
    }

    [LiveFact]
    public async Task Never_fetched_source_reads_no_successful_fetch_yet_and_unknown_counts_are_not_shown_as_zero_with_stubbed_long_strings()
    {
        await using var s = await browser.OpenAsync(390, 844);
        var catalog = StubCatalog.WithLongStrings();
        await catalog.InstallAsync(s);
        await s.GotoAsync("/sources");
        var never = catalog.NeverFetchedIds.Select(i => i.ToString(CultureInfo.InvariantCulture)).ToHashSet();
        var unknown = catalog.UnknownCountIds.Select(i => i.ToString(CultureInfo.InvariantCulture)).ToHashSet();
        Assert.NotEmpty(never);
        Assert.NotEmpty(unknown);

        var rows = s.Page.Locator(SourcesPage.Rows);
        for (var i = 0; i < await rows.CountAsync(); i++)
        {
            var id = await rows.Nth(i).GetAttributeAsync("data-source-id") ?? "";
            var fetched = (await rows.Nth(i).Locator("[data-fact=fetched]").InnerTextAsync()).Trim();
            // A null lastSuccessAt is said in words; it is not "Unknown", a dash or a date.
            if (never.Contains(id)) Assert.Contains("No successful fetch yet", fetched, StringComparison.Ordinal);
            else Assert.DoesNotContain("No successful fetch yet", fetched, StringComparison.Ordinal);

            var apps = rows.Nth(i).Locator("[data-fact=apps]");
            if (unknown.Contains(id))
            {
                // No published-app count in the answer: the fact is left out, or says it is unknown. Never "0".
                if (await apps.CountAsync() > 0)
                    Assert.DoesNotMatch(@"(^|\D)0(\D|$)", (await apps.InnerTextAsync()).Trim());
            }
            else
            {
                Assert.NotEqual("", Dom.Digits(await apps.InnerTextAsync()));
            }
        }

        // The source's own page says the same.
        var neverId = catalog.NeverFetchedIds[0];
        await s.GotoAsync("/source/" + neverId.ToString(CultureInfo.InvariantCulture));
        await Assertions.Expect(s.Page.Locator("#freshness")).ToContainTextAsync("No successful fetch yet");
        Assert.Empty(s.PageErrors);
        Assert.Empty(s.BlockedWrites);
    }

    [LiveFact]
    public async Task Labels_are_written_out_and_explained_in_text_not_in_tooltips_with_stubbed_long_strings()
    {
        await using var s = await browser.OpenAsync(390, 844);
        var catalog = StubCatalog.WithLongStrings();
        await catalog.InstallAsync(s);
        await s.GotoAsync("/sources");

        // The legend is ordinary text behind a disclosure: what the three kinds of label mean, and where the rights
        // policy is.
        var legend = s.Page.Locator("details#label-legend");
        Assert.Equal("What do these labels mean?", Normalize(await legend.Locator("summary").InnerTextAsync()));
        if (!await legend.EvaluateAsync<bool>("d => d.open")) await legend.Locator("summary").ClickAsync();
        var explained = Normalize(await legend.InnerTextAsync());
        foreach (var topic in new[] { "Fetch status", "Publisher review", "Listing rights" })
            Assert.Contains(topic, explained, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotMatch(@"(?i)\b(is|are|100%|guaranteed)\s+safe\b|\bsafe to (install|download|use)\b", explained);
        var policy = legend.Locator("a[href$=\"/transparency#rights\"]");
        await Assertions.Expect(policy.First).ToBeVisibleAsync();

        // Every row says its fetch status in words, and a publisher-verified source says so (the first nine rows are
        // the nine combinations of status and review level).
        var fetchText = new Dictionary<string, string> { ["Active"] = "Fetch OK", ["Degraded"] = "Fetch degraded", ["Offline"] = "Fetch offline" };
        var rows = s.Page.Locator(SourcesPage.Rows);
        Assert.Equal(9, await rows.CountAsync());
        for (var i = 0; i < 9; i++)
        {
            var text = Normalize(await rows.Nth(i).InnerTextAsync());
            Assert.Contains(fetchText[StubCatalog.Statuses[i % 3]], text, StringComparison.Ordinal);
            if (StubCatalog.Trusts[i / 3 % 3] == "PublisherVerified") Assert.Contains("Publisher verified", text, StringComparison.Ordinal);
            else Assert.DoesNotContain("Publisher verified", text, StringComparison.Ordinal);
        }

        // The source page spells the three out, one row each: fetch status, publisher review, listing rights.
        await s.GotoAsync("/source/" + catalog.SourceIds[1].ToString(CultureInfo.InvariantCulture)); // Degraded, PublisherVerified
        var status = s.Page.Locator("#source-status");
        foreach (var label in new[] { "fetch", "review", "rights" })
        {
            var row = status.Locator($"[data-label={label}]");
            await Assertions.Expect(row).ToBeVisibleAsync();
            Assert.NotEqual("", Normalize(await row.InnerTextAsync()));
        }
        Assert.Contains("Fetch degraded", Normalize(await status.Locator("[data-label=fetch]").InnerTextAsync()), StringComparison.Ordinal);
        Assert.Contains("Publisher verified", Normalize(await status.Locator("[data-label=review]").InnerTextAsync()), StringComparison.Ordinal);
        Assert.Contains("Listing permitted", Normalize(await status.Locator("[data-label=rights]").InnerTextAsync()), StringComparison.Ordinal);
        Assert.Empty(s.PageErrors);
        Assert.Empty(s.BlockedWrites);
    }

    /// <summary>
    /// App cards are a shared component (Explore, the category pages, Home, a source's apps). A card whose name,
    /// developer and version are long unbroken strings must wrap inside the card on Explore too, where no page
    /// stylesheet helps. Stubbed data: one app in the /apps answer.
    /// </summary>
    [LiveTheory]
    [MemberData(nameof(SmallAndLargePhone))]
    public async Task App_cards_with_stubbed_long_unbroken_strings_do_not_widen_explore(int width, int height)
    {
        await using var s = await browser.OpenAsync(width, height);
        var app = new System.Text.Json.Nodes.JsonObject
        {
            ["id"] = StubCatalog.AppId,
            ["name"] = LongStrings.Name60,
            ["bundleId"] = LongStrings.BundleId100,
            ["developer"] = LongStrings.Name60,
            ["subtitle"] = LongStrings.Name200,
            ["iconUrl"] = null,
            ["category"] = "utilities",
            ["latestVersion"] = "2026.12.18.1234567890-beta.42+build.9876543210.stubbed.abcdef0123456789",
            ["latestReleaseDate"] = null,
            ["variantCount"] = 3,
            ["sourceCount"] = 3,
            ["verified"] = false,
            ["qualityScore"] = null,
            ["updatedAt"] = "2026-12-18T12:00:00.000Z",
        };
        var page = new System.Text.Json.Nodes.JsonObject
        {
            ["items"] = new System.Text.Json.Nodes.JsonArray(app),
            ["nextCursor"] = null,
            ["catalogRevision"] = 1,
        };
        var body = page.ToJsonString();
        await s.StubApiAsync(url => url.AbsolutePath == "/api/v1/apps" ? StubAnswer.Json(body) : null);

        await s.GotoAsync("/explore");
        Assert.Equal(1, await s.Page.Locator("main .app-card").CountAsync());
        await s.AssertNoHorizontalOverflowAsync($"/explore at {width} px with one long-named app");
        Problems.AssertNone($"/explore at {width} px", await Problems.RuntimeAsync(s));
    }

    [LiveTheory]
    [MemberData(nameof(SmallAndLargePhone))]
    public async Task Controls_are_at_least_24px_and_add_copy_and_row_actions_40px_high_with_stubbed_long_strings(int width, int height)
    {
        await using var s = await browser.OpenAsync(width, height);
        var catalog = StubCatalog.WithLongStrings();
        await catalog.InstallAsync(s);
        var problems = new List<string>();
        var sourcePath = "/source/" + catalog.SourceIds[1].ToString(CultureInfo.InvariantCulture);

        foreach (var path in new[] { "/sources", sourcePath, "/builder", "/install", AppPath })
        {
            await s.GotoAsync(path);
            if (path == "/sources")
            {
                // With the panel open and a row selected, so the filter selects and the selection bar are measured too.
                await SourcesPage.OpenFiltersAsync(s);
                await Dom.ToggleWithKeyboardAsync(s.Page.Locator(SourcesPage.Rows + " input.src-select").First);
                await Assertions.Expect(s.Page.Locator("#selection-bar")).ToBeVisibleAsync();
            }
            var found = await s.Page.EvaluateAsync<string[]>(TargetSizeProbe);
            problems.AddRange(found.Select(p => $"{path}: {p}"));
            var actions = await s.Page.EvaluateAsync<int>(ActionCountProbe);
            if (path != AppPath && actions == 0) problems.Add($"{path}: no Add or Copy control was found to measure");
        }
        Problems.AssertNone($"tap targets at {width} px", problems);
    }

    [LiveFact]
    public async Task Selection_bar_sits_above_the_bottom_navigation_and_never_covers_the_focused_control_with_stubbed_long_strings()
    {
        await using var s = await browser.OpenAsync(390, 844);
        await StubCatalog.WithLongStrings(30).InstallAsync(s);
        await s.GotoAsync("/sources");
        await Assertions.Expect(s.Page.Locator("#selection-bar")).ToBeHiddenAsync();
        Assert.False(await s.Page.EvaluateAsync<bool>("() => document.body.classList.contains('has-sticky-actions')"));

        var firstBox = s.Page.Locator(SourcesPage.Rows + " input.src-select").First;
        await Dom.ToggleWithKeyboardAsync(firstBox);
        await Assertions.Expect(s.Page.Locator("#selection-bar")).ToBeVisibleAsync();
        Assert.True(await s.Page.EvaluateAsync<bool>("() => document.body.classList.contains('has-sticky-actions')"),
            "<body> lacks has-sticky-actions while the selection bar shows");

        Problems.AssertNone("#selection-bar", await StickyBarProblemsAsync(s, "#selection-bar", tabs: 45));
        Assert.Empty(s.PageErrors);
        Assert.Empty(s.BlockedWrites);
    }

    [LiveFact]
    public async Task Builder_bar_sits_above_the_bottom_navigation_and_never_covers_the_focused_control_with_stubbed_long_strings()
    {
        await using var s = await browser.OpenAsync(390, 844);
        var catalog = StubCatalog.WithLongStrings(30);
        await catalog.InstallAsync(s);
        await s.GotoAsync("/builder?installer=sidestore&sources=" + string.Join(',', catalog.SourceIds.Take(3).Select(i => i.ToString(CultureInfo.InvariantCulture))));
        var bar = s.Page.Locator("#builder-bar");
        await Assertions.Expect(bar).ToBeVisibleAsync();
        // The bar repeats the three actions: add (one link for an installer with a scheme; never clicked), copy, preview.
        Assert.Equal(1, await bar.Locator("a#bar-add, #bar-add a").CountAsync());
        await Assertions.Expect(bar.Locator("button#bar-copy")).ToBeEnabledAsync();
        await Assertions.Expect(bar.Locator("button#bar-preview")).ToBeEnabledAsync();

        await s.Page.Locator("#b-installer").FocusAsync();
        Problems.AssertNone("#builder-bar", await StickyBarProblemsAsync(s, "#builder-bar", tabs: 60));
        Assert.Empty(s.PageErrors);
        Assert.Empty(s.BlockedWrites);
    }

    [LiveFact]
    public async Task Newest_health_bar_is_inside_the_strip_at_320px_with_stubbed_50_samples()
    {
        await using var s = await browser.OpenAsync(320, 568);
        var catalog = StubCatalog.WithLongStrings();
        await catalog.InstallAsync(s);
        await s.GotoAsync("/source/" + catalog.SourceIds[1].ToString(CultureInfo.InvariantCulture));

        var strip = s.Page.Locator("#health .health-strip");
        await Assertions.Expect(strip).ToBeVisibleAsync();
        var result = await strip.EvaluateAsync<string?>("""
            strip => {
              const bars = Array.from(strip.querySelectorAll('.health-bar'));
              if (!bars.length) return 'the strip has no .health-bar';
              // Oldest first unless the strip says otherwise.
              const newestFirst = /newest (first|to oldest)/i.test(strip.getAttribute('aria-label') || '');
              const newest = (newestFirst ? bars[0] : bars[bars.length - 1]).getBoundingClientRect();
              const box = strip.getBoundingClientRect();
              if (newest.width < 1 || newest.height < 1) return 'the newest bar has no size (' + newest.width + ' x ' + newest.height + ')';
              if (newest.left < box.left - 0.5 || newest.right > box.right + 0.5 || newest.top < box.top - 0.5 || newest.bottom > box.bottom + 0.5)
                return 'the newest of ' + bars.length + ' bars spans x ' + Math.round(newest.left) + '-' + Math.round(newest.right)
                  + ', the strip x ' + Math.round(box.left) + '-' + Math.round(box.right);
              if (box.right > document.documentElement.clientWidth + 0.5) return 'the strip itself is wider than the page';
              return null;
            }
            """);
        Assert.True(result is null, "Fetch health at 320 px: " + result);
        // The strip is not the only way to read it: the same numbers are in text next to it.
        await Assertions.Expect(s.Page.Locator("#health")).ToContainTextAsync("50");
        await s.AssertNoHorizontalOverflowAsync("/source with 50 health samples");
        Assert.Empty(s.PageErrors);
    }

    /* ---------- probes ---------- */

    private static ColorScheme Scheme(string theme) => theme == "dark" ? ColorScheme.Dark : ColorScheme.Light;

    private static string Normalize(string text) => System.Text.RegularExpressions.Regex.Replace(text, @"\s+", " ").Trim();

    /// <summary>Why the open dialog does not fit the screen, or null.</summary>
    private static Task<string?> DialogOutsideViewportAsync(PageSession s) => s.Page.EvaluateAsync<string?>("""
        () => {
          const dialog = document.querySelector('.modal.show .modal-content');
          if (!dialog) return 'no dialog';
          const r = dialog.getBoundingClientRect();
          return r.left < -0.5 || r.right > window.innerWidth + 0.5
            ? 'the dialog spans x ' + Math.round(r.left) + '-' + Math.round(r.right) + ' on a ' + window.innerWidth + ' px screen' : null;
        }
        """);

    private const string ProbeHelpers = """
          const visible = el => {
            if (el.closest('.visually-hidden, [hidden], [aria-hidden="true"]')) return false;
            const style = getComputedStyle(el);
            if (style.visibility === 'hidden' || style.display === 'none' || style.pointerEvents === 'none') return false;
            const r = el.getBoundingClientRect();
            return r.width > 0 && r.height > 0;
          };
          const label = el => {
            const text = (el.textContent || el.value || '').replace(/\s+/g, ' ').trim();
            return el.tagName.toLowerCase() + (el.id ? '#' + el.id : '')
              + (typeof el.className === 'string' && el.className.trim() ? '.' + el.className.trim().split(/\s+/).slice(0, 3).join('.') : '')
              + (text ? ' "' + text.slice(0, 40) + '"' : '');
          };
          const roots = Array.from(document.querySelectorAll('main, #selection-bar, #builder-bar'));
          const all = selector => {
            const seen = new Set();
            roots.forEach(root => root.querySelectorAll(selector).forEach(el => { if (visible(el)) seen.add(el); }));
            return Array.from(seen);
          };
          const isAction = el => el.matches('[data-feed-add], [data-feed-copy], [data-feed-more], .feed-quick a, .feed-quick button,'
              + ' #selection-bar a, #selection-bar button, #builder-bar a, #builder-bar button, #custom-add a, #custom-url-slot button, .repo-url-slot button, .repo-url-slot a.btn')
            || /^(Add to |Add feed|Copy\b|Copied)/.test((el.textContent || '').replace(/\s+/g, ' ').trim());
        """;

    /// <summary>
    /// Every visible button, button-styled link, chip and select in main (and in the sticky bars) is at least 24 x 24
    /// CSS px; a checkbox counts together with its label; Add, Copy and row actions are at least 40 px high.
    /// </summary>
    private const string TargetSizeProbe = "() => {\n" + ProbeHelpers + """
          const problems = [];
          const size = el => { const r = el.getBoundingClientRect(); return [r.width, r.height]; };
          for (const el of all('button, a.btn, .chip, select')) {
            const [w, h] = size(el);
            if (w < 23.5 || h < 23.5) problems.push(label(el) + ' is ' + Math.round(w) + ' x ' + Math.round(h) + ' px, needs 24 x 24');
            else if ((el.tagName === 'BUTTON' || el.tagName === 'A') && isAction(el) && h < 39.5)
              problems.push(label(el) + ' is ' + Math.round(h) + ' px high, an Add, Copy or row action needs 40');
          }
          for (const box of all('input[type=checkbox], input[type=radio]')) {
            const tag = box.id ? document.querySelector('label[for="' + CSS.escape(box.id) + '"]') : box.closest('label');
            const rects = [box.getBoundingClientRect()].concat(tag && visible(tag) ? [tag.getBoundingClientRect()] : []);
            const w = Math.max(...rects.map(r => r.right)) - Math.min(...rects.map(r => r.left));
            const h = Math.max(...rects.map(r => r.bottom)) - Math.min(...rects.map(r => r.top));
            if (w < 23.5 || h < 23.5) problems.push(label(tag || box) + ' (checkbox with its label) is ' + Math.round(w) + ' x ' + Math.round(h) + ' px, needs 24 x 24');
          }
          return Array.from(new Set(problems)).slice(0, 25);
        }
        """;

    /// <summary>How many Add, Copy and row-action controls the page shows (so a page without any is noticed).</summary>
    private const string ActionCountProbe = "() => {\n" + ProbeHelpers + """
          return all('button, a.btn, a[data-feed-add]').filter(isAction).length;
        }
        """;

    /// <summary>
    /// The bar is on screen, wholly above the bottom navigation, and while Tab moves through the page (from wherever
    /// focus is) no focused control outside the bar ends up underneath it.
    /// </summary>
    private static async Task<List<string>> StickyBarProblemsAsync(PageSession s, string barSelector, int tabs)
    {
        var problems = new List<string>();
        var placement = await s.Page.EvaluateAsync<string?>("""
            selector => {
              const bar = document.querySelector(selector).getBoundingClientRect();
              const nav = document.querySelector('.bottom-nav').getBoundingClientRect();
              if (bar.height < 1) return 'the bar has no height';
              if (nav.height < 1) return 'the bottom navigation is not shown at this width';
              if (bar.bottom > nav.top + 0.5) return 'the bar ends at ' + Math.round(bar.bottom) + ' px, the bottom navigation starts at ' + Math.round(nav.top);
              if (bar.top < 0 || bar.left < -0.5 || bar.right > window.innerWidth + 0.5) return 'the bar is partly off screen';
              return null;
            }
            """, barSelector);
        if (placement is not null) problems.Add(placement);

        for (var i = 0; i < tabs; i++)
        {
            await s.Page.Keyboard.PressAsync("Tab");
            var covered = await s.Page.EvaluateAsync<string?>("""
                async selector => {
                  await new Promise(done => requestAnimationFrame(() => requestAnimationFrame(done)));
                  const bar = document.querySelector(selector), active = document.activeElement;
                  if (!active || active === document.body || bar.contains(active)) return null;
                  if (active.closest('.bottom-nav, .site-header, .skip-link, .site-footer')) return null;
                  const a = active.getBoundingClientRect(), b = bar.getBoundingClientRect();
                  if (a.width === 0 && a.height === 0) return null;
                  const under = a.bottom > b.top + 1 && a.top < b.bottom - 1 && a.right > b.left + 1 && a.left < b.right - 1;
                  if (!under) return null;
                  const text = (active.textContent || active.value || '').replace(/\s+/g, ' ').trim().slice(0, 40);
                  return active.tagName.toLowerCase() + (active.id ? '#' + active.id : '') + ' "' + text + '" has focus at y '
                    + Math.round(a.top) + '-' + Math.round(a.bottom) + ', under the bar at y ' + Math.round(b.top) + '-' + Math.round(b.bottom);
                }
                """, barSelector);
            if (covered is not null) problems.Add(covered);
        }
        return problems.Distinct().ToList();
    }
}
