using System.Text.RegularExpressions;

namespace IPAHub.UnitTests.Web;

/// <summary>
/// Static checks of the app page (/app/{id}): section order, the hooks the end-to-end tests read, the shared helpers
/// its script calls (they live in js/ui.js and are never redefined by the page), the variant kept in the address, the
/// wording of the hash-agreement lines and the page stylesheet's rules. What the page does in a browser is checked by
/// the end-to-end tests.
/// </summary>
public sealed partial class StaticSiteTests
{
    private const string AppPage_SafetyClaim =
        @"(?i)\b(is|are|100%|guaranteed)\s+safe\b|\bsafe to (install|download|use)\b|\bmalware[- ]free\b|\bvirus[- ]free\b";

    private static readonly string[] AppPage_AgreementSentences =
    [
        "Sources state the same SHA-256 (not checked by Sideload).",
        "Sources state different hashes. These may be different files.",
        "Identical file: Sideload computed the same SHA-256 for these links.",
        "Sideload computed different hashes. These are different files.",
    ];

    private static string AppPage_Js() => Script("js/pages/app.js");

    private static string AppPage_Css() => Regex.Replace(Asset("css/pages/app.css"), @"/\*.*?\*/", "", RegexOptions.Singleline);

    private static int AppPage_IndexOf(string text, string value)
    {
        var index = text.IndexOf(value, StringComparison.Ordinal);
        Assert.True(index >= 0, $"\"{value}\" not found");
        return index;
    }

    [Fact]
    public void AppPage_sections_are_in_reading_order_and_the_sources_precede_the_versions()
    {
        var html = Page("app");
        string[] order = ["about-title", "shots-title", "variants-title", "provenance-title", "versions-title"];
        var positions = order.Select(id => AppPage_IndexOf(html, $@"aria-labelledby=""{id}""")).ToList();
        Assert.Equal(positions.Order(), positions);
        Assert.True(AppPage_IndexOf(html, @"id=""provenance""") < AppPage_IndexOf(html, @"<ul id=""versions"""),
            "the sources section must come before the versions section");
    }

    [Fact]
    public void AppPage_markup_keeps_its_hooks_and_links_its_stylesheet_after_the_shared_one()
    {
        var html = Page("app");
        foreach (var hook in new[]
                 {
                     @"id=""app-header""", @"id=""app-actions""", @"id=""app-content""", @"id=""app-description""", @"id=""screenshots""",
                     @"id=""variants"" class=""variant-list"" role=""group"" aria-labelledby=""variants-title""",
                     @"<ul id=""versions"" class=""version-list"" aria-busy=""true"">", @"id=""versions-more""", @"id=""versions-variant""",
                     @"<div id=""provenance"" aria-busy=""true"">",
                 })
            Assert.Contains(hook, html, StringComparison.Ordinal);

        // The header's summary link targets the heading, which must be able to take focus.
        Assert.Contains(@"<h2 id=""provenance-title"" tabindex=""-1"">Sources listing this app</h2>", html, StringComparison.Ordinal);

        var head = html[..AppPage_IndexOf(html, "</head>")];
        Assert.True(AppPage_IndexOf(head, @"<link rel=""stylesheet"" href=""/css/site.css"">") <
                    AppPage_IndexOf(head, @"<link rel=""stylesheet"" href=""/css/pages/app.css"">"));
    }

    /// <summary>The page stylesheet overrides shared rules of equal weight, so it is the last stylesheet of the page:
    /// after site.css and after any other shared stylesheet (such as /shared/css/dialogs.css) the page also links.</summary>
    [Fact]
    public void AppPage_stylesheet_is_the_last_stylesheet_of_the_page()
    {
        var html = Page("app");
        var head = html[..AppPage_IndexOf(html, "</head>")];
        var sheets = Regex.Matches(head, @"<link rel=""stylesheet"" href=""(?<h>[^""]+)"">").Select(m => m.Groups["h"].Value).ToList();
        Assert.Equal("/css/pages/app.css", sheets[^1]);
        Assert.Single(sheets, s => s == "/css/pages/app.css");
        Assert.Single(sheets, s => s == "/css/site.css");
        // No stylesheet is linked outside the head.
        Assert.DoesNotContain(@"rel=""stylesheet""", html[head.Length..], StringComparison.Ordinal);
    }

