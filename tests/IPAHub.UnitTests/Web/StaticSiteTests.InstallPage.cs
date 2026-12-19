using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using IPAHub.Contracts;

namespace IPAHub.UnitTests.Web;

/// <summary>
/// Static checks of the install page (/install): one section per installer with steps that match what the section
/// offers (an "Add to" button only where the installer has an add link), the remembered installer shown first through
/// the shared <c>ui.installers</c> helpers, the page stylesheet's rules, and the privacy notice that says what the
/// browser keeps. The last tests run the real script under Node against a small page model, for what text checks
/// cannot show: a control that was just used keeps its place on screen when its section moves first. What the page
/// does in a browser is checked by the end-to-end tests.
/// </summary>
public sealed partial class StaticSiteTests
{
    /// <summary>Installer key, display name, and whether the installer has an add link (a URL scheme).</summary>
    private static readonly (string Key, string Label, bool HasAddLink)[] InstallPage_Installers =
    [
        (InstallerKeys.AltStore, "AltStore", true),
        (InstallerKeys.SideStore, "SideStore", true),
        (InstallerKeys.LiveContainer, "LiveContainer", true),
        (InstallerKeys.Feather, "Feather", true),
        (InstallerKeys.ESign, "ESign", false),
        (InstallerKeys.KSign, "KSign", true),
        (InstallerKeys.Scarlet, "Scarlet", false),
    ];

    private const string InstallPage_LastStep = "The installer downloads the list; apps are installed from the publishers' links.";

    public static TheoryData<string, string, bool> InstallPage_InstallerData()
    {
        var data = new TheoryData<string, string, bool>();
        foreach (var (key, label, hasAddLink) in InstallPage_Installers) data.Add(key, label, hasAddLink);
        return data;
    }

    /// <summary>The whole &lt;section&gt; of one installer, opening tag included.</summary>
    private static string InstallPage_Section(string html, string key)
    {
        var m = Regex.Match(html, $@"<section\b[^>]*\bid=""install-{Regex.Escape(key)}""[^>]*>.*?</section>", RegexOptions.Singleline);
        Assert.True(m.Success, $"section #install-{key} not found");
        return m.Value;
    }

    /// <summary>Text of markup: tags removed, entities decoded, white space collapsed.</summary>
    private static string InstallPage_Text(string markup) =>
        Regex.Replace(WebUtility.HtmlDecode(Regex.Replace(markup, "<[^>]+>", "")), @"\s+", " ").Trim();

    private static List<string> InstallPage_Steps(string section)
    {
        var list = Assert.Single(Regex.Matches(section, @"<ol\b[^>]*>(?<b>.*?)</ol>", RegexOptions.Singleline));
        return Regex.Matches(list.Groups["b"].Value, @"<li\b[^>]*>(?<t>.*?)</li>", RegexOptions.Singleline)
            .Select(m => InstallPage_Text(m.Groups["t"].Value)).ToList();
    }

    private static int InstallPage_Count(string text, string value)
    {
        var count = 0;
        for (var i = text.IndexOf(value, StringComparison.Ordinal); i >= 0; i = text.IndexOf(value, i + value.Length, StringComparison.Ordinal)) count++;
        return count;
    }

    [Fact]
    public void InstallPage_lists_every_installer_once_in_key_order()
    {
        Assert.Equal(InstallerKeys.All, InstallPage_Installers.Select(i => i.Key));

        var html = Page("install");
        var sections = Regex.Matches(html, @"<section\b[^>]*\bdata-installer=""(?<k>[^""]+)""").Select(m => m.Groups["k"].Value).ToList();
        Assert.Equal(InstallerKeys.All, sections);

        // The table of contents names the same installers; its anchors are the sections' ids.
        var toc = Regex.Match(html, @"<nav\b[^>]*aria-label=""Installers""[^>]*>(?<b>.*?)</nav>", RegexOptions.Singleline);
        Assert.True(toc.Success, "installers navigation not found");
        Assert.Contains(@"id=""installer-toc""", toc.Value, StringComparison.Ordinal);
        var anchors = Regex.Matches(toc.Groups["b"].Value, @"<a href=""#install-(?<k>[a-z]+)"">(?<t>[^<]+)</a>")
            .Select(m => (m.Groups["k"].Value, m.Groups["t"].Value)).ToList();
        Assert.Equal(InstallPage_Installers.Select(i => (i.Key, i.Label)), anchors);

        // The list container holds the sections and nothing else, so "first child" is the installer shown first.
        var list = Regex.Match(html, @"<div\b[^>]*\bid=""installer-list""[^>]*>(?<b>.*?)</div>\s*</div>\s*</main>", RegexOptions.Singleline);
        Assert.True(list.Success, "#installer-list not found directly before the end of <main>");
        Assert.Equal("", Regex.Replace(list.Groups["b"].Value, @"<section\b.*?</section>", "", RegexOptions.Singleline).Trim());
        Assert.Equal(InstallerKeys.All.Count, Regex.Count(list.Groups["b"].Value, @"<section\b"));
    }

