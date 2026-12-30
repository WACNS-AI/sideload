using System.Text.RegularExpressions;
using IPAHub.Application.Publication.Custom;

namespace IPAHub.UnitTests.Web;

/// <summary>
/// Static checks of the shared UI that the pages build on: every shared class of css/site.css exists and keeps the
/// sizes and positions the pages rely on, js/ui.js exports every shared name, and the script loads where the browser
/// offers no storage, clipboard, fetch or Bootstrap (run for real, see <see cref="SiteScripts"/>). What the functions
/// do is tested in <see cref="SharedUiBehaviourTests"/>.
/// </summary>
public sealed partial class StaticSiteTests
{
    private static readonly string[] SharedUi_Classes =
    [
        "feed-panel", "feed-scope", "feed-no-link", "feed-help", "feed-untested", "feed-quick", "label-legend", "chip", "chip-count", "chip-row",
        "fact-line", "clamp-2", "clamp-3", "break-anywhere", "sticky-actions", "has-sticky-actions",
    ];

    private static readonly string[] SharedUi_Functions =
    [
        "copy", "copyField", "repositoryAddLink", "statusBadge", "trustBadge", "verifiedBadge", "rightsBadge", "labelLegend", "modificationLabel",
        "channelLabel", "time", "exactTime", "appCard", "pickVariant", "hashAgreement",
    ];

    private static readonly string[] SharedUi_InstallerMembers = ["all", "get", "label", "preferred", "remember", "forget", "ordered"];

    private static readonly string[] SharedUi_FeedMembers =
    [
        "MAX_LIMIT", "MAX_SOURCES", "MAX_UPDATED_WITHIN", "normalize", "isFiltered", "canonical", "url", "fromParams", "toParams", "builderHref",
        "addLink", "info", "emptyNote", "preview", "panel", "dialog", "quick",
    ];

    private static readonly string[] SharedUi_SourcesStateMembers = ["read", "remember", "returnHref"];

    /// <summary>Names every page already used before this release: none may disappear from IH.ui.</summary>
    private static readonly string[] SharedUi_EarlierExports =
    [
        "el", "icon", "icons", "srOnly", "safeUrl", "displayUrl", "hostOf", "externalLink", "appIcon", "time", "announce", "toast", "busy",
        "skeletonCards", "skeletonLines", "errorState", "errorMessage", "isRetryable", "searchProblem", "appFilterProblem", "loadMoreFocus", "focusInto",
        "emptyState", "badge", "verifiedBadge", "statusBadge", "trustBadge", "qualityText", "appCard", "categorySlug", "params", "setParams", "idFromPath",
        "copy", "copyField", "repositoryAddLink", "reportDialog",
    ];

    private static bool SharedUi_Selects(string selector, string cls) => Regex.IsMatch(selector, @"\." + Regex.Escape(cls) + @"(?![\w-])");

    private static List<(string Media, string Selector, string Body)> SharedUi_Rules(string cls) =>
        CssRules(Asset("css/site.css")).Where(r => SharedUi_Selects(r.Selector, cls)).ToList();

    /// <summary>Declarations of the rule whose whole selector is <paramref name="selector"/>, outside any @media unless one is named.</summary>
    private static string SharedUi_Rule(string selector, string media = "")
    {
        var rules = CssRules(Asset("css/site.css")).Where(r => r.Selector == selector && r.Media == media).ToList();
        Assert.True(rules.Count > 0, $"site.css has no rule \"{selector}\"" + (media.Length > 0 ? " in " + media : ""));
        return string.Join(' ', rules.Select(r => r.Body));
    }

    [Fact]
    public void SharedUi_site_css_defines_every_shared_class()
    {
        foreach (var cls in SharedUi_Classes)
            Assert.True(SharedUi_Rules(cls).Count > 0, $"site.css has no rule for .{cls}");
    }

