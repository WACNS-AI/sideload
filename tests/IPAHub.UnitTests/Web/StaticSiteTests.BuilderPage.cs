using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace IPAHub.UnitTests.Web;

/// <summary>
/// Static checks of the repository builder (/builder): the hooks the end-to-end tests are written against, feed URLs
/// and page state built only through the shared helpers (<c>ui.feeds</c>, <c>ui.installers</c>), history that is
/// replaced and never pushed, the texts of the entry count and the in-page preview, and the rules for the page's own
/// stylesheet (css/pages/builder.css). The page cannot run before the shared script of the same release is merged, so
/// its behaviour is checked end to end after the merge. Two parts of the script need nothing of that release and are
/// run for real under Node (<see cref="BuilderPage_Behaviour"/>): when the entry count sends a request, and how a value
/// of the page URL is put into a select.
/// </summary>
public sealed partial class StaticSiteTests
{
    private static string BuilderPage_Html() => Page("builder");

    private static string BuilderPage_Js() => Script("js/pages/builder.js");

    private static string BuilderPage_Css() => Asset("css/pages/builder.css");

    /// <summary>The opening tag of the element with this id; the id must occur exactly once in the page.</summary>
    private static string BuilderPage_Tag(string html, string id)
    {
        var matches = Regex.Matches(html, @"<(?<tag>[a-z][a-z0-9]*)\b[^>]*\sid=""" + Regex.Escape(id) + @"""[^>]*>");
        Assert.True(matches.Count == 1, $"builder.html: expected one element with id \"{id}\", found {matches.Count}");
        return matches[0].Value;
    }

    private static string BuilderPage_TagName(string html, string id) =>
        Regex.Match(BuilderPage_Tag(html, id), @"^<([a-z][a-z0-9]*)").Groups[1].Value;

    /// <summary>The script without its comments, so a rule about code is not satisfied or broken by prose.</summary>
    private static string BuilderPage_Code()
    {
        var js = Regex.Replace(BuilderPage_Js(), @"/\*.*?\*/", "", RegexOptions.Singleline);
        return Regex.Replace(js, @"(?m)(^|\s)//.*$", "$1");
    }

    /// <summary>Body of a named function of the page script: from its declaration to the next top-level declaration.</summary>
    private static string BuilderPage_Function(string js, string name)
    {
        var start = js.IndexOf("function " + name + "(", StringComparison.Ordinal);
        Assert.True(start >= 0, $"builder.js: function {name} not found");
        var next = Regex.Match(js[(start + 1)..], @"\n  (?:function |/\*|\$\(function)");
        return next.Success ? js.Substring(start, next.Index + 1) : js[start..];
    }

    [Theory]
    [InlineData("builder-form", "form")]
    [InlineData("b-installer", "select")]
    [InlineData("category-options", "div")]
    [InlineData("source-options", "div")]
    [InlineData("source-filter", "input")]
    [InlineData("clear-sources", "button")]
    [InlineData("source-count", "span")]
    [InlineData("b-limit", "input")]
    [InlineData("b-updated", "select")]
    [InlineData("b-score", "select")]
    [InlineData("b-sort", "select")]
    [InlineData("b-verified", "input")]
    [InlineData("custom-url-slot", "div")]
    [InlineData("custom-url-error", "p")]
    [InlineData("custom-add", "div")]
    [InlineData("custom-open", "a")]
    [InlineData("repositories", "div")]
    [InlineData("builder-note", "div")]
    [InlineData("selection-summary", "div")]
    [InlineData("custom-count", "p")]
    [InlineData("custom-preview-btn", "button")]
    [InlineData("custom-preview", "section")]
    [InlineData("custom-preview-json", "pre")]
    [InlineData("reset-builder", "button")]
    [InlineData("builder-bar", "div")]
    [InlineData("bar-add", "div")]
    [InlineData("bar-copy", "button")]
    [InlineData("bar-preview", "button")]
    public void BuilderPage_has_every_contract_hook_once(string id, string tag) =>
        Assert.Equal(tag, BuilderPage_TagName(BuilderPage_Html(), id));

    [Fact]
    public void BuilderPage_buttons_never_submit_the_form()
    {
        var html = BuilderPage_Html();
        foreach (var id in new[] { "clear-sources", "reset-builder", "custom-preview-btn", "bar-copy", "bar-preview" })
            Assert.Contains(@"type=""button""", BuilderPage_Tag(html, id), StringComparison.Ordinal);
        Assert.Contains("Reset all", html, StringComparison.Ordinal);
    }

    [Fact]
    public void BuilderPage_output_names_what_it_does_and_keeps_the_untested_note()
    {
        var html = BuilderPage_Html();
        Assert.Contains("Not yet tested on real devices", html, StringComparison.Ordinal);
        Assert.Contains("adds a feed to your installer. It does not install an app.", html, StringComparison.Ordinal);
        Assert.Contains("Publisher verified only (provenance, not a security check)", html, StringComparison.Ordinal);

        var open = BuilderPage_Tag(html, "custom-open");
        Assert.Contains(@"target=""_blank""", open, StringComparison.Ordinal);
        Assert.Contains(@"rel=""noopener noreferrer nofollow""", open, StringComparison.Ordinal);
        Assert.Contains(@"href=""/custom/altstore.json""", open, StringComparison.Ordinal);
        Assert.Matches(@"id=""custom-open""[^>]*>Open full JSON<span class=""visually-hidden""> \(opens in a new tab\)</span></a>", html);
        Assert.Matches(@"id=""custom-preview-btn""[^>]*>Preview</button>", html);

        // The Add links are created by the script (ui.feeds.addLink): the markup holds empty slots, never a deep link.
        Assert.Matches(@"<div id=""custom-add""[^>]*></div>", html);
        Assert.Matches(@"<div id=""bar-add""[^>]*></div>", html);
        Assert.DoesNotMatch(@"href=""[a-z]+://source", html);
    }

    [Fact]
    public void BuilderPage_status_regions_fieldsets_and_preview_are_accessible()
    {
        var html = BuilderPage_Html();
        Assert.Contains(@"role=""status""", BuilderPage_Tag(html, "builder-note"), StringComparison.Ordinal);
        Assert.Contains(@"role=""status""", BuilderPage_Tag(html, "custom-count"), StringComparison.Ordinal);

        // The summary sentence is the status region; the removable chips sit next to it, outside the live region, so
        // removing one does not read every remaining "Remove ..." button again.
        var summary = Regex.Match(html, @"<div id=""selection-summary""[^>]*>(?<body>.*?)\n            </div>", RegexOptions.Singleline);
        Assert.True(summary.Success, "#selection-summary not found");
        var sentence = BuilderPage_Tag(html, "selection-text");
        Assert.Contains(sentence, summary.Groups["body"].Value, StringComparison.Ordinal);
        Assert.Contains(@"role=""status""", sentence, StringComparison.Ordinal);
        Assert.Contains(@"tabindex=""-1""", sentence, StringComparison.Ordinal);
        var chips = BuilderPage_Tag(html, "selection-chips");
        Assert.Contains(chips, summary.Groups["body"].Value, StringComparison.Ordinal);
        Assert.Contains("chip-row", chips, StringComparison.Ordinal);
        Assert.DoesNotContain("role=", chips, StringComparison.Ordinal);

        // Categories and sources stay grouped and named.
        Assert.Equal(2, Regex.Count(html, @"<fieldset\b"));
        Assert.Matches(@"<legend[^>]*>Categories</legend>", html);
        Assert.Matches(@"<legend[^>]*>Sources ", html);

        // The preview is hidden until used, labelled by its heading (which takes focus when it opens), and the JSON
        // excerpt scrolls on its own, so it is focusable and named.
        var preview = BuilderPage_Tag(html, "custom-preview");
        Assert.Contains("d-none", preview, StringComparison.Ordinal);
        Assert.Contains(@"aria-labelledby=""custom-preview-title""", preview, StringComparison.Ordinal);
        Assert.Contains(@"tabindex=""-1""", BuilderPage_Tag(html, "custom-preview-title"), StringComparison.Ordinal);
        var pre = BuilderPage_Tag(html, "custom-preview-json");
        Assert.Contains(@"tabindex=""0""", pre, StringComparison.Ordinal);
        Assert.Contains(@"role=""region""", pre, StringComparison.Ordinal);
        Assert.Matches(@"aria-label=""[^""]+""", pre);
        Assert.Contains("Excerpt truncated", html, StringComparison.Ordinal);

        // The bar is a named group of the shared sticky kind, shown below 992 px only. The count is said once, in the
        // output panel's status region: the bar holds no copy of it and no live region.
        var bar = BuilderPage_Tag(html, "builder-bar");
        Assert.Contains("sticky-actions", bar, StringComparison.Ordinal);
        Assert.Contains("d-lg-none", bar, StringComparison.Ordinal);
        Assert.Contains(@"role=""group""", bar, StringComparison.Ordinal);
        Assert.Matches(@"aria-label=""[^""]+""", bar);
        var inBar = BuilderPage_BarMarkup(html);
        Assert.DoesNotContain(@"role=""status""", inBar, StringComparison.Ordinal);
        Assert.DoesNotContain("aria-live", inBar, StringComparison.Ordinal);
    }

    [Fact]
    public void BuilderPage_links_its_stylesheet_after_the_site_stylesheet()
    {
        var html = BuilderPage_Html();
        var site = html.IndexOf(@"<link rel=""stylesheet"" href=""/css/site.css"">", StringComparison.Ordinal);
        var page = html.IndexOf(@"<link rel=""stylesheet"" href=""/css/pages/builder.css"">", StringComparison.Ordinal);
        Assert.True(site >= 0 && page > site, "builder.css must be linked after site.css");
        Assert.Contains(@"class=""container-xxl bld-page""", html, StringComparison.Ordinal);
    }

