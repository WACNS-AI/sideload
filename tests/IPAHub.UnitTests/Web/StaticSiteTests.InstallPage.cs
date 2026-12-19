using System.Net;
using System.Text.RegularExpressions;
using IPAHub.Contracts;

namespace IPAHub.UnitTests.Web;

/// <summary>
/// Static checks of the install page (/install): one section per installer with steps that match what the section
/// offers (an "Add to" button only where the installer has an add link), the remembered installer shown first through
/// the shared <c>ui.installers</c> helpers, the page stylesheet's rules, and the privacy notice that says what the
/// browser keeps. What the page does in a browser is checked by the end-to-end tests.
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
            Assert.Equal($"Tap Add to {label} below. Your installer opens and asks to add the feed.", steps[0]);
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

        // The steps follow the shared script: an installer has an add link exactly when ui.js knows a URL scheme for it.
        Assert.Equal(hasAddLink, Asset("js/ui.js").Contains($"{key}://source", StringComparison.Ordinal));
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
        // Moving a section must not drop the focus of the control that was just used inside it.
        Assert.Contains("keepPlace(function () {", apply, StringComparison.Ordinal);
        Assert.Contains("held.focus({ preventScroll: true })", JsFunction(js, "keepPlace"), StringComparison.Ordinal);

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
            "None of this is sent to the server.",
            text, StringComparison.Ordinal);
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
}