    [Fact]
    public void AppPage_copy_explains_variants_grouping_the_preferred_link_and_verification()
    {
        var html = Page("app");
        Assert.Contains("Builds that differ (for example a modified build or a beta) are listed separately when a source says so. Choose one to see its versions.",
            html, StringComparison.Ordinal);
        Assert.Contains("When several sources list one version, Sideload groups them by bundle ID, version and build. That does not prove the files are identical. " +
                        "Only equal hashes computed from the files would.", html, StringComparison.Ordinal);
        Assert.Contains("The published feed can lag behind this page until the next publication.", html, StringComparison.Ordinal);
        Assert.Contains("Preferred by Sideload's feeds", html, StringComparison.Ordinal);
        Assert.Contains("not a security review", html, StringComparison.Ordinal);
        Assert.Contains("claimed by source", html, StringComparison.Ordinal);
    }

    [Fact]
    public void AppPage_script_calls_the_shared_helpers_and_never_defines_them()
    {
        var js = AppPage_Js();
        foreach (var call in new[]
                 {
                     "ui.pickVariant(", "ui.hashAgreement(", "ui.modificationLabel(", "ui.channelLabel(", "ui.feeds.quick(",
                     "ui.verifiedBadge('source')", "ui.verifiedBadge('build')", "ui.statusBadge(", "ui.trustBadge(", "ui.loadMoreFocus(",
                 })
            Assert.Contains(call, js, StringComparison.Ordinal);

        // The helpers belong to js/ui.js: no local copy, stub or fallback.
        Assert.DoesNotMatch(@"ui\.(pickVariant|hashAgreement|modificationLabel|channelLabel|verifiedBadge|statusBadge|feeds(\.\w+)?)\s*=[^=]", js);
        Assert.DoesNotMatch(@"function\s+(pickVariant|hashAgreement|modificationLabel|channelLabel)\b", js);
        // The bare badge is gone from this page: every verified badge says whether it is about a source or a build.
        Assert.DoesNotContain("ui.verifiedBadge()", js, StringComparison.Ordinal);
        Assert.Contains("' · Sideload'", js, StringComparison.Ordinal);
    }

    [Fact]
    public void AppPage_script_reads_and_writes_the_variant_parameter()
    {
        var js = AppPage_Js();
        Assert.Contains("ui.params().get('variant')", js, StringComparison.Ordinal);
        Assert.Contains("ui.pickVariant(app.variants, wanted)", js, StringComparison.Ordinal);
        // A click is one history entry; an id the app does not have is dropped with replace, never shown as an error.
        Assert.Contains("ui.setParams({ variant: v.id }, true);", js, StringComparison.Ordinal);
        Assert.Contains("ui.setParams({}, false);", js, StringComparison.Ordinal);
        Assert.Contains("window.addEventListener('popstate'", js, StringComparison.Ordinal);
        // The buttons are updated in place (focus stays on the pressed one) and keep their state attribute.
        Assert.Contains("this.setAttribute('aria-pressed', this.getAttribute('data-variant') === String(variantId) ? 'true' : 'false');", js,
            StringComparison.Ordinal);
        Assert.Contains("'data-variant': v.id", js, StringComparison.Ordinal);
        Assert.Contains("btn.focus();", js, StringComparison.Ordinal);
    }

    [Fact]
    public void AppPage_script_loads_the_detail_first_and_uses_the_answered_id_afterwards()
    {
        var js = AppPage_Js();
        var detail = AppPage_IndexOf(js, "IH.api.get('/apps/' + id).then(function (a) {");
        var adopt = AppPage_IndexOf(js, "adoptId(a);");
        Assert.True(detail < adopt, "the id is adopted inside the detail answer");
        Assert.True(adopt < AppPage_IndexOf(js, "loadVersions(true);\n      else ui.emptyState('#versions'"), "versions start after the id is adopted");
        Assert.True(adopt < js.LastIndexOf("loadProvenance();", StringComparison.Ordinal), "sources start after the id is adopted");
        Assert.Contains("IH.api.get('/apps/' + id + '/sources')", js, StringComparison.Ordinal);
        Assert.Contains("IH.api.get('/apps/' + id + '/versions'", js, StringComparison.Ordinal);
        // A merged application's old address is replaced by the target's, query kept.
        Assert.Contains("window.history.replaceState(null, '', '/app/' + encodeURIComponent(id) + window.location.search);", js, StringComparison.Ordinal);
    }