    [Fact]
    public void BuilderPage_builds_feed_urls_only_through_the_shared_helpers()
    {
        var js = BuilderPage_Js();
        foreach (var call in new[]
                 {
                     "ui.feeds.url(", "ui.feeds.fromParams(", "ui.feeds.toParams(", "ui.feeds.info(", "ui.feeds.preview(", "ui.feeds.addLink(",
                     "ui.feeds.normalize(", "ui.feeds.isFiltered(", "ui.installers.preferred(", "ui.installers.remember(", "ui.installers.label(",
                 })
            Assert.Contains(call, js, StringComparison.Ordinal);

        Assert.Contains("return ui.feeds.url(form.elements.installer.value, filtersOf(limit, sources));", js, StringComparison.Ordinal);
        Assert.Contains("ui.feeds.addLink(installer, url, { cls: 'btn btn-primary bld-btn', scope: SCOPE })", js, StringComparison.Ordinal);
        Assert.Contains("var SCOPE = 'your filtered selection';", js, StringComparison.Ordinal);

        // The feed address is no longer assembled here: no path literal, no query string, no deep-link scheme.
        var code = BuilderPage_Code();
        Assert.DoesNotContain("'/custom/'", code, StringComparison.Ordinal);
        Assert.DoesNotContain("/custom/", code, StringComparison.Ordinal);
        Assert.DoesNotContain("URLSearchParams", js, StringComparison.Ordinal);
        Assert.DoesNotContain("://source", js, StringComparison.Ordinal);
        Assert.DoesNotContain("repositoryAddLink", js, StringComparison.Ordinal);
        Assert.DoesNotContain("window.fetch", code, StringComparison.Ordinal);
        Assert.DoesNotContain("localStorage", js, StringComparison.Ordinal);
        Assert.DoesNotContain("sessionStorage", js, StringComparison.Ordinal);
    }

    [Fact]
    public void BuilderPage_keeps_its_state_in_the_url_by_replacing_never_pushing()
    {
        var js = BuilderPage_Js();
        Assert.Contains("ui.feeds.fromParams(ui.params())", js, StringComparison.Ordinal);
        Assert.Contains("var values = ui.feeds.toParams(form.elements.installer.value, state.filters);", js, StringComparison.Ordinal);
        Assert.Contains("ui.setParams(values, false);", js, StringComparison.Ordinal);
        Assert.Contains("window.addEventListener('popstate', restore);", js, StringComparison.Ordinal);

        // Every write to the page URL replaces the entry.
        var writes = Regex.Matches(js, @"ui\.setParams\((?<args>[^;]*)\);");
        Assert.NotEmpty(writes);
        foreach (Match w in writes) Assert.EndsWith(", false", w.Groups["args"].Value, StringComparison.Ordinal);
        Assert.DoesNotContain("pushState", js, StringComparison.Ordinal);
        Assert.DoesNotContain("replaceState", js, StringComparison.Ordinal);
        Assert.DoesNotContain("location.href", js, StringComparison.Ordinal);

        // An invalid form is not written: the URL keeps the last valid state.
        var sync = BuilderPage_Function(js, "syncUrl");
        var guard = sync.IndexOf("if (!state.ok) return;", StringComparison.Ordinal);
        Assert.True(guard >= 0 && guard < sync.IndexOf("ui.setParams(", StringComparison.Ordinal));
        // Nothing is written on load unless the link carried something that had to be dropped.
        Assert.Contains("if (noteText()) syncUrl(state);", BuilderPage_Function(js, "applyLists"), StringComparison.Ordinal);
    }

    /// <summary>
    /// /builder?sources=3,12 must offer the feed of sources 3 and 12 from the first paint, also while (or if) the source
    /// list cannot be loaded: a wider feed than the link describes is never offered. The selection of the URL therefore
    /// counts as selected until its list arrives and turns it into checkboxes.
    /// </summary>
    [Fact]
    public void BuilderPage_a_selection_from_the_url_counts_before_its_list_has_loaded()
    {
        var js = BuilderPage_Js();
        var selected = BuilderPage_Function(js, "selectedValues");
        var waiting = selected.IndexOf("if (Array.isArray(pending[name])) return pending[name].slice();", StringComparison.Ordinal);
        Assert.True(waiting >= 0 && waiting < selected.IndexOf(":checked", StringComparison.Ordinal));
        Assert.Contains("pending = { categories: filters.categories.slice(), sources: filters.sources.map(String) };", js, StringComparison.Ordinal);

        // The filters of the feed, the 50 cap and the page URL all read the selection through that one function.
        Assert.Contains("categories: selectedValues('categories'),", BuilderPage_Function(js, "filtersOf"), StringComparison.Ordinal);
        Assert.Contains("var sources = selectedValues('sources');", BuilderPage_Function(js, "update"), StringComparison.Ordinal);
        // Chips, Clear and Reset change it wherever it lives.
        var deselect = BuilderPage_Function(js, "deselect");
        Assert.Contains("if (Array.isArray(pending[name]))", deselect, StringComparison.Ordinal);
        foreach (var call in new[] { "deselect(kind, value);", "deselect('sources');", "deselect('categories');" })
            Assert.Contains(call, js, StringComparison.Ordinal);
        // The list arriving consumes it exactly once.
        var apply = BuilderPage_Function(js, "applyLists");
        Assert.Contains("pending.categories = null;", apply, StringComparison.Ordinal);
        Assert.Contains("pending.sources = null;", apply, StringComparison.Ordinal);
        // The count waits for a loading list (ids may still be dropped) but not for a failed one.
        Assert.Contains("if (repoState === 'loading' || catState === 'loading' || srcState === 'loading') return;", js, StringComparison.Ordinal);
    }

    [Fact]
    public void BuilderPage_names_what_a_link_carried_that_it_could_not_keep()
    {
        var js = BuilderPage_Js();
        Assert.Contains("'1 source in this link is no longer listed and was removed.'", js, StringComparison.Ordinal);
        Assert.Contains("' sources in this link are no longer listed and were removed.'", js, StringComparison.Ordinal);
        Assert.Contains("'Ignored: ' + note.ignored.join(', ')", js, StringComparison.Ordinal);
        Assert.Contains("(read.dropped || []).forEach(ignore);", js, StringComparison.Ordinal);
        // Ids that are not in the loaded list are dropped and counted.
        Assert.Contains("var listed = ids.filter(function (id) { return !!sourcesById[id]; });", js, StringComparison.Ordinal);
        Assert.Contains("note.sources = ids.length - listed.length;", js, StringComparison.Ordinal);
    }

    [Fact]
    public void BuilderPage_offers_the_remembered_installer_and_stores_only_a_user_change()
    {
        var js = BuilderPage_Js();
        // The URL wins; otherwise the remembered installer is preselected.
        Assert.Contains("var installer = read.installer || ui.installers.preferred();", js, StringComparison.Ordinal);
        // Stored in exactly one place: the change event of the field, which setting .value from a script does not fire.
        Assert.Single(Regex.Matches(js, @"ui\.installers\.remember\("));
        Assert.Contains("$(form.elements.installer).on('change', function () { ui.installers.remember(this.value); });", js, StringComparison.Ordinal);
        Assert.DoesNotMatch(@"elements\.installer\)\.trigger\(", js);
        Assert.DoesNotContain("installers.forget(", js, StringComparison.Ordinal);
    }

    [Fact]
    public void BuilderPage_entry_count_texts_and_request_rules_are_present()
    {
        var js = BuilderPage_Js();
        foreach (var text in new[]
                 {
                     "'Checking this feed…'",
                     "'This feed contains '",
                     "' app entries.'",
                     "'This feed is currently empty. Some installers reject an empty feed.'",
                     "'Could not check this feed right now.'",
                     "'No catalog has been published yet.'",
                     "' most recently updated; narrow the filters to see everything.'",
                     "'No filters set. The ready-made '",
                     "' repository below is complete and cached.'",
                 })
            Assert.Contains(text, js, StringComparison.Ordinal);

        var refresh = BuilderPage_Function(js, "refreshCount");
        // No request for an unfiltered feed, before any catalog exists, or for a feed whose count is remembered; the
        // timer of the previous change is cleared and a request for another feed is aborted.
        var timer = refresh.IndexOf("countTimer = window.setTimeout(function () { requestCount(state); }, countDelay(now, quiet || COUNT_DELAY_MS));", StringComparison.Ordinal);
        Assert.True(timer > 0, "refreshCount: the request must be scheduled through countDelay");
        foreach (var guard in new[]
                 {
                     "window.clearTimeout(countTimer);", "if (repoState === 'none')", "if (!ui.feeds.isFiltered(state.filters))",
                     "var known = cachedCount(state.url, now);", "if (countCtrl && countUrl === state.url) return;", "stopCount();",
                     "if (repoState === 'loading' || catState === 'loading' || srcState === 'loading') return;",
                 })
        {
            var at = refresh.IndexOf(guard, StringComparison.Ordinal);
            Assert.True(at >= 0 && at < timer, $"refreshCount: \"{guard}\" must come before the request is scheduled");
        }

        Assert.Contains("if (ctrl) ctrl.abort();", BuilderPage_Function(js, "stopCount"), StringComparison.Ordinal);
        // The request itself is made in one place only, and never straight from a change.
        Assert.Single(Regex.Matches(js, @"ui\.feeds\.info\("));
        Assert.DoesNotContain("ui.feeds.info(", refresh, StringComparison.Ordinal);
        var request = BuilderPage_Function(js, "requestCount");
        Assert.Contains("new AbortController()", request, StringComparison.Ordinal);
        Assert.Contains("ui.feeds.info(state.url, ctrl.signal)", request, StringComparison.Ordinal);
        Assert.Contains("IH.api.isAbort(err)", request, StringComparison.Ordinal);
        Assert.Contains("err.status === 503 && err.title === 'No publication yet'", request, StringComparison.Ordinal);
        Assert.Equal(2, Regex.Count(js, @"requestCount\(state\); \}, countDelay\("));

        // Unknown is not zero: a missing count is never reported as an empty feed.
        var message = BuilderPage_Function(js, "countMessage");
        Assert.True(message.IndexOf("return NOT_CHECKED;", StringComparison.Ordinal) < message.IndexOf("if (n === 0)", StringComparison.Ordinal));
        Assert.Contains("if (n === limit)", message, StringComparison.Ordinal);
    }