    [Theory]
    [MemberData(nameof(InstallPage_InstallerData))]
    public void InstallPage_section_has_its_heading_one_empty_url_slot_and_the_builder_link(string key, string label, bool hasAddLink)
    {
        var section = InstallPage_Section(Page("install"), key);
        var open = section[..(section.IndexOf('>') + 1)];
        Assert.Matches(@"class=""[^""]*\binstaller-card\b", open);
        Assert.Contains($@"data-installer=""{key}""", open, StringComparison.Ordinal);
        Assert.Contains($@"data-label=""{label}""", open, StringComparison.Ordinal);
        Assert.Contains($@"aria-labelledby=""install-{key}-title""", open, StringComparison.Ordinal);

        // One h2 that names the installer and nothing else: the "Your installer" marker is added by the script.
        var heading = Assert.Single(Regex.Matches(section, @"<h[1-6]\b[^>]*>.*?</h[1-6]>", RegexOptions.Singleline));
        Assert.Matches($@"^<h2\b[^>]*\bid=""install-{key}-title""", heading.Value);
        Assert.Equal(label, InstallPage_Text(heading.Value));
        Assert.Matches(@"class=""[^""]*\bins-title\b", heading.Value);

        // Exactly one slot, empty and marked busy in the markup: everything inside it comes from the script.
        Assert.Equal(1, Regex.Count(section, @"\brepo-url-slot\b"));
        var slot = Regex.Match(section, @"<div\b(?<a>[^>]*\brepo-url-slot\b[^>]*)></div>");
        Assert.True(slot.Success, $"{key}: the slot is not an empty <div>");
        Assert.Contains(@"aria-busy=""true""", slot.Groups["a"].Value, StringComparison.Ordinal);
        Assert.Matches(@"\bins-slot\b", slot.Groups["a"].Value);
        // The reserved loading height is the taller one only where an Add button will follow the URL field.
        Assert.Equal(hasAddLink, Regex.IsMatch(slot.Groups["a"].Value, @"\bins-slot-link\b"));

        // Static markup has no field and no deep link; the only link is the one to the builder.
        Assert.DoesNotContain("<input", section, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<button", section, StringComparison.OrdinalIgnoreCase);
        var link = Assert.Single(Regex.Matches(section, @"<a\b[^>]*>.*?</a>", RegexOptions.Singleline));
        Assert.Equal($@"<a href=""/builder?installer={key}"">Build a filtered {label} feed</a>", link.Value);
        Assert.True(section.IndexOf("repo-url-slot", StringComparison.Ordinal) < link.Index, $"{key}: the builder link comes after the slot");
    }

    [Theory]
    [MemberData(nameof(InstallPage_InstallerData))]
    public void InstallPage_steps_name_the_add_button_only_where_the_installer_has_an_add_link(string key, string label, bool hasAddLink)
    {
        var section = InstallPage_Section(Page("install"), key);
        var steps = InstallPage_Steps(section);
        Assert.Equal(3, steps.Count);
        Assert.Equal(InstallPage_LastStep, steps[2]);

        if (hasAddLink)
        {
            // What the installer does after the tap was not tried on a device (ui.js: handoff 'untested'), so the step
            // says what should happen and that it is unconfirmed; it never states it as a fact.
            Assert.Equal($"Tap Add to {label} below. It should open {label} and offer to add the feed; this has not been confirmed on a device.", steps[0]);
            Assert.DoesNotContain("Your installer opens", section, StringComparison.Ordinal);
            Assert.Equal($"If nothing opens, copy the feed URL and add it in {label} as a new source or repository. Menu names differ between versions.", steps[1]);
        }
        else
        {
            Assert.Equal("Copy the feed URL below.", steps[0]);
            Assert.Equal($"{label} has no add link. Open it and add the URL as a new source or repository.", steps[1]);
            // No step, and nothing else in the section, sends the reader to a button that is not there.
            var text = InstallPage_Text(section);
            Assert.DoesNotContain("Add to", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Tap ", text, StringComparison.Ordinal);
            Assert.DoesNotContain("button", text, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void InstallPage_intro_says_what_the_links_add_and_where_to_filter()
    {
        var html = Page("install");
        var head = Regex.Match(html, @"<div class=""page-head"">(?<b>.*?)</div>", RegexOptions.Singleline).Groups["b"].Value;
        Assert.Contains(
            "These links add Sideload's full catalog feed to your installer. To add one source or a filtered selection, use Sources or the Repository builder.",
            InstallPage_Text(head), StringComparison.Ordinal);
        Assert.Contains(@"<a class=""ins-link"" href=""/sources"">Sources</a>", head, StringComparison.Ordinal);
        Assert.Contains(@"<a class=""ins-link"" href=""/builder"">Repository builder</a>", head, StringComparison.Ordinal);
        Assert.Contains("Not yet tested on real devices", html, StringComparison.Ordinal);
    }

    [Fact]
    public void InstallPage_has_an_empty_status_note_above_the_list_and_loads_its_stylesheet()
    {
        var html = Page("install");

        // Empty in the markup (the script fills it), a status region, and before the list so the list holds only sections.
        var note = Regex.Match(html, @"<p\b(?<a>[^>]*\bid=""your-installer-note""[^>]*)></p>");
        Assert.True(note.Success, "p#your-installer-note is missing or not empty");
        Assert.Contains(@"role=""status""", note.Groups["a"].Value, StringComparison.Ordinal);
        Assert.Matches(@"<div class=""ins-note"">\s*<p\b[^>]*\bid=""your-installer-note""", html);
        Assert.True(note.Index < html.IndexOf(@"id=""installer-list""", StringComparison.Ordinal));
        Assert.True(html.IndexOf(@"id=""installer-toc""", StringComparison.Ordinal) < note.Index);

        // What the script adds for a remembered installer is not in the served page.
        foreach (var added in new[] { "forget-installer", "is-preferred", "ins-yours", "ins-preferred", "ins-note-on" })
            Assert.DoesNotContain(added, html, StringComparison.Ordinal);

        const string site = @"<link rel=""stylesheet"" href=""/css/site.css"">";
        const string page = @"<link rel=""stylesheet"" href=""/css/pages/install.css"">";
        Assert.Equal(1, InstallPage_Count(html, page));
        Assert.Contains(site, html, StringComparison.Ordinal);
        Assert.True(html.IndexOf(site, StringComparison.Ordinal) < html.IndexOf(page, StringComparison.Ordinal), "install.css must be linked after site.css");
        Assert.True(html.IndexOf(page, StringComparison.Ordinal) < html.IndexOf("</head>", StringComparison.Ordinal));
    }

    [Fact]
    public void InstallPage_script_shows_the_remembered_installer_first_through_the_shared_helpers()
    {
        var js = Script("js/pages/install.js");

        // The preference is read, cleared and followed only through ui.installers: the page has no storage code.
        Assert.Contains("ui.installers.preferred()", js, StringComparison.Ordinal);
        Assert.Contains("ui.installers.forget()", js, StringComparison.Ordinal);
        Assert.Contains("document.addEventListener('ih:installer'", js, StringComparison.Ordinal);
        // A choice made on the page takes over from ?installer=; the event of "forget" carries no key.
        Assert.Contains("if (e && e.detail && e.detail.key) urlKey = null;", js, StringComparison.Ordinal);
        Assert.DoesNotContain("localStorage", js, StringComparison.Ordinal);
        Assert.DoesNotContain("sessionStorage", js, StringComparison.Ordinal);
        Assert.DoesNotContain("ih-installer", js, StringComparison.Ordinal);

        // ?installer= is read and compared with the sections' data-installer; it is never put into a selector.
        Assert.Contains("ui.params().get('installer')", js, StringComparison.Ordinal);
        Assert.Contains("s.getAttribute('data-installer') === key", JsFunction(js, "sectionFor"), StringComparison.Ordinal);
        Assert.Contains("sectionFor(key) ? key : null", JsFunction(js, "keyFromUrl"), StringComparison.Ordinal);

        // The URL parameter wins, then the stored key; the marker and the note are for the stored one only.
        var apply = JsFunction(js, "applyOrder");
        Assert.Contains("var first = sectionFor(urlKey) || sectionFor(stored);", apply, StringComparison.Ordinal);
        Assert.Contains("var yours = !!first && first.getAttribute('data-installer') === stored;", apply, StringComparison.Ordinal);
        Assert.Contains("s.classList.toggle('is-preferred', s === first);", apply, StringComparison.Ordinal);
        Assert.Contains("placeMarker(yours ? first : null);", apply, StringComparison.Ordinal);
        Assert.Contains("renderNote(yours ? first : null);", apply, StringComparison.Ordinal);
        Assert.Contains("list.insertBefore(s, list.children[i] || null)", apply, StringComparison.Ordinal);
        // Moving a section must not lose the reader's place (what keepPlace does is run in the tests at the end).
        Assert.Contains("keepPlace(function () {", apply, StringComparison.Ordinal);
        // The control comes from the click itself, in the capture phase: before the handlers that move the section.
        Assert.Contains("document.addEventListener('click', notePressed, true);", JsFunction(js, "initOrder"), StringComparison.Ordinal);
        Assert.Contains("target.closest('a, button')", JsFunction(js, "notePressed"), StringComparison.Ordinal);
        // No scroll in this script is left to the page's smooth scrolling.
        Assert.Equal(1, InstallPage_Count(js, "window.scrollBy({ top: top, left: 0, behavior: 'instant' })"));
        Assert.Equal(2, InstallPage_Count(js, "scrollBy("));
        Assert.Equal(2, InstallPage_Count(js, "scrollIntoView("));
        Assert.DoesNotContain("scrollTo(", js, StringComparison.Ordinal);

        Assert.Contains("el('span', { cls: 'ins-yours', text: 'Your installer' })", js, StringComparison.Ordinal);
        Assert.Contains("'Showing ' + labelOf(section) + ' first because you chose it on this device.'", JsFunction(js, "renderNote"), StringComparison.Ordinal);
        Assert.Contains("document.getElementById('your-installer-note')", JsFunction(js, "renderNote"), StringComparison.Ordinal);
    }

    [Fact]
    public void InstallPage_change_button_forgets_the_installer_announces_it_and_keeps_focus_on_the_page()
    {
        var js = Script("js/pages/install.js");

        // Visible "Change", accessible name "Change installer", a real button with the contract's id.
        Assert.Contains("attrs: { type: 'button', id: 'forget-installer' } }, ['Change', ui.srOnly(' installer')]", js, StringComparison.Ordinal);
        Assert.Contains("changeButton.addEventListener('click', forgetInstaller);", js, StringComparison.Ordinal);

        var forget = JsFunction(js, "forgetInstaller");
        var cleared = forget.IndexOf("ui.installers.forget()", StringComparison.Ordinal);
        var applied = forget.IndexOf("applyOrder();", StringComparison.Ordinal);
        var announced = forget.IndexOf("ui.announce(", StringComparison.Ordinal);
        var focused = forget.IndexOf("ui.focusInto(", StringComparison.Ordinal);
        Assert.True(cleared >= 0 && cleared < applied && applied < announced && announced < focused, "forget, re-apply, announce, then move focus");
        // The button is removed with the note, so focus has to go somewhere that still exists.
        Assert.Contains("ui.focusInto(document.getElementById('installer-toc'))", forget, StringComparison.Ordinal);
        Assert.Contains("urlKey = null;", forget, StringComparison.Ordinal);
    }

    [Fact]
    public void InstallPage_slot_holds_the_copy_field_then_the_add_link_then_the_entries_note()
    {
        var js = Script("js/pages/install.js");
        var fill = JsFunction(js, "fill");

        var field = fill.IndexOf("ui.copyField('repo-' + key, label + ' feed URL', url)", StringComparison.Ordinal);
        var add = fill.IndexOf("ui.feeds.addLink(key, url, { scope: \"Sideload's full catalog feed\" })", StringComparison.Ordinal);
        var entries = fill.IndexOf("$slot.append(entriesNote(repo.entries));", StringComparison.Ordinal);
        Assert.True(field >= 0, "copy field");
        Assert.True(add > field, "the add link comes from ui.feeds.addLink, after the copy field");
        Assert.True(entries > add, "the entries note comes last");

        // One field per section: copyField is the only thing that creates an input.
        Assert.Equal(1, InstallPage_Count(js, "ui.copyField("));
        Assert.DoesNotContain("el('input'", js, StringComparison.Ordinal);
        // The link is the shared one (it remembers the installer itself); the page builds no deep link of its own.
        Assert.DoesNotContain("ui.repositoryAddLink(", js, StringComparison.Ordinal);
        Assert.DoesNotContain("://", js, StringComparison.Ordinal);
        Assert.Contains("if (add) {", fill, StringComparison.Ordinal);
        Assert.Contains("el('div', { cls: 'ins-add' }, [add])", fill, StringComparison.Ordinal);

        // Copy remembers the installer of its section. It is the page's only remember call: ?installer= never stores.
        Assert.Contains("$(field).find('button').on('click', function () { ui.installers.remember(key); });", fill, StringComparison.Ordinal);
        Assert.Equal(1, InstallPage_Count(js, "ui.installers.remember("));

        // States: skeleton while loading, the published-nothing text, and an error with retry in every slot.
        Assert.Contains("'No repository has been published yet. Check the Status page.'", fill, StringComparison.Ordinal);
        var load = JsFunction(js, "load");
        Assert.Contains("ui.skeletonLines(this, 1)", load, StringComparison.Ordinal);
        Assert.Contains("ui.errorState(this, err, load)", load, StringComparison.Ordinal);
        Assert.Contains("IH.api.get('/repositories')", load, StringComparison.Ordinal);
    }

    [Fact]
    public void InstallPage_privacy_notice_names_the_installer_and_session_storage()
    {
        var html = Page("transparency");
        var privacy = html[html.IndexOf(@"id=""privacy""", StringComparison.Ordinal)..html.IndexOf(@"id=""contact""", StringComparison.Ordinal)];
        var item = Regex.Match(privacy, @"<li><strong>No tracking cookies\.</strong>(?<t>.*?)</li>", RegexOptions.Singleline);
        Assert.True(item.Success, "the 'No tracking cookies' item is missing");

        var text = InstallPage_Text(item.Groups["t"].Value);
        Assert.Contains(
            "Your theme choice and, if you pick one, your installer are kept in your browser's local storage. " +
            "The Sources page keeps your last filters, scroll position and builder selection in session storage for the open tab. " +
            "No cookie carries these values and they are not uploaded as stored values. " +
            "What they describe is part of the addresses your browser requests: the installer you chose and a feed's filters are in that " +
            "feed's address (for example /custom/sidestore/limit=1000_sources=12.json), which a page with an Add to installer block " +
            "requests once to count the feed's entries, and your Sources filters and selected sources are in page and API addresses.",
            text, StringComparison.Ordinal);
        // The feed address, with the installer in its path, is requested and logged: the notice may not say nothing is sent.
        Assert.DoesNotContain("None of this is sent to the server", html, StringComparison.Ordinal);
        Assert.DoesNotContain("never sent to the server", html, StringComparison.Ordinal);
        Assert.Contains("installer", text, StringComparison.Ordinal);
        Assert.Contains("session storage", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Your theme choice is kept", html, StringComparison.Ordinal);
        Assert.Equal(5, Regex.Count(privacy, @"<li>"));
    }

    [Fact]
    public void InstallPage_stylesheet_uses_only_tokens_and_its_own_prefix()
    {
        var raw = Asset("css/pages/install.css");
        Assert.StartsWith("/*", raw.TrimStart(), StringComparison.Ordinal);
        var css = Regex.Replace(raw, @"/\*.*?\*/", "", RegexOptions.Singleline);

        Assert.DoesNotContain("@import", css, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("1400px", css, StringComparison.Ordinal);
        Assert.DoesNotContain("url(", css, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("!important", css, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotMatch(@"outline\s*:\s*(none|0)\b", css);

        // Colours come from the theme tokens: no literal colours and no variables other than --ih-*.
        Assert.DoesNotMatch(@"#[0-9A-Fa-f]{3,8}\b", css);
        Assert.DoesNotMatch(@"(?i)\b(rgb|rgba|hsl|hsla|oklch|oklab|lab|lch)\(", css);
        foreach (Match m in Regex.Matches(css, @"var\(\s*(?<n>--[A-Za-z0-9-]+)"))
            Assert.StartsWith("--ih-", m.Groups["n"].Value, StringComparison.Ordinal);
        Assert.DoesNotMatch(@"(?<![A-Za-z0-9-])--(?!ih-)[A-Za-z]", css); // no custom properties of its own or Bootstrap's

        var rules = CssRules(raw).ToList();
        Assert.NotEmpty(rules);
        foreach (var (_, selector, _) in rules)
        {
            Assert.DoesNotContain("#", selector, StringComparison.Ordinal);
            var bare = Regex.Replace(selector, @"\[[^\]]*\]", ""); // attribute values are not class names
            var classes = Regex.Matches(bare, @"\.(?<c>[A-Za-z_][A-Za-z0-9_-]*)").Select(m => m.Groups["c"].Value).ToList();
            Assert.True(classes.Count > 0, $"\"{selector}\" is not scoped by a page class");
            foreach (var c in classes) Assert.StartsWith("ins-", c, StringComparison.Ordinal);
        }

        foreach (var (media, _, _) in rules.Where(r => r.Media.Length > 0))
            Assert.Matches(@"^@media \((min|max)-width: \d+(\.\d+)?px\)$", media);
    }

    [Fact]
    public void InstallPage_stylesheet_sizes_the_actions_for_touch_and_lets_long_text_wrap()
    {
        var rules = CssRules(Asset("css/pages/install.css")).ToList();
        string Body(string selector, string media = "") =>
            Assert.Single(rules, r => r.Selector == selector && r.Media == media).Body;

        // Add button: 44 px high and full width on phones, as wide as its text from 576 px.
        var add = Body(".ins-add > a");
        Assert.Matches(@"min-height:\s*44px", add);
        Assert.Matches(@"width:\s*100%", add);
        Assert.Matches(@"width:\s*auto", Body(".ins-add > a", "@media (min-width: 576px)"));

        // "Change" is an action button: at least 40 px high.
        Assert.Matches(@"min-height:\s*40px", Body(".ins-change"));

        // The marker wraps under the installer's name instead of widening the page; long text may break anywhere.
        var title = Body(".ins-title");
        Assert.Matches(@"display:\s*flex", title);
        Assert.Matches(@"flex-wrap:\s*wrap", title);
        Assert.Matches(@"overflow-wrap:\s*anywhere", title);
        Assert.Matches(@"flex-wrap:\s*wrap", Body(".ins-note"));
        Assert.Matches(@"overflow-wrap:\s*anywhere", Body(".ins-note-text"));

        // The empty status paragraph takes no room, and it is never hidden (a hidden region is not announced).
        Assert.Matches(@"margin:\s*0", Body(".ins-note-text"));
        foreach (var (_, selector, body) in rules.Where(r => r.Selector.Contains("ins-note", StringComparison.Ordinal)))
            Assert.False(Regex.IsMatch(body, @"display:\s*none|visibility:\s*hidden"), $"\"{selector}\" hides the status note");
    }

    [Fact]
    public void InstallPage_classes_in_the_stylesheet_and_in_the_page_are_the_same_set()
    {
        var css = Regex.Replace(Asset("css/pages/install.css"), @"/\*.*?\*/", "", RegexOptions.Singleline);
        var styled = Regex.Matches(css, @"\.(?<c>ins-[a-z0-9-]+)").Select(m => m.Groups["c"].Value).ToHashSet(StringComparer.Ordinal);

        var html = Page("install");
        var js = Regex.Replace(Script("js/pages/install.js"), @"/\*.*?\*/|//[^\n]*", "", RegexOptions.Singleline);
        var used = Regex.Matches(html, @"class=""(?<v>[^""]*)""").SelectMany(m => m.Groups["v"].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .Concat(Regex.Matches(js, @"'(?<v>[^'\n]*\bins-[^'\n]*)'").SelectMany(m => m.Groups["v"].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries)))
            .Where(c => c.StartsWith("ins-", StringComparison.Ordinal))
            .ToHashSet(StringComparer.Ordinal);

        Assert.True(styled.SetEquals(used),
            "styled only: " + string.Join(", ", styled.Except(used).Order()) + "; used only: " + string.Join(", ", used.Except(styled).Order()));
    }

    /* ---------- the reader's place when a section moves (run under Node) ---------- */

    /// <summary>
    /// A page model for the real install.js: seven sections in the list, each with a Copy button, an Add link and a
    /// builder link, and a layout in which the top of a section follows from its place in the list and from the note
    /// above it. Clicks go through capture, target and bubble phases; taking a section out of the list drops focus
    /// inside it, as a browser does. Prints what each scenario observed.
    /// </summary>
    private const string InstallPage_Model = """
    'use strict';
    // Runs the real install.js against a small page model: seven sections in a list, a Copy button and an Add link in
    // each, and a layout in which a section's top depends on its place in the list and on the note above it.
    const fs = require('fs');
    const vm = require('vm');
    const source = fs.readFileSync(process.argv[2], 'utf8');
    const KEYS = ['altstore', 'sidestore', 'livecontainer', 'feather', 'esign', 'ksign', 'scarlet'];
    const LIST_TOP = 500, NOTE_HEIGHT = 60, SECTION_HEIGHT = 300, GAP = 16, CONTROL_TOP = 180;

    function page(opts) {
      const w = { scrollY: 0, stored: opts.stored || null, scrolls: [], focuses: [], views: [], announced: [], byId: {} };

      function listen(node, type, fn, capture) { node.listeners.push({ type: type, fn: fn, capture: !!capture }); }
      function fire(node, e, phase) {
        node.listeners.slice().forEach(function (l) {
          if (l.type !== e.type) return;
          if (phase === 'capture' ? l.capture : phase === 'bubble' ? !l.capture : true) l.fn(e);
        });
      }
      function dispatch(target, type, detail) {
        const path = [];
        for (let n = target === document ? null : target.parentNode; n; n = n.parentNode) path.unshift(n);
        if (target !== document) path.unshift(document);
        const e = { type: type, target: target, detail: detail };
        path.forEach(function (n) { fire(n, e, 'capture'); });
        fire(target, e, 'target');
        path.reverse().forEach(function (n) { fire(n, e, 'bubble'); });
      }

      class El {
        constructor(tag) {
          const classes = new Set();
          this.nodeType = 1; this.tagName = tag.toUpperCase(); this.id = ''; this.textContent = '';
          this.children = []; this.parentNode = null; this.attrs = {}; this.listeners = [];
          this.classList = {
            toggle: function (c, on) { if (on) classes.add(c); else classes.delete(c); },
            contains: function (c) { return classes.has(c); }
          };
        }
        setAttribute(n, v) { this.attrs[n] = String(v); if (n === 'id') { this.id = String(v); w.byId[this.id] = this; } }
        getAttribute(n) { return Object.prototype.hasOwnProperty.call(this.attrs, n) ? this.attrs[n] : null; }
        hasAttribute(n) { return Object.prototype.hasOwnProperty.call(this.attrs, n); }
        contains(n) { for (; n; n = n.parentNode) if (n === this) return true; return false; }
        appendChild(n) { return this.insertBefore(n, null); }
        insertBefore(n, ref) {
          if (n.parentNode) n.parentNode.removeChild(n);
          this.children.splice(ref ? this.children.indexOf(ref) : this.children.length, 0, n);
          n.parentNode = this;
          return n;
        }
        removeChild(n) {
          this.children.splice(this.children.indexOf(n), 1);
          n.parentNode = null;
          // A browser drops focus when the focused element, or a section around it, is taken out of the page.
          if (n.nodeType === 1 && n.contains(document.activeElement)) document.activeElement = document.body;
          return n;
        }
        querySelector(tag) {
          for (const c of this.children) {
            if (c.nodeType !== 1) continue;
            if (c.tagName === tag.toUpperCase()) return c;
            const inner = c.querySelector(tag);
            if (inner) return inner;
          }
          return null;
        }
        closest(selector) {
          const tags = selector.split(',').map(function (t) { return t.trim().toUpperCase(); });
          for (let n = this; n && n.nodeType === 1; n = n.parentNode) if (tags.indexOf(n.tagName) >= 0) return n;
          return null;
        }
        addEventListener(type, fn, capture) { listen(this, type, fn, capture); }
        focus(o) { w.focuses.push({ id: this.id, preventScroll: !!(o && o.preventScroll) }); document.activeElement = this; }
        scrollIntoView(o) {
          w.views.push({ id: this.id, options: o === undefined ? null : o });
          if (o && opts.oldEngine && o.behavior === 'instant') throw new TypeError("'instant' is not a valid ScrollBehavior");
        }
        getBoundingClientRect() { return { top: w.top(this) - w.scrollY }; }
      }

      function make(tag, id, parent) {
        const e = new El(tag);
        if (id) e.setAttribute('id', id);
        if (parent) parent.appendChild(e);
        return e;
      }

      const document = {
        listeners: [], body: null, activeElement: null,
        getElementById: function (id) { const e = w.byId[id]; return e && document.body.contains(e) ? e : null; },
        createTextNode: function (text) { return { nodeType: 3, textContent: text, parentNode: null }; },
        addEventListener: function (type, fn, capture) { listen(document, type, fn, capture); }
      };
      document.body = make('body', '', null);
      document.activeElement = document.body;
      make('nav', 'installer-toc', document.body);
      const box = make('div', '', document.body);
      make('p', 'your-installer-note', box);
      const list = make('div', 'installer-list', document.body);

      // Document position of a section, or of a control inside one: both depend on the order and on the note.
      w.top = function (node) {
        let section = node;
        while (section && section.parentNode !== list) section = section.parentNode;
        if (!section) return 0;
        const note = box.classList.contains('ins-note-on') ? NOTE_HEIGHT : 0;
        return LIST_TOP + note + list.children.indexOf(section) * (SECTION_HEIGHT + GAP) + (node === section ? 0 : CONTROL_TOP);
      };

      const window = {
        listeners: [], document: document, location: { hash: opts.hash || '', search: opts.search || '' },
        addEventListener: function (type, fn, capture) { listen(window, type, fn, capture); },
        scrollBy: function (a, b) {
          const options = typeof a === 'object' && a !== null;
          w.scrolls.push(options ? { top: a.top, left: a.left, behavior: a.behavior } : { x: a, y: b });
          if (options && opts.oldEngine && a.behavior === 'instant') throw new TypeError("'instant' is not a valid ScrollBehavior");
          w.scrollY = Math.max(0, w.scrollY + (options ? a.top : b));
        }
      };

      const installers = {
        preferred: function () { return w.stored; },
        label: function (key) { return key ? key.toUpperCase() : ''; },
        get: function (key) { return KEYS.indexOf(key) >= 0 ? { key: key } : null; },
        remember: function (key) { w.stored = key; dispatch(document, 'ih:installer', { key: key }); return true; },
        forget: function () { w.stored = null; dispatch(document, 'ih:installer', { key: null }); }
      };
      const ui = {
        installers: installers,
        el: function (tag, o, kids) {
          const e = new El(tag);
          o = o || {};
          (o.cls || '').split(' ').filter(Boolean).forEach(function (c) { e.classList.toggle(c, true); });
          if (o.text) e.textContent = o.text;
          Object.keys(o.attrs || {}).forEach(function (n) { e.setAttribute(n, o.attrs[n]); });
          (kids || []).forEach(function (k) { if (typeof k === 'string') e.textContent += k; else e.appendChild(k); });
          return e;
        },
        srOnly: function (text) { const e = new El('span'); e.textContent = text; return e; },
        params: function () { return new URLSearchParams(window.location.search); },
        focusInto: function (node) { if (!node) return false; node.focus(); return true; },
        announce: function (text) { w.announced.push(text); },
        toast: function () {}, icons: function () {}, busy: function () {}, skeletonLines: function () {},
        safeUrl: function (u) { return u; }
      };

      // What the page puts into a section's slot: Copy remembers the installer of its section, and so does the Add link.
      KEYS.forEach(function (key) {
        const section = make('section', 'install-' + key, list);
        section.setAttribute('data-installer', key);
        make('h2', '', section);
        const copy = make('button', 'copy-' + key, section);
        const add = make('a', 'add-' + key, section);
        make('span', 'add-text-' + key, add);
        make('a', 'builder-' + key, section);
        [copy, add].forEach(function (c) { c.addEventListener('click', function () { installers.remember(key); }); });
      });

      const ready = [];
      const jQuery = function (arg) {
        if (typeof arg === 'function') { ready.push(arg); return undefined; }
        return { each: function () { return this; } }; // no slots: this run is about the order, not about the feeds
      };
      window.jQuery = jQuery;
      window.IPAHub = { ui: ui, fmt: {}, api: { get: function () { return new Promise(function () {}); } } };
      vm.runInNewContext(source, { window: window, document: document, URL: URL, URLSearchParams: URLSearchParams });
      ready.forEach(function (fn) { fn(); });

      w.el = function (id) { return w.byId[id]; };
      /** Scrolls so that the element sits at this distance from the top of the viewport. */
      w.place = function (id, top) { w.scrollY = w.top(w.el(id)) - top; };
      w.focusOn = function (id) { document.activeElement = w.el(id); };
      w.click = function (id) { dispatch(w.el(id), 'click'); };
      w.restore = function () { fire(window, { type: 'pageshow', persisted: true }, 'target'); };
      w.report = function (id) {
        return {
          top: id ? w.el(id).getBoundingClientRect().top : null,
          order: list.children.map(function (s) { return s.getAttribute('data-installer'); }),
          scrolls: w.scrolls.slice(), focuses: w.focuses.slice(), views: w.views.slice(), announced: w.announced.length,
          active: document.activeElement === document.body ? 'body' : document.activeElement.id,
          note: box.classList.contains('ins-note-on'), stored: w.stored
        };
      };
      return w;
    }

    const out = {};
    let p;

    // iPhone: a tap focuses nothing. Copy in the sixth section.
    p = page({}); p.place('copy-ksign', 400); p.click('copy-ksign'); out.tapCopy = p.report('copy-ksign');

    // The same for the Add link, tapped on the text inside it.
    p = page({}); p.place('add-ksign', 400); p.click('add-text-ksign'); out.tapAdd = p.report('add-ksign');

    // A browser that focuses the button it clicks.
    p = page({}); p.place('copy-ksign', 400); p.focusOn('copy-ksign'); p.click('copy-ksign'); out.focusedClick = p.report('copy-ksign');

    // Keyboard focus rests in one section while another section's button is tapped: the tapped one is held.
    p = page({}); p.place('copy-ksign', 400); p.focusOn('copy-feather'); p.click('copy-ksign'); out.tapWhileFocusElsewhere = p.report('copy-ksign');

    // An engine whose scrollBy does not take behavior: 'instant'.
    p = page({ oldEngine: true }); p.place('copy-ksign', 400); p.click('copy-ksign'); out.oldEngine = p.report('copy-ksign');

    // The installer that is already first: nothing moves, nothing scrolls.
    p = page({ stored: 'ksign' }); p.place('copy-ksign', 300); p.click('copy-ksign'); out.alreadyFirst = p.report('copy-ksign');

    // "Change" after a tap in the list: the earlier tap is not held any more.
    p = page({ stored: 'ksign' }); p.place('copy-esign', 400); p.click('copy-esign');
    out.beforeChange = p.report('copy-esign'); p.click('forget-installer'); out.afterChange = p.report(null);

    // Back-forward cache: the choice changed on another page. No click counts; a focused control is held.
    p = page({}); p.place('builder-altstore', 400); p.click('builder-altstore'); p.stored = 'scarlet'; p.restore(); out.restoredAfterClick = p.report('builder-altstore');
    p = page({}); p.place('copy-feather', 400); p.focusOn('copy-feather'); p.stored = 'feather'; p.restore(); out.restoredWithFocus = p.report('copy-feather');

    // First view: remembered installer first, nothing pressed or focused; with a fragment, the moved section is shown.
    p = page({ stored: 'ksign' }); out.firstView = p.report(null);
    p = page({ stored: 'ksign', hash: '#install-ksign' }); out.firstViewWithFragment = p.report(null);
    p = page({ stored: 'ksign', hash: '#install-ksign', oldEngine: true }); out.firstViewWithFragmentOldEngine = p.report(null);

    process.stdout.write(JSON.stringify(out));
    """;

    private static readonly Lazy<JsonNode> InstallPage_ModelRun = new(() =>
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
        psi.ArgumentList.Add("-"); // the script comes from standard input
        psi.ArgumentList.Add(Path.Combine(WebRoot, "js", "pages", "install.js"));

        using var p = Process.Start(psi) ?? throw new InvalidOperationException("node did not start");
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        using (var stdin = new StreamWriter(p.StandardInput.BaseStream, new UTF8Encoding(false)))
            stdin.Write(InstallPage_Model);
        if (!p.WaitForExit(60_000))
        {
            p.Kill(entireProcessTree: true);
            throw new TimeoutException("the install page model did not finish in 60 s");
        }

        Assert.True(p.ExitCode == 0, "the install page model failed:\n" + stderr.Result);
        return JsonNode.Parse(stdout.Result) ?? throw new InvalidOperationException("empty output of the install page model");
    });

    private static JsonNode InstallPage_Scenario(string name) =>
        InstallPage_ModelRun.Value[name] ?? throw new InvalidOperationException($"scenario {name} is missing");

    private static double InstallPage_Top(JsonNode scenario) => scenario["top"]!.GetValue<double>();

    private static List<string> InstallPage_Order(JsonNode scenario) => scenario["order"]!.AsArray().Select(n => n!.GetValue<string>()).ToList();

    /// <summary>The one scroll of a scenario: the options form, not animated, by exactly this much.</summary>
    private static void InstallPage_AssertOneInstantScroll(JsonNode scenario, double top)
    {
        var scroll = Assert.Single(scenario["scrolls"]!.AsArray())!;
        Assert.Equal("instant", scroll["behavior"]?.GetValue<string>());
        Assert.Equal(0, scroll["left"]!.GetValue<double>());
        Assert.Equal(top, scroll["top"]!.GetValue<double>());
    }

    // In the model a section with the gap below it is 316 px and the note above the list is 60 px, so the sixth section
    // moving first while the note appears takes a control in it 5 * 316 - 60 = 1520 px up the page.
    [NodeFact]
    public void InstallPage_a_tapped_control_stays_where_it_is_when_nothing_has_focus()
    {
        // Safari does not focus a button or link that is tapped: document.activeElement is <body> throughout.
        // The Copy button, then the Add link tapped on the text inside it.
        foreach (var name in new[] { "tapCopy", "tapAdd" })
        {
            var s = InstallPage_Scenario(name);
            Assert.Equal("ksign", InstallPage_Order(s)[0]);
            Assert.True(s["note"]!.GetValue<bool>());
            Assert.Equal(400, InstallPage_Top(s)); // where it was before the tap
            InstallPage_AssertOneInstantScroll(s, -1520);
            // Focus is not pushed onto a control that did not have it.
            Assert.Empty(s["focuses"]!.AsArray());
            Assert.Equal("body", s["active"]!.GetValue<string>());
        }
    }

    [NodeFact]
    public void InstallPage_a_focused_control_keeps_focus_and_place_and_a_tap_elsewhere_wins_over_focus()
    {
        // A browser that focuses what it clicks: moving the section drops focus, and the control gets it back unscrolled.
        var clicked = InstallPage_Scenario("focusedClick");
        Assert.Equal(400, InstallPage_Top(clicked));
        InstallPage_AssertOneInstantScroll(clicked, -1520);
        Assert.Equal("copy-ksign", clicked["active"]!.GetValue<string>());
        var focus = Assert.Single(clicked["focuses"]!.AsArray())!;
        Assert.Equal("copy-ksign", focus["id"]!.GetValue<string>());
        Assert.True(focus["preventScroll"]!.GetValue<bool>());

        // Keyboard focus rests in Feather while KSign's Copy is tapped: the tapped button is held, focus stays put.
        var elsewhere = InstallPage_Scenario("tapWhileFocusElsewhere");
        Assert.Equal(400, InstallPage_Top(elsewhere));
        InstallPage_AssertOneInstantScroll(elsewhere, -1520);
        Assert.Equal("copy-feather", elsewhere["active"]!.GetValue<string>());
        Assert.Empty(elsewhere["focuses"]!.AsArray());
    }

    [NodeFact]
    public void InstallPage_scrolling_after_a_move_is_not_animated_and_survives_an_engine_without_instant()
    {
        // scrollBy({ behavior: 'instant' }) throws there: the plain form follows, and the control still keeps its place.
        var old = InstallPage_Scenario("oldEngine");
        Assert.Equal(400, InstallPage_Top(old));
        var scrolls = old["scrolls"]!.AsArray();
        Assert.Equal(2, scrolls.Count);
        Assert.Equal("instant", scrolls[0]!["behavior"]?.GetValue<string>());
        Assert.Equal(0, scrolls[1]!["x"]!.GetValue<double>());
        Assert.Equal(-1520, scrolls[1]!["y"]!.GetValue<double>());

        // A fragment (#install-ksign) whose section moved first is brought back into view, also without animation.
        var view = Assert.Single(InstallPage_Scenario("firstViewWithFragment")["views"]!.AsArray())!;
        Assert.Equal("install-ksign", view["id"]!.GetValue<string>());
        Assert.Equal("instant", view["options"]!["behavior"]!.GetValue<string>());
        Assert.Equal("start", view["options"]!["block"]!.GetValue<string>());
        var views = InstallPage_Scenario("firstViewWithFragmentOldEngine")["views"]!.AsArray();
        Assert.Equal(2, views.Count);
        Assert.Equal("instant", views[0]!["options"]!["behavior"]!.GetValue<string>());
        Assert.Null(views[1]!["options"]);
        Assert.Empty(InstallPage_Scenario("firstViewWithFragment")["scrolls"]!.AsArray());
    }

    [NodeFact]
    public void InstallPage_nothing_scrolls_when_nothing_moved_or_no_control_was_used()
    {
        // Copy in the section that is already first.
        var same = InstallPage_Scenario("alreadyFirst");
        Assert.Equal(300, InstallPage_Top(same));
        Assert.Empty(same["scrolls"]!.AsArray());

        // First view with a remembered installer: the page stays at the top.
        var first = InstallPage_Scenario("firstView");
        Assert.Equal("ksign", InstallPage_Order(first)[0]);
        Assert.Empty(first["scrolls"]!.AsArray());
        Assert.Empty(first["views"]!.AsArray());

        // "Change" is outside the list: the control tapped before it is not held again when the served order returns.
        var before = InstallPage_Scenario("beforeChange");
        Assert.Equal("esign", InstallPage_Order(before)[0]);
        Assert.Equal(400, InstallPage_Top(before));
        InstallPage_AssertOneInstantScroll(before, -1580); // five places up (KSign was first); the note was already showing
        var after = InstallPage_Scenario("afterChange");
        Assert.Equal(InstallerKeys.All, InstallPage_Order(after));
        Assert.False(after["note"]!.GetValue<bool>());
        Assert.Single(after["scrolls"]!.AsArray()); // still only the scroll of the tap
        Assert.Equal("installer-toc", after["active"]!.GetValue<string>());
        Assert.Equal(1, after["announced"]!.GetValue<int>());
    }

    [NodeFact]
    public void InstallPage_restored_page_holds_the_focused_control_but_not_a_click_from_before_leaving()
    {
        // The choice changed on another page. The link that was clicked to leave says nothing about the reader's place now.
        var clicked = InstallPage_Scenario("restoredAfterClick");
        Assert.Equal("scarlet", InstallPage_Order(clicked)[0]);
        Assert.Empty(clicked["scrolls"]!.AsArray());
        Assert.Empty(clicked["focuses"]!.AsArray());

        // A control that has keyboard focus is where the reader is: it keeps its place and its focus.
        var focused = InstallPage_Scenario("restoredWithFocus");
        Assert.Equal("feather", InstallPage_Order(focused)[0]);
        Assert.Equal(400, InstallPage_Top(focused));
        InstallPage_AssertOneInstantScroll(focused, -(3 * 316 - 60));
        Assert.Equal("copy-feather", focused["active"]!.GetValue<string>());
        Assert.True(Assert.Single(focused["focuses"]!.AsArray())!["preventScroll"]!.GetValue<bool>());
    }
}
