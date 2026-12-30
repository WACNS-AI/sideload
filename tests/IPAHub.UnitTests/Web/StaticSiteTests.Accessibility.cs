using System.Globalization;
using System.Text.RegularExpressions;
using IPAHub.Infrastructure.ReadModels;

namespace IPAHub.UnitTests.Web;

/// <summary>
/// Regression checks for the public-site review (round 2) that are about markup and styles: focus ring contrast and
/// forced-colours visibility, sticky bars not hiding focus, list containers, input limits, full source URLs in Copy,
/// empty repositories explained, and the spec's 1440 px breakpoint. What the scripts do is tested by running them:
/// <see cref="SiteScriptBehaviourTests"/>.
/// </summary>
public sealed partial class StaticSiteTests
{
    private static string Asset(string relative) => File.ReadAllText(Path.Combine(WebRoot, relative.Replace('/', Path.DirectorySeparatorChar)));

    /// <summary>Body of a named JavaScript function (from its declaration to the next top-level function in the IIFE).</summary>
    private static string JsFunction(string js, string name)
    {
        var start = js.IndexOf("function " + name + "(", StringComparison.Ordinal);
        Assert.True(start >= 0, $"function {name} not found");
        var next = Regex.Match(js[(start + 1)..], @"\n  (?:function |/\*\*|/\* -|IH\.|\$\(function)");
        return next.Success ? js.Substring(start, next.Index + 1) : js[start..];
    }

