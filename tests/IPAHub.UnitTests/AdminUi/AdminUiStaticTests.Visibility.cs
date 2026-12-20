using System.Text.RegularExpressions;

namespace IPAHub.UnitTests.AdminUi;

/// <summary>
/// Static checks of the visibility control and the private-feed panel (docs/design/unlisted-sources.md, section 9): the
/// element names the contract fixes, the cache pairing of old and new files (admin assets carry no release token), the
/// stylesheet, and how the script treats the token answer.
/// </summary>
public partial class AdminScriptTests
{
    private static string Sources => StripComments(AdminUiFiles.Read("js/pages/sources.js"));

    [Fact]
    public void Sources_page_has_the_visibility_filter_hidden_until_the_script_shows_it()
    {
        var html = AdminUiFiles.Read("sources.html");
        Assert.Contains("<div class=\"ih-filter\" id=\"f-visibility-wrap\" hidden>", html, StringComparison.Ordinal);
        Assert.Contains("<label for=\"f-visibility\">Visibility</label>", html, StringComparison.Ordinal);
        Assert.Contains("<select id=\"f-visibility\" name=\"visibility\" class=\"form-select\">", html, StringComparison.Ordinal);
        // An older cached sources.js ignores the filter, so the page keeps it hidden; the new script shows it.
        Assert.Contains("var shown = IH.byId('f-visibility-wrap');", Sources, StringComparison.Ordinal);
        Assert.Contains("if (shown) shown.hidden = false;", Sources, StringComparison.Ordinal);
        // The filter sits inside the filter form, before its buttons.
        var form = html[html.IndexOf("<form id=\"source-filters\"", StringComparison.Ordinal)..html.IndexOf("</form>", StringComparison.Ordinal)];
        Assert.True(form.IndexOf("f-visibility", StringComparison.Ordinal) < form.IndexOf("ih-filter-actions", StringComparison.Ordinal));
    }

    [Fact]
    public void Page_leads_say_what_unlisted_means()
    {
        Assert.Contains("Unlisted sources are held to the same rule, are never shown publicly, and export only through their private feed address.",
            AdminUiFiles.Read("sources.html"), StringComparison.Ordinal);
        Assert.Contains("Unlisted (never shown publicly; exported only through its private feed address)", AdminUiFiles.Read("discovery.html"),
            StringComparison.Ordinal);
    }

    [Fact]
    public void Sources_script_uses_the_contract_names()
    {
        var js = Sources;
        foreach (var name in new[]
                 {
                     "id: 'f-visibility', name: 'visibility'", "'class': 'badge ih-badge ih-badge-secondary ih-badge-unlisted'", "text: 'Unlisted'",
                     "id: 'private-feed-panel', 'class': 'ih-card ih-feed-panel mb-3'", "'btn-feed-rotate' : 'btn-feed-generate'", "revoke.id = 'btn-feed-revoke';",
                     "id: 'private-feed-once', 'class': 'ih-feed-once'", "h('div', { 'class': 'ih-feed-row', 'data-installer': key }", "className: 'ih-feed-copy'",
                     "'class': 'btn btn-sm btn-outline-secondary ih-feed-add', rel: 'noreferrer noopener'",
                     "{ name: 'visibility', label: 'Visibility', type: 'select'", "field('visibility', 'Visibility', visibility,",
                 })
            Assert.Contains(name, js, StringComparison.Ordinal);
        Assert.Contains("{ name: 'visibility', label: 'Visibility', type: 'select', required: true, options: visibilityOptions, value: 'Listed',",
            StripComments(AdminUiFiles.Read("js/pages/discovery.js")), StringComparison.Ordinal);
    }

    [Fact]
    public void Visibility_is_sent_by_add_edit_approve_and_list()
    {
        var js = Sources;
        Assert.Contains("rights: v.rights, visibility: v.visibility };", js, StringComparison.Ordinal);
        Assert.Contains("settingsJson: settingsJson, visibility: v.visibility || LISTED }", js, StringComparison.Ordinal);
        Assert.Contains("settingsJson: null, visibility: null", js, StringComparison.Ordinal);
        Assert.Contains("if (visibility.value !== visibilityOf(s)) { body.visibility = visibility.value;", js, StringComparison.Ordinal);
        Assert.Contains("visibility: v.visibility || 'Listed' }", AdminUiFiles.Read("js/pages/discovery.js"), StringComparison.Ordinal);
    }

    [Fact]
    public void Visibility_changes_are_confirmed_with_the_exact_consequence()
    {
        var js = Sources;
        Assert.Contains("Unlisted: 'Leaves the public site and feeds now; public files follow at the next publication, which is queued.'", js, StringComparison.Ordinal);
        Assert.Contains("Listed: 'Revokes the private feed address. Its apps appear publicly after the next successful fetch.'", js, StringComparison.Ordinal);
        Assert.Contains("if (destructive || visibilityEffect) {", js, StringComparison.Ordinal);
    }