    [Fact]
    public void SharedUi_shared_classes_use_tokens_and_never_remove_the_outline()
    {
        foreach (var cls in SharedUi_Classes.Append("copy-buffer"))
        foreach (var (_, selector, body) in SharedUi_Rules(cls))
        {
            // Colours come from the tokens (and system colours in forced-colours mode), so both themes are covered.
            Assert.False(Regex.IsMatch(body, @"#[0-9A-Fa-f]{3,8}\b"), $"\"{selector}\" hard-codes a colour");
            Assert.False(Regex.IsMatch(body, @"outline\s*:\s*(none|0)\b"), $"\"{selector}\" removes the outline");
        }

        var css = Asset("css/site.css");
        Assert.DoesNotContain("@import", css, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("1400px", css, StringComparison.Ordinal);
    }

    [Fact]
    public void SharedUi_sticky_actions_sit_above_the_bottom_navigation_and_stick_to_the_window_edge_on_wide_screens()
    {
        var bar = SharedUi_Rule(".sticky-actions");
        Assert.Matches(@"position:\s*fixed", bar);
        Assert.Matches(@"bottom:\s*calc\(var\(--ih-bottom-nav-h\) \+ env\(safe-area-inset-bottom", bar);

        // From 992 px there is no bottom navigation. A static bar at the end of a list of 30 to 200 rows was off screen
        // when it appeared, so selecting a source showed nothing. The bar keeps its place in the page and sticks to the
        // bottom edge of the window while that place is further down, on an opaque background, and the page keeps
        // focused controls and toasts clear of it there too.
        const string wide = "@media (min-width: 992px)";
        var wideBar = SharedUi_Rule(".sticky-actions", wide);
        Assert.Matches(@"position:\s*sticky", wideBar);
        Assert.Matches(@"(?<![\w-])bottom:\s*0\b", wideBar);
        Assert.Matches(@"background:\s*var\(--ih-bg\)", wideBar);
        Assert.DoesNotMatch(@"position:\s*static|background:\s*none", wideBar);
        Assert.Matches(@"scroll-padding-bottom:\s*calc\(var\(--ih-sticky-actions-h\) \+ 8px\)", SharedUi_Rule("html:has(body.has-sticky-actions)", wide));
        Assert.Matches(@"bottom:\s*calc\(var\(--ih-sticky-actions-h\) \+", SharedUi_Rule(".has-sticky-actions .toast-region", wide));

        // While a bar shows, the page keeps content, focused controls and toasts clear of it (WCAG 2.4.11).
        const string narrow = "@media (max-width: 991.98px)";
        foreach (var (selector, property) in new[]
                 {
                     ("body.has-sticky-actions", "padding-bottom"),
                     ("html:has(body.has-sticky-actions)", "scroll-padding-bottom"),
                     (".has-sticky-actions .toast-region", "bottom"),
                 })
        {
            var body = SharedUi_Rule(selector, narrow);
            Assert.Matches(property + @":\s*calc\(var\(--ih-bottom-nav-h\) \+ var\(--ih-sticky-actions-h\)", body);
        }

        Assert.Matches(@"--ih-sticky-actions-h:\s*\d+px", Asset("css/site.css"));
        // The bar is placed --ih-bottom-nav-h above the bottom edge, so the navigation must be exactly that high
        // including its 1px top border, or the two would overlap by a pixel.
        Assert.Matches(@"border-top:\s*1px solid", SharedUi_Rule(".bottom-nav"));
        Assert.Matches(@"min-height:\s*calc\(var\(--ih-bottom-nav-h\) - 1px\)", SharedUi_Rule(".bottom-nav a"));
        Assert.Matches(@"min-height:\s*40px", SharedUi_Rule(".sticky-actions .btn"));
    }

    /// <summary>
    /// WCAG 1.4.11: the outline of a field, a select and an empty checkbox is what shows the control. With the divider
    /// colour (--ih-border) it was 1.3:1 on a panel in the light theme and 1.7:1 in the dark one, so the "Select" box of
    /// a source row could not be seen. The colours are mixed from the text tokens; the contrast is computed here.
    /// </summary>
    [Fact]
    public void SharedUi_fields_and_empty_checkboxes_have_a_boundary_of_at_least_3_to_1_in_both_themes()
    {
        var css = Asset("css/site.css");
        Assert.Matches(@"--ih-control-border:\s*color-mix\(in srgb, var\(--ih-text-muted\) 70%, var\(--ih-surface\)\);", css);
        Assert.Matches(@"border-color:\s*var\(--ih-control-border\)", SharedUi_Rule(".form-control, .form-select"));
        var box = SharedUi_Rule(".form-check-input");
        Assert.Matches(@"border-color:\s*var\(--ih-text-muted\)", box);
        Assert.Matches(@"background-color:\s*var\(--ih-surface\)", box);
        // The checked box keeps its own fill and outline: its selector is the more specific one.
        Assert.Matches(@"border-color:\s*var\(--ih-btn-bg\)", SharedUi_Rule(".form-check-input:checked"));

        var tokens = Asset("shared/css/tokens.css");
        static double Channel(int c) { var v = c / 255.0; return v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4); }
        static double Luminance((int R, int G, int B) c) => 0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);
        static double Contrast((int, int, int) a, (int, int, int) b)
        {
            var (hi, lo) = (Math.Max(Luminance(a), Luminance(b)), Math.Min(Luminance(a), Luminance(b)));
            return (hi + 0.05) / (lo + 0.05);
        }
        static (int, int, int) Mix((int R, int G, int B) a, (int R, int G, int B) b, double share) =>
            ((int)Math.Round(a.R * share + b.R * (1 - share)), (int)Math.Round(a.G * share + b.G * (1 - share)), (int)Math.Round(a.B * share + b.B * (1 - share)));

