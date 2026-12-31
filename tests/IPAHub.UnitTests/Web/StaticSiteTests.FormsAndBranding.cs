using System.Globalization;
using System.Text.RegularExpressions;
using IPAHub.Application.Publication.Custom;

namespace IPAHub.UnitTests.Web;

/// <summary>
/// Static checks for the repository builder's limits (they must match <see cref="CustomRepoQueryParser"/>, which rejects
/// anything beyond them), form error messages that are actually displayed, focus return from the report dialog, and
/// the public site's branding ("Sideload", full name "Sideload by WACNS", at https://sideload.wacns.com).
/// </summary>
public sealed partial class StaticSiteTests
{
    private const string SiteOrigin = "https://sideload.wacns.com";

    private static string Script(string relative) => File.ReadAllText(Path.Combine(WebRoot, relative.Replace('/', Path.DirectorySeparatorChar)));

    private static int JsConstant(string js, string name)
    {
        var m = Regex.Match(js, @"\bvar " + name + @" = (\d+);");
        Assert.True(m.Success, name + " is not declared in builder.js");
        return int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
    }

    [Fact]
    public void Builder_limits_match_the_server_parser()
    {
        var js = Script("js/pages/builder.js");
        Assert.Equal(CustomRepoQuery.MaxLimit, JsConstant(js, "MAX_LIMIT"));
        Assert.Equal(CustomRepoQuery.MaxSources, JsConstant(js, "MAX_SOURCES"));

        var html = Page("builder");
        var limitInput = Regex.Match(html, @"<input[^>]*id=""b-limit""[^>]*>").Value;
        Assert.Contains(@"min=""1""", limitInput, StringComparison.Ordinal);
        Assert.Contains($@"max=""{CustomRepoQuery.MaxLimit}""", limitInput, StringComparison.Ordinal);
        Assert.Contains($"1 to {CustomRepoQuery.MaxLimit}.", html, StringComparison.Ordinal);
        Assert.Contains($"Enter a whole number from 1 to {CustomRepoQuery.MaxLimit}.", html, StringComparison.Ordinal);
        Assert.Contains($"Up to {CustomRepoQuery.MaxSources} sources.", html, StringComparison.Ordinal);
        Assert.Contains($"Select at most {CustomRepoQuery.MaxSources} sources", html, StringComparison.Ordinal);

        foreach (var days in SelectOptionValues(html, "b-updated").Where(v => v.Length > 0))
        {
            var n = int.Parse(days, NumberStyles.None, CultureInfo.InvariantCulture);
            Assert.InRange(n, 1, CustomRepoQuery.MaxUpdatedWithinDays);
        }

        foreach (var score in SelectOptionValues(html, "b-score").Where(v => v.Length > 0))
            Assert.InRange(double.Parse(score, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture), 0, 100);
    }

    [Fact]
    public void Builder_offered_values_are_accepted_by_the_server_parser()
    {
        var html = Page("builder");
        var updated = SelectOptionValues(html, "b-updated").Where(v => v.Length > 0);
        var scores = SelectOptionValues(html, "b-score").Where(v => v.Length > 0);
        foreach (var installer in Regex.Matches(Regex.Match(html, @"<select[^>]*id=""b-installer""[^>]*>(?<o>.*?)</select>", RegexOptions.Singleline).Groups["o"].Value,
                     @"<option value=""([^""]+)""").Select(m => m.Groups[1].Value))
        foreach (var u in updated)
        foreach (var s in scores)
        {
            var query = new Dictionary<string, Microsoft.Extensions.Primitives.StringValues>
            {
                ["limit"] = CustomRepoQuery.MaxLimit.ToString(CultureInfo.InvariantCulture),
                ["updatedWithin"] = u,
                ["minScore"] = s,
                ["verified"] = "true",
                ["sources"] = string.Join(',', Enumerable.Range(1, CustomRepoQuery.MaxSources)),
            };
            var result = CustomRepoQueryParser.Parse(installer, query);
            Assert.True(result.IsValid, $"{installer}?updatedWithin={u}&minScore={s}: " + string.Join("; ", result.Errors.SelectMany(e => e.Value)));
        }
    }

    [Fact]
    public void Builder_offers_every_sort_the_server_knows_with_the_default_first()
    {
        var offered = SelectOptionValues(Page("builder"), "b-sort").ToList();
        Assert.Equal("", offered[0]); // the default: most recently updated, not written into the URL
        Assert.Equal(CustomRepoQueryParser.SortNames.Where(n => n != "updated").Order(StringComparer.Ordinal), offered.Skip(1).Order(StringComparer.Ordinal));
        foreach (var sort in offered.Skip(1))
            Assert.True(CustomRepoQueryParser.Parse("altstore", new Dictionary<string, Microsoft.Extensions.Primitives.StringValues> { ["sort"] = sort }).IsValid, sort);
    }

