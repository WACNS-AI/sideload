using System.Text.RegularExpressions;

namespace IPAHub.UnitTests.Web;

/// <summary>
/// Static checks of the Sources directory (sources.html, js/pages/sources.js, css/pages/sources.css): the hooks the
/// end-to-end tests are written against, the exact option values and summary texts of the shared contract, labels on
/// every control, the shared functions the script relies on, guarded browser storage, honest counts, and a page
/// stylesheet that only uses its own prefix and the design tokens.
/// </summary>
public sealed partial class StaticSiteTests
{
    private const string SourcesPage_ScriptPath = "js/pages/sources.js";
    private const string SourcesPage_StylesPath = "css/pages/sources.css";

    private static string SourcesPage_WithoutComments(string code)
    {
        code = Regex.Replace(code, @"/\*.*?\*/", "", RegexOptions.Singleline);
        return Regex.Replace(code, @"(?m)(^|\s)//.*$", "$1");
    }

    /// <summary>The opening tag of the element with this id.</summary>
    private static string SourcesPage_Tag(string html, string id)
    {
        var m = Regex.Match(html, @"<[a-z][a-z0-9]*\b[^>]*\bid=""" + Regex.Escape(id) + @"""[^>]*>");
        Assert.True(m.Success, $"sources.html: #{id} is missing");
        return m.Value;
    }

    private static int SourcesPage_IndexOf(string html, string id)
    {
        var index = html.IndexOf($@"id=""{id}""", StringComparison.Ordinal);
        Assert.True(index >= 0, $"sources.html: #{id} is missing");
        return index;
    }

