using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using IPAHub.Domain;

namespace IPAHub.UnitTests.Web;

/// <summary>
/// Static checks of the source detail page (/source/{id}): the stable hooks of the release contract, the shared
/// helpers it must use (feed block, labels, return link), honest texts for unknown values, the app list's URL state and
/// the rules for its page stylesheet. What the page does in a browser is checked by the end-to-end tests.
/// </summary>
public sealed partial class StaticSiteTests
{
    private static string SourcePage_Html() => Page("source");

    private static string SourcePage_Js() => Script("js/pages/source.js");

    private static string SourcePage_Css() => Asset("css/pages/source.css");

    private static readonly JsonSerializerOptions SourcePage_Json = new(JsonSerializerDefaults.Web);

    /// <summary>The script without comments, so a check for a removed construct is not fooled by a remark about it.</summary>
    private static string SourcePage_Code()
    {
        var js = Regex.Replace(SourcePage_Js(), @"/\*.*?\*/", "", RegexOptions.Singleline);
        return Regex.Replace(js, @"(?m)(^|\s)//.*$", "$1");
    }

    /// <summary>Text of a named function of the page script, up to the next top-level declaration in its IIFE.</summary>
    private static string SourcePage_Function(string js, string name)
    {
        var start = js.IndexOf("function " + name + "(", StringComparison.Ordinal);
        Assert.True(start >= 0, $"function {name} not found in source.js");
        var next = Regex.Match(js[(start + 1)..], @"\n  (?:function |/\*\*|/\* -|\$\(function)");
        return next.Success ? js.Substring(start, next.Index + 1) : js[start..];
    }

    private static List<string> SourcePage_OptionValues(string html, string selectId)
    {
        var select = Regex.Match(html, @"<select[^>]*id=""" + Regex.Escape(selectId) + @"""[^>]*>(?<opts>.*?)</select>", RegexOptions.Singleline);
        Assert.True(select.Success, selectId + " not found");
        return Regex.Matches(select.Groups["opts"].Value, @"<option value=""([^""]*)""").Select(m => m.Groups[1].Value).ToList();
    }

    /// <summary>(selector, declarations) of every rule in the page stylesheet, media queries flattened.</summary>
    private static List<(string Selector, string Body)> SourcePage_CssRules()
    {
        var css = Regex.Replace(SourcePage_Css(), @"/\*.*?\*/", "", RegexOptions.Singleline);
        css = Regex.Replace(css, @"@media[^{]*\{", "");
        return Regex.Matches(css, @"(?<sel>[^{}]+)\{(?<body>[^{}]*)\}")
            .Select(m => (m.Groups["sel"].Value.Trim(), m.Groups["body"].Value))
            .ToList();
    }

    [Fact]
    public void SourcePage_has_the_hooks_of_the_contract()
    {
        var html = SourcePage_Html();
        var js = SourcePage_Js();
        foreach (var hook in new[]
                 {
                     @"<a id=""source-back""", @"id=""source-header""", @"id=""source-status""", @"id=""source-counts""",
                     @"<section id=""source-feed""", @"<section id=""source-upstream""", @"id=""freshness""", @"id=""quality""",
                     @"id=""health""", @"<select class=""form-select"" id=""sa-category"" name=""category"">",
                     @"<select class=""form-select"" id=""sa-modification"" name=""modification"">", @"id=""source-apps""",
                     @"<button id=""apps-more""",
                 })
            Assert.Contains(hook, html, StringComparison.Ordinal);

        // Rows of the status block and the copy field are built by the script.
        foreach (var key in new[] { "fetch", "review", "rights" })
            Assert.Matches(@"statusRow\('" + key + "', '", js);
        Assert.Contains("attrs: { 'data-label': key }", js, StringComparison.Ordinal);
        // The Copy button's hidden text and the visible label are one string (WCAG 2.5.3: label in name).
        Assert.Contains("var name = \"Publisher's feed URL\";", js, StringComparison.Ordinal);
        Assert.Contains("ui.copyField('source-url', name, ui.safeUrl(s.url) || '')", js, StringComparison.Ordinal);
        Assert.Contains("attrs: { for: 'source-url' }, text: name }", js, StringComparison.Ordinal);
        Assert.DoesNotContain("'Source URL'", js, StringComparison.Ordinal);
        Assert.Contains("ui.labelLegend('label-legend')", js, StringComparison.Ordinal);
        // The legend creates #label-legend itself, so the markup must not carry that id a second time.
        Assert.DoesNotContain(@"id=""label-legend""", html, StringComparison.Ordinal);
    }