    [Fact]
    public void BuilderPage_preview_writes_text_only_and_covers_every_state()
    {
        var js = BuilderPage_Js();
        Assert.Contains("ui.feeds.preview(url, ctrl.signal)", js, StringComparison.Ordinal);
        Assert.Contains("pre.textContent = preview.excerpt;", js, StringComparison.Ordinal);
        Assert.Contains("fmt.bytes(preview.bytes)", js, StringComparison.Ordinal);
        Assert.Contains("'First apps:'", js, StringComparison.Ordinal);
        Assert.Contains("nodes.truncated.classList.toggle('d-none', !preview.truncated);", js, StringComparison.Ordinal);
        Assert.Contains("ui.skeletonLines(nodes.body, 4);", js, StringComparison.Ordinal);

        var error = BuilderPage_Function(js, "previewError");
        foreach (var branch in new[] { "status === 400", "status === 429", "status === 503", "status === 0" })
            Assert.Contains(branch, error, StringComparison.Ordinal);
        Assert.Contains("lines.push(name + ': ' + messages.join(' '));", error, StringComparison.Ordinal); // the server's errors per parameter
        Assert.Contains("'Too many requests'", error, StringComparison.Ordinal);
        Assert.Contains("err.retryAfter", error, StringComparison.Ordinal);
        Assert.Contains("' Retry'", error, StringComparison.Ordinal);
        Assert.Contains("el('li', { text: line })", error, StringComparison.Ordinal);
        // A failed preview disables nothing.
        Assert.DoesNotContain("disabled", error, StringComparison.Ordinal);
        Assert.DoesNotContain("disabled", BuilderPage_Function(js, "loadPreview"), StringComparison.Ordinal);

        // Opening moves focus to the heading; a change of the feed removes a stale preview.
        var open = BuilderPage_Function(js, "openPreview");
        Assert.Contains("nodes.section.classList.remove('d-none');", open, StringComparison.Ordinal);
        Assert.Contains("nodes.heading.focus(", open, StringComparison.Ordinal);
        Assert.Contains("$('#custom-preview-btn, #bar-preview').on('click', openPreview);", js, StringComparison.Ordinal);
        var update = BuilderPage_Function(js, "update");
        Assert.Contains("if (feed !== lastFeed)", update, StringComparison.Ordinal);
        Assert.Contains("hidePreview();", update, StringComparison.Ordinal);
    }

    [Fact]
    public void BuilderPage_invalid_form_disables_add_copy_and_preview_together()
    {
        var js = BuilderPage_Js();
        Assert.Contains("$('#custom-preview-btn, #bar-copy, #bar-preview').prop('disabled', !ok);", js, StringComparison.Ordinal);
        var add = BuilderPage_Function(js, "renderAdd");
        Assert.Contains("var $panel = $('#custom-add').empty();", add, StringComparison.Ordinal);
        Assert.Contains("var $bar = $('#bar-add').empty();", add, StringComparison.Ordinal);
        Assert.Contains("if (!url) return false;", add, StringComparison.Ordinal);
        // One link per slot: a node cannot sit in two places.
        Assert.Equal(2, Regex.Count(add, @"ui\.feeds\.addLink\("));
        // The bar's Copy falls back to the URL field, which is always on the page.
        Assert.Contains("ui.copy(current.url, { input: document.getElementById('custom-url') });", js, StringComparison.Ordinal);
        Assert.Contains("ui.copyField('custom-url', 'Custom repository URL', '')", js, StringComparison.Ordinal);
    }

    [Fact]
    public void BuilderPage_says_why_an_installer_has_no_add_link()
    {
        var fallback = BuilderPage_Function(BuilderPage_Js(), "renderFallback");
        Assert.Contains("'Nothing opened? Copy the URL and add it in ' + label + '.'", fallback, StringComparison.Ordinal);
        Assert.Contains("label + ' has no add link. Copy the URL and add it in ' + label + '.'", fallback, StringComparison.Ordinal);
        Assert.Contains("'/install#install-'", fallback, StringComparison.Ordinal);
    }

    [Fact]
    public void BuilderPage_selection_chips_are_buttons_with_full_names()
    {
        var js = BuilderPage_Js();
        var chip = BuilderPage_Function(js, "chip");
        Assert.Contains("el('button', { cls: 'chip bld-chip', attrs: { type: 'button'", chip, StringComparison.Ordinal);
        Assert.Contains("ui.srOnly('Remove ' + name + ' from the selection')", chip, StringComparison.Ordinal);
        Assert.Contains("var MAX_SOURCE_CHIPS = 6;", js, StringComparison.Ordinal);
        Assert.Contains("'and ' + fmt.number(sources.length - MAX_SOURCE_CHIPS) + ' more'", js, StringComparison.Ordinal);
        // Focus does not fall to the page when the chip that had it is removed.
        Assert.Contains("else document.getElementById('selection-text').focus();", js, StringComparison.Ordinal);
    }

    /// <summary>
    /// Design 3.2: the legend "What do these labels mean?" is on every page that shows the labels. The builder's source
    /// rows carry the fetch-status and publisher-review badges, whose only other explanation is a tooltip.
    /// </summary>
    [Fact]
    public void BuilderPage_explains_the_labels_of_its_source_rows_in_the_shared_legend()
    {
        var html = BuilderPage_Html();
        var slot = BuilderPage_Tag(html, "builder-legend");
        Assert.StartsWith("<div", slot, StringComparison.Ordinal);
        Assert.Contains(@"class=""bld-legend""", slot, StringComparison.Ordinal);
        Assert.Matches(@"<div id=""builder-legend""[^>]*></div>", html);
        // Under the list it explains, inside the Sources group.
        var at = html.IndexOf(slot, StringComparison.Ordinal);
        Assert.True(at > html.IndexOf(@"id=""source-options""", StringComparison.Ordinal), "the legend follows the source list");
        Assert.True(at < html.IndexOf("</fieldset>", html.IndexOf(@"id=""source-options""", StringComparison.Ordinal), StringComparison.Ordinal),
            "the legend is inside the Sources group");
        // The legend element (#label-legend) is built by the shared helper, once.
        Assert.DoesNotContain(@"id=""label-legend""", html, StringComparison.Ordinal);
        var js = BuilderPage_Code();
        Assert.Single(Regex.Matches(js, @"ui\.labelLegend\("));
        Assert.Contains("document.getElementById('builder-legend').appendChild(ui.labelLegend('label-legend'));", js, StringComparison.Ordinal);
        Assert.Matches(@"(?m)^\.bld-legend \{", BuilderPage_Css());
    }

    [Fact]
    public void BuilderPage_source_rows_and_category_labels_never_invent_numbers()
    {
        var js = BuilderPage_Js();
        var row = BuilderPage_Function(js, "sourceRow");
        Assert.Contains("ui.statusBadge(source.status), ui.trustBadge(source.trust)", row, StringComparison.Ordinal);
        Assert.Contains("typeof source.publishedAppCount === 'number'", row, StringComparison.Ordinal);
        Assert.Contains("bld-source-name break-anywhere", row, StringComparison.Ordinal);

        var labels = BuilderPage_Function(js, "renderCategoryLabels");
        Assert.Contains("' · none in selection'", labels, StringComparison.Ordinal);
        Assert.Contains("' · in ' + fmt.number(n) + ' of '", labels, StringComparison.Ordinal);
        Assert.Contains("Array.isArray(s.categories)", labels, StringComparison.Ordinal);
        // Sources are counted; their app counts are never added up (one app can be in several sources).
        Assert.DoesNotMatch(@"\+=\s*\w+\.appCount", js);
        Assert.DoesNotContain("reduce(", labels, StringComparison.Ordinal);

        // Checked rows first when the list is built, and the text filter never hides a checked row.
        Assert.Contains("if (first !== second) return first ? -1 : 1;", BuilderPage_Function(js, "renderSources"), StringComparison.Ordinal);
        Assert.Contains("this.classList.toggle('d-none', !match && !isChecked);", BuilderPage_Function(js, "applySourceFilter"), StringComparison.Ordinal);
        Assert.Contains("this.disabled = atCap && !this.checked;", js, StringComparison.Ordinal);
    }

    [Fact]
    public void BuilderPage_sort_is_part_of_the_feed_the_link_and_the_summary()
    {
        var html = BuilderPage_Html();
        Assert.Contains("aria-describedby=\"b-sort-help\"", BuilderPage_Tag(html, "b-sort"), StringComparison.Ordinal);
        Assert.Contains("The limit always keeps the most recently updated apps; this sets the order they are listed in.", html, StringComparison.Ordinal);

        var js = BuilderPage_Js();
        Assert.Contains("sort: form.elements.sort.value", BuilderPage_Function(js, "filtersOf"), StringComparison.Ordinal);
        Assert.Contains("form.elements.sort.value = filters.sort || '';", BuilderPage_Function(js, "restore"), StringComparison.Ordinal);
        Assert.Contains("f.sort === 'name'", BuilderPage_Function(js, "summaryText"), StringComparison.Ordinal);
    }