    [Fact]
    public void AppPage_script_summarises_and_lists_the_sources_with_their_feeds()
    {
        var js = AppPage_Js();
        Assert.Contains("id: 'app-sources-summary'", js, StringComparison.Ordinal);
        Assert.Contains("link.setAttribute('href', '#provenance-title');", js, StringComparison.Ordinal);
        Assert.Contains("'Listed by ' + counted(rows.length, 'source')", js, StringComparison.Ordinal);
        Assert.Contains("counted(verified, 'publisher-verified source')", js, StringComparison.Ordinal);
        Assert.Contains("counted(variants.length, 'variant') + ' from a publisher-verified source'", js, StringComparison.Ordinal);
        Assert.Contains("if (!verified) return null;", js, StringComparison.Ordinal); // never "0 of 1" beside a verified source
        // No summary while loading, when the request fails or when nothing lists the app.
        Assert.Contains("if (!rows || !rows.length) return;", js, StringComparison.Ordinal);

        Assert.Contains("cls: 'appx-source', attrs: { 'data-source-id': s.sourceId }", js, StringComparison.Ordinal);
        Assert.Contains("ui.srOnly(', source page')", js, StringComparison.Ordinal);
        Assert.Contains("'Lists: all variants'", js, StringComparison.Ordinal);
        Assert.Contains("if (!Array.isArray(s.variantIds) || !app) return null;", js, StringComparison.Ordinal);
        Assert.Contains("\"Add feed adds that source's Sideload feed to your installer. It does not download this app.\"", js, StringComparison.Ordinal);
        Assert.Contains("filters: { sources: [s.sourceId] }", js, StringComparison.Ordinal);
        Assert.Contains("scope: 'published apps from ' + s.sourceName", js, StringComparison.Ordinal);
        Assert.Contains("idPrefix: 'as-' + s.sourceId", js, StringComparison.Ordinal);
        Assert.Contains("direct: false", js, StringComparison.Ordinal);
        Assert.Contains("ui.emptyState('#provenance', 'No sources listed', null);", js, StringComparison.Ordinal);
        Assert.Contains("ui.errorState('#provenance', err, loadProvenance);", js, StringComparison.Ordinal);
    }

    [Fact]
    public void AppPage_script_describes_each_variant_without_guessing()
    {
        var js = AppPage_Js();
        // Same label: the build type is appended, and the stated channel, so a beta next to the regular build of the
        // same type does not get the same name (the list of sources per variant and "Variant shown" use this label).
        Assert.Contains("v.label + ' (' + ui.modificationLabel(v.modification) + (channel ? ', ' + channel : '') + ')'", js, StringComparison.Ordinal);
        Assert.Contains("var channel = ui.channelLabel(v.channel);", js, StringComparison.Ordinal);
        Assert.Contains("if (Array.isArray(v.sourceIds) && v.sourceIds.length) texts.push(counted(v.sourceIds.length, 'source'));", js, StringComparison.Ordinal);
        Assert.Contains("var ownBundle = v.bundleId && v.bundleId !== a.bundleId;", js, StringComparison.Ordinal);
        Assert.Contains("'Bundle ID: '", js, StringComparison.Ordinal);
        Assert.Contains("PublisherClaimed: 'claimed by the source, not confirmed'", js, StringComparison.Ordinal);
        Assert.Contains("Unverified: 'not confirmed'", js, StringComparison.Ordinal);
        Assert.Contains("Conflicting: 'sources disagree'", js, StringComparison.Ordinal);
        Assert.Contains("ui.emptyState('#variants', 'No published variants', null);", js, StringComparison.Ordinal);
    }