    private static List<(string Value, string Text)> SourcesPage_Options(string html, string selectId)
    {
        var select = Regex.Match(html, @"<select\b[^>]*\bid=""" + Regex.Escape(selectId) + @"""[^>]*>(?<o>.*?)</select>", RegexOptions.Singleline);
        Assert.True(select.Success, $"sources.html: select #{selectId} is missing");
        return Regex.Matches(select.Groups["o"].Value, @"<option value=""(?<v>[^""]*)""[^>]*>(?<t>[^<]*)</option>")
            .Select(m => (m.Groups["v"].Value, m.Groups["t"].Value.Trim())).ToList();
    }

    /// <summary>The source text from one function declaration to the next named one.</summary>
    private static string SourcesPage_Between(string js, string from, string to)
    {
        var start = js.IndexOf(from, StringComparison.Ordinal);
        Assert.True(start >= 0, from + " not found in sources.js");
        var end = js.IndexOf(to, start + from.Length, StringComparison.Ordinal);
        Assert.True(end > start, to + " not found after " + from);
        return js[start..end];
    }

    private const string SourcesPage_SiteStylesLink = @"<link rel=""stylesheet"" href=""/css/site.css"">";
    private const string SourcesPage_PageStylesLink = @"<link rel=""stylesheet"" href=""/css/pages/sources.css"">";

    /// <summary>
    /// True when the page stylesheet is linked exactly once, in the head, somewhere after the shared one. Other
    /// stylesheets may sit between the two (the shared contract only says "after /css/site.css").
    /// </summary>
    private static bool SourcesPage_PageStylesFollowSiteStyles(string html)
    {
        var site = html.IndexOf(SourcesPage_SiteStylesLink, StringComparison.Ordinal);
        var page = html.IndexOf(SourcesPage_PageStylesLink, StringComparison.Ordinal);
        var headEnd = html.IndexOf("</head>", StringComparison.Ordinal);
        return site >= 0 && page > site && page < headEnd
               && html.IndexOf(SourcesPage_PageStylesLink, page + 1, StringComparison.Ordinal) < 0;
    }

    [Fact]
    public void SourcesPage_markup_has_the_contract_hooks()
    {
        var html = Page("sources");

        var form = SourcesPage_Tag(html, "source-filters");
        Assert.StartsWith("<form", form, StringComparison.Ordinal);
        Assert.Contains(@"role=""search""", form, StringComparison.Ordinal);

        var search = SourcesPage_Tag(html, "s-q");
        Assert.StartsWith("<input", search, StringComparison.Ordinal);
        foreach (var attribute in new[] { @"name=""q""", @"type=""search""", @"maxlength=""100""" })
            Assert.Contains(attribute, search, StringComparison.Ordinal);

        var sort = SourcesPage_Tag(html, "s-sort");
        Assert.StartsWith("<select", sort, StringComparison.Ordinal);
        Assert.Contains(@"name=""sort""", sort, StringComparison.Ordinal);
        Assert.Contains(@"name=""trust""", SourcesPage_Tag(html, "s-trust"), StringComparison.Ordinal);
        Assert.Contains(@"name=""category""", SourcesPage_Tag(html, "s-category"), StringComparison.Ordinal);

        var toggle = Regex.Match(html, @"<button\b[^>]*class=""[^""]*\bfilter-toggle\b[^""]*""[^>]*>").Value;
        foreach (var attribute in new[] { @"type=""button""", @"data-bs-toggle=""collapse""", @"data-bs-target=""#filters-panel""", @"aria-controls=""filters-panel""", @"aria-expanded=""false""" })
            Assert.Contains(attribute, toggle, StringComparison.Ordinal);
        Assert.Matches(@"class=""[^""]*\bcollapse\b", SourcesPage_Tag(html, "filters-panel"));

        // Search, sort and the status chips stay visible; publisher review, category and Clear sit in the panel.
        var formEnd = html.IndexOf("</form>", StringComparison.Ordinal);
        var panel = SourcesPage_IndexOf(html, "filters-panel");
        foreach (var id in new[] { "s-q", "filter-count", "s-sort", "status-chips" })
            Assert.True(SourcesPage_IndexOf(html, id) < panel, $"#{id} must come before the collapsible panel");
        foreach (var id in new[] { "s-trust", "s-category", "clear-filters" })
            Assert.InRange(SourcesPage_IndexOf(html, id), panel, formEnd);
        Assert.Contains(@"type=""button""", SourcesPage_Tag(html, "clear-filters"), StringComparison.Ordinal);
        // No submit button: filters apply as they change.
        Assert.DoesNotContain(@"type=""submit""", html[html.IndexOf("<form", StringComparison.Ordinal)..formEnd], StringComparison.Ordinal);

        Assert.Matches(@"class=""[^""]*\bresult-summary\b", SourcesPage_Tag(html, "result-summary"));
        Assert.Contains(@"<p id=""add-note""", html, StringComparison.Ordinal);
        // One note for the page. It is static, so it holds with and without a remembered installer: it names the
        // direct links ("Add to …"), says that opening an installer from them was not tested on a device, and names
        // both buttons that lead to the feed URL ("More" beside a direct link, "Add feed" where a row has none).
        Assert.Contains(">“Add to …” buttons open your installer with a feed. This has not been tested on an iPhone. If nothing opens, use More or Add feed to copy the feed URL.</p>", html, StringComparison.Ordinal);
        Assert.DoesNotContain("Add buttons add a feed", html, StringComparison.Ordinal);
        Assert.Contains(@"aria-busy=""true""", SourcesPage_Tag(html, "source-list"), StringComparison.Ordinal);
        var more = SourcesPage_Tag(html, "load-more");
        Assert.StartsWith("<button", more, StringComparison.Ordinal);
        Assert.Contains(@"type=""button""", more, StringComparison.Ordinal);
        Assert.Contains(@"href=""/submit""", html[SourcesPage_IndexOf(html, "load-more")..html.IndexOf("</main>", StringComparison.Ordinal)], StringComparison.Ordinal);

        var bar = SourcesPage_Tag(html, "selection-bar");
        Assert.Matches(@"class=""[^""]*\bsticky-actions\b", bar);
        Assert.Matches(@"\shidden(\s|>)", bar);
        var barIndex = SourcesPage_IndexOf(html, "selection-bar");
        // The bar follows the list in the page: that is where it is fixed (below 992 px) or sticks (from 992 px), at
        // the bottom edge of the window, and the order of the page matches what is seen.
        Assert.True(barIndex > SourcesPage_IndexOf(html, "load-more"), "#selection-bar follows the list and Load more");
        foreach (var id in new[] { "selection-count", "selection-build", "selection-clear" })
            Assert.True(SourcesPage_IndexOf(html, id) > barIndex, $"#{id} belongs in the selection bar");
        var build = SourcesPage_Tag(html, "selection-build");
        Assert.StartsWith("<a ", build, StringComparison.Ordinal);
        Assert.Contains(@"href=""/builder""", build, StringComparison.Ordinal);
        Assert.StartsWith("<button", SourcesPage_Tag(html, "selection-clear"), StringComparison.Ordinal);
        Assert.Contains("Up to 50 sources", html[barIndex..], StringComparison.Ordinal);

        // The legend element itself (#label-legend) is built by ui.labelLegend, into a container with another id.
        Assert.DoesNotContain(@"id=""label-legend""", html, StringComparison.Ordinal);
        SourcesPage_Tag(html, "label-legend-slot");

        // The page stylesheet comes after the shared one (see SourcesPage_page_stylesheet_only_has_to_follow_the_shared_one).
        Assert.True(SourcesPage_PageStylesFollowSiteStyles(html), "sources.html: /css/pages/sources.css must be linked once, in the head, after /css/site.css");
        Assert.Matches(@"<h1>Sources</h1>\s*<p>[^<]+</p>", html);
    }

    [Fact]
    public void SourcesPage_page_stylesheet_only_has_to_follow_the_shared_one()
    {
        const string before = "<head>\n  <link rel=\"stylesheet\" href=\"/shared/css/tokens.css\">\n  ";
        const string dialogs = @"<link rel=""stylesheet"" href=""/shared/css/dialogs.css"">";
        const string after = "\n</head>\n<body></body>";

        // Directly after site.css, and with another shared stylesheet on either side: every order a merge can produce.
        Assert.True(SourcesPage_PageStylesFollowSiteStyles(before + SourcesPage_SiteStylesLink + "\n  " + SourcesPage_PageStylesLink + after));
        Assert.True(SourcesPage_PageStylesFollowSiteStyles(before + SourcesPage_SiteStylesLink + "\n  " + dialogs + "\n  " + SourcesPage_PageStylesLink + after));
        Assert.True(SourcesPage_PageStylesFollowSiteStyles(before + SourcesPage_SiteStylesLink + "\n  " + SourcesPage_PageStylesLink + "\n  " + dialogs + after));

        // Before site.css, missing, linked twice, or outside the head: rejected.
        Assert.False(SourcesPage_PageStylesFollowSiteStyles(before + SourcesPage_PageStylesLink + "\n  " + SourcesPage_SiteStylesLink + after));
        Assert.False(SourcesPage_PageStylesFollowSiteStyles(before + SourcesPage_SiteStylesLink + "\n  " + dialogs + after));
        Assert.False(SourcesPage_PageStylesFollowSiteStyles(before + SourcesPage_PageStylesLink + after));
        Assert.False(SourcesPage_PageStylesFollowSiteStyles(before + SourcesPage_SiteStylesLink + "\n  " + SourcesPage_PageStylesLink + "\n  " + SourcesPage_PageStylesLink + after));
        Assert.False(SourcesPage_PageStylesFollowSiteStyles(before + SourcesPage_SiteStylesLink + "\n</head>\n<body>" + SourcesPage_PageStylesLink + "</body>"));
    }