    [Fact]
    public void BuilderPage_reset_clears_every_field_except_the_installer()
    {
        var js = BuilderPage_Js();
        var start = js.IndexOf("$('#reset-builder').on('click'", StringComparison.Ordinal);
        Assert.True(start >= 0);
        var handler = js[start..js.IndexOf("$('#selection-chips').on('click'", start, StringComparison.Ordinal)];
        foreach (var line in new[]
                 {
                     "deselect('categories');", "deselect('sources');",
                     "form.elements.limit.value = '';", "form.elements.updatedWithin.value = '';", "form.elements.minScore.value = '';",
                     "form.elements.verified.checked = false;", "form.elements.sort.value = '';", "changed();",
                 })
            Assert.Contains(line, handler, StringComparison.Ordinal);
        Assert.DoesNotContain("elements.installer", handler, StringComparison.Ordinal);
        // An option that only a link brought is removed again, so the lists are back to what the page offers.
        foreach (var name in new[] { "updatedWithin", "minScore" })
        {
            var drop = handler.IndexOf($"dropLinkOptions(form.elements.{name});", StringComparison.Ordinal);
            Assert.True(drop >= 0 && drop < handler.IndexOf($"form.elements.{name}.value = '';", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void BuilderPage_groups_ready_made_repositories_and_keeps_one_card_per_item()
    {
        var js = BuilderPage_Js();
        Assert.Contains("var REPO_GROUPS = ['By installer', 'Other editions', 'Data files'];", js, StringComparison.Ordinal);
        var load = BuilderPage_Function(js, "loadRepositories");
        Assert.Contains("el('details', { cls: 'bld-group', attrs: { open: wide } }", load, StringComparison.Ordinal);
        Assert.Contains("window.matchMedia('(min-width: 992px)').matches", load, StringComparison.Ordinal);
        Assert.Contains("groups[repoGroup(repo)].push(repoCard(repo, i));", load, StringComparison.Ordinal);
        Assert.Contains("'No repositories published yet'", load, StringComparison.Ordinal);
        Assert.Contains("ui.errorState($box, err, loadRepositories);", load, StringComparison.Ordinal);
        Assert.Contains("el('article', { cls: 'repo-card bld-repo-card' }", BuilderPage_Function(js, "repoCard"), StringComparison.Ordinal);
        // The grid moved to the groups: #repositories itself is no longer the two-column list.
        Assert.DoesNotContain("repo-list", BuilderPage_Tag(BuilderPage_Html(), "repositories"), StringComparison.Ordinal);
    }

    [Fact]
    public void BuilderPage_stylesheet_follows_the_page_stylesheet_rules()
    {
        var raw = BuilderPage_Css();
        Assert.StartsWith("/*", raw.TrimStart(), StringComparison.Ordinal);
        var css = Regex.Replace(raw, @"/\*.*?\*/", "", RegexOptions.Singleline);

        Assert.DoesNotContain("@import", css, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("1400px", css, StringComparison.Ordinal);
        Assert.DoesNotContain("url(", css, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("!important", css, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotMatch(@"outline\s*:\s*(none|0)\b", css);
        // Colours and sizes of the design system come from the tokens: no other custom property, no literal colour.
        Assert.DoesNotMatch(@"var\(\s*--(?!ih-)", css);
        Assert.DoesNotMatch(@"--[a-z0-9-]+\s*:", css); // the page defines no custom properties of its own
        Assert.DoesNotMatch(@"#[0-9a-fA-F]{3,8}\b", css);
        Assert.DoesNotMatch(@"\b(rgb|rgba|hsl|hsla)\(", css);
        Assert.Matches(@"var\(--ih-[a-z0-9-]+\)", css);

        // Every selector is anchored on a class of this page, and names no class of anything else: a shared component
        // (.btn, .chip, .repo-card, .form-control ...) is never restyled from here, not even under a bld- ancestor.
        var selectors = Regex.Matches(css, @"(?<sel>[^{}]+)\{[^{}]*\}").Select(m => m.Groups["sel"].Value.Trim()).ToList();
        Assert.True(selectors.Count > 20, "builder.css: rules not found");
        var classes = 0;
        foreach (var selector in selectors)
        {
            Assert.False(selector.StartsWith('@'), $"builder.css: unexpected at-rule body \"{selector}\"");
            foreach (var part in selector.Split(','))
            {
                var one = part.Trim();
                Assert.True(one.Contains(".bld-", StringComparison.Ordinal), $"builder.css: selector \"{one}\" has no bld- class");
                foreach (Match cls in Regex.Matches(one, @"\.(?<name>-?[A-Za-z_][\w-]*)"))
                {
                    classes++;
                    Assert.True(cls.Groups["name"].Value.StartsWith("bld-", StringComparison.Ordinal),
                        $"builder.css: selector \"{one}\" names .{cls.Groups["name"].Value}, which is not a class of this page");
                }

                Assert.DoesNotContain("#", one, StringComparison.Ordinal); // no id selectors either
            }
        }

        Assert.True(classes > 20);
    }

    [Fact]
    public void BuilderPage_stylesheet_carries_the_mobile_rules()
    {
        var css = BuilderPage_Css();
        // Option boxes take at least half the screen below 576 px.
        Assert.Matches(@"@media \(max-width: 575\.98px\) \{[^}]*\.bld-options \{[^}]*min-height: 50vh;", css);
        // Action buttons are at least 40 px high, in the page and in the bar.
        Assert.Matches(@"\.bld-btn \{[^}]*min-height: 40px;", css);
        Assert.Matches(@"\.bld-page button:not\(\.bld-chip\) \{ min-height: 40px; \}", css);
        Assert.Matches(@"\.bld-page input\[readonly\] \{[^}]*min-height: 40px;", css);
        // Every button and button-like link the page itself creates carries the class (the bar's three included).
        var markup = BuilderPage_Html();
        foreach (var id in new[] { "clear-sources", "reset-builder", "custom-preview-btn", "custom-open", "bar-copy", "bar-preview" })
            Assert.Contains("bld-btn", BuilderPage_Tag(markup, id), StringComparison.Ordinal);
        foreach (Match made in Regex.Matches(BuilderPage_Js(), @"cls: '(?<cls>btn [^']*)'"))
            Assert.Contains("bld-btn", made.Groups["cls"].Value, StringComparison.Ordinal);
        // Checkboxes are 24 px targets; rows, chips and the bar's buttons wrap.
        Assert.Matches(@"\.bld-check \{[^}]*width: 1\.5rem; height: 1\.5rem;", css);
        Assert.Matches(@"\.bld-source-meta \{[^}]*flex-wrap: wrap;", css);
        Assert.Matches(@"\.bld-chip \{[^}]*overflow-wrap: anywhere;", css);
        // The JSON excerpt wraps, never widens the page and scrolls on its own.
        var json = Regex.Match(css, @"\.bld-json \{(?<body>[^}]*)\}").Groups["body"].Value;
        foreach (var rule in new[] { "white-space: pre-wrap;", "overflow-wrap: anywhere;", "max-height: 50vh;", "overflow: auto;", "max-width: 100%;" })
            Assert.Contains(rule, json, StringComparison.Ordinal);

        // Every bld- class the stylesheet styles is used by the page or its script, and the other way round for the
        // classes that carry layout.
        var used = BuilderPage_Html() + BuilderPage_Js();
        foreach (var name in Regex.Matches(css, @"\.(bld-[a-z0-9-]+)").Select(m => m.Groups[1].Value).Distinct())
            Assert.True(used.Contains(name, StringComparison.Ordinal), $"builder.css styles .{name}, which nothing uses");
    }

    [Fact]
    public void BuilderPage_toggles_the_sticky_bar_class_with_the_viewport()
    {
        var js = BuilderPage_Js();
        var watch = BuilderPage_Function(js, "watchBar");
        Assert.Contains("window.matchMedia('(max-width: 991.98px)')", watch, StringComparison.Ordinal);
        Assert.Contains("document.body.classList.toggle('has-sticky-actions'", watch, StringComparison.Ordinal);
        // The class is set by the script only, so a page without the bar's script never reserves the space.
        Assert.DoesNotContain("has-sticky-actions", BuilderPage_Html(), StringComparison.Ordinal);
    }

    /* ---------- the sticky bar: one row inside the room the shared bar keeps free ---------- */

    /// <summary>Everything inside <c>#builder-bar</c>.</summary>
    private static string BuilderPage_BarMarkup(string html)
    {
        var bar = Regex.Match(html, @"<div id=""builder-bar""[^>]*>(?<body>.*?)\n      </div>", RegexOptions.Singleline);
        Assert.True(bar.Success, "builder.html: #builder-bar not found");
        return bar.Groups["body"].Value;
    }

    private static string BuilderPage_CssCode() => Regex.Replace(BuilderPage_Css(), @"/\*.*?\*/", "", RegexOptions.Singleline);

    /// <summary>
    /// has-sticky-actions keeps one bar height free (64 px: room at the end of the page, the scroll padding for focused
    /// controls, and the lift of the toasts). A bar with a text row above its buttons was 96 to 112 px high, so focused
    /// controls and toasts ended up behind it. The bar is therefore one row of three actions and nothing else, and the
    /// page reserves no room of its own for a taller one.
    /// </summary>
    [Fact]
    public void BuilderPage_bar_is_one_row_of_three_actions()
    {
        var html = BuilderPage_Html();
        var inBar = BuilderPage_BarMarkup(html);
        var children = Regex.Matches(inBar, @"\n        <(?<tag>[a-z][a-z0-9]*)\b[^>]*?\sid=""(?<id>[^""]+)""")
            .Select(m => m.Groups["tag"].Value + "#" + m.Groups["id"].Value).ToArray();
        Assert.Equal(new[] { "div#bar-add", "button#bar-copy", "button#bar-preview" }, children);
        Assert.Equal(3, Regex.Count(inBar, @"\n        <[a-z]")); // no further child, with or without an id
        Assert.DoesNotContain("<p", inBar, StringComparison.Ordinal);
        Assert.DoesNotContain("<br", inBar, StringComparison.Ordinal);

        // The text row is gone from the page, the script and the stylesheet.
        var css = BuilderPage_CssCode();
        foreach (var gone in new[] { "bar-count", "bar-installer", "bld-bar-text", "bld-bar-actions" })
        {
            Assert.DoesNotContain(gone, html, StringComparison.Ordinal);
            Assert.DoesNotContain(gone, BuilderPage_Js(), StringComparison.Ordinal);
            Assert.DoesNotContain(gone, css, StringComparison.Ordinal);
        }

        // Nothing wraps to a second row; Copy and Preview stay on one line; a long Add label takes two tight lines
        // inside its own button instead (2 x 1.15 x 14 px + 8 px padding + 2 px border = 42.2 px, under the 47 px a
        // 64 px bar has between its paddings and border).
        var bar = Regex.Match(css, @"(?m)^\.bld-bar \{(?<body>[^}]*)\}").Groups["body"].Value;
        Assert.Contains("display: flex;", bar, StringComparison.Ordinal);
        Assert.Contains("flex-wrap: nowrap;", bar, StringComparison.Ordinal);
        Assert.Matches(@"(?m)^\.bld-bar \.bld-btn \{[^}]*white-space: nowrap;", css);
        var add = Regex.Match(css, @"(?m)^\.bld-bar \.bld-add \.bld-btn \{(?<body>[^}]*)\}").Groups["body"].Value;
        foreach (var rule in new[] { "min-width: 0;", "line-height: 1.15;", "white-space: normal;" })
            Assert.Contains(rule, add, StringComparison.Ordinal);
        Assert.DoesNotMatch(@"\.bld-bar[^{,]*\{[^}]*(display: block|flex-wrap: wrap|min-height|(?<!-)height)", css);

        // The end-of-page padding and the toast position are the shared ones, sized for one row: the page has no
        // rule for <body> and reserves no taller bar.
        Assert.DoesNotContain("9rem", css, StringComparison.Ordinal);
        Assert.DoesNotMatch(@"(?m)^\s*body\b", css);
        Assert.DoesNotContain("body:has", css, StringComparison.Ordinal);
    }

    /// <summary>Selectors of a list, split at the commas outside parentheses.</summary>
    private static List<string> BuilderPage_SplitSelectors(string list)
    {
        var parts = new List<string>();
        var depth = 0;
        var start = 0;
        for (var i = 0; i < list.Length; i++)
        {
            if (list[i] == '(') depth++;
            else if (list[i] == ')') depth--;
            else if (list[i] == ',' && depth == 0)
            {
                parts.Add(list[start..i].Trim());
                start = i + 1;
            }
        }

        parts.Add(list[start..].Trim());
        return parts;
    }

    /// <summary>
    /// Specificity of one selector as (ids, classes + attributes + pseudo-classes, types + pseudo-elements). :has(),
    /// :is() and :not() count as their most specific argument and :where() as nothing (Selectors Level 4).
    /// </summary>
    private static (int Ids, int Classes, int Types) BuilderPage_Specificity(string selector)
    {
        int ids = 0, classes = 0, types = 0;
        var rest = new StringBuilder();
        for (var i = 0; i < selector.Length; i++)
        {
            var function = Regex.Match(selector[i..], @"^:(has|is|not|where)\(");
            if (!function.Success)
            {
                rest.Append(selector[i]);
                continue;
            }

            var open = i + function.Length;
            var end = open;
            for (var depth = 1; end < selector.Length; end++)
            {
                if (selector[end] == '(') depth++;
                else if (selector[end] == ')' && --depth == 0) break;
            }

            if (function.Groups[1].Value != "where")
            {
                var most = BuilderPage_SplitSelectors(selector[open..end]).Select(BuilderPage_Specificity).Max();
                ids += most.Ids;
                classes += most.Classes;
                types += most.Types;
            }

            rest.Append(' ');
            i = end;
        }

        var simple = rest.ToString();
        simple = Regex.Replace(simple, @"\[[^\]]*\]", _ => { classes++; return " "; });
        simple = Regex.Replace(simple, @"#[\w-]+", _ => { ids++; return " "; });
        simple = Regex.Replace(simple, @"\.[\w-]+", _ => { classes++; return " "; });
        simple = Regex.Replace(simple, @"::[\w-]+", _ => { types++; return " "; });
        simple = Regex.Replace(simple, @":[\w-]+(\([^)]*\))?", _ => { classes++; return " "; });
        types += Regex.Count(simple, @"[A-Za-z][\w-]*");
        return (ids, classes, types);
    }

    /// <summary>The style rules of a stylesheet (comments removed) as (selector, declarations), media blocks included.</summary>
    private static List<(string Selector, string Body)> BuilderPage_Rules(string stylesheet)
    {
        var css = Regex.Replace(stylesheet, @"/\*.*?\*/", "", RegexOptions.Singleline);
        return Regex.Matches(css, @"(?<sel>[^{}]+)\{(?<body>[^{}]*)\}")
            .Select(m => (m.Groups["sel"].Value.Trim(), m.Groups["body"].Value)).ToList();
    }

    [Theory]
    [InlineData("html", 0, 0, 1)]
    [InlineData("html:has(.bld-bar)", 0, 1, 1)]               // the rule that lost
    [InlineData("html:has(body.has-sticky-actions)", 0, 1, 2)] // the shared rule it lost to
    [InlineData("html:has(.bld-page .bld-bar)", 0, 2, 1)]
    [InlineData(".bld-page button:not(.bld-chip)", 0, 2, 1)]
    [InlineData(".bld-page input[readonly]", 0, 2, 1)]
    [InlineData("#a .b:hover > c::before", 1, 2, 2)]
    [InlineData(":where(.a, #b) .c", 0, 1, 0)]
    [InlineData(":is(.a, #b) .c", 1, 1, 0)]
    public void BuilderPage_specificity_helper_counts_as_css_does(string selector, int ids, int classes, int types) =>
        Assert.Equal((ids, classes, types), BuilderPage_Specificity(selector));

    /// <summary>
    /// The scroll padding that keeps a focused control above the bar (WCAG 2.4.11) used to be written as
    /// <c>html:has(.bld-bar)</c>, specificity 0,1,1. The shared rule for pages with a sticky bar,
    /// <c>html:has(body.has-sticky-actions)</c>, is 0,1,2 and won, so the page's rule never applied although its text
    /// was there. This test therefore does not look for the text only: the rule must outrank every rule of site.css
    /// that sets the same property, whatever site.css holds when this runs.
    /// </summary>
    [Fact]
    public void BuilderPage_scroll_padding_for_the_bar_outranks_every_shared_rule()
    {
        var own = BuilderPage_Rules(BuilderPage_Css()).Where(r => r.Body.Contains("scroll-padding", StringComparison.Ordinal)).ToList();
        var rule = Assert.Single(own);
        Assert.Equal("html:has(.bld-page .bld-bar)", rule.Selector);
        // Room for the bottom navigation, the safe area, the bar (the shared height when site.css names one, else the
        // 64 px of one row) and 8 px of air. The fallback keeps the declaration valid without the shared property.
        Assert.Equal(
            "scroll-padding-bottom: calc(var(--ih-bottom-nav-h) + env(safe-area-inset-bottom, 0px) + var(--ih-sticky-actions-h, 64px) + 8px);",
            rule.Body.Trim());
        // Only where the bar shows.
        Assert.Matches(@"@media \(max-width: 991\.98px\) \{\s*html:has\(\.bld-page \.bld-bar\) \{", BuilderPage_CssCode());

        var mine = BuilderPage_Specificity(rule.Selector);
        var shared = BuilderPage_Rules(Asset("css/site.css")).Where(r => r.Body.Contains("scroll-padding-bottom", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(shared); // site.css sets it for the bottom navigation at least
        foreach (var other in shared)
        foreach (var selector in BuilderPage_SplitSelectors(other.Selector))
        {
            Assert.True(mine.CompareTo(BuilderPage_Specificity(selector)) > 0,
                $"builder.css: {rule.Selector} {mine} does not outrank site.css \"{selector}\" {BuilderPage_Specificity(selector)}, so its scroll padding is dead");
        }

        // It also outranks the rule the shared stylesheet of this release adds for has-sticky-actions pages.
        Assert.True(mine.CompareTo(BuilderPage_Specificity("html:has(body.has-sticky-actions)")) > 0);
    }

    /* ---------- the entry count and the request budget of /custom/ ---------- */

    /// <summary>Requests a minute the server allows one network for every feed URL together (RateLimiting.cs).</summary>
    private static int BuilderPage_FeedBudgetPerMinute()
    {
        var source = File.ReadAllText(Path.Combine(WebRoot, "..", "Shared", "RateLimiting.cs"));
        var m = Regex.Match(source, @"Window\(o, CustomRepo, (\d+),");
        Assert.True(m.Success, "RateLimiting.cs: the custom-repo window was not found");
        return int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Count, preview, "Open full JSON" and the installer's own download share 30 requests a minute per network. The
    /// count used to send one HEAD per change after 600 ms of quiet, so ticking sources at an ordinary pace used the
    /// whole budget and adding the finished feed failed with 429. The count may use a third of the budget at most.
    /// </summary>
    [Fact]
    public void BuilderPage_entry_count_is_held_to_a_third_of_the_feed_request_budget()
    {
        var js = BuilderPage_Js();
        var budget = BuilderPage_FeedBudgetPerMinute();
        var gap = JsConstant(js, "COUNT_GAP_MS");
        Assert.True(60_000 / gap * 3 <= budget, $"a count every {gap} ms is more than a third of {budget} requests a minute");
        Assert.Equal(600, JsConstant(js, "COUNT_DELAY_MS"));
        // Boxes are ticked in runs: their quiet time is longer than a field's.
        Assert.True(JsConstant(js, "COUNT_LIST_DELAY_MS") >= 1500);
        Assert.Contains("changed(!!e.target && (e.target.name === 'sources' || e.target.name === 'categories'));", js, StringComparison.Ordinal);
        Assert.Contains("var state = update(list ? COUNT_LIST_DELAY_MS : COUNT_DELAY_MS);", BuilderPage_Function(js, "changed"), StringComparison.Ordinal);
        Assert.Contains("refreshCount(quiet);", BuilderPage_Function(js, "update"), StringComparison.Ordinal);

        // The gap is measured from the moment a request is sent (an aborted one was still received by the server) and
        // applies to every request, the re-check after a 429 included.
        var request = BuilderPage_Function(js, "requestCount");
        var sent = request.IndexOf("countSentAt = Date.now();", StringComparison.Ordinal);
        Assert.True(sent >= 0 && sent < request.IndexOf("ui.feeds.info(", StringComparison.Ordinal));
        Assert.Contains("return Math.max(quiet, countSentAt ? countSentAt + COUNT_GAP_MS - now : 0, countBlockedUntil - now);",
            BuilderPage_Function(js, "countDelay"), StringComparison.Ordinal);

        // A count is remembered per feed URL for as long as the server keeps the feed itself (max-age 300), and only
        // when it was really read; the preview's count is remembered too.
        Assert.Equal(300_000, JsConstant(js, "COUNT_CACHE_MS"));
        var remember = BuilderPage_Function(js, "rememberCount");
        Assert.True(remember.IndexOf("if (typeof n !== 'number' || !isFinite(n)) return;", StringComparison.Ordinal) is var check && check >= 0
                    && check < remember.IndexOf("countCache[url] =", StringComparison.Ordinal));
        Assert.Contains("rememberCount(state.url, info);", request, StringComparison.Ordinal);
        Assert.Contains("rememberCount(url, preview);", BuilderPage_Function(js, "loadPreview"), StringComparison.Ordinal);
    }

    [Fact]
    public void BuilderPage_a_refused_count_is_named_waits_and_is_checked_once_more()
    {
        var js = BuilderPage_Js();
        Assert.Contains("'Too many requests just now. This feed will be checked again in about '", js, StringComparison.Ordinal);
        Assert.Contains("'; adding it to your installer may fail until then.'", js, StringComparison.Ordinal);
        Assert.Contains("var RATE_STOPPED = 'Too many requests just now, so this feed was not checked. Wait a minute, then change a filter or use Preview.';", js, StringComparison.Ordinal);
        Assert.Contains("var RETRY_MIN_S = 5, RETRY_MAX_S = 120, RETRY_DEFAULT_S = 60;", js, StringComparison.Ordinal);

        Assert.Contains("if (err && err.status === 429) { countLimited(state, err); return; }", BuilderPage_Function(js, "requestCount"), StringComparison.Ordinal);
        var limited = BuilderPage_Function(js, "countLimited");
        var stop = limited.IndexOf("if (countRetried === state.url) {", StringComparison.Ordinal);
        var again = limited.IndexOf("countTimer = window.setTimeout(", StringComparison.Ordinal);
        Assert.True(stop >= 0 && stop < again, "countLimited: a second refusal for the same feed must stop before a re-check is scheduled");
        Assert.Contains("setCount(RATE_STOPPED);", limited, StringComparison.Ordinal);
        Assert.Contains("err.retryAfter", BuilderPage_Function(js, "retrySeconds"), StringComparison.Ordinal);
        // While blocked, a change says so instead of "Checking", and a refused preview blocks the count as well.
        Assert.Contains("setCount(countBlockedUntil > now ? waitMessage(countBlockedUntil - now) : 'Checking this feed…');",
            BuilderPage_Function(js, "refreshCount"), StringComparison.Ordinal);
        Assert.Contains("if (err && err.status === 429) blockCount(err);", BuilderPage_Function(js, "loadPreview"), StringComparison.Ordinal);
    }

    /// <summary>
    /// A value of the page URL that the server accepts (updatedWithin 1-365, minScore 0-100) is kept even when the
    /// select has no such option: it used to be dropped with "Ignored: updatedWithin", which offered a wider feed than
    /// the link described.
    /// </summary>
    [Fact]
    public void BuilderPage_keeps_values_of_a_link_that_the_selects_do_not_offer()
    {
        var js = BuilderPage_Js();
        var set = BuilderPage_Function(js, "setSelect");
        Assert.DoesNotContain("ignore(", set, StringComparison.Ordinal);
        Assert.Contains("el('option', { attrs: { value: text, 'data-from-link': 'true' }, text: label(value) })", set, StringComparison.Ordinal);
        Assert.Contains("select.insertBefore(option, next || null);", set, StringComparison.Ordinal);
        Assert.True(set.IndexOf("dropLinkOptions(select);", StringComparison.Ordinal) is var drop && drop >= 0
                    && drop < set.IndexOf("el('option'", StringComparison.Ordinal), "setSelect: an earlier link's option must go first");
        Assert.Contains("setSelect(form.elements.updatedWithin, filters.updatedWithin, daysLabel);", js, StringComparison.Ordinal);
        Assert.Contains("setSelect(form.elements.minScore, filters.minScore, scoreLabel);", js, StringComparison.Ordinal);
        // "Ignored:" names only what ui.feeds.fromParams rejected.
        Assert.Equal(2, Regex.Count(BuilderPage_Code(), @"\bignore\b")); // its declaration and (read.dropped || []).forEach(ignore)
    }

    /* ---------- the same code, run ---------- */

    /// <summary>
    /// Node script: cuts the entry-count code and the select code out of builder.js and runs them against a virtual
    /// clock, a recording <c>ui.feeds.info</c> and a minimal select element. Nothing here needs the shared script.
    /// </summary>
    private const string BuilderPage_Driver =
        """
        'use strict';
        // Runs the entry-count code and the select code of builder.js (cut out of the real file, path in argv) against a
        // virtual clock, a recording ui.feeds.info and a minimal select element, and prints what happened as JSON.
        const fs = require('fs');
        const js = fs.readFileSync(process.argv[2], 'utf8').replace(/\r\n/g, '\n');

        function between(start, end) {
          const a = js.indexOf(start), b = js.indexOf(end, a + 1);
          if (a < 0 || b < 0) throw new Error('builder.js: section "' + start + '" .. "' + end + '" not found');
          return js.slice(a, b);
        }
        function fn(name) {
          const a = js.indexOf('function ' + name + '(');
          if (a < 0) throw new Error('builder.js: function ' + name + ' not found');
          const m = /\n  (?:function |\/\*|\$\(function)/.exec(js.slice(a + 1));
          return m ? js.slice(a, a + 1 + m.index) : js.slice(a);
        }
        const lastVar = '  var previewCtrl = null;\n';
        const declarations = between('  var MAX_LIMIT = ', lastVar) + lastVar;
        const countCode = "'use strict';\n" + declarations + fn('plural') + '\n'
          + between('/* ---------- entry count ---------- */', '/* ---------- preview ---------- */')
          + '\nreturn { refreshCount: refreshCount, rememberCount: rememberCount, blockCount: blockCount,'
          + ' show: function (s) { current = s; }, lists: function (r, c, s) { repoState = r; catState = c; srcState = s; },'
          + ' quiet: COUNT_DELAY_MS, listQuiet: COUNT_LIST_DELAY_MS, gap: COUNT_GAP_MS, keep: COUNT_CACHE_MS, stopped: RATE_STOPPED, notChecked: NOT_CHECKED };';

        function page() {
          let clock = 1000000;
          let seq = 0;
          const timers = [];
          const win = {
            setTimeout(f, ms) { const id = ++seq; timers.push({ id, at: clock + Math.max(0, ms || 0), f }); return id; },
            clearTimeout(id) { const i = timers.findIndex(t => t.id === id); if (i >= 0) timers.splice(i, 1); }
          };
          const count = { textContent: '' };
          const doc = { getElementById(id) { if (id !== 'custom-count') throw new Error('unexpected element #' + id); return count; } };
          const sent = [];
          const p = { answer: url => ({ entries: 7 }) }; // set to null to hold requests
          const ui = { feeds: {
            isFiltered: f => !!f.filtered,
            normalize: f => ({ limit: f.limit || null }),
            info(url, signal) {
              return new Promise((resolve, reject) => {
                const r = { url, at: clock, aborted: false, resolve, reject };
                signal.addEventListener('abort', () => { r.aborted = true; const e = new Error('aborted'); e.name = 'AbortError'; reject(e); });
                sent.push(r);
                if (p.answer) { const a = p.answer(url, sent.length); if (a && a.status) reject(a); else resolve(a); }
              });
            }
          } };
          const IH = { api: { isAbort: e => !!e && e.name === 'AbortError' } };
          const fmt = { number: n => String(n) };
          const api = new Function('window', 'document', 'ui', 'IH', 'fmt', 'Date', countCode)(win, doc, ui, IH, fmt, { now: () => clock });
          async function settle() { for (let i = 0; i < 4; i++) await new Promise(r => setImmediate(r)); }
          p.api = api; p.sent = sent; p.count = count; p.settle = settle;
          p.now = () => clock;
          p.advance = async ms => {
            const end = clock + ms;
            for (;;) {
              timers.sort((a, b) => a.at - b.at || a.id - b.id);
              if (!timers.length || timers[0].at > end) break;
              const t = timers.shift();
              clock = t.at;
              t.f();
              await settle();
            }
            clock = end;
            await settle();
          };
          // What update() does when the feed changed: the new state, then refreshCount with the quiet time of the change.
          p.change = (url, quiet) => { api.show({ ok: true, url, label: 'SideStore', filters: { filtered: true } }); api.refreshCount(quiet); };
          api.lists('some', 'ready', 'ready');
          return p;
        }

        function perMinute(times) {
          let most = 0;
          times.forEach((t, i) => { most = Math.max(most, times.filter((u, j) => j >= i && u < t + 60000).length); });
          return most;
        }
        function minGap(times) {
          let least = null;
          for (let i = 1; i < times.length; i++) least = least === null ? times[i] - times[i - 1] : Math.min(least, times[i] - times[i - 1]);
          return least;
        }

        // Thirty boxes ticked one after another, each making another feed.
        async function ticking(everyMs) {
          const p = page();
          const start = p.now();
          for (let i = 1; i <= 30; i++) { p.change('feed-' + i, p.api.listQuiet); await p.advance(everyMs); }
          await p.advance(60000);
          const times = p.sent.map(r => r.at - start);
          return { requests: times.length, perMinute: perMinute(times), minGap: minGap(times), lastUrl: p.sent[p.sent.length - 1].url, text: p.count.textContent };
        }

        // A field changed every 700 ms (longer than the quiet time of a field) for two minutes.
        async function fields() {
          const p = page();
          const start = p.now();
          for (let i = 1; i <= 170; i++) { p.change('limit-' + i, p.api.quiet); await p.advance(700); }
          await p.advance(60000);
          const times = p.sent.map(r => r.at - start);
          return { requests: times.length, perMinute: perMinute(times), minGap: minGap(times), lastUrl: p.sent[p.sent.length - 1].url };
        }

        async function returning() {
          const p = page();
          p.answer = url => ({ entries: url === 'a' ? 12 : 1 });
          p.change('a'); await p.advance(10000);
          const first = p.count.textContent;
          p.change('b'); await p.advance(10000);
          const second = p.count.textContent;
          p.change('a');
          const back = p.count.textContent;      // shown at once, without "Checking"
          await p.advance(10000);
          const afterBack = p.sent.length;
          await p.advance(p.api.keep);           // the remembered count is too old now
          p.change('b'); p.change('a');
          await p.advance(10000);
          return { first, second, back, afterBack, afterExpiry: p.sent.length, lastUrl: p.sent[p.sent.length - 1].url };
        }

        async function refused() {
          const p = page();
          p.answer = () => ({ status: 429, retryAfter: 20 });
          p.change('a'); await p.advance(p.api.quiet);
          const out = { sentFirst: p.sent.length, waitText: p.count.textContent };
          // Ten changes inside the 20 seconds: none of them may send anything.
          for (let i = 1; i <= 10; i++) { p.change('c-' + i); await p.advance(1000); }
          out.sentWhileBlocked = p.sent.length;
          out.textWhileBlocked = p.count.textContent;
          p.answer = () => ({ status: 429, retryAfter: 30 });
          await p.advance(10000);                // the 20 seconds are over: one request, for the feed shown now
          out.sentAfterBlock = p.sent.length;
          out.urlAfterBlock = p.sent[p.sent.length - 1].url;
          out.textAfterSecondRefusal = p.count.textContent;
          await p.advance(30000);                // its one re-check, refused again
          out.sentAfterRecheck = p.sent.length;
          out.textStopped = p.count.textContent;
          await p.advance(600000);               // nothing more without a change
          out.sentLater = p.sent.length;
          p.answer = () => ({ entries: 3 });
          p.change('d'); await p.advance(10000);
          out.sentAfterChange = p.sent.length;
          out.textAfterChange = p.count.textContent;
          return out;
        }

        async function recheck(retryAfter) {
          const p = page();
          p.answer = (url, n) => n === 1 ? { status: 429, retryAfter } : { entries: 5 };
          const start = p.now();
          p.change('a'); await p.advance(p.api.quiet);
          const waitText = p.count.textContent;
          await p.advance(600000);
          return { waitText, times: p.sent.map(r => r.at - start), text: p.count.textContent };
        }

        async function sameFeed() {
          const p = page();
          p.answer = null;                       // hold the request
          p.change('a'); await p.advance(p.api.quiet);
          p.api.refreshCount(); p.api.refreshCount(); // a list settles: the same feed again
          await p.advance(30000);
          const out = { sent: p.sent.length, aborted: p.sent.filter(r => r.aborted).length, textWaiting: p.count.textContent };
          p.sent[0].resolve({ entries: 2 }); await p.settle();
          out.text = p.count.textContent;
          return out;
        }

        async function unknown() {
          const p = page();
          const answers = { a: { status: 500 }, b: { entries: null } };
          p.answer = url => answers[url];
          p.change('a'); await p.advance(10000);
          const failed = p.count.textContent;
          p.change('b'); await p.advance(10000);
          const noHeader = p.count.textContent;
          p.change('a'); await p.advance(10000);
          p.change('b'); await p.advance(10000);
          return { failed, noHeader, sent: p.sent.length };
        }

        async function waitsForLists() {
          const p = page();
          p.api.lists('loading', 'ready', 'loading');
          p.change('a'); await p.advance(60000);
          const whileLoading = p.sent.length;
          p.api.lists('some', 'ready', 'ready'); p.api.refreshCount();
          await p.advance(10000);
          const out = { whileLoading, sent: p.sent.length };
          p.api.lists('none', 'ready', 'ready'); p.change('b'); await p.advance(10000);
          out.noCatalogText = p.count.textContent; out.sentNoCatalog = p.sent.length;
          return out;
        }

        /* ---------- the selects of "Updated within" and "Source quality" ---------- */
        function selects() {
          function option(value, text) { return { value: String(value), text, attrs: {} }; }
          function select(options) {
            const s = { options, value: '' };
            s.insertBefore = (o, before) => { const i = before ? s.options.indexOf(before) : -1; if (i < 0) s.options.push(o); else s.options.splice(i, 0, o); };
            return s;
          }
          function $(s) {
            const wrap = list => ({
              length: list.length,
              filter: f => wrap(list.filter(o => f.call(o))),
              get: i => list[i],
              remove: () => { s.options = s.options.filter(o => list.indexOf(o) < 0); }
            });
            return { find: sel => {
              if (sel === 'option') return wrap(s.options.slice());
              if (sel === 'option[data-from-link]') return wrap(s.options.filter(o => 'data-from-link' in o.attrs));
              throw new Error('unexpected selector ' + sel);
            } };
          }
          const el = (tag, opts) => { if (tag !== 'option') throw new Error('unexpected element ' + tag); return { value: opts.attrs.value, text: opts.text, attrs: opts.attrs }; };
          const fmt = { number: n => String(n) };
          const api = new Function('$', 'el', 'fmt', "'use strict';\n" + ['hasOption', 'plural', 'daysLabel', 'scoreLabel', 'dropLinkOptions', 'setSelect'].map(fn).join('\n')
            + '\nreturn { setSelect: setSelect, dropLinkOptions: dropLinkOptions, daysLabel: daysLabel, scoreLabel: scoreLabel };')($, el, fmt);
          const days = api.daysLabel, plus = api.scoreLabel;
          const show = s => ({ value: s.value, options: s.options.map(o => o.value + '=' + o.text) });
          const updated = () => select([option('', 'Any time'), option(7, 'Last 7 days'), option(30, 'Last 30 days'), option(90, 'Last 90 days'), option(365, 'Last year')]);
          const score = () => select([option('', 'Any'), option(60, '60+'), option(70, '70+'), option(80, '80+'), option(90, '90+')]);
          const out = {};
          let s = updated(); api.setSelect(s, 14, days); out.days14 = show(s);
          api.setSelect(s, 200, days); out.days200 = show(s);          // history navigation: the earlier extra option is gone
          api.setSelect(s, 30, days); out.days30 = show(s);
          api.setSelect(s, 1, days); out.days1 = show(s);
          api.setSelect(s, null, days); out.daysNone = show(s);
          s = score(); api.setSelect(s, 75, plus); out.score75 = show(s);
          api.setSelect(s, 0, plus); out.score0 = show(s);
          api.setSelect(s, 62.5, plus); out.score625 = show(s);
          api.setSelect(s, 100, plus); out.score100 = show(s);
          api.dropLinkOptions(s); out.scoreReset = show(s).options;
          return out;
        }

        (async () => {
          const out = {
            ticking1500: await ticking(1500), ticking2500: await ticking(2500), ticking7000: await ticking(7000), fields: await fields(),
            returning: await returning(), refused: await refused(),
            recheck20: await recheck(20), recheckNone: await recheck(null), recheckZero: await recheck(0), recheckLong: await recheck(3600),
            sameFeed: await sameFeed(), unknown: await unknown(), waitsForLists: await waitsForLists(), selects: selects()
          };
          process.stdout.write(JSON.stringify(out));
        })().catch(e => { process.stderr.write(String(e && e.stack || e)); process.exit(1); });
        """;

    /// <summary>What the driver observed (one Node process for all tests of this class).</summary>
    private static readonly Lazy<JsonNode> BuilderPage_Behaviour = new(BuilderPage_RunDriver);

    private static JsonNode BuilderPage_RunDriver()
    {
        var psi = new ProcessStartInfo("node")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        psi.ArgumentList.Add("-"); // the script comes on standard input
        psi.ArgumentList.Add(Path.Combine(WebRoot, "js", "pages", "builder.js"));
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("node did not start");
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        using (var stdin = new StreamWriter(p.StandardInput.BaseStream, new UTF8Encoding(false)))
            stdin.Write(BuilderPage_Driver);
        if (!p.WaitForExit(60_000))
        {
            p.Kill(entireProcessTree: true);
            throw new TimeoutException("the builder script driver did not finish in 60 s");
        }

        Assert.True(p.ExitCode == 0, "the builder script driver failed:\n" + stderr.Result);
        return JsonNode.Parse(stdout.Result) ?? throw new InvalidOperationException("empty driver output");
    }

    private static int BuilderPage_Int(JsonNode? node) => node!.GetValue<int>();

    private static string BuilderPage_Text(JsonNode? node) => node!.GetValue<string>();

    private static string[] BuilderPage_Texts(JsonNode? node) => node!.AsArray().Select(BuilderPage_Text).ToArray();

    /// <summary>The reviewer's case: 30 of the sources ticked one every 1.5 seconds. One request, for the final feed.</summary>
    [NodeFact]
    public void BuilderPage_run_ticking_thirty_sources_sends_one_count_request()
    {
        var run = BuilderPage_Behaviour.Value["ticking1500"]!;
        Assert.Equal(1, BuilderPage_Int(run["requests"]));
        Assert.Equal("feed-30", BuilderPage_Text(run["lastUrl"]));
        Assert.Equal("This feed contains 7 app entries.", BuilderPage_Text(run["text"]));
    }

    /// <summary>
    /// A pace slower than the quiet time defeats a debounce: every change would send a request. The gap between
    /// requests holds them to a third of the budget whatever the pace, and the last change still gets its count.
    /// </summary>
    [NodeFact]
    public void BuilderPage_run_count_requests_stay_within_a_third_of_the_budget_at_any_pace()
    {
        var budget = BuilderPage_FeedBudgetPerMinute();
        var gap = JsConstant(BuilderPage_Js(), "COUNT_GAP_MS");
        var cases = new[]
        {
            ("ticking2500", "feed-30"), // a box every 2.5 s, longer than the 2 s quiet time of a box
            ("ticking7000", "feed-30"), // a box every 7 s
            ("fields", "limit-170"),    // a field changed every 0.7 s for two minutes
        };
        foreach (var (scenario, lastUrl) in cases)
        {
            var run = BuilderPage_Behaviour.Value[scenario]!;
            var perMinute = BuilderPage_Int(run["perMinute"]);
            Assert.True(perMinute * 3 <= budget, $"{scenario}: {perMinute} count requests in one minute of a budget of {budget}");
            Assert.True(BuilderPage_Int(run["minGap"]) >= gap, $"{scenario}: two count requests {BuilderPage_Int(run["minGap"])} ms apart");
            Assert.True(BuilderPage_Int(run["requests"]) > 1, $"{scenario}: the pace was not slower than the quiet time");
            Assert.Equal(lastUrl, BuilderPage_Text(run["lastUrl"]));
        }
    }

    [NodeFact]
    public void BuilderPage_run_returning_to_an_earlier_feed_sends_nothing()
    {
        var run = BuilderPage_Behaviour.Value["returning"]!;
        Assert.Equal("This feed contains 12 app entries.", BuilderPage_Text(run["first"]));
        Assert.Equal("This feed contains 1 app entry.", BuilderPage_Text(run["second"]));
        Assert.Equal("This feed contains 12 app entries.", BuilderPage_Text(run["back"])); // at once, without "Checking"
        Assert.Equal(2, BuilderPage_Int(run["afterBack"]));
        // After five minutes the count is asked for again, once, for the feed shown.
        Assert.Equal(3, BuilderPage_Int(run["afterExpiry"]));
        Assert.Equal("a", BuilderPage_Text(run["lastUrl"]));
    }

    [NodeFact]
    public void BuilderPage_run_a_refused_count_sends_nothing_per_change_and_one_recheck()
    {
        var run = BuilderPage_Behaviour.Value["refused"]!;
        Assert.Equal(1, BuilderPage_Int(run["sentFirst"]));
        Assert.Equal("Too many requests just now. This feed will be checked again in about 20 seconds; adding it to your installer may fail until then.",
            BuilderPage_Text(run["waitText"]));
        // Ten changes while the server asked for silence: not one request, and the text keeps saying why.
        Assert.Equal(1, BuilderPage_Int(run["sentWhileBlocked"]));
        Assert.StartsWith("Too many requests just now. This feed will be checked again in about ", BuilderPage_Text(run["textWhileBlocked"]), StringComparison.Ordinal);
        // When the time is over: one request, for the feed shown then.
        Assert.Equal(2, BuilderPage_Int(run["sentAfterBlock"]));
        Assert.Equal("c-10", BuilderPage_Text(run["urlAfterBlock"]));
        Assert.Contains("about 30 seconds", BuilderPage_Text(run["textAfterSecondRefusal"]), StringComparison.Ordinal);
        // Its one re-check is refused too: the page says so and stops until the feed changes.
        Assert.Equal(3, BuilderPage_Int(run["sentAfterRecheck"]));
        Assert.Equal("Too many requests just now, so this feed was not checked. Wait a minute, then change a filter or use Preview.", BuilderPage_Text(run["textStopped"]));
        Assert.Equal(3, BuilderPage_Int(run["sentLater"]));
        Assert.Equal(4, BuilderPage_Int(run["sentAfterChange"]));
        Assert.Equal("This feed contains 3 app entries.", BuilderPage_Text(run["textAfterChange"]));
    }

    /// <summary>The wait is the server's Retry-After, at least 5 and at most 120 seconds, and 60 when it names none.</summary>
    [NodeFact]
    public void BuilderPage_run_the_recheck_waits_as_long_as_the_server_asked()
    {
        var gap = JsConstant(BuilderPage_Js(), "COUNT_GAP_MS");
        foreach (var (scenario, seconds) in new[] { ("recheck20", 20), ("recheckNone", 60), ("recheckZero", 5), ("recheckLong", 120) })
        {
            var run = BuilderPage_Behaviour.Value[scenario]!;
            Assert.Contains($"in about {seconds} seconds;", BuilderPage_Text(run["waitText"]), StringComparison.Ordinal);
            var times = run["times"]!.AsArray().Select(BuilderPage_Int).ToArray();
            Assert.Equal(2, times.Length); // the refused request and one re-check, nothing else in ten minutes
            Assert.Equal(600, times[0]);
            Assert.True(times[1] - times[0] >= seconds * 1000, $"{scenario}: re-checked after {times[1] - times[0]} ms");
            Assert.True(times[1] - times[0] <= seconds * 1000 + gap, $"{scenario}: re-checked after {times[1] - times[0]} ms");
            Assert.Equal("This feed contains 5 app entries.", BuilderPage_Text(run["text"]));
        }
    }

    [NodeFact]
    public void BuilderPage_run_count_asks_once_per_feed_and_never_remembers_an_unknown_count()
    {
        var all = BuilderPage_Behaviour.Value;
        // A list that settles while the answer is on its way does not abort the request and send it again.
        var same = all["sameFeed"]!;
        Assert.Equal(1, BuilderPage_Int(same["sent"]));
        Assert.Equal(0, BuilderPage_Int(same["aborted"]));
        Assert.Equal("Checking this feed…", BuilderPage_Text(same["textWaiting"]));
        Assert.Equal("This feed contains 2 app entries.", BuilderPage_Text(same["text"]));

        // A failed request and an answer without X-Entries read "could not check", never "empty", and are asked again.
        var unknown = all["unknown"]!;
        Assert.Equal("Could not check this feed right now.", BuilderPage_Text(unknown["failed"]));
        Assert.Equal("Could not check this feed right now.", BuilderPage_Text(unknown["noHeader"]));
        Assert.Equal(4, BuilderPage_Int(unknown["sent"]));

        // Nothing is sent while a list is loading (its ids may still be dropped) or when no catalog exists.
        var lists = all["waitsForLists"]!;
        Assert.Equal(0, BuilderPage_Int(lists["whileLoading"]));
        Assert.Equal(1, BuilderPage_Int(lists["sent"]));
        Assert.Equal("No catalog has been published yet.", BuilderPage_Text(lists["noCatalogText"]));
        Assert.Equal(1, BuilderPage_Int(lists["sentNoCatalog"]));
    }

    [NodeFact]
    public void BuilderPage_run_a_link_value_gets_its_own_option_in_numeric_order()
    {
        var run = BuilderPage_Behaviour.Value["selects"]!;
        string[] days = ["=Any time", "7=Last 7 days", "30=Last 30 days", "90=Last 90 days", "365=Last year"];
        string[] scores = ["=Any", "60=60+", "70=70+", "80=80+", "90=90+"];

        // /builder?updatedWithin=14
        Assert.Equal("14", BuilderPage_Text(run["days14"]!["value"]));
        Assert.Equal(new[] { "=Any time", "7=Last 7 days", "14=Last 14 days", "30=Last 30 days", "90=Last 90 days", "365=Last year" }, BuilderPage_Texts(run["days14"]!["options"]));
        // Another link (history navigation): the earlier extra option is gone, the new one is in its place.
        Assert.Equal("200", BuilderPage_Text(run["days200"]!["value"]));
        Assert.Equal(new[] { "=Any time", "7=Last 7 days", "30=Last 30 days", "90=Last 90 days", "200=Last 200 days", "365=Last year" }, BuilderPage_Texts(run["days200"]!["options"]));
        // A value the list offers adds nothing.
        Assert.Equal("30", BuilderPage_Text(run["days30"]!["value"]));
        Assert.Equal(days, BuilderPage_Texts(run["days30"]!["options"]));
        Assert.Equal("1", BuilderPage_Text(run["days1"]!["value"]));
        Assert.Equal("1=Last 1 day", BuilderPage_Texts(run["days1"]!["options"])[1]);
        Assert.Equal("", BuilderPage_Text(run["daysNone"]!["value"]));
        Assert.Equal(days, BuilderPage_Texts(run["daysNone"]!["options"]));

        // /builder?minScore=75, and the ends of the range: 0 is a value, not "no filter".
        Assert.Equal("75", BuilderPage_Text(run["score75"]!["value"]));
        Assert.Equal(new[] { "=Any", "60=60+", "70=70+", "75=75+", "80=80+", "90=90+" }, BuilderPage_Texts(run["score75"]!["options"]));
        Assert.Equal("0", BuilderPage_Text(run["score0"]!["value"]));
        Assert.Equal(new[] { "=Any", "0=0+", "60=60+", "70=70+", "80=80+", "90=90+" }, BuilderPage_Texts(run["score0"]!["options"]));
        Assert.Equal("62.5", BuilderPage_Text(run["score625"]!["value"]));
        Assert.Equal("62.5=62.5+", BuilderPage_Texts(run["score625"]!["options"])[2]);
        Assert.Equal("100", BuilderPage_Text(run["score100"]!["value"]));
        Assert.Equal("100=100", BuilderPage_Texts(run["score100"]!["options"])[^1]);
        // Reset: the lists are back to what the page offers.
        Assert.Equal(scores, BuilderPage_Texts(run["scoreReset"]));
    }
}