    [Fact]
    public void Builder_never_offers_a_url_beyond_the_limits()
    {
        var js = Script("js/pages/builder.js");
        // Both conditions gate the URL, the Copy button, the Preview link and the submit (copy) action.
        Assert.Contains("var sourcesOk = sources.length <= MAX_SOURCES;", js, StringComparison.Ordinal);
        Assert.Contains("var ok = limit.ok && sourcesOk;", js, StringComparison.Ordinal);
        Assert.Contains("var url = ok ? buildUrl(limit, sources) : '';", js, StringComparison.Ordinal);
        Assert.Contains("$('#custom-url-slot button').prop('disabled', !ok);", js, StringComparison.Ordinal);
        Assert.Contains("open.removeAttribute('href');", js, StringComparison.Ordinal);
        // Every copy path names the URL field, so a refused copy leaves it focused and selected (also after Enter).
        Assert.Contains("if (state.ok) { ui.copy(state.url, { input: document.getElementById('custom-url') }); return; }", js, StringComparison.Ordinal);
        Assert.DoesNotContain("ui.copy(state.url);", js, StringComparison.Ordinal);
        // A number input with unparseable text reports value '' and must not pass as "no limit".
        Assert.Contains("input.validity.badInput", js, StringComparison.Ordinal);
        // Errors are visible (not only aria-invalid) and announced once when the form becomes invalid.
        Assert.Contains("getElementById('b-sources-error').classList.toggle('d-block', !sourcesOk)", js, StringComparison.Ordinal);
        Assert.Contains("getElementById('custom-url-error').classList.toggle('d-block', !ok)", js, StringComparison.Ordinal);
        Assert.Contains("if (lastValid && !ok)", js, StringComparison.Ordinal);
        Assert.Contains("ui.announce(", js, StringComparison.Ordinal);
    }

    /// <summary>
    /// Bootstrap shows <c>.invalid-feedback</c> only as a following sibling of an <c>.is-invalid</c> control. Every
    /// feedback element must therefore be a later sibling of the control that references it, or be shown by a script
    /// that toggles <c>d-block</c> on it.
    /// </summary>
    [Fact]
    public void Every_validation_message_can_be_displayed()
    {
        var scripts = string.Concat(OwnFiles("*.js").Select(File.ReadAllText));
        var checkedAny = false;
        foreach (var file in OwnFiles("*.html"))
        {
            var html = File.ReadAllText(file);
            foreach (Match fb in Regex.Matches(html, @"<(?:div|p|span)\b[^>]*\bid=""(?<id>[^""]+)""[^>]*class=""[^""]*\binvalid-feedback\b[^""]*""[^>]*>"))
            {
                checkedAny = true;
                var id = fb.Groups["id"].Value;
                if (scripts.Contains($"getElementById('{id}').classList.toggle('d-block'", StringComparison.Ordinal)) continue;
                var control = Regex.Matches(html[..fb.Index], @"<(?:input|select|textarea)\b[^>]*aria-describedby=""[^""]*\b" + Regex.Escape(id) + @"\b[^""]*""[^>]*>")
                    .LastOrDefault();
                Assert.True(control is not null, $"{Path.GetFileName(file)}: #{id} has no control that references it");
                Assert.True(IsLaterSibling(html, control.Index + control.Length, fb.Index),
                    $"{Path.GetFileName(file)}: #{id} is not a sibling after its control, so Bootstrap never shows it");
            }
        }

        Assert.True(checkedAny);
    }

    [Fact]
    public void Transparency_report_start_error_sits_next_to_its_input()
    {
        var html = Page("transparency");
        var group = Regex.Match(html, @"<div class=""input-group has-validation"">(?<body>.*?)\n\s*</div>", RegexOptions.Singleline);
        Assert.True(group.Success, "the report-start input group needs has-validation");
        var body = group.Groups["body"].Value;
        Assert.True(body.IndexOf(@"id=""contact-target""", StringComparison.Ordinal) < body.IndexOf(@"id=""contact-target-error""", StringComparison.Ordinal));
        Assert.Contains(@"id=""contact-target-error"" class=""invalid-feedback""", body, StringComparison.Ordinal);
    }

