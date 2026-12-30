using System.Text.RegularExpressions;
using IPAHub.Contracts;

namespace IPAHub.UnitTests.Web;

/// <summary>
/// Static checks of the public site in src/IPAHub.Host/wwwroot (spec §13/§14): CSP-compatible markup (no inline
/// scripts, handlers or styles), accessibility landmarks on every page, no unsafe DOM sinks in the scripts, every local
/// asset reference resolves, and the builder/install pages stay in sync with <see cref="InstallerKeys"/>.
/// The vendored libraries (lib/) and the admin UI (admin/) are owned elsewhere and not scanned.
/// </summary>
public sealed partial class StaticSiteTests
{
    private static readonly string WebRoot = FindWebRoot();

    public static readonly string[] Pages =
    [
        "index", "explore", "games", "apps", "emulators", "utilities", "app", "sources", "source", "updates", "builder",
        "install", "status", "api-docs", "submit", "about", "transparency", "404",
    ];

    public static TheoryData<string> PageNames() => new(Pages);

    private static string FindWebRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "IPAHub.slnx"))) dir = dir.Parent;
        if (dir is null) throw new InvalidOperationException("IPAHub.slnx not found above " + AppContext.BaseDirectory);
        return Path.Combine(dir.FullName, "src", "IPAHub.Host", "wwwroot");
    }

    private static IEnumerable<string> OwnFiles(string pattern) =>
        Directory.EnumerateFiles(WebRoot, pattern, SearchOption.AllDirectories).Where(f =>
        {
            var rel = Path.GetRelativePath(WebRoot, f).Replace('\\', '/');
            return !rel.StartsWith("lib/", StringComparison.Ordinal) && !rel.StartsWith("admin/", StringComparison.Ordinal);
        });

    private static string RawPage(string name) => File.ReadAllText(Path.Combine(WebRoot, name + ".html"));

    /// <summary>The page as these tests read it: its markup with the release token taken off the site's own scripts
    /// and stylesheets (<c>/js/ui.js?v=…</c> reads <c>/js/ui.js</c>). The token itself is checked on the files as
    /// written, in <see cref="Own_scripts_and_stylesheets_carry_one_release_token_on_every_page"/>.</summary>
    private static string Page(string name) => OwnAssetToken().Replace(RawPage(name), "${ref}\"");

    [GeneratedRegex(@"(?<ref>\s(?:src|href)=""/(?:js|css)/[^""?#]+)\?v=[^""#]*""")]
    private static partial Regex OwnAssetToken();

    [GeneratedRegex(@"<script\b(?<attrs>[^>]*)>(?<body>.*?)</script>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex ScriptTag();

    [GeneratedRegex(@"<[a-z][^>]*\son[a-z]+\s*=", RegexOptions.IgnoreCase)]
    private static partial Regex InlineHandler();

    [GeneratedRegex(@"<[a-z][^>]*\sstyle\s*=", RegexOptions.IgnoreCase)]
    private static partial Regex StyleAttribute();

    [GeneratedRegex(@"<style\b", RegexOptions.IgnoreCase)]
    private static partial Regex StyleBlock();

    [GeneratedRegex(@"\s(?:src|href)\s*=\s*""(?<url>[^""]*)""", RegexOptions.IgnoreCase)]
    private static partial Regex UrlAttribute();

    [GeneratedRegex(@"<a\b[^>]*target\s*=\s*""_blank""[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex BlankTargetLink();

    [GeneratedRegex(@"<button\b[^>]*class\s*=\s*""[^""]*\btheme-toggle\b[^""]*""[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex ThemeToggle();

    [Fact]
    public void Every_page_exists()
    {
        foreach (var p in Pages) Assert.True(File.Exists(Path.Combine(WebRoot, p + ".html")), p + ".html is missing");
    }

    [Fact]
    public void Html_has_no_inline_scripts_handlers_or_styles()
    {
        var files = OwnFiles("*.html").ToList();
        Assert.NotEmpty(files);
        foreach (var file in files)
        {
            var html = File.ReadAllText(file);
            var name = Path.GetFileName(file);
            foreach (Match m in ScriptTag().Matches(html))
            {
                Assert.Contains("src=", m.Groups["attrs"].Value, StringComparison.OrdinalIgnoreCase);
                Assert.True(string.IsNullOrWhiteSpace(m.Groups["body"].Value), $"{name}: inline script body");
            }

            Assert.False(InlineHandler().IsMatch(html), $"{name}: inline event handler attribute");
            Assert.False(StyleAttribute().IsMatch(html), $"{name}: style attribute");
            Assert.False(StyleBlock().IsMatch(html), $"{name}: <style> block");
            Assert.DoesNotContain("javascript:", html, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Theory]
    [MemberData(nameof(PageNames))]
    public void Page_has_landmarks_skip_link_lang_title_and_theme_toggle(string name)
    {
        var html = Page(name);
        Assert.Matches(@"<html\b[^>]*\slang=""en""", html);
        Assert.Matches(@"<title>[^<]*\S[^<]*</title>", html);
        Assert.Matches(@"<main\b[^>]*\sid=""main""", html);
        Assert.Matches(@"<a\b[^>]*class=""skip-link""[^>]*href=""#main""|<a\b[^>]*href=""#main""[^>]*class=""skip-link""", html);
        Assert.Matches(@"<header\b", html);
        Assert.Matches(@"<footer\b", html);
        Assert.Matches(@"<nav\b[^>]*aria-label=", html);
        Assert.Contains(@"name=""viewport""", html, StringComparison.Ordinal);
        Assert.Contains(@"role=""status""", html, StringComparison.Ordinal); // live region for async results
        var toggle = ThemeToggle().Match(html);
        Assert.True(toggle.Success, $"{name}: theme toggle missing");
        Assert.Matches(@"aria-label=""[^""]+""", toggle.Value);
        Assert.Contains(@"type=""button""", toggle.Value, StringComparison.Ordinal);
        // The theme must be applied before first paint, from an external script.
        Assert.Contains(@"<script src=""/js/theme-init.js""></script>", html[..html.IndexOf("</head>", StringComparison.Ordinal)], StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(PageNames))]
    public void Every_local_reference_resolves_and_nothing_loads_from_other_origins(string name)
    {
        var html = Page(name);
        foreach (Match m in UrlAttribute().Matches(html))
        {
            var url = m.Groups["url"].Value;
            if (url.StartsWith('#')) continue;
            if (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                url.StartsWith("//", StringComparison.Ordinal))
                Assert.Fail($"{name}: external reference {url} (no CDNs or external fonts)");
            var path = url.Split('?', '#')[0];
            if (!Path.HasExtension(path)) continue; // clean page URLs (/explore, /app/1) are routes, checked by the host tests
            if (path.StartsWith("/custom/", StringComparison.Ordinal) || path.StartsWith("/api/", StringComparison.Ordinal) || path == "/status.json") continue;
            Assert.True(File.Exists(Path.Combine(WebRoot, path.TrimStart('/'))), $"{name}: {url} does not exist in wwwroot");
        }
    }

    [Theory]
    [MemberData(nameof(PageNames))]
    public void Page_scripts_exist_and_load_in_dependency_order(string name)
    {
        var html = Page(name);
        var scripts = ScriptTag().Matches(html).Select(m => Regex.Match(m.Groups["attrs"].Value, @"src=""([^""]+)""").Groups[1].Value).ToList();
        string[] shared = ["/js/theme-init.js", "/lib/jquery/jquery.min.js", "/lib/bootstrap/bootstrap.bundle.min.js", "/shared/js/visual-viewport.js", "/lib/lucide/lucide.min.js", "/js/api.js", "/js/ui.js"];
        Assert.Equal(shared, scripts.Take(shared.Length));
        Assert.True(scripts.Count <= shared.Length + 1, $"{name}: at most one page script");
        foreach (var s in scripts) Assert.True(File.Exists(Path.Combine(WebRoot, s.TrimStart('/'))), s);
    }

    /// <summary>
    /// A page script calls functions of /js/ui.js and addresses elements of its own page, and the files are deployed
    /// together. A browser or an edge that kept one of them from before a deployment (they used to be cached for an
    /// hour) would pair it with new ones: the page script stops with a TypeError and the page stays a skeleton. Every
    /// page therefore names the site's own scripts and stylesheets with one release token in the query, which is a
    /// new cache key wherever an older copy is held. The token is the same on every tag of every page; a release that
    /// has to reach past caches again changes it everywhere at once.
    /// </summary>
    [Fact]
    public void Own_scripts_and_stylesheets_carry_one_release_token_on_every_page()
    {
        Assert.Equal(Pages.Order(StringComparer.Ordinal),
            Directory.EnumerateFiles(WebRoot, "*.html").Select(f => Path.GetFileNameWithoutExtension(f)!).Order(StringComparer.Ordinal));
        var tokens = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var name in Pages)
        {
            var own = UrlAttribute().Matches(RawPage(name)).Select(m => m.Groups["url"].Value)
                .Where(u => u.StartsWith("/js/", StringComparison.Ordinal) || u.StartsWith("/css/", StringComparison.Ordinal)).ToList();
            // theme-init.js, api.js, ui.js and site.css are on every page.
            Assert.True(own.Count >= 4, $"{name}.html names {own.Count} own scripts and stylesheets");
            foreach (var url in own)
            {
                var m = Regex.Match(url, @"^/(?:js|css)/[A-Za-z0-9/_.-]+\.(?:js|css)\?v=(?<v>[A-Za-z0-9._-]{1,32})$");
                Assert.True(m.Success, $"{name}.html: {url} carries no release token (?v=…)");
                tokens.Add(m.Groups["v"].Value);
                Assert.True(File.Exists(Path.Combine(WebRoot, url.Split('?')[0].TrimStart('/'))), $"{name}.html: {url} does not exist");
            }

            // Vendored and shared files have their own long-lived addresses and carry none.
            Assert.DoesNotMatch(@"=""/(?:lib|shared)/[^""]*\?", RawPage(name));
            // And the tests that read Page(name) see the plain addresses.
            Assert.DoesNotContain("?v=", Page(name), StringComparison.Ordinal);
        }

        Assert.True(tokens.Count == 1, "one release token on every page, found: " + string.Join(", ", tokens));
    }

    /// <summary>Phone layout (docs/testing/mobile-audit-findings.md, F1): on every public and admin page the viewport
    /// resizes with the on-screen keyboard (Chrome on Android), and the dialog sizing and visualViewport handler for
    /// iOS Safari are loaded.</summary>
    [Fact]
    public void Every_page_keeps_dialogs_above_the_on_screen_keyboard()
    {
        var pages = Directory.EnumerateFiles(WebRoot, "*.html").Concat(Directory.EnumerateFiles(Path.Combine(WebRoot, "admin"), "*.html")).ToList();
        Assert.True(pages.Count >= 34, "expected the public and admin pages, found " + pages.Count);
        foreach (var file in pages)
        {
            var html = File.ReadAllText(file);
            var name = Path.GetRelativePath(WebRoot, file);
            Assert.Contains(@"<meta name=""viewport"" content=""width=device-width, initial-scale=1, interactive-widget=resizes-content"">", html, StringComparison.Ordinal);
            Assert.True(html.Contains(@"<link rel=""stylesheet"" href=""/shared/css/dialogs.css"">", StringComparison.Ordinal), name + ": dialogs.css missing");
            Assert.True(html.Contains(@"<script src=""/shared/js/visual-viewport.js""></script>", StringComparison.Ordinal), name + ": visual-viewport.js missing");
        }

        Assert.True(File.Exists(Path.Combine(WebRoot, "shared", "css", "dialogs.css")));
        Assert.True(File.Exists(Path.Combine(WebRoot, "shared", "js", "visual-viewport.js")));
    }

    [Fact]
    public void External_links_in_markup_are_isolated()
    {
        foreach (var file in OwnFiles("*.html"))
        foreach (Match m in BlankTargetLink().Matches(File.ReadAllText(file)))
            Assert.Contains(@"rel=""noopener noreferrer nofollow""", m.Value, StringComparison.Ordinal);
    }

    [Fact]
    public void Scripts_never_use_html_sinks_or_removed_jquery_apis()
    {
        var files = OwnFiles("*.js").ToList();
        Assert.Contains(files, f => f.EndsWith("api.js", StringComparison.Ordinal));
        string[] forbidden =
        [
            ".html(", "innerHTML", "outerHTML", "insertAdjacentHTML", "document.write", "eval(", "new Function(", "$.parseHTML",
            ".append('<", ".append(\"<", "$.trim(", "$.isArray(", "$.parseJSON(", "$.isFunction(", "$.type(", "$.now(", ".andSelf(",
            ".size()", "setAttribute('style'", "setAttribute(\"style\"", "localStorage.getItem('token",
        ];
        foreach (var file in files)
        {
            var js = File.ReadAllText(file);
            foreach (var f in forbidden)
                Assert.False(js.Contains(f, StringComparison.Ordinal), $"{Path.GetFileName(file)} uses {f}");
            Assert.StartsWith("/*", js.TrimStart(), StringComparison.Ordinal);
            Assert.Contains("'use strict';", js, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void External_links_built_by_scripts_are_isolated()
    {
        foreach (var file in OwnFiles("*.js"))
        {
            var js = File.ReadAllText(file);
            var index = 0;
            while ((index = js.IndexOf("target: '_blank'", index, StringComparison.Ordinal)) >= 0)
            {
                var window = js.Substring(index, Math.Min(120, js.Length - index));
                Assert.Contains("rel: 'noopener noreferrer nofollow'", window, StringComparison.Ordinal);
                index++;
            }
        }
    }

    [Fact]
    public void Css_loads_nothing_from_other_origins()
    {
        foreach (var file in OwnFiles("*.css"))
        {
            var css = File.ReadAllText(file);
            Assert.DoesNotContain("@import", css, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotMatch(@"url\(\s*['""]?(https?:)?//", css);
        }
    }

    [Fact]
    public void Builder_offers_exactly_the_installer_keys()
    {
        var html = Page("builder");
        var select = Regex.Match(html, @"<select[^>]*id=""b-installer""[^>]*>(?<opts>.*?)</select>", RegexOptions.Singleline);
        Assert.True(select.Success);
        var values = Regex.Matches(select.Groups["opts"].Value, @"<option value=""([^""]+)""").Select(m => m.Groups[1].Value).ToList();
        Assert.Equal(InstallerKeys.All, values);
    }

    [Fact]
    public void Install_page_covers_every_installer_and_says_untested()
    {
        var html = Page("install");
        foreach (var key in InstallerKeys.All) Assert.Contains($@"data-installer=""{key}""", html, StringComparison.Ordinal);
        Assert.Contains("Not yet tested on real devices", html, StringComparison.Ordinal);
    }

    [Fact]
    public void Category_pages_preset_their_category()
    {
        foreach (var slug in new[] { "games", "apps", "emulators", "utilities" })
            Assert.Contains($@"<body data-preset-category=""{slug}"">", Page(slug), StringComparison.Ordinal);
        Assert.DoesNotContain("data-preset-category", Page("explore"), StringComparison.Ordinal);
    }

    [Fact]
    public void Copy_never_calls_anything_safe_and_explains_verified()
    {
        foreach (var file in OwnFiles("*.html").Concat(OwnFiles("*.js")))
        {
            var text = File.ReadAllText(file);
            Assert.DoesNotMatch(@"(?i)\b(is|are|100%|guaranteed)\s+safe\b|\bsafe to (install|download|use)\b|\bmalware[- ]free\b|\bvirus[- ]free\b", text);
        }

        Assert.Contains("not a security review", Page("app"), StringComparison.Ordinal);
        Assert.Contains("claimed by source", Page("app"), StringComparison.Ordinal);
    }

    [Fact]
    public void Submit_form_requires_rights_confirmation_and_explains_review()
    {
        var html = Page("submit");
        Assert.Matches(@"<input[^>]*name=""rightsConfirmed""[^>]*required", html);
        Assert.Contains("Quarantine", html, StringComparison.Ordinal);
        Assert.Contains("Human review", html, StringComparison.Ordinal);
    }

    [Fact]
    public void Transparency_page_has_privacy_and_takedown_sections()
    {
        var html = Page("transparency");
        foreach (var id in new[] { "approval", "rights", "reports", "privacy", "contact" })
            Assert.Contains($@"id=""{id}""", html, StringComparison.Ordinal);
        Assert.Contains("No tracking cookies", html, StringComparison.Ordinal);
    }

    [Fact]
    public void Fallback_icon_and_logo_exist()
    {
        Assert.True(File.Exists(Path.Combine(WebRoot, "img", "app-fallback.svg")));
        Assert.True(File.Exists(Path.Combine(WebRoot, "img", "logo.svg")));
        Assert.Contains("/img/app-fallback.svg", File.ReadAllText(Path.Combine(WebRoot, "js", "ui.js")), StringComparison.Ordinal);
    }

    [Fact]
    public void No_static_file_shadows_a_machine_endpoint()
    {
        string[] reserved = ["manifest.json", "status.json", "sources.json", "metrics"];
        foreach (var r in reserved) Assert.False(File.Exists(Path.Combine(WebRoot, r)) || Directory.Exists(Path.Combine(WebRoot, r)), r);
        Assert.Empty(Directory.EnumerateFiles(WebRoot, "repo*.json", SearchOption.TopDirectoryOnly));
        foreach (var d in new[] { "api", "g", "custom", "health" }) Assert.False(Directory.Exists(Path.Combine(WebRoot, d)), d);
    }

    [Fact]
    public void The_logo_the_feeds_name_is_a_square_png_in_wwwroot()
    {
        var bytes = File.ReadAllBytes(Path.Combine(WebRoot, IPAHub.Application.Publication.Exporters.ExportJson.LogoIconPath.TrimStart('/')));
        Assert.Equal([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A], bytes[..8]);
        Assert.Equal(512, System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(16)));
        Assert.Equal(512, System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(20)));
    }
}