        // Both themes: the first block of tokens.css is the light theme, the [data-theme="dark"] block the dark one.
        var dark = tokens.IndexOf(@"[data-theme=""dark""]", StringComparison.Ordinal);
        Assert.True(dark > 0, "tokens.css: the dark theme block was not found");
        foreach (var (theme, block) in new[] { ("light", tokens[..dark]), ("dark", tokens[dark..]) })
        {
            (int, int, int) Token(string name)
            {
                var m = Regex.Match(block, Regex.Escape(name) + @":\s*#(?<hex>[0-9A-Fa-f]{6})\b");
                Assert.True(m.Success, $"tokens.css ({theme}): {name} is not a six-digit colour");
                var hex = m.Groups["hex"].Value;
                return (Convert.ToInt32(hex[..2], 16), Convert.ToInt32(hex[2..4], 16), Convert.ToInt32(hex[4..], 16));
            }

            var (muted, surface, page) = (Token("--ih-text-muted"), Token("--ih-surface"), Token("--ih-bg"));
            var field = Mix(muted, surface, 0.7);
            Assert.True(Contrast(field, surface) >= 3, $"{theme}: a field outline is {Contrast(field, surface):F2}:1 on a panel");
            Assert.True(Contrast(field, page) >= 3, $"{theme}: a field outline is {Contrast(field, page):F2}:1 on the page");
            Assert.True(Contrast(muted, surface) >= 3, $"{theme}: an empty checkbox is {Contrast(muted, surface):F2}:1 on a panel");
            // What it replaced fails, so the numbers above are not an accident of the method.
            Assert.True(Contrast(Token("--ih-border"), surface) < 3, $"{theme}: --ih-border would have been enough");
        }
    }

    [Fact]
    public void SharedUi_chips_facts_and_feed_controls_keep_their_sizes()
    {
        var chip = SharedUi_Rule(".chip");
        Assert.Matches(@"min-height:\s*36px", chip);
        Assert.Matches(@"border-radius:\s*999px", chip);
        Assert.True(SharedUi_Rule(@".chip[aria-pressed=""true""]").Length > 0);
        // The selected state is not colour alone: a check mark, and system colours in forced-colours mode.
        Assert.Matches(@"content:", SharedUi_Rule(@".chip[aria-pressed=""true""]::before"));
        Assert.Contains("Highlight", SharedUi_Rule(@".chip[aria-pressed=""true""]", "@media (forced-colors: active)"), StringComparison.Ordinal);
        Assert.Matches(@"tabular-nums", SharedUi_Rule(".chip-count"));

        var row = SharedUi_Rule(".chip-row");
        Assert.Matches(@"flex-wrap:\s*wrap", row);
        Assert.Matches(@"gap:\s*8px", row);

        var facts = SharedUi_Rule(".fact-line");
        Assert.Matches(@"flex-wrap:\s*wrap", facts);
        Assert.Matches(@"font-variant-numeric:\s*tabular-nums", facts);
        Assert.Contains(@"""\00b7""", SharedUi_Rule(".app-meta > li:not(:first-child)::before, .fact-line > :not(:first-child)::before"), StringComparison.Ordinal);
        // The dot belongs to the gap before a fact and is clipped at the start of a line, so no line ends or starts with one.
        Assert.Matches(@"clip-path:\s*inset\(-\.3rem\)", SharedUi_Rule(".app-meta, .fact-line"));

        // The Add link is a 44 px target and full width on a phone; the URL field and Copy stack until 576 px.
        var add = SharedUi_Rule(".feed-add");
        Assert.Matches(@"min-height:\s*44px", add);
        Assert.Matches(@"width:\s*100%", add);
        Assert.Matches(@"flex-direction:\s*column", SharedUi_Rule(".feed-url"));
        Assert.Matches(@"flex-direction:\s*row", SharedUi_Rule(".feed-url", "@media (min-width: 576px)"));
        Assert.Matches(@"min-height:\s*44px", SharedUi_Rule(".feed-url .btn"));
        // Every add link is at least 40 px high wherever a page places it, and so is the dialog's Close button.
        Assert.Matches(@"min-height:\s*40px", SharedUi_Rule("[data-add-installer]"));
        Assert.Contains("link.setAttribute('data-add-installer', entry.key)", Asset("js/ui.js"), StringComparison.Ordinal);
        Assert.Matches(@"min-height:\s*40px", SharedUi_Rule(".feed-dialog .modal-footer .btn"));
        Assert.Contains("cls: 'modal fade feed-dialog'", Asset("js/ui.js"), StringComparison.Ordinal);

        // Row actions work inside a card with a stretched link, and are 40 px high.
        var quick = SharedUi_Rule(".feed-quick");
        Assert.Matches(@"position:\s*relative", quick);
        Assert.Matches(@"z-index:\s*2\b", quick);
        Assert.Matches(@"flex-wrap:\s*wrap", quick);
        Assert.Matches(@"min-height:\s*40px", SharedUi_Rule(".feed-quick .btn"));

        // Text links in the block and the legend reach 24 px (WCAG 2.5.8).
        Assert.Matches(@"min-height:\s*24px", SharedUi_Rule(".feed-panel a:not(.btn), .label-legend a"));
        Assert.Matches(@"min-height:\s*24px", SharedUi_Rule(".label-legend summary"));
        // So do the title links of cards, whose headings have a tighter line height.
        Assert.Matches(@"min-height:\s*24px", SharedUi_Rule(".app-card-title a, .source-card-title a"));
    }

    [Fact]
    public void SharedUi_long_text_wraps_or_is_clamped_instead_of_widening_the_page()
    {
        var titles = CssRules(Asset("css/site.css")).Where(r => r.Body.Contains("overflow-wrap: anywhere", StringComparison.Ordinal)).ToList();
        foreach (var cls in new[] { "app-title", "source-card-title", "variant-label", "version-title", "break-anywhere", "clamp-2", "clamp-3", "feed-scope" })
            Assert.True(titles.Any(r => SharedUi_Selects(r.Selector, cls)), $".{cls} does not set overflow-wrap: anywhere");

        // An app card's facts are flex items: a long unbroken version string must be able to shrink and wrap.
        Assert.Matches(@"min-width:\s*0;\s*overflow-wrap:\s*anywhere", SharedUi_Rule(".app-meta li"));

        Assert.Matches(@"line-clamp:\s*2\b", SharedUi_Rule(".clamp-2"));
        Assert.Matches(@"line-clamp:\s*3\b", SharedUi_Rule(".clamp-3"));
        Assert.Matches(@"overflow:\s*hidden", SharedUi_Rule(".clamp-2, .clamp-3"));
    }

    [Fact]
    public void SharedUi_copy_buffer_is_rendered_off_screen_not_hidden()
    {
        var buffer = SharedUi_Rule(".copy-buffer");
        Assert.Matches(@"position:\s*fixed", buffer);
        Assert.Matches(@"left:\s*-\d+px", buffer);
        Assert.Matches(@"font-size:\s*16px", buffer); // smaller text makes iOS zoom to the field
        Assert.DoesNotMatch(@"display\s*:\s*none|visibility\s*:\s*hidden", buffer); // iOS copies only from a rendered field

        // The field itself: a textarea that is not read-only, selected with setSelectionRange.
        var legacy = JsFunction(Asset("js/ui.js"), "legacyCopy");
        Assert.Contains("el('textarea', { cls: 'copy-buffer'", legacy, StringComparison.Ordinal);
        Assert.DoesNotContain("readonly", legacy, StringComparison.Ordinal);
        Assert.Contains("setSelectionRange(0, text.length)", legacy, StringComparison.Ordinal);
    }

    private static string SharedUi_ExportBlock(string js, string opening)
    {
        var start = js.IndexOf(opening, StringComparison.Ordinal);
        Assert.True(start >= 0, $"ui.js has no \"{opening.Trim()}\"");
        var indent = opening.Length - opening.TrimStart().Length;
        var end = js.IndexOf("\n" + new string(' ', indent) + "}", start, StringComparison.Ordinal);
        Assert.True(end > start);
        return js[start..end];
    }

    [Fact]
    public void SharedUi_ui_js_exports_every_shared_name_and_keeps_the_earlier_ones()
    {
        var js = Asset("js/ui.js");
        var ui = SharedUi_ExportBlock(js, "  IH.ui = {");
        foreach (var name in SharedUi_EarlierExports.Concat(SharedUi_Functions))
            Assert.True(Regex.IsMatch(ui, @"\n    " + Regex.Escape(name) + @": \w+,?(\n|$)"), $"IH.ui.{name} is not exported");

        void Members(string group, string[] names)
        {
            var block = SharedUi_ExportBlock(ui, "    " + group + ": {");
            foreach (var name in names)
                Assert.True(Regex.IsMatch(block, @"\n      " + Regex.Escape(name) + @": \w+,?(\n|$)"), $"IH.ui.{group}.{name} is not exported");
        }

        Members("installers", SharedUi_InstallerMembers);
        Members("feeds", SharedUi_FeedMembers);
        Members("sourcesState", SharedUi_SourcesStateMembers);

        // The shared block's hooks, as the pages and the end-to-end tests select them.
        foreach (var hook in new[]
                 {
                     "feed-panel", "feed-scope", "feed-no-link", "feed-help", "feed-untested", "feed-quick", "label-legend", "data-feed-installer",
                     "data-feed-add", "data-feed-url", "data-feed-copy", "data-feed-count", "data-feed-json", "data-feed-builder", "data-feed-more",
                 })
            Assert.Contains("'" + hook, js, StringComparison.Ordinal);

        // Storage keys and the event of the shared contract.
        Assert.Contains("var INSTALLER_STORE = 'ih-installer';", js, StringComparison.Ordinal);
        Assert.Contains("var INSTALLER_EVENT = 'ih:installer';", js, StringComparison.Ordinal);
        Assert.Contains("var SOURCES_RETURN_STORE = 'ih-sources-return';", js, StringComparison.Ordinal);
    }

    /// <summary>
    /// Behaviour, not text: ui.js is run where storage, the clipboard, fetch and Bootstrap do not exist, and again where
    /// merely reading them throws. Neither run may fail, and nothing may be read while the script loads.
    /// </summary>
    [NodeFact]
    public void SharedUi_ui_js_loads_without_storage_clipboard_fetch_or_bootstrap()
    {
        var r = SiteScripts.Run("sharedLoad");
        foreach (var mode in new[] { "absent", "throwing" })
        {
            var run = r[mode]!;
            Assert.True(run["error"] is null, $"{mode}: {run["error"]}");
            Assert.Empty(run["touched"]!.AsArray());

            var functions = run["ui"]!.AsArray().Select(n => n!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
            foreach (var name in SharedUi_EarlierExports.Concat(SharedUi_Functions)) Assert.True(functions.Contains(name), $"{mode}: IH.ui.{name} is not a function");
            Assert.Equal(SharedUi_InstallerMembers, run["installers"]!.AsArray().Select(n => n!.GetValue<string>()));
            Assert.Equal(SharedUi_FeedMembers, run["feeds"]!.AsArray().Select(n => n!.GetValue<string>()));
            Assert.Equal(SharedUi_SourcesStateMembers, run["sourcesState"]!.AsArray().Select(n => n!.GetValue<string>()));
            // The limits the builder shows are the server parser's.
            Assert.Equal([CustomRepoQuery.MaxLimit, CustomRepoQuery.MaxSources, CustomRepoQuery.MaxUpdatedWithinDays], run["limits"]!.AsArray().Select(n => n!.GetValue<int>()));
        }
    }
}
