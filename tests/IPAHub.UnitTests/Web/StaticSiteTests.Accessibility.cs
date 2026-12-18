using System.Globalization;
using System.Text.RegularExpressions;
using IPAHub.Infrastructure.ReadModels;

namespace IPAHub.UnitTests.Web;

/// <summary>
/// Regression checks for the public-site review (round 2): focus ring contrast, sticky bars not hiding focus, valid list
/// markup for loading/empty/error states, honest empty states, client-side search rules that match the API, fresh status
/// refreshes, full source URLs in Copy, focus kept when "Load more" hides, empty repositories explained, and the
/// spec's 1440 px breakpoint.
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

        // Visible in forced-colours mode too, where box-shadow is not painted.
        Assert.Matches(@":focus-visible\s*\{[^}]*outline:\s*2px solid transparent", css);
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
    public void Loading_empty_and_error_states_inside_a_list_are_wrapped_in_a_list_item()
    {
        var ui = Asset("js/ui.js");
        var host = JsFunction(ui, "stateHost");
        Assert.Contains("node.tagName === 'UL' || node.tagName === 'OL'", host, StringComparison.Ordinal);
        Assert.Contains("el('li', { cls: 'state-item' })", host, StringComparison.Ordinal);
        foreach (var fn in new[] { "skeletonCards", "skeletonLines", "errorState", "emptyState" })
        {
            var body = JsFunction(ui, fn);
            Assert.Contains("stateHost(container)", body, StringComparison.Ordinal);
            Assert.DoesNotContain("$(container).empty()", body, StringComparison.Ordinal);
        }

        Assert.Contains(".state-item {", Asset("css/site.css"), StringComparison.Ordinal);
        // The lists these states are rendered into (E2E defect: #category-list had <div> children).
        Assert.Contains(@"<ul id=""category-list""", Page("index"), StringComparison.Ordinal);
        Assert.Contains(@"<ul id=""versions""", Page("app"), StringComparison.Ordinal);
    }

    [Fact]
    public void Validation_errors_get_no_try_again_button()
    {
        var ui = Asset("js/ui.js");
        var retryable = JsFunction(ui, "isRetryable");
        Assert.Contains("status === 0 || status === 408 || status === 429 || status >= 500", retryable, StringComparison.Ordinal);
        Assert.Contains("if (onRetry && isRetryable(err))", JsFunction(ui, "errorState"), StringComparison.Ordinal);
    }

    [Fact]
    public void Client_search_rules_match_the_api()
    {
        var ui = Asset("js/ui.js");
        int Const(string name) => int.Parse(Regex.Match(ui, name + @" = (\d+)").Groups[1].Value, CultureInfo.InvariantCulture);
        Assert.Equal(SearchTerms.MinQueryLength, Const("SEARCH_MIN_LENGTH"));
        Assert.Equal(SearchTerms.MaxQueryLength, Const("SEARCH_MAX_LENGTH"));
        Assert.Equal(SearchTerms.MinTokenLength, Const("SEARCH_MIN_TOKEN"));

        var list = Regex.Match(ui, @"var SEARCH_STOPWORDS = \[(?<w>[^\]]*)\]", RegexOptions.Singleline).Groups["w"].Value;
        var words = Regex.Matches(list, @"'([^']*)'").Select(m => m.Groups[1].Value).ToHashSet(StringComparer.Ordinal);
        Assert.True(SearchTerms.Stopwords.SetEquals(words), "ui.js stopwords differ from SearchTerms.Stopwords");

        // The bundle-ID shortcut uses the same pattern as IPAHub.Domain.BundleIdentifier.
        Assert.Contains(@"var BUNDLE_ID = /^[A-Za-z0-9][A-Za-z0-9-]*(\.[A-Za-z0-9-]+)+$/;", ui, StringComparison.Ordinal);
        Assert.Contains(@"var SEARCH_TOKEN = /[\p{L}\p{Nd}_]+/gu;", ui, StringComparison.Ordinal);
    }

    [Fact]
    public void Explore_never_requests_search_text_the_api_rejects()
    {
        var js = Asset("js/pages/explore.js");
        Assert.Contains("ui.searchProblem(state.q)", JsFunction(js, "searchProblem"), StringComparison.Ordinal);
        var apply = JsFunction(js, "apply");
        Assert.True(apply.IndexOf("validate(state)", StringComparison.Ordinal) < apply.IndexOf("load(true)", StringComparison.Ordinal),
            "apply must validate before loading");
        var fromUrl = JsFunction(js, "loadFromUrl");
        Assert.True(fromUrl.IndexOf("showSearchHint(problem)", StringComparison.Ordinal) < fromUrl.IndexOf("load(true)", StringComparison.Ordinal));
        Assert.Matches(@"popstate', function \(\) \{\s*writeForm\(ui\.params\(\)\);\s*loadFromUrl\(\);", js);

        // The API's OsVersion rule rejects a major version of 0.
        var minOs = new Regex(Regex.Match(js, @"var MIN_OS = /(?<r>.+)/;").Groups["r"].Value);
        foreach (var ok in new[] { "1", "15", "15.4", "16.1.2", "01" }) Assert.Matches(minOs, ok);
        foreach (var bad in new[] { "0", "00", "0.5", "100", "1.2.3.4", "15." }) Assert.DoesNotMatch(minOs, bad);

        var home = Asset("js/pages/home.js");
        Assert.Contains("ui.searchProblem(input.value)", home, StringComparison.Ordinal);
        Assert.Contains(@"aria-describedby=""home-q-error""", Page("index"), StringComparison.Ordinal);
    }

    [Fact]
    public void Inputs_are_limited_the_way_the_api_limits_them()
    {
        foreach (var page in new[] { "explore", "games", "apps", "emulators", "utilities" })
        {
            var html = Page(page);
            Assert.Matches(@"<input[^>]*name=""tag""[^>]*maxlength=""64""", html);
            Assert.Matches(@"<input[^>]*id=""f-q""[^>]*aria-describedby=""f-q-error""", html);
            Assert.Contains(@"id=""f-q-error"" class=""invalid-feedback""", html, StringComparison.Ordinal);
        }

        Assert.Matches(@"<input[^>]*id=""s-q""[^>]*maxlength=""100""", Page("sources")); // QueryParams.LikeText default
    }

    [Fact]
    public void Empty_results_without_filters_say_nothing_is_published_instead_of_blaming_filters()
    {
        var explore = Asset("js/pages/explore.js");
        var empty = JsFunction(explore, "showEmpty");
        Assert.True(empty.IndexOf("if (n)", StringComparison.Ordinal) < empty.IndexOf("No apps match these filters", StringComparison.Ordinal));
        Assert.Contains("Nothing is published yet", empty, StringComparison.Ordinal);
        Assert.Contains("are published yet", empty, StringComparison.Ordinal);
        Assert.Contains("href: '/status'", empty, StringComparison.Ordinal);
        Assert.Contains("showEmpty(n)", explore, StringComparison.Ordinal);

        var updates = Asset("js/pages/updates.js");
        Assert.Contains("var filtered = !!(state().category || state().days);", updates, StringComparison.Ordinal);
        Assert.Contains("!loaded && filtered", updates, StringComparison.Ordinal);
        Assert.Contains("No releases are published yet", updates, StringComparison.Ordinal);
    }

    [Fact]
    public void Status_page_shows_a_failed_refresh_and_bypasses_the_browser_cache()
    {
        var api = Asset("js/api.js");
        Assert.Contains("if (options.fresh) init.cache = 'no-cache';", api, StringComparison.Ordinal);

        var js = Asset("js/pages/status.js");
        var refresh = JsFunction(js, "refresh");
        Assert.Contains("IH.api.get('/status', null, null, { fresh: true })", refresh, StringComparison.Ordinal);
        Assert.Contains("renderFailure(err)", refresh, StringComparison.Ordinal);
        Assert.DoesNotContain("ui.toast(", refresh, StringComparison.Ordinal);
        Assert.Contains("ok ? 'Status refreshed.' : 'Status could not be refreshed.'", refresh, StringComparison.Ordinal);

        var failure = JsFunction(js, "renderFailure");
        Assert.Contains("err.status === 503", failure, StringComparison.Ordinal);
        Assert.Contains("'Outage'", failure, StringComparison.Ordinal);
        Assert.Contains("'Status unknown'", failure, StringComparison.Ordinal);
        Assert.Contains("addClass('status-stale')", failure, StringComparison.Ordinal);
        Assert.Contains("fmt.dateTime(lastGoodAt)", failure, StringComparison.Ordinal);
        Assert.Contains("ui.announce('Status changed: '", JsFunction(js, "showOverall"), StringComparison.Ordinal);
        Assert.Contains("loadPublications(true)", js, StringComparison.Ordinal);
    }

    [Fact]
    public void Source_copy_button_copies_the_full_url_including_its_query()
    {
        var js = Asset("js/pages/source.js");
        Assert.Contains("ui.copyField('source-url', 'Source URL', ui.safeUrl(s.url) || '')", js, StringComparison.Ordinal);
        Assert.DoesNotContain("copyField('source-url', 'Source URL', ui.displayUrl", js, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("js/pages/explore.js", "$more")]
    [InlineData("js/pages/updates.js", "$more")]
    [InlineData("js/pages/sources.js", "$more")]
    [InlineData("js/pages/source.js", "$more")]
    [InlineData("js/pages/app.js", "$more")]
    public void Load_more_keeps_focus_when_the_button_hides(string file, string button)
    {
        var js = Asset(file);
        Assert.Contains($"var settleFocus = reset ? null : ui.loadMoreFocus({button});", js, StringComparison.Ordinal);
        Assert.Matches(@"if \(settleFocus\) settleFocus\(!!\w+, ", js);
        Assert.Contains("if (settleFocus) settleFocus(true);", js, StringComparison.Ordinal);

        var ui = Asset("js/ui.js");
        var settle = JsFunction(ui, "loadMoreFocus");
        Assert.Contains("document.activeElement === btn", settle, StringComparison.Ordinal);
        Assert.Contains("focusInto(firstNew) || focusInto(fallback)", settle, StringComparison.Ordinal);
    }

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