    [Fact]
    public void SourcePage_blocks_come_in_the_agreed_order()
    {
        var html = SourcePage_Html();
        string[] order =
        [
            @"id=""source-back""", @"id=""source-header""", @"id=""source-status""", @"id=""source-counts""", @"id=""source-feed""",
            @"id=""source-upstream""", @"id=""freshness""", @"id=""quality""", @"id=""health""", @"id=""sa-category""",
            @"id=""sa-modification""", @"id=""source-apps""", @"id=""apps-more""", @"id=""source-report""",
        ];
        var last = -1;
        foreach (var marker in order)
        {
            var at = html.IndexOf(marker, StringComparison.Ordinal);
            Assert.True(at > last, $"{marker} is missing or out of order");
            last = at;
        }

        // The feed block is always there once the page loads: not folded away in a <details>.
        var feed = Regex.Match(html, @"<section id=""source-feed""[^>]*>(?<b>.*?)</section>", RegexOptions.Singleline);
        Assert.True(feed.Success);
        Assert.DoesNotContain("<details", feed.Groups["b"].Value, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(">Add to your installer</h2>", feed.Groups["b"].Value, StringComparison.Ordinal);
        Assert.Contains("</i> Report this source</button>", html, StringComparison.Ordinal);
    }

    [Fact]
    public void SourcePage_links_its_stylesheet_after_the_site_stylesheet_and_keeps_its_script()
    {
        var html = SourcePage_Html();
        var site = html.IndexOf(@"<link rel=""stylesheet"" href=""/css/site.css"">", StringComparison.Ordinal);
        var page = html.IndexOf(@"<link rel=""stylesheet"" href=""/css/pages/source.css"">", StringComparison.Ordinal);
        Assert.True(site >= 0 && page > site, "source.css must be linked after site.css");
        // The dialog stylesheet every page carries sits between them (it merged at the same line as the page stylesheet).
        var sheets = Regex.Matches(html, @"<link rel=""stylesheet"" href=""([^""]+)"">").Select(m => m.Groups[1].Value).ToList();
        Assert.Equal(
            new[] { "/lib/bootstrap/bootstrap.min.css", "/shared/css/tokens.css", "/css/site.css", "/shared/css/dialogs.css", "/css/pages/source.css" },
            sheets);
        Assert.Contains(@"<script src=""/js/pages/source.js""></script>", html, StringComparison.Ordinal);
        Assert.DoesNotContain("og:url", html, StringComparison.Ordinal);
    }

    [Fact]
    public void SourcePage_sections_are_labelled_by_their_headings_and_filters_have_visible_labels()
    {
        var html = SourcePage_Html();
        // The only h1 is the source name, written by the script.
        Assert.DoesNotContain("<h1", html, StringComparison.OrdinalIgnoreCase);
        Assert.Single(Regex.Matches(SourcePage_Js(), @"el\('h1'"));

        var sections = Regex.Matches(html, @"<section\b[^>]*>");
        Assert.True(sections.Count >= 7);
        foreach (Match section in sections)
        {
            var labelledBy = Regex.Match(section.Value, @"aria-labelledby=""([^""]+)""");
            Assert.True(labelledBy.Success, section.Value + " has no aria-labelledby");
            Assert.Matches(@"<h2 id=""" + Regex.Escape(labelledBy.Groups[1].Value) + @"""", html);
        }

        Assert.Contains(@"<label class=""form-label sd-filter-label"" for=""sa-category"">Category</label>", html, StringComparison.Ordinal);
        Assert.Contains(@"<label class=""form-label sd-filter-label"" for=""sa-modification"">Build type</label>", html, StringComparison.Ordinal);
        Assert.Equal("", Assert.Single(SourcePage_OptionValues(html, "sa-category"))); // "All categories"; the rest comes from the source
        Assert.Contains(@"<option value="""">All categories</option>", html, StringComparison.Ordinal);

        // Build type: "Any" plus exactly the values the API accepts for ?modification=.
        var offered = SourcePage_OptionValues(html, "sa-modification");
        Assert.Equal("", offered[0]);
        Assert.Equal(Enum.GetNames<ModificationType>().Order(), offered.Skip(1).Order());
        foreach (var label in new[] { ">Any<", ">Original<", ">Open source<", ">Modified<", ">Not stated<" })
            Assert.Contains(label, html, StringComparison.Ordinal);
        Assert.Contains("Version and variant counts on these cards cover all sources of the app.", html, StringComparison.Ordinal);

        // The copy field gets a visible <label>, and that label is its accessible name.
        var js = SourcePage_Js();
        Assert.Contains(@"var name = ""Publisher's feed URL"";", js, StringComparison.Ordinal);
        Assert.Contains("attrs: { for: 'source-url' }, text: name }", js, StringComparison.Ordinal);
        Assert.Contains("input.removeAttribute('aria-label')", js, StringComparison.Ordinal);
    }

    [Fact]
    public void SourcePage_uses_the_shared_feed_block_labels_and_return_link()
    {
        var js = SourcePage_Js();
        Assert.Matches(@"ui\.feeds\.panel\(\{\s*filters: \{ sources: \[id\] \}, scope: 'published apps from ' \+ s\.name, idPrefix: 'sf',\s*emptyNote: s\.publishedAppCount !== 0[^\n]*\s*\}\)", js);
        Assert.Contains("ui.sourcesState.returnHref()", js, StringComparison.Ordinal);
        Assert.Contains("ui.rightsBadge(s.rights)", js, StringComparison.Ordinal);
        Assert.Contains("ui.labelLegend(", js, StringComparison.Ordinal);
        Assert.Contains("ui.statusBadge(s.status)", js, StringComparison.Ordinal);
        Assert.Contains("ui.trustBadge(s.trust)", js, StringComparison.Ordinal);
        Assert.Matches(@"ui\.appCard\(app, \{ verified: false, note: ", js);
        Assert.Matches(@"'Also in ' \+ fmt\.number\(others\) \+ ' other source' \+ \(others === 1 \? '' : 's'\)", js);
        Assert.Contains("ui.externalLink(url, 'Open feed', ", js, StringComparison.Ordinal);
        Assert.Contains("ui.appIcon(s.iconUrl, 56)", js, StringComparison.Ordinal);
        Assert.Contains("ui.announce('Source loaded')", js, StringComparison.Ordinal);
        Assert.Contains("ui.loadMoreFocus(", js, StringComparison.Ordinal);
        Assert.Contains("' · Sources · Sideload'", js, StringComparison.Ordinal);
    }

    /// <summary>A misspelt helper passes a syntax check, so every <c>ui.*</c> name the page calls must be one that ui.js
    /// exported before this release or that the release contract (section 4) adds.</summary>
    [Fact]
    public void SourcePage_calls_only_shared_helpers_that_exist()
    {
        string[] known =
        [
            // exported by ui.js before this release
            "ui.el", "ui.icons", "ui.safeUrl", "ui.externalLink", "ui.appIcon", "ui.time", "ui.announce", "ui.toast", "ui.busy",
            "ui.skeletonCards", "ui.skeletonLines", "ui.errorState", "ui.errorMessage", "ui.appFilterProblem", "ui.loadMoreFocus",
            "ui.emptyState", "ui.badge", "ui.statusBadge", "ui.trustBadge", "ui.appCard", "ui.params", "ui.setParams",
            "ui.idFromPath", "ui.copyField", "ui.reportDialog",
            // added by the release contract
            "ui.exactTime", "ui.rightsBadge", "ui.labelLegend", "ui.feeds.panel", "ui.sourcesState.returnHref",
        ];
        var used = Regex.Matches(SourcePage_Code(), @"\bui\.[A-Za-z]+(?:\.[A-Za-z]+)?").Select(m => m.Value).Distinct().ToList();
        foreach (var name in used) Assert.Contains(name, known);
        foreach (var name in new[] { "ui.feeds.panel", "ui.sourcesState.returnHref", "ui.rightsBadge", "ui.labelLegend", "ui.exactTime" })
            Assert.Contains(name, used);
        foreach (Match m in Regex.Matches(SourcePage_Code(), @"\b(?:IH\.api|fmt)\.[A-Za-z]+"))
            Assert.Contains(m.Value, new[]
            {
                "IH.api.get", "IH.api.isAbort", "fmt.number", "fmt.bytes", "fmt.date", "fmt.percent", "fmt.category", "fmt.format", "fmt.words",
            });
    }

    [Fact]
    public void SourcePage_no_longer_builds_feed_urls_or_hides_the_feed_block()
    {
        var js = SourcePage_Js();
        Assert.DoesNotContain("/custom/", js, StringComparison.Ordinal);
        Assert.DoesNotContain("installerLinks", js, StringComparison.Ordinal);
        Assert.DoesNotContain("repositoryAddLink", js, StringComparison.Ordinal);
        Assert.DoesNotContain("URLSearchParams", js, StringComparison.Ordinal);
        Assert.DoesNotContain("entryCount === 0", js, StringComparison.Ordinal);
    }

    /// <summary>The feed block is always rendered once the detail loads, and never folded away. The script builds its
    /// DOM with <c>el('details', …)</c>, not with markup, so the checks look for what the script can really contain.</summary>
    [Fact]
    public void SourcePage_feed_block_is_rendered_unconditionally_and_never_folded_or_hidden()
    {
        var code = SourcePage_Code();
        // renderFeed: the shared panel goes straight into its slot. No wrapper, no condition, no early exit, no hiding,
        // no dependence on a count.
        var render = SourcePage_Function(code, "renderFeed");
        Assert.Matches(@"\$\('#source-feed-panel'\)\.empty\(\)\.append\(ui\.feeds\.panel\(", render);
        Assert.DoesNotContain("'details'", render, StringComparison.Ordinal);
        Assert.DoesNotContain("'summary'", render, StringComparison.Ordinal);
        Assert.DoesNotMatch(@"\bel\(", render); // no element of its own around the panel
        Assert.DoesNotMatch(@"\b(return|if|else|switch)\b|\?|&&|\|\|", render);
        Assert.DoesNotMatch(@"d-none|hidden|\.hide\(|toggleClass|addClass", render);
        // The one use of a count is the wording of the block's "empty" line (emptyNote), never whether the block shows.
        Assert.Equal(1, Regex.Count(render, @"emptyNote: s\.publishedAppCount !== 0"));
        Assert.DoesNotMatch(@"(?i)count", render.Replace("emptyNote: s.publishedAppCount !== 0", "", StringComparison.Ordinal));

        // renderDetail calls it as a plain statement of its body, with nothing conditional before it.
        var detail = SourcePage_Function(code, "renderDetail");
        var call = Regex.Match(detail, @"(?m)^    renderFeed\(s\);\r?$");
        Assert.True(call.Success, "renderDetail must call renderFeed(s) as a top-level statement");
        Assert.DoesNotMatch(@"\b(return|if|else|switch|for|while|try)\b|\?|&&|\|\|", detail[..call.Index]);
        Assert.Equal(2, Regex.Count(code, @"\brenderFeed\(")); // the declaration and that one call

        // Nothing else in the script touches the block: its slot is only filled (skeleton, then panel), and the section
        // itself is never addressed. A source that is not found hides all of #source-content, which is a different case.
        Assert.DoesNotMatch(@"source-feed(?!-panel)", code);
        var slotUses = Regex.Count(code, @"source-feed-panel");
        var allowed = Regex.Count(code, @"\$\('#source-feed-panel'\)\.empty\(\)\.append\(ui\.feeds\.panel\(|ui\.busy\('#source-feed-panel', false\)|ui\.skeletonLines\('#source-feed-panel', 3\)");
        Assert.Equal(3, slotUses);
        Assert.Equal(slotUses, allowed);
        Assert.Contains("renderDetail(d);", SourcePage_Function(code, "load"), StringComparison.Ordinal);
    }

    [Fact]
    public void SourcePage_says_no_successful_fetch_yet_and_never_shows_a_missing_count_as_zero()
    {
        var js = SourcePage_Js();
        var calls = Regex.Matches(js, @"ui\.time\(s\.lastSuccessAt[^)]*\)");
        Assert.Equal(2, calls.Count); // status block and Freshness
        foreach (Match call in calls) Assert.EndsWith(", 'No successful fetch yet')", call.Value, StringComparison.Ordinal);
        Assert.Contains("ui.time(s.lastSuccessAt, 'Fetched', 'No successful fetch yet')", js, StringComparison.Ordinal);

        // Exact times are text next to the relative time, not only a title attribute.
        Assert.Contains("exactSuffix(s.lastSuccessAt)", js, StringComparison.Ordinal);
        Assert.Contains("exactLine(s.lastSuccessAt)", js, StringComparison.Ordinal);
        Assert.Contains("return exact ? ' (' + exact + ')' : null;", SourcePage_Function(js, "exactSuffix"), StringComparison.Ordinal);
        Assert.DoesNotMatch(@"\btitle:", SourcePage_Code());

        // Counts: each part only when the API sent a number.
        var status = SourcePage_Function(js, "renderStatus");
        Assert.Contains("if (known(s.publishedAppCount))", status, StringComparison.Ordinal);
        Assert.Contains("if (entriesKnown(s))", status, StringComparison.Ordinal);
        Assert.Contains("' published on Sideload'", status, StringComparison.Ordinal);
        Assert.Contains(@""" in the publisher's feed""", status, StringComparison.Ordinal);
        Assert.Contains(".toggleClass('d-none', !counts.length)", status, StringComparison.Ordinal);
        Assert.Contains("return typeof n === 'number' && isFinite(n);", SourcePage_Function(js, "known"), StringComparison.Ordinal);

        // Failed attempts and the last attempt.
        Assert.Contains("if (failures > 0)", status, StringComparison.Ordinal);
        Assert.Contains("' failed attempts in a row'", status, StringComparison.Ordinal);
        Assert.Contains("', last attempt '", status, StringComparison.Ordinal);
        Assert.Contains("ui.time(s.lastFetchAt)", status, StringComparison.Ordinal);
        // The rights row is left out when there is no badge for the value.
        Assert.Contains("if (rights) {", status, StringComparison.Ordinal);
        Assert.Contains("attrs: { href: '/transparency#rights' }, text: 'How listing works'", status, StringComparison.Ordinal);
    }

    [Fact]
    public void SourcePage_texts_describe_review_as_provenance_and_separate_the_two_feeds()
    {
        var html = SourcePage_Html();
        var js = SourcePage_Js();
        Assert.Contains("This adds a feed to your installer. The app cards below open pages on Sideload.", html, StringComparison.Ordinal);
        Assert.Contains(">Publisher's original feed</h2>", html, StringComparison.Ordinal);
        Assert.Contains("This is the publisher's own file. It is not filtered by Sideload's publication rules.", html, StringComparison.Ordinal);
        Assert.True(html.IndexOf(@"id=""source-feed""", StringComparison.Ordinal) < html.IndexOf("This is the publisher's own file.", StringComparison.Ordinal));

        Assert.Contains(@"""Reviewers confirmed this feed comes from the apps' publisher. This is not a security review.""", js, StringComparison.Ordinal);
        Assert.Contains("'Reviewed by the community. The publisher has not been confirmed.'", js, StringComparison.Ordinal);
        Assert.Contains("'Not reviewed yet.'", js, StringComparison.Ordinal);
        foreach (var label in new[] { "'Fetch status'", "'Publisher review'", "'Listing rights'" })
            Assert.Contains(label, js, StringComparison.Ordinal);
        Assert.Contains("the feed's content last differed from the previous fetch", js, StringComparison.Ordinal);
        Assert.DoesNotMatch(@"(?i)\bsafe\b", Regex.Replace(js, @"ui\.safeUrl", ""));
        Assert.DoesNotMatch(@"(?i)\bsafe\b", html);
    }

    [Fact]
    public void SourcePage_description_is_clamped_with_a_show_more_button()
    {
        var js = SourcePage_Js();
        var header = SourcePage_Function(js, "renderHeader");
        Assert.Contains("cls: 'sd-desc clamp-3 text-break'", header, StringComparison.Ordinal);
        Assert.Contains("'aria-expanded': 'false', 'aria-controls': 'source-description'", header, StringComparison.Ordinal);
        Assert.Contains("setDescriptionExpanded(toggle.getAttribute('aria-expanded') !== 'true');", header, StringComparison.Ordinal);
        Assert.Contains("description = { text: text, toggle: toggle, heading: title };", header, StringComparison.Ordinal);
        var set = SourcePage_Function(js, "setDescriptionExpanded");
        Assert.Contains("text.classList.toggle('clamp-3', !expand);", set, StringComparison.Ordinal);
        Assert.Contains("toggle.setAttribute('aria-expanded', expand ? 'true' : 'false');", set, StringComparison.Ordinal);
        Assert.Contains("expand ? 'Show less' : 'Show more'", set, StringComparison.Ordinal);
        // The button appears only while the clamp really hides text.
        Assert.Contains("text.scrollHeight <= text.clientHeight + 1", SourcePage_Function(js, "syncDescriptionToggle"), StringComparison.Ordinal);

        // "Show less": the clamp is measured again and the header is scrolled back into view, in that order and only
        // when collapsing. (What these calls do is run for real in the Node test below.)
        var code = SourcePage_Function(SourcePage_Code(), "setDescriptionExpanded");
        var collapseOnly = code.IndexOf("if (expand) return;", StringComparison.Ordinal);
        var sync = code.IndexOf("syncDescriptionToggle();", StringComparison.Ordinal);
        var scroll = code.IndexOf("document.getElementById('source-header').scrollIntoView({ block: 'nearest' });", StringComparison.Ordinal);
        Assert.True(collapseOnly >= 0 && sync > collapseOnly && scroll > sync, "collapse: re-check the clamp, then scroll the header into view");
        Assert.Contains("heading.focus({ preventScroll: true });", code, StringComparison.Ordinal);
        Assert.DoesNotContain("behavior:", code, StringComparison.Ordinal); // no forced smooth scrolling (reduced motion)
    }

    /// <summary>Runs <c>syncDescriptionToggle</c> and <c>setDescriptionExpanded</c> exactly as written in source.js
    /// under Node, against a stand-in header whose paragraph is three lines high while clamped.</summary>
    private static JsonNode SourcePage_RunDescription(object input)
    {
        var code = SourcePage_Code();
        var functions = SourcePage_Function(code, "syncDescriptionToggle") + "\n" + SourcePage_Function(code, "setDescriptionExpanded");
        const string Driver = """
            'use strict';
            const input = JSON.parse(process.env.SD_INPUT);
            const log = [];
            function node(name, classes) {
              const set = new Set(classes), attrs = {};
              return {
                name, textContent: '', scrollHeight: 0,
                get clientHeight() { return set.has('clamp-3') ? 72 : this.scrollHeight; },
                classList: {
                  contains: c => set.has(c),
                  toggle(c, force) { const on = force === undefined ? !set.has(c) : !!force; if (on) set.add(c); else set.delete(c); return on; }
                },
                classes: () => Array.from(set).sort(),
                hasAttribute: n => n in attrs,
                getAttribute: n => (n in attrs ? attrs[n] : null),
                setAttribute(n, v) { attrs[n] = String(v); },
                focus(o) { log.push({ call: 'focus', on: name, options: o === undefined ? null : o }); },
                scrollIntoView(o) { log.push({ call: 'scrollIntoView', on: name, options: o === undefined ? null : o }); }
              };
            }
            const text = node('text', ['sd-desc', 'clamp-3']), toggle = node('toggle', ['d-none']), title = node('title', []), header = node('header', []);
            toggle.setAttribute('aria-expanded', 'false');
            toggle.textContent = 'Show more';
            const description = { text, toggle, heading: title };
            const document = { getElementById: id => (id === 'source-header' ? header : null) };
            const api = new Function('description', 'document', process.env.SD_FUNCTIONS + '\nreturn { sync: syncDescriptionToggle, set: setDescriptionExpanded };')(description, document);
            const steps = [];
            for (const step of input.steps) {
              if (step.textHeight !== undefined) text.scrollHeight = step.textHeight;
              log.length = 0;
              if (step.action === 'sync') api.sync(); else api.set(step.action === 'expand');
              steps.push({
                expanded: toggle.getAttribute('aria-expanded'), label: toggle.textContent, clamped: text.classList.contains('clamp-3'),
                toggleHidden: toggle.classList.contains('d-none'), titleTabindex: title.getAttribute('tabindex'), calls: log.slice()
              });
            }
            process.stdout.write(JSON.stringify(steps));
            """;
        var psi = new ProcessStartInfo("node")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8,
        };
        psi.ArgumentList.Add("-"); // the driver comes from standard input
        psi.Environment["SD_INPUT"] = JsonSerializer.Serialize(input, SourcePage_Json);
        psi.Environment["SD_FUNCTIONS"] = functions;
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("node did not start");
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        using (var stdin = new StreamWriter(p.StandardInput.BaseStream, new System.Text.UTF8Encoding(false)))
            stdin.Write(Driver);
        if (!p.WaitForExit(60_000))
        {
            p.Kill(entireProcessTree: true);
            throw new TimeoutException("the description scenario did not finish in 60 s");
        }

        Assert.True(p.ExitCode == 0, "the description scenario failed:\n" + stderr.Result);
        return JsonNode.Parse(stdout.Result) ?? throw new InvalidOperationException("empty output");
    }

    private static string[] SourcePage_Calls(JsonNode step) =>
        step["calls"]!.AsArray().Select(c => $"{c!["call"]!.GetValue<string>()}:{c["on"]!.GetValue<string>()}:{c["options"]?.ToJsonString() ?? "null"}").ToArray();

    /// <summary>A 4000-character description is about 2000 px high on a phone. Closing it must bring the header back
    /// into view (the page does not scroll by itself), keep the button, and leave the focus where it is.</summary>
    [NodeFact]
    public void SourcePage_show_less_scrolls_the_header_back_into_view()
    {
        var steps = SourcePage_RunDescription(new
        {
            steps = new object[] { new { action = "sync", textHeight = 2000 }, new { action = "expand" }, new { action = "collapse" } },
        }).AsArray();

        Assert.False(steps[0]!["toggleHidden"]!.GetValue<bool>()); // the clamp hides text: "Show more" is offered

        var open = steps[1]!;
        Assert.Equal("true", open["expanded"]!.GetValue<string>());
        Assert.Equal("Show less", open["label"]!.GetValue<string>());
        Assert.False(open["clamped"]!.GetValue<bool>());
        Assert.Empty(SourcePage_Calls(open)); // opening never scrolls or moves the focus

        var closed = steps[2]!;
        Assert.Equal("false", closed["expanded"]!.GetValue<string>());
        Assert.Equal("Show more", closed["label"]!.GetValue<string>());
        Assert.True(closed["clamped"]!.GetValue<bool>());
        Assert.False(closed["toggleHidden"]!.GetValue<bool>());
        Assert.Null(closed["titleTabindex"]);
        Assert.Equal(new[] { "scrollIntoView:header:{\"block\":\"nearest\"}" }, SourcePage_Calls(closed));
    }

    /// <summary>The width changed while the description was open (rotation) and the text now fits in three lines:
    /// after "Show less" no "Show more" may stay that reveals nothing, and the focus goes to the source's name.</summary>
    [NodeFact]
    public void SourcePage_show_less_rechecks_the_clamp_and_moves_focus_when_the_button_goes()
    {
        var steps = SourcePage_RunDescription(new
        {
            steps = new object[]
            {
                new { action = "sync", textHeight = 2000 }, new { action = "expand" },
                new { action = "sync", textHeight = 60 }, // a resize while open leaves "Show less" alone
                new { action = "collapse" },
            },
        }).AsArray();

        var resized = steps[2]!;
        Assert.Equal("Show less", resized["label"]!.GetValue<string>());
        Assert.False(resized["toggleHidden"]!.GetValue<bool>());

        var closed = steps[3]!;
        Assert.Equal("false", closed["expanded"]!.GetValue<string>());
        Assert.True(closed["clamped"]!.GetValue<bool>());
        Assert.True(closed["toggleHidden"]!.GetValue<bool>());
        Assert.Equal("-1", closed["titleTabindex"]!.GetValue<string>());
        Assert.Equal(new[] { "focus:title:{\"preventScroll\":true}", "scrollIntoView:header:{\"block\":\"nearest\"}" }, SourcePage_Calls(closed));
    }

    [Fact]
    public void SourcePage_requests_start_together_and_a_missing_source_hides_the_rest()
    {
        var js = SourcePage_Js();
        var load = SourcePage_Function(js, "load");
        var detail = load.IndexOf("IH.api.get('/sources/' + id)", StringComparison.Ordinal);
        var health = load.IndexOf("loadHealth();", StringComparison.Ordinal);
        var apps = load.IndexOf("loadApps(true, false);", StringComparison.Ordinal);
        Assert.True(detail >= 0 && health > detail && apps > health, "detail, health and apps are requested in one go");
        // Neither list waits for the detail: they are not started from its success handler.
        Assert.DoesNotContain("loadHealth", SourcePage_Function(js, "renderDetail"), StringComparison.Ordinal);
        Assert.DoesNotContain("loadApps", SourcePage_Function(js, "renderDetail"), StringComparison.Ordinal);
        Assert.Contains("if (err && err.status === 404) { notFound(); return; }", load, StringComparison.Ordinal);
        Assert.Contains("ui.errorState('#source-header', err, load);", load, StringComparison.Ordinal);

        var notFound = SourcePage_Function(js, "notFound");
        Assert.Contains("'Source not found'", notFound, StringComparison.Ordinal);
        Assert.Contains("$('#source-content').addClass('d-none');", notFound, StringComparison.Ordinal);
        Assert.Contains("abortLists();", notFound, StringComparison.Ordinal);

        // A health failure stays inside #health.
        var loadHealth = SourcePage_Function(js, "loadHealth");
        Assert.Contains("ui.errorState('#health', err, loadHealth);", loadHealth, StringComparison.Ordinal);
        Assert.DoesNotContain("#source-status", loadHealth, StringComparison.Ordinal);
        Assert.DoesNotContain("#source-content", loadHealth, StringComparison.Ordinal);
    }

    [Fact]
    public void SourcePage_app_list_state_lives_in_the_url()
    {
        var js = SourcePage_Js();
        var read = SourcePage_Function(js, "readFilters");
        Assert.Contains("ui.appFilterProblem({ category: category })", read, StringComparison.Ordinal);
        Assert.Contains("m.toLowerCase() === wanted", read, StringComparison.Ordinal);
        Assert.Contains("ui.setParams(filters, false);", read, StringComparison.Ordinal); // rewrite, never a new history entry
        var names = Regex.Match(js, @"var MODIFICATIONS = \[(?<n>[^\]]*)\];").Groups["n"].Value;
        Assert.Equal(Enum.GetNames<ModificationType>().Order(), Regex.Matches(names, @"'([^']+)'").Select(m => m.Groups[1].Value).Order());

        Assert.Contains("ui.setParams(filters, true);", SourcePage_Function(js, "applyFilters"), StringComparison.Ordinal);
        Assert.Contains("window.addEventListener('popstate'", js, StringComparison.Ordinal);

        var apps = SourcePage_Function(js, "loadApps");
        Assert.Contains("if (appsController) appsController.abort();", apps, StringComparison.Ordinal);
        Assert.Contains("appsController = new AbortController();", apps, StringComparison.Ordinal);
        Assert.Contains("IH.api.get('/sources/' + id + '/apps', { limit: 24, cursor: cursor, category: category, modification: modification }, signal)", apps, StringComparison.Ordinal);
        Assert.Contains("if (IH.api.isAbort(err) || signal.aborted) return;", apps, StringComparison.Ordinal);
        Assert.Contains("ui.toast(ui.errorMessage(err), 'error');", apps, StringComparison.Ordinal);

        var empty = SourcePage_Function(js, "showNoApps");
        Assert.Contains("'No apps match these filters'", empty, StringComparison.Ordinal);
        Assert.Contains("text: 'Clear filters'", empty, StringComparison.Ordinal);
        Assert.Contains("'No published apps'", empty, StringComparison.Ordinal);
        Assert.Contains("document.getElementById('sa-category').focus();", SourcePage_Function(js, "clearFilters"), StringComparison.Ordinal);
    }

    [Fact]
    public void SourcePage_health_keeps_its_image_label_and_adds_a_key_a_list_and_a_focusable_table()
    {
        var health = SourcePage_Function(SourcePage_Js(), "renderHealth");
        Assert.Contains("cls: 'health-strip sd-strip', attrs: { role: 'img', 'aria-label': summary + ' (oldest to newest).' }", health, StringComparison.Ordinal);
        Assert.Contains("cls: 'sd-key'", health, StringComparison.Ordinal);
        Assert.Contains("[['ok', 'success'], ['warn', 'temporary failure'], ['fail', 'failure']]", SourcePage_Js(), StringComparison.Ordinal);
        Assert.Contains("el('ul', { cls: 'sd-log'", health, StringComparison.Ordinal);
        Assert.Contains("cls: 'table-responsive sd-log-table', attrs: { tabindex: '0', role: 'region', 'aria-labelledby': 'fetch-log-title' }", health, StringComparison.Ordinal);

        var rules = SourcePage_CssRules();
        Assert.Contains(rules, r => r.Selector == ".sd-strip" && Regex.IsMatch(r.Body, @"justify-content:\s*flex-end"));
        Assert.Contains(rules, r => r.Selector == ".sd-log-table" && Regex.IsMatch(r.Body, @"display:\s*none"));
        var css = SourcePage_Css();
        Assert.Matches(@"@media \(min-width: 576px\) \{\s*\.sd-log \{ display: none; \}\s*\.sd-log-table \{ display: block; \}\s*\}", css);
    }

    [Fact]
    public void SourcePage_stylesheet_follows_the_rules_for_page_stylesheets()
    {
        var css = SourcePage_Css();
        Assert.StartsWith("/*", css.TrimStart(), StringComparison.Ordinal);
        Assert.DoesNotContain("@import", css, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("1400px", css, StringComparison.Ordinal);
        Assert.DoesNotContain("!important", css, StringComparison.Ordinal);
        Assert.DoesNotMatch(@"outline\s*:\s*(none|0)\b", css);
        Assert.DoesNotMatch(@"url\(", css);
        var plain = Regex.Replace(css, @"/\*.*?\*/", "", RegexOptions.Singleline);
        Assert.DoesNotMatch(@"#[0-9A-Fa-f]{3,8}\b|\brgba?\(|\bhsla?\(", plain); // colours come from tokens only
        foreach (Match v in Regex.Matches(plain, @"var\(\s*(--[A-Za-z0-9-]+)"))
            Assert.StartsWith("--ih-", v.Groups[1].Value, StringComparison.Ordinal);
        var tokens = Asset("shared/css/tokens.css");
        foreach (Match v in Regex.Matches(plain, @"var\(\s*(--ih-[A-Za-z0-9-]+)"))
            Assert.Contains(v.Groups[1].Value + ":", tokens, StringComparison.Ordinal);

        var rules = SourcePage_CssRules();
        Assert.NotEmpty(rules);
        var html = SourcePage_Html();
        var js = SourcePage_Js();
        foreach (var (selector, _) in rules)
        {
            var classes = Regex.Matches(selector, @"\.([A-Za-z_][A-Za-z0-9_-]*)").Select(m => m.Groups[1].Value).ToList();
            Assert.True(classes.Count > 0, $"\"{selector}\" must target an sd- class");
            foreach (var cls in classes)
            {
                Assert.StartsWith("sd-", cls, StringComparison.Ordinal);
                // No dead rules: the class is used by the page or its script.
                Assert.True(Regex.IsMatch(html + js, @"[""' ]" + Regex.Escape(cls) + @"[""' ]"), $".{cls} is styled but never used");
            }

            foreach (var part in selector.Split(','))
                Assert.StartsWith(".sd-", part.Trim(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void SourcePage_layout_holds_on_narrow_screens()
    {
        var rules = SourcePage_CssRules();
        string Body(string selector) => string.Join(";", rules.Where(r => r.Selector == selector).Select(r => r.Body));

        // Header: icon and title on one row; the title can shrink and breaks anywhere; no minimum width.
        Assert.Matches(@"grid-template-columns:\s*auto minmax\(0, 1fr\)", Body(".sd-header"));
        Assert.Matches(@"min-width:\s*0", Body(".sd-title"));
        Assert.Matches(@"overflow-wrap:\s*anywhere", Body(".sd-title"));
        Assert.Matches(@"grid-column:\s*1 / -1", Body(".sd-desc-wrap"));
        Assert.Matches(@"overflow-wrap:\s*anywhere", Body(".sd-desc"));
        foreach (var (selector, body) in rules)
            Assert.False(Regex.IsMatch(body, @"min-width:\s*[1-9]"), $"\"{selector}\" sets a minimum width");
        var js = SourcePage_Js();
        Assert.DoesNotContain("app-header-body", js, StringComparison.Ordinal); // carries min-width: 220px in site.css
        Assert.Contains("cls: 'app-title sd-title'", js, StringComparison.Ordinal);

        // The shared feed block repeats the source's name and the cards show app names: both wrap unbroken text, and
        // the card grid's columns may shrink below their content.
        Assert.Matches(@"overflow-wrap:\s*anywhere", Body(".sd-feed"));
        Assert.Matches(@"overflow-wrap:\s*anywhere", Body(".sd-apps"));
        Assert.Matches(@"grid-template-columns:\s*minmax\(0, 1fr\)", Body(".sd-apps"));
        Assert.Contains(@"<div id=""source-feed-panel"" class=""sd-feed""", SourcePage_Html(), StringComparison.Ordinal);
        Assert.Contains(@"<div id=""source-apps"" class=""card-grid sd-apps""", SourcePage_Html(), StringComparison.Ordinal);

        // Targets: the back link and action buttons are 44 px high, Show more 40 px; actions are full width on phones.
        Assert.Matches(@"min-height:\s*44px", Body(".sd-back"));
        // The back link's box comes from one rule: site.css styles every breadcrumb link (inline-block, taller tap
        // area) with a selector that outranks .sd-back, so the page stylesheet only adds the height.
        Assert.DoesNotMatch(@"\b(display|align-items|justify-content|padding(-\w+)?|margin(-\w+)?)\s*:", Body(".sd-back"));
        Assert.Matches(@"nav\[aria-label=""Breadcrumb""\] a\s*\{[^}]*display:\s*inline-block", Asset("css/site.css"));
        Assert.Contains(@"<nav aria-label=""Breadcrumb"" class=""mb-2""><a id=""source-back"" class=""sd-back""", SourcePage_Html(), StringComparison.Ordinal);
        Assert.Matches(@"min-height:\s*44px", Body(".sd-action"));
        Assert.Matches(@"min-height:\s*40px", Body(".sd-desc-toggle"));
        var css = SourcePage_Css();
        Assert.Matches(@"@media \(max-width: 575\.98px\) \{\s*\.sd-action \{ width: 100%; \}\s*\}", css);
        Assert.Matches(@"@media \(max-width: 359\.98px\) \{\s*\.sd-facts \{ grid-template-columns: minmax\(0, 1fr\); \}\s*\}", css);
        Assert.Contains("cls: 'source-facts sd-facts'", js, StringComparison.Ordinal);
        // Status rows: label over value by default, two columns from 576 px.
        Assert.Matches(@"grid-template-columns:\s*minmax\(0, 1fr\)", rules.First(r => r.Selector == ".sd-status-row").Body);
        Assert.Matches(@"@media \(min-width: 576px\) \{\s*\.sd-status-row \{ grid-template-columns: 10rem minmax\(0, 1fr\);", css);

        var html = SourcePage_Html();
        Assert.Contains(@"<a id=""source-back"" class=""sd-back"" href=""/sources"">", html, StringComparison.Ordinal);
        Assert.Matches(@"<button id=""apps-more"" class=""[^""]*\bsd-action\b", html);
        Assert.Matches(@"<button id=""source-report"" class=""[^""]*\bsd-action\b", html);
    }
}