    [Fact]
    public void Report_dialog_returns_focus_to_the_element_that_opened_it()
    {
        var js = Script("js/ui.js");
        var start = js.IndexOf("function reportDialog(", StringComparison.Ordinal);
        Assert.True(start >= 0);
        var end = js.IndexOf("/* ---------- theme toggle", start, StringComparison.Ordinal);
        var body = js[start..end];
        Assert.Contains("modal.addEventListener('hidden.bs.modal'", body, StringComparison.Ordinal);
        Assert.Contains("opener = document.activeElement;", body, StringComparison.Ordinal);
        Assert.Contains("document.contains(target)", body, StringComparison.Ordinal);
        Assert.Contains("target.focus()", body, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(PageNames))]
    public void Page_is_branded_sideload(string name)
    {
        var html = Page(name);
        var title = Regex.Match(html, @"<title>(?<t>[^<]*)</title>").Groups["t"].Value;
        if (name == "index") Assert.StartsWith("Sideload by WACNS", title, StringComparison.Ordinal);
        else Assert.EndsWith(" · Sideload", title, StringComparison.Ordinal);

        Assert.Contains(@"<a class=""brand"" href=""/"" aria-label=""Sideload by WACNS, home"">", html, StringComparison.Ordinal);
        Assert.Contains("<span>Sideload</span></a>", html, StringComparison.Ordinal);
        Assert.Matches(@"<footer\b[\s\S]*Sideload by WACNS lists app metadata[\s\S]*</footer>", html);

        Assert.Contains(@"<meta name=""application-name"" content=""Sideload"">", html, StringComparison.Ordinal);
        Assert.Contains(@"<meta property=""og:site_name"" content=""Sideload by WACNS"">", html, StringComparison.Ordinal);
        Assert.Contains($@"<meta property=""og:title"" content=""{title}"">", html, StringComparison.Ordinal);
        var description = Regex.Match(html, @"<meta name=""description"" content=""(?<d>[^""]*)"">").Groups["d"].Value;
        Assert.Contains($@"<meta property=""og:description"" content=""{description}"">", html, StringComparison.Ordinal);

        // Pages with a fixed address declare it on the public origin; per-item and error pages do not.
        var ogUrl = Regex.Match(html, @"<meta property=""og:url"" content=""(?<u>[^""]*)"">");
        if (name is "app" or "source" or "404") Assert.False(ogUrl.Success, name + " must not claim a fixed og:url");
        else Assert.Equal(SiteOrigin + (name == "index" ? "/" : "/" + name), ogUrl.Groups["u"].Value);

        Assert.DoesNotContain("IPAHub", html, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void About_page_names_the_operator_and_address()
    {
        var html = Page("about");
        Assert.Contains("<h1>About Sideload</h1>", html, StringComparison.Ordinal);
        Assert.Contains("Sideload by WACNS, at sideload.wacns.com", html, StringComparison.Ordinal);
    }

    [Fact]
    public void Scripts_show_no_old_product_name()
    {
        foreach (var file in OwnFiles("*.js"))
        {
            var js = Regex.Replace(File.ReadAllText(file), @"/\*.*?\*/", "", RegexOptions.Singleline);
            js = Regex.Replace(js, @"(?m)(^|\s)//.*$", "$1");
            // Code identifiers keep the project name; user-visible strings must not.
            js = js.Replace("window.IPAHubTheme", "", StringComparison.Ordinal).Replace("window.IPAHub", "", StringComparison.Ordinal);
            Assert.DoesNotContain("IPAHub", js, StringComparison.OrdinalIgnoreCase);
        }

        Assert.Contains("' · Sideload'", Script("js/pages/app.js"), StringComparison.Ordinal);
        Assert.Contains("' · Sources · Sideload'", Script("js/pages/source.js"), StringComparison.Ordinal);
        // The OpenAPI document's title is the server assembly name, so the API page must not display it.
        Assert.DoesNotContain("info.title", Script("js/pages/api-docs.js"), StringComparison.Ordinal);
        Assert.Contains("'Sideload public API'", Script("js/pages/api-docs.js"), StringComparison.Ordinal);
    }

    private static List<string> SelectOptionValues(string html, string selectId)
    {
        var select = Regex.Match(html, @"<select[^>]*id=""" + Regex.Escape(selectId) + @"""[^>]*>(?<opts>.*?)</select>", RegexOptions.Singleline);
        Assert.True(select.Success, selectId + " not found");
        return Regex.Matches(select.Groups["opts"].Value, @"<option value=""([^""]*)""").Select(m => m.Groups[1].Value).ToList();
    }

    private static readonly HashSet<string> VoidElements = new(StringComparer.OrdinalIgnoreCase)
        { "area", "base", "br", "col", "embed", "hr", "img", "input", "link", "meta", "source", "track", "wbr" };

    /// <summary>True when the markup between two positions opens and closes elements in balance without ever closing
    /// the parent, i.e. the element at <paramref name="to"/> is a later sibling of the one ending at <paramref name="from"/>.</summary>
    private static bool IsLaterSibling(string html, int from, int to)
    {
        var depth = 0;
        foreach (Match tag in Regex.Matches(html[from..to], @"<(?<close>/)?(?<name>[a-zA-Z][a-zA-Z0-9-]*)\b[^>]*?(?<self>/)?>"))
        {
            if (tag.Groups["close"].Success) depth--;
            else if (!VoidElements.Contains(tag.Groups["name"].Value) && !tag.Groups["self"].Success) depth++;
            if (depth < 0) return false;
        }

        return depth == 0;
    }
}