    [Fact]
    public void SourcesPage_status_chips_are_four_toggle_buttons_in_a_labelled_group()
    {
        var html = Page("sources");
        var group = SourcesPage_Tag(html, "status-chips");
        Assert.Contains(@"role=""group""", group, StringComparison.Ordinal);
        var labelledBy = Regex.Match(group, @"aria-labelledby=""([^""]+)""").Groups[1].Value;
        Assert.Matches(@"id=""" + Regex.Escape(labelledBy) + @"""[^>]*>Fetch status<", html);

        var start = SourcesPage_IndexOf(html, "status-chips");
        var block = html[start..SourcesPage_IndexOf(html, "filters-panel")];
        var chips = Regex.Matches(block, @"<button\b(?<a>[^>]*)>(?<text>[^<]*)<span class=""chip-count""></span></button>");
        Assert.Equal(["", "Active", "Degraded", "Offline"], chips.Select(c => Regex.Match(c.Groups["a"].Value, @"data-status=""([^""]*)""").Groups[1].Value));
        Assert.Equal(["All", "OK", "Degraded", "Offline"], chips.Select(c => c.Groups["text"].Value.Trim()));
        Assert.Equal(["true", "false", "false", "false"], chips.Select(c => Regex.Match(c.Groups["a"].Value, @"aria-pressed=""([^""]*)""").Groups[1].Value));
        foreach (Match chip in chips)
        {
            Assert.Matches(@"class=""chip""", chip.Groups["a"].Value);
            Assert.Contains(@"type=""button""", chip.Groups["a"].Value, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void SourcesPage_sort_and_trust_options_are_exactly_the_contract_values()
    {
        var html = Page("sources");
        Assert.Equal(
            [("", "Name A-Z"), ("AppsDesc", "Most apps"), ("AppsAsc", "Fewest apps"), ("ChangedDesc", "Recently changed")],
            SourcesPage_Options(html, "s-sort"));
        Assert.Equal(
            [("", "Any"), ("PublisherVerified", "Publisher verified"), ("CommunityReviewed", "Community reviewed"), ("Unreviewed", "Unreviewed")],
            SourcesPage_Options(html, "s-trust"));
        // Category options come from the summary request; the markup only offers "no filter".
        Assert.Equal([("", "Any category")], SourcesPage_Options(html, "s-category"));
    }

    [Fact]
    public void SourcesPage_every_control_has_a_label()
    {
        var html = Page("sources");
        var main = html[html.IndexOf("<main", StringComparison.Ordinal)..html.IndexOf("</main>", StringComparison.Ordinal)];

        var expected = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["s-q"] = "Search sources",
            ["s-sort"] = "Sort",
            ["s-trust"] = "Publisher review",
            ["s-category"] = "Category",
        };
        var controls = Regex.Matches(main, @"<(?:input|select|textarea)\b[^>]*>").Select(m => m.Value).ToList();
        Assert.Equal(expected.Count, controls.Count);
        foreach (var control in controls)
        {
            var id = Regex.Match(control, @"\bid=""([^""]+)""").Groups[1].Value;
            Assert.True(expected.ContainsKey(id), $"unexpected control {control}");
            var label = Regex.Match(main, @"<label\b[^>]*\bfor=""" + Regex.Escape(id) + @"""[^>]*>(?<t>[^<]+)</label>");
            Assert.True(label.Success, $"#{id} has no visible label");
            Assert.Equal(expected[id], label.Groups["t"].Value.Trim());
        }

        // The hint is tied to the search field.
        var hint = Regex.Match(SourcesPage_Tag(html, "s-q"), @"aria-describedby=""([^""]+)""").Groups[1].Value;
        Assert.Matches(@"id=""" + Regex.Escape(hint) + @"""[^>]*>Searches names and feed addresses<", main);

        // Every button and link in the page body has text of its own (nothing is icon-only).
        foreach (Match m in Regex.Matches(main, @"<(?<tag>button|a)\b[^>]*>(?<body>.*?)</\k<tag>>", RegexOptions.Singleline))
            Assert.False(string.IsNullOrWhiteSpace(Regex.Replace(m.Groups["body"].Value, "<[^>]+>", "")), $"no text in {m.Value}");
        // Nothing depends on a tooltip.
        Assert.DoesNotMatch(@"\stitle=""", main);
    }

    [Fact]
    public void SourcesPage_script_calls_the_shared_functions_and_defines_none_of_them()
    {
        var js = Script(SourcesPage_ScriptPath);
        foreach (var call in new[]
                 {
                     "ui.sourcesState.read(ui.params())", "ui.sourcesState.remember()", "ui.feeds.quick({", "ui.feeds.builderHref({ sources: selection }, ui.installers.preferred())",
                     "ui.labelLegend('label-legend')", "IH.api.get('/sources/summary', filterQuery(), signal)", "IH.api.get('/sources', query, signal)",
                     "ui.loadMoreFocus($more)", "ui.setParams(state, push)", "ui.announce(", "ui.errorState($list, err,", "ui.toast(ui.errorMessage(err), 'error')",
                     "var PAGE_SIZE = 30;", "'has-sticky-actions'", "'ih:installer'",
                 })
            Assert.Contains(call, js, StringComparison.Ordinal);

        // The shared pieces live in ui.js; this page neither defines nor stubs them, and keeps its own loading rows.
        var code = SourcesPage_WithoutComments(js);
        Assert.DoesNotMatch(@"ui\.(feeds|installers|sourcesState|labelLegend|copy|time|statusBadge)(\.\w+)?\s*=[^=]", code);
        Assert.DoesNotContain("ui.skeletonCards", code, StringComparison.Ordinal);
        Assert.DoesNotContain("repositoryAddLink", code, StringComparison.Ordinal);
        // Installer deep links are only made by ui.feeds: no scheme is spelled out here.
        Assert.DoesNotMatch(@"(altstore|sidestore|livecontainer|feather|ksign)://", code);
    }

    [Fact]
    public void SourcesPage_script_sends_the_filters_to_both_requests_and_shares_one_abort_controller()
    {
        var js = Script(SourcesPage_ScriptPath);
        Assert.Contains("return { q: state.q, status: state.status, trust: state.trust, category: state.category };", js, StringComparison.Ordinal);
        Assert.Contains("$.extend(filterQuery(), { sort: state.sort, limit: limit, cursor: cursor || '' })", js, StringComparison.Ordinal);

        var load = SourcesPage_Between(js, "function load(reset, view)", "function rememberView(");
        // One controller per filter set: a reset aborts it; "Load more" reuses its signal, so the summary survives.
        Assert.Single(Regex.Matches(load, @"new AbortController\(\)"));
        Assert.Matches(@"if \(reset\) \{\s*if \(controller\) controller\.abort\(\);\s*controller = new AbortController\(\);\s*cursor = null;", load);
        Assert.Contains("loadSummary(controller.signal);", load, StringComparison.Ordinal);
        Assert.Contains("if (signal.aborted) return;", load, StringComparison.Ordinal);
        // A failed first page shows the error state; a failed later page keeps the rows and re-enables the button.
        Assert.Contains("$more.prop('disabled', false).removeAttr('aria-busy');", load, StringComparison.Ordinal);
        Assert.Matches(@"if \(reset\) \{[^}]*ui\.errorState\(\$list, err, function \(\) \{ load\(true, null\); \}\);\s*setSummary\('Sources could not be loaded\.', true\);\s*\} else \{\s*ui\.toast\(", load);

        // A failed summary is silent: no counts on the chips, no total in the line.
        var summary = SourcesPage_Between(js, "function loadSummary(signal)", "function load(reset, view)");
        Assert.Contains("if (!IH.api.isAbort(err)) settle(null);", summary, StringComparison.Ordinal);
        Assert.DoesNotContain("ui.toast", summary, StringComparison.Ordinal);
        Assert.DoesNotContain("ui.errorState", summary, StringComparison.Ordinal);
        Assert.Contains("$(this).find('.chip-count').text(typeof n === 'number' ? fmt.number(n) : '');", js, StringComparison.Ordinal);
    }

    [Fact]
    public void SourcesPage_script_has_the_exact_summary_and_empty_state_texts()
    {
        var js = Script(SourcesPage_ScriptPath);
        foreach (var text in new[]
                 {
                     "setSummary('Loading sources…', false);",
                     "'Showing ' + fmt.number(loaded) + ' of ' + fmt.number(matching) + (matching === 1 ? ' source.' : ' sources.')",
                     "'Showing ' + fmt.number(loaded) + (loaded === 1 ? ' source.' : ' sources.') + (cursor ? ' More available.' : '')",
                     "return filtersActive() ? 'No sources match these filters.' : 'No sources found.';",
                     "'Sources could not be loaded.'",
                     // Rows on the page are never described as loading: the line is written when they land and again with the total.
                     "setSummary(text, settled && text !== announced);",
                     "var settled = !loaded || summarySettled;",
                     "ui.emptyState($list, 'No sources match these filters', 'Try fewer filters or a different search.', clear);",
                     "ui.emptyState($list, 'No sources found', 'No source has been approved yet.',",
                     "text: 'Clear filters'",
                     "attrs: { href: '/submit' }",
                 })
            Assert.Contains(text, js, StringComparison.Ordinal);
    }

    [Fact]
    public void SourcesPage_script_builds_rows_with_the_contract_hooks()
    {
        var js = Script(SourcesPage_ScriptPath);
        var row = SourcesPage_Between(js, "function sourceRow(s)", "function showSkeleton(");
        foreach (var part in new[]
                 {
                     "el('article', { cls: 'source-card src-row', attrs: { 'data-source-id': id } }",
                     "ui.appIcon(s.iconUrl, 40)",
                     "el('h2', { cls: 'source-card-title clamp-2 src-title' }",
                     "el('a', { cls: 'stretched-link src-link', attrs: { href: '/source/' + encodeURIComponent(id) }, text: name })",
                     "ui.icon('chevron-right', 'src-chevron')",
                     "ui.statusBadge(s.status), ui.trustBadge(s.trust)",
                     "el('p', { cls: 'fact-line src-facts' }",
                     "fact('apps', fmt.number(apps) + (apps === 1 ? ' app' : ' apps'))",
                     "fact('fetched', ui.time(s.lastSuccessAt, 'Fetched', 'No successful fetch yet'))",
                     "fact('changed', ui.time(s.lastChangedAt, 'Changed', 'No content change recorded'))",
                     "ui.hostOf(s.url)",
                     "cls: 'form-check-input src-select', attrs: { type: 'checkbox', value: id }",
                     "el('span', { text: 'Select' }), ui.srOnly(' ' + name + ' for the builder')",
                     "filters: { sources: [s.id] }",
                     "scope: 'published apps from ' + name",
                     "name: name",
                     "idPrefix: 'src-' + id",
                     "direct: apps !== null && apps > 0 && s.status !== 'Offline'",
                 })
            Assert.Contains(part, row, StringComparison.Ordinal);
        Assert.Contains("return el('span', { attrs: { 'data-fact': name } }, [content]);", js, StringComparison.Ordinal);

        // Focus order follows the DOM: the link, then the checkbox, then the feed actions.
        var link = row.IndexOf("stretched-link", StringComparison.Ordinal);
        var actions = row.IndexOf("el('div', { cls: 'src-actions' }", StringComparison.Ordinal);
        Assert.True(link >= 0 && link < actions);
        Assert.Matches(@"el\('div', \{ cls: 'src-actions' \}, \[\s*pick,\s*ui\.feeds\.quick\(", row);

        // Loading rows are skeletons of their own: never .source-card, and the list stays busy until rows or a state.
        var skeleton = SourcesPage_Between(js, "function showSkeleton(count)", "function showEmpty(");
        Assert.Contains("ui.busy($list, true);", skeleton, StringComparison.Ordinal);
        Assert.Contains("cls: 'src-skeleton', attrs: { 'aria-hidden': 'true' }", skeleton, StringComparison.Ordinal);
        Assert.Contains("'skeleton src-sk-", skeleton, StringComparison.Ordinal);
        Assert.DoesNotContain("source-card", SourcesPage_WithoutComments(skeleton), StringComparison.Ordinal);
        Assert.DoesNotContain("ui.busy($list, false)", skeleton, StringComparison.Ordinal);
    }

    [Fact]
    public void SourcesPage_script_never_shows_an_app_count_the_api_did_not_send()
    {
        var code = SourcesPage_WithoutComments(Script(SourcesPage_ScriptPath));
        var lines = code.Split('\n').Where(l => l.Contains("publishedAppCount", StringComparison.Ordinal)).ToList();
        // The count is read in one place, behind a type check; null and undefined both become "unknown".
        var line = Assert.Single(lines);
        Assert.Contains("var apps = typeof s.publishedAppCount === 'number' ? s.publishedAppCount : null;", line, StringComparison.Ordinal);
        Assert.Contains("apps === null ? null : fact('apps',", code, StringComparison.Ordinal);
        // Entry counts of the upstream file are not shown as app counts, and nothing falls back to zero.
        Assert.DoesNotContain("entryCount", code, StringComparison.Ordinal);
        Assert.DoesNotContain("|| 0", SourcesPage_Between(code, "function sourceRow(s)", "function showSkeleton("), StringComparison.Ordinal);
    }

    [Fact]
    public void SourcesPage_script_touches_storage_only_inside_try_blocks()
    {
        var code = SourcesPage_WithoutComments(Script(SourcesPage_ScriptPath));
        Assert.DoesNotContain("localStorage", code, StringComparison.Ordinal);

        var storageLines = code.Split('\n').Where(l => l.Contains("sessionStorage", StringComparison.Ordinal)).ToList();
        Assert.Equal(3, storageLines.Count);
        foreach (var line in storageLines)
            Assert.Matches(@"^\s*try \{ [^}]*window\.sessionStorage\.(getItem|setItem|removeItem)\([^}]*\} catch \(e\) \{ return (null|false); \}\s*$", line);

        // Two keys belong to this page, each named once and used only through the guarded helpers.
        foreach (var (name, key) in new[] { ("VIEW_KEY", "ih-sources-view"), ("SELECTION_KEY", "ih-source-selection") })
        {
            Assert.Single(Regex.Matches(code, Regex.Escape("'" + key + "'")));
            Assert.Contains($"var {name} = '{key}';", code, StringComparison.Ordinal);
            var uses = Regex.Matches(code, @"(?<before>\w+\()?" + name + @"\b").Where(m => !code[..m.Index].EndsWith("var ", StringComparison.Ordinal)).ToList();
            Assert.NotEmpty(uses);
            foreach (var use in uses)
                Assert.Contains(use.Groups["before"].Value, new[] { "readStore(", "writeStore(", "clearStore(" });
        }

        // The return address and the remembered installer are owned by ui.js.
        Assert.DoesNotContain("ih-sources-return", code, StringComparison.Ordinal);
        Assert.DoesNotContain("ih-installer", code, StringComparison.Ordinal);
        // Parsing what was stored is guarded too.
        Assert.Contains("try { view = JSON.parse(readStore(VIEW_KEY) || 'null'); } catch (e) { view = null; }", code, StringComparison.Ordinal);
    }

    [Fact]
    public void SourcesPage_script_keeps_history_selection_and_restore_rules()
    {
        var js = Script(SourcesPage_ScriptPath);
        foreach (var rule in new[]
                 {
                     // Search: debounced; the first search of a typing session pushes, later ones replace; Enter does not reload.
                     "var DEBOUNCE_MS = 400;",
                     "apply(!typing);",
                     "$(form).on('submit', function (e) { e.preventDefault(); endSearch(); });",
                     ".on('change blur', endSearch)",
                     "if (debounce === null) return false;",
                     // Chips, selects and Clear push one entry each.
                     "apply(true);",
                     "window.addEventListener('popstate', function () { fromUrl(false); });",
                     // Selection for the builder, at most 50.
                     "var MAX_SELECTED = 50;",
                     "box.disabled = off;",
                     "box.setAttribute('aria-describedby', 'selection-limit')",
                     // Restore after Back/Forward (a page from the back-forward cache: SourcesPage_script_rereads_session_state_...).
                     "var RESTORE_LIMIT = 200;",
                     "if (type !== 'back_forward') return null;",
                     "view.search !== window.location.search",
                     "limit = Math.max(PAGE_SIZE, Math.min(RESTORE_LIMIT, view.count));",
                     "if (view) restoreScroll(view.y);",
                     "window.scrollTo(0, y);",
                     // The summary can land after the scroll and move the rows: the position is put right once, if untouched.
                     "restored = summarySettled ? null : { y: y, at: at, inList: at - listTop() };",
                     "correctRestoredScroll();",
                     "window.addEventListener('pagehide', rememberView);",
                     "$list.on('click', '.source-card-title a', rememberView);",
                     "window.addEventListener('pageshow', onPageShow);",
                 })
            Assert.Contains(rule, js, StringComparison.Ordinal);

        // A zero-count category can only stay chosen, not be chosen.
        Assert.Contains("option.disabled = item.count === 0 && item.slug !== state.category;", js, StringComparison.Ordinal);
        Assert.Contains("fmt.category(item.slug) + (item.count === null ? '' : ' (' + fmt.number(item.count) + ')')", js, StringComparison.Ordinal);
    }

    [Fact]
    public void SourcesPage_script_rereads_session_state_after_a_back_forward_cache_restore_and_requests_nothing()
    {
        var js = Script(SourcesPage_ScriptPath);
        var handler = SourcesPage_WithoutComments(SourcesPage_Between(js, "function onPageShow(e)", "function keepFocusClear("));

        // Only a persisted pageshow does anything: the ordinary one follows the first load, which read everything.
        Assert.Matches(@"^function onPageShow\(e\) \{\s*if \(!e\.persisted\) return;", handler);

        // Another Sources page of the tab may have changed the selection and the return address: both are refreshed
        // before the bar, the boxes and the builder link are drawn from them.
        var read = handler.IndexOf("selection = parseSelection(readStore(SELECTION_KEY));", StringComparison.Ordinal);
        var remember = handler.IndexOf("ui.sourcesState.remember();", StringComparison.Ordinal);
        var render = handler.IndexOf("renderSelection();", StringComparison.Ordinal);
        Assert.True(read >= 0, "the stored selection is not read again");
        Assert.True(remember > read, "the return address is not written again");
        Assert.True(render > remember, "the selection is drawn before it is refreshed");

        // Rows, scroll position and filters stay as the cache restored them: no request, no address change.
        foreach (var call in new[] { "load(", "fromUrl(", "IH.api", "syncUrl(", "ui.setParams(", "scrollTo(", "showSkeleton(" })
            Assert.DoesNotContain(call, handler, StringComparison.Ordinal);

        // A selection this page could not store lives in memory only; an empty store must not wipe it.
        Assert.Contains("if (selectionStored) selection = parseSelection(readStore(SELECTION_KEY));", handler, StringComparison.Ordinal);
        Assert.Contains("selectionStored = selection.length ? writeStore(SELECTION_KEY, selection.join(',')) : clearStore(SELECTION_KEY);", js, StringComparison.Ordinal);
        Assert.Contains("selectionStored = true,", js, StringComparison.Ordinal);
        Assert.Equal(3, Regex.Matches(SourcesPage_WithoutComments(js), @"\bselectionStored\b").Count);

        // The handler is the only pageshow listener, and the first load still reads the selection once.
        Assert.Single(Regex.Matches(js, @"addEventListener\('pageshow'"));
        Assert.Equal(2, Regex.Matches(js, @"parseSelection\(readStore\(SELECTION_KEY\)\)").Count);
    }

    /// <summary>
    /// Criterion 24: the selection bar never covers the control in use. It appears (and grows) at the bottom edge of
    /// the window as a result of ticking a box, which may be the box in the lowest line of the window: focus does not
    /// move then, so the focusin handler alone left the box and its new state under the bar.
    /// </summary>
    [Fact]
    public void SourcesPage_script_moves_the_ticked_box_clear_of_the_bar_that_appears_over_it()
    {
        var js = Script(SourcesPage_ScriptPath);
        var pick = SourcesPage_WithoutComments(SourcesPage_Between(js, "function onPick(box)", "function clearSelection("));
        var render = pick.IndexOf("renderSelection();", StringComparison.Ordinal);
        var clear = pick.IndexOf("clearOfBar(box);", StringComparison.Ordinal);
        Assert.True(render >= 0 && clear > render, "the box is moved clear after the bar is drawn");

        // One measurement for the box that was ticked, for a control that takes focus and for a bar that grows.
        var helper = SourcesPage_WithoutComments(SourcesPage_Between(js, "function clearOfBar(target)", "function watchBar("));
        Assert.Contains("if (bar.hidden || !target || target.nodeType !== 1 || bar.contains(target)) return;", helper, StringComparison.Ordinal);
        Assert.Contains("if (r.bottom > b.top && r.top < b.bottom) window.scrollBy(0, Math.ceil(r.bottom - b.top) + 8);", helper, StringComparison.Ordinal);
        // A box is measured with its label: the 44 px hit area that carries the word "Select".
        Assert.Contains("target.matches('input.src-select') && target.parentNode && target.parentNode.nodeType === 1 ? target.parentNode : target;", helper, StringComparison.Ordinal);
        Assert.Single(Regex.Matches(js, @"window\.scrollBy\("));
        Assert.Contains("if (target && target.nodeType === 1 && target.matches('a, button, input, select, summary')) clearOfBar(target);", js, StringComparison.Ordinal);
        Assert.Contains("new window.ResizeObserver(function () { keepFocusClear({ target: document.activeElement }); })", js, StringComparison.Ordinal);
        Assert.Contains("if (typeof window.ResizeObserver !== 'function') return;", js, StringComparison.Ordinal);

        // The bar is the last thing in the page: when it first appears the announcement says where its link is.
        Assert.Contains("(had === 0 ? ' Open in builder follows the list.' : '')", pick, StringComparison.Ordinal);
    }

    [Fact]
    public void SourcesPage_stylesheet_never_positions_the_selection_bar_itself()
    {
        var css = SourcesPage_WithoutComments(Asset(SourcesPage_StylesPath));

        // The shared .sticky-actions rule decides where the bar sits (fixed above the bottom navigation below 992 px,
        // stuck to the bottom edge of the window from 992 px) and lifts the toasts clear of it at both widths. A bar
        // positioned here as well would disagree with that room.
        Assert.DoesNotMatch(@"position\s*:\s*(sticky|fixed|absolute)", css);
        Assert.Equal(["relative"], Regex.Matches(css, @"position\s*:\s*([a-z-]+)").Select(m => m.Groups[1].Value));
        foreach (Match rule in Regex.Matches(css, @"\.src-bar[\w-]*\s*\{(?<b>[^}]*)\}"))
            Assert.DoesNotMatch(@"(?<![\w-])(position|z-index|top|right|bottom|left|inset[\w-]*)\s*:", rule.Groups["b"].Value);
        Assert.Equal(1, Regex.Matches(css, @"z-index\s*:").Count); // the row actions, above the stretched link

        // The bar is the shared component in the markup, and the script only toggles the shared body class.
        Assert.Contains("class=\"sticky-actions src-bar\"", SourcesPage_Tag(Page("sources"), "selection-bar"), StringComparison.Ordinal);
    }

    [Fact]
    public void SourcesPage_row_link_keeps_a_focus_indicator_in_forced_colours_mode()
    {
        var css = SourcesPage_WithoutComments(Asset(SourcesPage_StylesPath));

        // Normally the ring is a box-shadow on the link's stretched area, and the row's own focus-within ring is off.
        Assert.Contains(".src-link:focus-visible::after { border-radius: var(--ih-radius); box-shadow: var(--ih-focus); }", css, StringComparison.Ordinal);

        // Forced colours drop box-shadow, and the title's line clamp cuts off the link's own outline: the stretched
        // area, which is positioned against the row, carries an outline inside the row's edge.
        var forced = Regex.Match(css, @"@media \(forced-colors: active\) \{\s*\.src-link:focus-visible::after \{(?<b>[^}]*)\}\s*\}");
        Assert.True(forced.Success, "no forced-colours focus rule for the row link");
        Assert.Contains("outline: 2px solid var(--ih-focus-color);", forced.Groups["b"].Value, StringComparison.Ordinal);
        Assert.Contains("outline-offset: -2px;", forced.Groups["b"].Value, StringComparison.Ordinal);

        // The link is the stretched one the rule targets, inside the clamped title.
        var js = Script(SourcesPage_ScriptPath);
        Assert.Contains("el('h2', { cls: 'source-card-title clamp-2 src-title' }", js, StringComparison.Ordinal);
        Assert.Contains("cls: 'stretched-link src-link'", js, StringComparison.Ordinal);
    }

    [Fact]
    public void SourcesPage_stylesheet_uses_tokens_and_its_own_prefix_only()
    {
        var css = SourcesPage_WithoutComments(Asset(SourcesPage_StylesPath));

        // No colour literals: every colour is a design token.
        Assert.DoesNotMatch(@"#[0-9a-fA-F]{3,8}\b", css);
        Assert.DoesNotMatch(@"(?i)\b(rgba?|hsla?|hwb|lab|lch|oklab|oklch)\(", css);
        Assert.DoesNotMatch(@"(?i):\s*[^;{}]*\b(white|black|red|green|blue|gray|grey|silver|orange|yellow|purple|transparent)\b", css);
        foreach (Match variable in Regex.Matches(css, @"var\(\s*(--[\w-]+)"))
            Assert.StartsWith("--ih-", variable.Groups[1].Value, StringComparison.Ordinal);
        Assert.DoesNotMatch(@"(?<![\w(])--[\w-]+\s*:", css); // defines no custom property of its own

        // Forbidden constructs.
        Assert.DoesNotMatch(@"outline\s*:\s*(none|0)\b", css);
        Assert.DoesNotContain("@import", css, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("1400px", css, StringComparison.Ordinal);
        Assert.DoesNotContain("url(", css, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("!important", css, StringComparison.Ordinal);

        // Every rule hangs off a src- class and names no class of another owner.
        var selectors = Regex.Matches(css, @"(?<s>[^{}]+)\{").Select(m => m.Groups["s"].Value.Trim()).Where(s => !s.StartsWith('@')).ToList();
        Assert.NotEmpty(selectors);
        foreach (var selector in selectors.SelectMany(s => s.Split(',')).Select(s => s.Trim()))
        {
            var classes = Regex.Matches(selector, @"\.(-?[_a-zA-Z][\w-]*)").Select(m => m.Groups[1].Value).ToList();
            Assert.True(classes.Count > 0, $"\"{selector}\" is not anchored on a class");
            Assert.All(classes, c => Assert.StartsWith("src-", c, StringComparison.Ordinal));
            Assert.DoesNotContain("#", selector, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void SourcesPage_stylesheet_lays_out_the_list_and_tap_targets_as_specified()
    {
        var css = SourcesPage_WithoutComments(Asset(SourcesPage_StylesPath));
        string Rule(string selector, string media = "")
        {
            var scope = css;
            if (media.Length > 0)
            {
                var at = css.IndexOf("@media " + media + " {", StringComparison.Ordinal);
                Assert.True(at >= 0, media + " not found");
                scope = css[at..];
            }

            var m = Regex.Match(scope, @"(?m)^\s*" + Regex.Escape(selector) + @"\s*\{(?<b>[^}]*)\}");
            Assert.True(m.Success, selector + " not found");
            return m.Groups["b"].Value;
        }

        // One column with 8 px gaps, two columns from 768 px, three from 1440 px; tracks may shrink below their content.
        Assert.Contains("grid-template-columns: minmax(0, 1fr);", Rule(".src-list"), StringComparison.Ordinal);
        Assert.Contains("gap: 8px;", Rule(".src-list"), StringComparison.Ordinal);
        Assert.Contains("@media (min-width: 768px) { .src-list { grid-template-columns: repeat(2, minmax(0, 1fr));", css, StringComparison.Ordinal);
        Assert.Contains("@media (min-width: 1440px) { .src-list { grid-template-columns: repeat(3, minmax(0, 1fr)); } }", css, StringComparison.Ordinal);

        // A compact row: its own padding, and long unbroken names wrap instead of widening the page.
        Assert.Contains("padding: 8px 12px;", Rule(".src-row"), StringComparison.Ordinal);
        Assert.Contains("min-width: 0;", Rule(".src-row"), StringComparison.Ordinal);
        Assert.Contains("overflow-wrap: anywhere;", Rule(".src-title"), StringComparison.Ordinal);
        Assert.Contains("min-width: 0;", Rule(".src-head-text"), StringComparison.Ordinal);
        // The skeleton has the same box as a row.
        Assert.Contains("padding: 8px 12px;", Rule(".src-skeleton"), StringComparison.Ordinal);

        // The actions sit above the stretched link; buttons are at least 40 px high and 8 px apart; the checkbox has a 44 px hit area.
        var actions = Rule(".src-actions");
        Assert.Contains("position: relative; z-index: 2;", actions, StringComparison.Ordinal);
        Assert.Contains("flex-wrap: wrap;", actions, StringComparison.Ordinal);
        // 8 px in both directions: at 320 px with a long installer name the actions wrap, and with no gap between the
        // lines the 44 px hit area of "Select" reached into the Add link below it.
        Assert.Contains(" gap: 8px;", actions, StringComparison.Ordinal);
        Assert.DoesNotContain("gap: 0", actions, StringComparison.Ordinal);
        // The whole row is the link: a tap on a status or review badge goes through to it (shared badges lie above a
        // stretched link and would swallow the tap in the middle of the row). The property is inherited by the badges.
        Assert.Contains("pointer-events: none;", Rule(".src-badges"), StringComparison.Ordinal);
        Assert.Contains("min-height: 40px;", Rule(".src-actions a, .src-actions button, .src-list button"), StringComparison.Ordinal);
        Assert.Contains("min-width: 44px; min-height: 44px;", Rule(".src-pick"), StringComparison.Ordinal);
        Assert.Contains("min-height: 44px;", Rule(".src-btn"), StringComparison.Ordinal);
        Assert.Contains("min-height: 44px;", Rule(".src-toggle"), StringComparison.Ordinal);
        Assert.Contains("min-height: 44px;", Rule(".src-sort select"), StringComparison.Ordinal);

        // Description and host appear from 576 px, on one line each.
        Assert.Contains("display: none;", Rule(".src-desc"), StringComparison.Ordinal);
        Assert.Contains("display: none;", Rule(".src-host"), StringComparison.Ordinal);
        var wide = Rule(".src-host, .src-desc", "(min-width: 576px)");
        Assert.Contains("display: block;", wide, StringComparison.Ordinal);
        Assert.Contains("white-space: nowrap;", wide, StringComparison.Ordinal);
        Assert.Contains("text-overflow: ellipsis;", wide, StringComparison.Ordinal);
    }
}