    [Fact]
    public void AppPage_script_labels_only_the_link_the_api_marks_preferred()
    {
        var js = AppPage_Js();
        Assert.Contains("if (d.preferred !== true) return false;", js, StringComparison.Ordinal);
        Assert.Contains("ui.badge(\"Preferred by Sideload's feeds\", 'info', 'list-check')", js, StringComparison.Ordinal);
        Assert.Contains("chosen.classList.add('dl-preferred');", js, StringComparison.Ordinal);
        Assert.Contains("el('details', { cls: 'appx-others' }", js, StringComparison.Ordinal);
        Assert.Contains("counted(sources, 'other source') + (sources === 1 ? ' lists' : ' list') + ' this version'", js, StringComparison.Ordinal);
        Assert.Contains("cls: 'download appx-download', attrs: { 'data-source-id': d.sourceId }", js, StringComparison.Ordinal);
        Assert.Contains("d.sourceTrust === 'PublisherVerified' ? ui.verifiedBadge('source') : null", js, StringComparison.Ordinal);
        Assert.Contains("' Download from '", js, StringComparison.Ordinal);
        Assert.Contains("ui.srOnly(' for ' + d.sourceName + ' (opens in a new tab)')", js, StringComparison.Ordinal);
        Assert.Contains("'SHA-256 (observed by Sideload)' : 'SHA-256 (claimed by source, not checked)'", js, StringComparison.Ordinal);
        Assert.Contains("'SHA-256: not provided'", js, StringComparison.Ordinal);
    }

    [Fact]
    public void AppPage_script_states_hash_agreement_in_the_four_sentences_and_marks_warnings_with_an_icon()
    {
        var js = AppPage_Js();
        foreach (var sentence in AppPage_AgreementSentences) Assert.Contains("'" + sentence + "'", js, StringComparison.Ordinal);
        Assert.Contains("'claimed-same': ['Sources state the same SHA-256 (not checked by Sideload).', false, 'info']", js, StringComparison.Ordinal);
        Assert.Contains("'claimed-differ': ['Sources state different hashes. These may be different files.', true, 'triangle-alert']", js, StringComparison.Ordinal);
        Assert.Contains("'observed-same': ['Identical file: Sideload computed the same SHA-256 for these links.', false, 'circle-check']", js, StringComparison.Ordinal);
        Assert.Contains("'observed-differ': ['Sideload computed different hashes. These are different files.', true, 'triangle-alert']", js, StringComparison.Ordinal);
        Assert.Contains("attrs: { 'data-agreement': key }", js, StringComparison.Ordinal);
        // Any other answer of ui.hashAgreement ("unknown") shows no line.
        Assert.Contains("if (typeof key !== 'string' || !own(AGREEMENT, key)) return null;", js, StringComparison.Ordinal);
    }

    [Fact]
    public void AppPage_script_never_says_mirror_or_stable()
    {
        Assert.DoesNotMatch("(?i)mirror|stable", AppPage_Js());
    }

    [Theory]
    [InlineData("js/pages/home.js")]
    [InlineData("js/pages/updates.js")]
    public void AppPage_update_links_open_the_updated_variant(string file)
    {
        var js = Script(file);
        Assert.Contains("href: '/app/' + encodeURIComponent(String(u.appId)) + '?variant=' + encodeURIComponent(String(u.variantId))", js, StringComparison.Ordinal);
        Assert.DoesNotContain("href: '/app/' + encodeURIComponent(String(u.appId)) }", js, StringComparison.Ordinal);
    }

