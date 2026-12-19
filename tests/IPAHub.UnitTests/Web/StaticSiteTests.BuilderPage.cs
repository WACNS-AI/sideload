using System.Text.RegularExpressions;

namespace IPAHub.UnitTests.Web;

/// <summary>
/// Static checks of the repository builder (/builder): the hooks the end-to-end tests are written against, feed URLs
/// and page state built only through the shared helpers (<c>ui.feeds</c>, <c>ui.installers</c>), history that is
/// replaced and never pushed, the texts of the entry count and the in-page preview, and the rules for the page's own
/// stylesheet (css/pages/builder.css). The page cannot run before the shared script of the same release is merged, so
/// its behaviour is checked end to end after the merge.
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

        // The bar is a named group of the shared sticky kind, shown below 992 px only, and its copy of the count is
        // not a second live region.
        var bar = BuilderPage_Tag(html, "builder-bar");
        Assert.Contains("sticky-actions", bar, StringComparison.Ordinal);
        Assert.Contains("d-lg-none", bar, StringComparison.Ordinal);
        Assert.Contains(@"role=""group""", bar, StringComparison.Ordinal);
        Assert.Matches(@"aria-label=""[^""]+""", bar);
        Assert.DoesNotContain("role=", BuilderPage_Tag(html, "bar-count"), StringComparison.Ordinal);
        Assert.DoesNotContain("aria-live", BuilderPage_Tag(html, "bar-count"), StringComparison.Ordinal);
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

        Assert.Contains("var COUNT_DELAY_MS = 600;", js, StringComparison.Ordinal);
        var refresh = BuilderPage_Function(js, "refreshCount");
        // No request for an unfiltered feed or before any catalog exists; the previous request is aborted.
        var request = refresh.IndexOf("ui.feeds.info(", StringComparison.Ordinal);
        Assert.True(request > 0);
        foreach (var guard in new[] { "if (repoState === 'none')", "if (!ui.feeds.isFiltered(state.filters))", "countCtrl.abort();", "window.clearTimeout(countTimer);" })
        {
            var at = refresh.IndexOf(guard, StringComparison.Ordinal);
            Assert.True(at >= 0 && at < request, $"refreshCount: \"{guard}\" must come before the request");
        }

        Assert.Contains("new AbortController()", refresh, StringComparison.Ordinal);
        Assert.Contains("}, COUNT_DELAY_MS);", refresh, StringComparison.Ordinal);
        Assert.Contains("IH.api.isAbort(err)", refresh, StringComparison.Ordinal);
        Assert.Contains("err.status === 503 && err.title === 'No publication yet'", refresh, StringComparison.Ordinal);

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
                     "form.elements.verified.checked = false;", "changed();",
                 })
            Assert.Contains(line, handler, StringComparison.Ordinal);
        Assert.DoesNotContain("elements.installer", handler, StringComparison.Ordinal);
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
        Assert.Matches(@"\.bld-bar-actions \{[^}]*flex-wrap: wrap;", css);
        Assert.Matches(@"\.bld-chip \{[^}]*overflow-wrap: anywhere;", css);
        // The JSON excerpt wraps, never widens the page and scrolls on its own.
        var json = Regex.Match(css, @"\.bld-json \{(?<body>[^}]*)\}").Groups["body"].Value;
        foreach (var rule in new[] { "white-space: pre-wrap;", "overflow-wrap: anywhere;", "max-height: 50vh;", "overflow: auto;", "max-width: 100%;" })
            Assert.Contains(rule, json, StringComparison.Ordinal);
        // A focused control is not scrolled behind the sticky bar.
        Assert.Matches(@"html:has\(\.bld-bar\) \{ scroll-padding-bottom: calc\(var\(--ih-bottom-nav-h\)", css);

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
}