    [Fact]
    public void Feed_actions_use_the_contract_routes_and_policies()
    {
        var js = Sources;
        Assert.Contains("var canManageFeed = IH.can('owner');", js, StringComparison.Ordinal);
        Assert.Contains("if (canManageFeed) {", js, StringComparison.Ordinal);
        Assert.Contains("if (feed && canOperate) {", js, StringComparison.Ordinal);
        Assert.Contains("IH.api('POST', '/admin/sources/' + s.id + '/feed-token', { body: { reason: v.reason } })", js, StringComparison.Ordinal);
        Assert.Contains("IH.api('POST', '/admin/sources/' + s.id + '/feed-token/revoke', { body: { reason: v.reason } })", js, StringComparison.Ordinal);
        Assert.Contains("'The current address stops working at once for everyone who has it.'", js, StringComparison.Ordinal);
        Assert.Contains("what: 'The address stops working at once.'", js, StringComparison.Ordinal);
        Assert.Contains("'The address answers 404 until the source is approved with rights Permitted.'", js, StringComparison.Ordinal);
        Assert.Contains("'Copy these addresses now. They are shown only once.'", js, StringComparison.Ordinal);
        Assert.Contains("'No private feed address yet.'", js, StringComparison.Ordinal);
        Assert.Contains("'). It cannot be shown again.'", js, StringComparison.Ordinal);
    }

    [Fact]
    public void The_token_answer_stays_in_the_one_time_block()
    {
        var js = Sources;
        // The script never reads the token field: only the addresses, into read-only fields and add links of the block.
        Assert.DoesNotMatch(new Regex(@"\.token\b"), js);
        Assert.DoesNotMatch(new Regex(@"localStorage|sessionStorage|history\.(push|replace)State|location\.(hash|search|href)\s*="), js);
        Assert.DoesNotMatch(new Regex(@"\bconsole\."), js);
        Assert.Contains("input.value = String(f.url);", js, StringComparison.Ordinal);
        // The add link is set directly (IH.h would turn the installer schemes into "#"), and only after the scheme check.
        Assert.Contains("var link = safeAddLink(key, f.addLink);", js, StringComparison.Ordinal);
        Assert.Contains("add.setAttribute('href', link);", js, StringComparison.Ordinal);
        Assert.Single(Regex.Matches(js, @"setAttribute\('href'"));
        // Removed and blanked when the panel closes, another source opens, the panel is redrawn or the list loads.
        Assert.Contains("$(panelEl).on('hidden.bs.offcanvas', function () { dropFeedOnce(); });", js, StringComparison.Ordinal);
        Assert.Contains("function openPanel(id) {\n        dropFeedOnce();", js.Replace("\r\n", "\n", StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.Contains("function renderPanel(s) {\n        dropFeedOnce();", js.Replace("\r\n", "\n", StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.Contains("fetch: function (cursor) {\n          dropFeedOnce();", js.Replace("\r\n", "\n", StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.Contains("feedOnce.inputs.forEach(function (input) { input.value = ''; });", js, StringComparison.Ordinal);
        // The new script tolerates an older page: the filter is created when sources.html has none.
        Assert.Contains("if (!sel) {", js, StringComparison.Ordinal);
    }

    [Fact]
    public void Admin_css_styles_the_new_classes_with_theme_tokens_only()
    {
        var css = AdminUiFiles.Read("admin.css");
        foreach (var cls in new[] { ".ih-badge-unlisted", ".ih-feed-panel", ".ih-feed-once", ".ih-feed-row" })
        {
            var rules = Regex.Matches(css, Regex.Escape(cls) + @"[^{,]*\{([^}]*)\}").Select(m => m.Groups[1].Value).ToList();
            Assert.True(rules.Count > 0, cls + " is not styled");
            foreach (var body in rules)
            {
                Assert.DoesNotMatch(new Regex("#[0-9A-Fa-f]{3,8}\\b|rgba?\\(|hsla?\\("), body);
                foreach (Match colour in Regex.Matches(body, @"(?:^|;)\s*(?:color|background|border(?:-color)?)\s*:\s*([^;]+)"))
                    Assert.Contains("var(--ih-", colour.Groups[1].Value, StringComparison.Ordinal);
            }
        }

        // The badge pairs the theme's own text and surface colours, which meet AA contrast in both themes.
        Assert.Contains(".ih-badge.ih-badge-unlisted { background: var(--ih-surface-2); color: var(--ih-text);", css, StringComparison.Ordinal);
        // Two classes, so it wins over the dark theme's [data-bs-theme="dark"] .ih-badge-secondary rule it also carries.
        Assert.True(css.IndexOf(".ih-badge.ih-badge-unlisted", StringComparison.Ordinal) > css.IndexOf("[data-bs-theme=\"dark\"] .ih-badge-secondary", StringComparison.Ordinal));
    }
}