    private static double Luminance(string hex)
    {
        var h = hex.TrimStart('#');
        double Channel(int i)
        {
            var c = int.Parse(h.Substring(i, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255.0;
            return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }

        return 0.2126 * Channel(0) + 0.7152 * Channel(2) + 0.0722 * Channel(4);
    }

    private static double Contrast(string a, string b)
    {
        double la = Luminance(a), lb = Luminance(b);
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }

    private static string Token(string block, string name)
    {
        var m = Regex.Match(block, "--" + name + @":\s*(#[0-9A-Fa-f]{6})\s*;");
        Assert.True(m.Success, $"--{name} is not an opaque #RRGGBB colour in this theme block");
        return m.Groups[1].Value;
    }

    [Fact]
    public void Focus_ring_is_opaque_and_at_least_3_to_1_against_background_and_surface_in_every_theme()
    {
        var css = Asset("shared/css/tokens.css");
        var focus = Regex.Match(css, @"--ih-focus:\s*(?<v>[^;]+);").Groups["v"].Value;
        Assert.DoesNotContain("rgba", focus, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("var(--ih-focus-color)", focus, StringComparison.Ordinal);

        var light = Regex.Match(css, @":root\s*\{(?<b>.*?)\n\}", RegexOptions.Singleline).Groups["b"].Value;
        var dark = Regex.Match(css, @"\[data-theme=""dark""\]\s*\{(?<b>.*?)\}", RegexOptions.Singleline).Groups["b"].Value;
        var system = Regex.Match(css, @":root:not\(\[data-theme=""light""\]\)\s*\{(?<b>.*?)\}", RegexOptions.Singleline).Groups["b"].Value;
        foreach (var (theme, block) in new[] { ("light", light), ("dark", dark), ("system dark", system) })
        {
            var ring = Token(block, "ih-focus-color");
            foreach (var against in new[] { "ih-bg", "ih-surface" })
            {
                var ratio = Contrast(ring, Token(block, against));
                Assert.True(ratio >= 3.0, $"{theme}: focus ring {ring} is {ratio:0.00}:1 against --{against}");
            }
        }
    }

    /// <summary>CSS rules as (enclosing @-rule or "", selector, declarations). Enough for the site's flat stylesheets.</summary>
    private static IEnumerable<(string Media, string Selector, string Body)> CssRules(string css)
    {
        css = Regex.Replace(css, @"/\*.*?\*/", "", RegexOptions.Singleline);
        var media = new Stack<string>();
        var start = 0;
        for (var i = 0; i < css.Length; i++)
        {
            if (css[i] == '{')
            {
                var head = css[start..i].Trim();
                if (head.StartsWith('@'))
                {
                    media.Push(head);
                    start = i + 1;
                    continue;
                }

                var end = css.IndexOf('}', i);
                yield return (media.Count > 0 ? media.Peek() : "", head, css[(i + 1)..end]);
                i = end;
                start = i + 1;
            }
            else if (css[i] == '}')
            {
                if (media.Count > 0) media.Pop();
                start = i + 1;
            }
        }
    }

    /// <summary>
    /// In forced-colours mode (Windows High Contrast) box-shadow is not painted, so the outline is the only focus
    /// indicator: no focus rule may remove it, and tokens.css (loaded by every page, public and admin) forces it back
    /// with !important for anything a component stylesheet still sets to "outline: none".
    /// </summary>
    [Fact]
    public void Focus_stays_visible_in_forced_colours_mode()
    {
        foreach (var file in new[] { "shared/css/tokens.css", "css/site.css" })
        {
            foreach (var (_, selector, body) in CssRules(Asset(file)))
            {
                if (!selector.Contains(":focus", StringComparison.Ordinal)) continue;
                // Elements focused only by script (main after the skip link) may drop the outline.
                if (selector.Split(',').All(s => Regex.IsMatch(s.Trim(), @"^main:focus$"))) continue;
                Assert.False(Regex.IsMatch(body, @"outline\s*:\s*(none|0)\b"), $"{file}: \"{selector}\" removes the outline");
            }
        }

        var forced = CssRules(Asset("shared/css/tokens.css")).Where(r => r.Media.Contains("forced-colors: active", StringComparison.Ordinal)).ToList();
        var rule = Assert.Single(forced);
        foreach (var target in new[] { ":focus-visible", ".form-control:focus", ".form-select:focus", ".form-check-input:focus" })
            Assert.Contains(target, rule.Selector, StringComparison.Ordinal);
        Assert.Matches(@"outline\s*:\s*2px solid (Highlight|CanvasText) !important", rule.Body);

        // Every page, including the admin UI whose stylesheet is owned elsewhere, loads the tokens.
        var pages = Directory.EnumerateFiles(WebRoot, "*.html", SearchOption.AllDirectories)
            .Where(f => !Path.GetRelativePath(WebRoot, f).Replace('\\', '/').StartsWith("lib/", StringComparison.Ordinal));
        foreach (var page in pages)
            Assert.True(File.ReadAllText(page).Contains("/shared/css/tokens.css", StringComparison.Ordinal),
                $"{Path.GetRelativePath(WebRoot, page)} does not load tokens.css");
    }

    [Fact]
    public void Sticky_header_and_bottom_nav_never_cover_focused_elements_or_anchor_targets()
    {
        var css = Asset("css/site.css");
        var html = Regex.Match(css, @"(?<!-)\bhtml\s*\{(?<b>[^}]*scroll-padding[^}]*)\}").Groups["b"].Value;
        Assert.Matches(@"scroll-padding-top:\s*calc\(var\(--ih-header-h\)", html);
        Assert.Matches(@"scroll-padding-bottom:\s*calc\(var\(--ih-bottom-nav-h\)", html);
        // The bottom nav is hidden from 992 px (d-lg-none), so the bottom padding shrinks there.
        Assert.Matches(@"@media \(min-width: 992px\) \{\s*html \{ scroll-padding-bottom: 8px; \}", css);
    }

    [Fact]
    public void Layout_breakpoints_follow_the_spec_1440_not_1400()
    {
        var css = Asset("css/site.css");
        Assert.DoesNotContain("1400px", css, StringComparison.Ordinal);
        Assert.Contains("@media (min-width: 1440px)", css, StringComparison.Ordinal);
    }

    [Fact]
    public void Lists_that_receive_loading_and_empty_states_are_real_lists_and_the_state_item_is_styled()
    {
        Assert.Contains(".state-item {", Asset("css/site.css"), StringComparison.Ordinal);
        // The lists these states are rendered into (E2E defect: #category-list had <div> children).
        Assert.Contains(@"<ul id=""category-list""", Page("index"), StringComparison.Ordinal);
        Assert.Contains(@"<ul id=""versions""", Page("app"), StringComparison.Ordinal);
    }

    [Fact]
    public void Client_search_rules_match_the_api()
    {
        var ui = Asset("js/ui.js");
        int Const(string name) => int.Parse(Regex.Match(ui, name + @" = (\d+)").Groups[1].Value, CultureInfo.InvariantCulture);
        // The rules themselves are exercised against SearchTerms.Parse and AppListQuery.Parse in SiteScriptBehaviourTests;
        // these constants and the stopword list are compared directly so a change on either side shows up here first.
        Assert.Equal(SearchTerms.MinQueryLength, Const("SEARCH_MIN_LENGTH"));
        Assert.Equal(SearchTerms.MaxQueryLength, Const("SEARCH_MAX_LENGTH"));
        Assert.Equal(SearchTerms.MinTokenLength, Const("SEARCH_MIN_TOKEN"));

        var list = Regex.Match(ui, @"var SEARCH_STOPWORDS = \[(?<w>[^\]]*)\]", RegexOptions.Singleline).Groups["w"].Value;
        var words = Regex.Matches(list, @"'([^']*)'").Select(m => m.Groups[1].Value).ToHashSet(StringComparer.Ordinal);
        Assert.True(SearchTerms.Stopwords.SetEquals(words), "ui.js stopwords differ from SearchTerms.Stopwords");
        Assert.Equal(AppListQuery.MaxUpdatedWithinDays, Const("UPDATED_WITHIN_MAX_DAYS"));
        Assert.Equal(64, Const("TAG_MAX_LENGTH")); // AppListQuery.Parse: "'tag' must be at most 64 characters."

        var slugs = Regex.Matches(Regex.Match(ui, @"var CATEGORY_SLUGS = \[(?<s>[^\]]*)\]").Groups["s"].Value, @"'([^']*)'").Select(m => m.Groups[1].Value);
        Assert.Equal(Enum.GetValues<IPAHub.Domain.AppCategory>().Select(IPAHub.Application.Normalization.Classifier.Slug).Order(), slugs.Order());
    }

    [Fact]
    public void Home_search_field_has_an_error_hint_and_uses_the_shared_search_rules()
    {
        Assert.Contains(@"aria-describedby=""home-q-error""", Page("index"), StringComparison.Ordinal);
        // Wiring only: the rules themselves are run against SearchTerms.Parse in SiteScriptBehaviourTests.
        Assert.Contains("ui.searchProblem(input.value)", Asset("js/pages/home.js"), StringComparison.Ordinal);
    }

    [Fact]
    public void Inputs_are_limited_the_way_the_api_limits_them()
    {
        foreach (var page in new[] { "explore", "games", "apps", "emulators", "utilities" })
        {
            var html = Page(page);
            Assert.Matches(@"<input[^>]*name=""tag""[^>]*maxlength=""64""", html);
            Assert.Matches(@"<input[^>]*id=""f-q""[^>]*aria-describedby=""f-q-error""", html);
            // The search is in the filter form but not in the panel that is collapsed on phones.
            Assert.InRange(html.IndexOf(@"id=""f-q""", StringComparison.Ordinal), html.IndexOf(@"id=""filters""", StringComparison.Ordinal),
                html.IndexOf(@"id=""filters-panel""", StringComparison.Ordinal));
            Assert.Contains(@"id=""f-q-error"" class=""invalid-feedback""", html, StringComparison.Ordinal);
        }

        Assert.Matches(@"<input[^>]*id=""s-q""[^>]*maxlength=""100""", Page("sources")); // QueryParams.LikeText default
    }

    [Fact]
    public void Source_copy_button_copies_the_full_url_including_its_query()
    {
        var js = Asset("js/pages/source.js");
        Assert.Contains("ui.copyField('source-url', name, ui.safeUrl(s.url) || '')", js, StringComparison.Ordinal);
        Assert.DoesNotContain("ui.displayUrl(s.url", js, StringComparison.Ordinal);
    }

    /// <summary>The focus behaviour itself is run in SiteScriptBehaviourTests; this only checks every paged list uses it.</summary>
    [Theory]
    [InlineData("js/pages/explore.js")]
    [InlineData("js/pages/updates.js")]
    [InlineData("js/pages/sources.js")]
    [InlineData("js/pages/source.js")]
    [InlineData("js/pages/app.js")]
    public void Every_load_more_button_uses_the_shared_focus_handling(string file) =>
        Assert.Contains("ui.loadMoreFocus(", Asset(file), StringComparison.Ordinal);

    [Fact]
    public void Install_page_says_when_a_repository_lists_no_apps()
    {
        var js = Asset("js/pages/install.js");
        Assert.Contains("$slot.append(entriesNote(repo.entries));", js, StringComparison.Ordinal);
        var note = JsFunction(js, "entriesNote");
        Assert.Contains("if (entries === 0)", note, StringComparison.Ordinal);
        Assert.Contains("currently lists no apps", note, StringComparison.Ordinal);
    }
}