    [Fact]
    public void AppPage_stylesheet_uses_only_tokens_and_its_own_classes()
    {
        var raw = Asset("css/pages/app.css");
        Assert.DoesNotContain("@import", raw, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("1400px", raw, StringComparison.Ordinal);
        Assert.DoesNotMatch(@"outline\s*:\s*(none|0)\b", raw);
        Assert.DoesNotMatch(@"url\(", raw);
        Assert.DoesNotContain("!important", raw, StringComparison.Ordinal);

        var css = AppPage_Css();
        Assert.DoesNotMatch(@"#[0-9A-Fa-f]{3,8}\b", css); // colours come from the tokens
        Assert.DoesNotMatch(@"\brgba?\(|\bhsla?\(", css);
        var variables = Regex.Matches(css, @"var\(\s*(--[\w-]+)").Select(m => m.Groups[1].Value).ToList();
        Assert.NotEmpty(variables);
        Assert.All(variables, v => Assert.StartsWith("--ih-", v, StringComparison.Ordinal));

        // Selectors only: with the declaration blocks removed, every class that is left must carry the page prefix.
        var selectors = Regex.Replace(css, @"\{[^{}]*\}", " ");
        var classes = Regex.Matches(selectors, @"\.(?<c>[A-Za-z_][\w-]*)").Select(m => m.Groups["c"].Value).Distinct().ToList();
        Assert.NotEmpty(classes);
        Assert.All(classes, c => Assert.StartsWith("appx-", c, StringComparison.Ordinal));
        Assert.DoesNotMatch(@"(^|[\s,>+~])#[A-Za-z]", selectors); // no id selectors either

        // Every class the stylesheet styles is used by the page's markup or script.
        var used = Page("app") + AppPage_Js();
        foreach (var c in classes) Assert.True(used.Contains(c, StringComparison.Ordinal), $".{c} is styled but never used");
    }

    [Fact]
    public void AppPage_layout_rules_cover_the_narrow_screen_and_target_sizes()
    {
        var css = AppPage_Css();
        // Long names, bundle IDs, hashes and hosts may break anywhere instead of widening the page.
        Assert.Matches(@"\.appx-header,\s*\.appx-content\s*\{\s*overflow-wrap:\s*anywhere;", css);
        // Below 576 px the header stacks without the 220 px minimum and a variant button takes the full width.
        Assert.Matches(@"@media \(max-width: 575\.98px\) \{\s*\.appx-header \{ flex-direction: column;[^}]*\}\s*\.appx-header-body \{[^}]*min-width: 0;", css);
        Assert.Matches(@"@media \(max-width: 575\.98px\) \{\s*\.appx-variant \{ width: 100%; \}", css);
        Assert.Matches(@"\.appx-chips \{[^}]*flex-wrap: wrap;[^}]*width: 100%;", css);
        // The download button wraps its text and is a 40 px action.
        var button = Regex.Match(css, @"\.appx-download-btn \{(?<b>[^}]*)\}").Groups["b"].Value;
        foreach (var rule in new[] { "min-width: 0;", "min-height: 40px;", "white-space: normal;", "overflow-wrap: anywhere;" })
            Assert.Contains(rule, button, StringComparison.Ordinal);
        Assert.Matches(@"\.appx-action \{[^}]*min-height: 40px;", css);
        Assert.Matches(@"\.appx-source \{[^}]*flex-direction: column;", css);
    }

    /// <summary>"Report this link" is a small link button that keeps the small button's own vertical padding
    /// (px-0 removes the side padding only), which makes it 31 px high: 21 px of text, 8 px of padding and the
    /// 2 px border. With p-0 it was 23 px, under the 24 px minimum target (phone layout audit, N3). The class list
    /// is the one the shared phone-layout fix uses, and no page rule sizes the button a second time.</summary>
    [Fact]
    public void AppPage_report_link_button_keeps_the_small_button_padding()
    {
        var js = AppPage_Js();
        Assert.Contains("var btn = el('button', { cls: 'btn btn-link btn-sm px-0 mt-1', attrs: { type: 'button' } }, ['Report this link', ui.srOnly(' from ' + d.sourceName)]);",
            js, StringComparison.Ordinal);
        // Nothing in the script removes a button's vertical padding.
        Assert.DoesNotMatch(@"\bbtn[\w -]*\s(p|py)-0\b", js);
        Assert.DoesNotContain("appx-report", js, StringComparison.Ordinal);
        Assert.DoesNotContain("appx-report", Asset("css/pages/app.css"), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("app.html")]
    [InlineData("js/pages/app.js")]
    [InlineData("js/pages/home.js")]
    [InlineData("js/pages/updates.js")]
    [InlineData("css/pages/app.css")]
    public void AppPage_files_make_no_safety_claim(string file)
    {
        Assert.DoesNotMatch(AppPage_SafetyClaim, Asset(file));
    }
}
