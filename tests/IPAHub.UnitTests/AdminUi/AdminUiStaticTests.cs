using System.Text.RegularExpressions;

namespace IPAHub.UnitTests.AdminUi;

/// <summary>
/// File-based checks of the static admin UI under src/IPAHub.Host/wwwroot/admin (spec §13, §14): accessibility landmarks,
/// CSP compatibility (no inline script, style or handlers; same-origin scripts only) and no HTML injection sinks in JS.
/// </summary>
public static partial class AdminUiFiles
{
    public static string RepoRoot { get; } = FindRepoRoot();

    public static string WwwRoot => Path.Combine(RepoRoot, "src", "IPAHub.Host", "wwwroot");

    public static string AdminRoot => Path.Combine(WwwRoot, "admin");

    public static IEnumerable<string> HtmlPages() => Directory.EnumerateFiles(AdminRoot, "*.html", SearchOption.AllDirectories).Order(StringComparer.Ordinal);

    public static IEnumerable<string> ScriptFiles() => Directory.EnumerateFiles(AdminRoot, "*.js", SearchOption.AllDirectories).Order(StringComparer.Ordinal);

    public static TheoryData<string> Pages() => Data(HtmlPages());

    public static TheoryData<string> Scripts() => Data(ScriptFiles());

    public static string Relative(string path) => Path.GetRelativePath(AdminRoot, path).Replace('\\', '/');

    public static string Read(string relative) => File.ReadAllText(Path.Combine(AdminRoot, relative.Replace('/', Path.DirectorySeparatorChar)));

    private static TheoryData<string> Data(IEnumerable<string> files)
    {
        var data = new TheoryData<string>();
        foreach (var f in files) data.Add(Relative(f));
        return data;
    }

    private static string FindRepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "IPAHub.slnx")))
                return dir.FullName;
        throw new InvalidOperationException("IPAHub.slnx not found above " + AppContext.BaseDirectory);
    }

    /// <summary>Opening tags only (comments removed) so attribute checks never match text content.</summary>
    public static IEnumerable<string> Tags(string html) => TagPattern().Matches(CommentPattern().Replace(html, string.Empty)).Select(m => m.Value);

    [GeneratedRegex("<!--.*?-->", RegexOptions.Singleline)]
    private static partial Regex CommentPattern();

    [GeneratedRegex(@"<[a-zA-Z][^<>]*>", RegexOptions.Singleline)]
    private static partial Regex TagPattern();
}

public partial class AdminHtmlPageTests
{
    public static TheoryData<string> Pages() => AdminUiFiles.Pages();

    [Fact]
    public void Every_required_page_exists()
    {
        string[] required =
        [
            "index.html", "sources.html", "discovery.html", "catalog.html", "reports.html", "downloads.html", "files.html", "publications.html", "jobs.html",
            "notifications.html", "users.html", "settings.html", "audit.html", "incidents.html", "backups.html", "proxies.html", "telegram.html", "mfa.html", "account.html",
        ];
        var present = AdminUiFiles.HtmlPages().Select(AdminUiFiles.Relative).ToHashSet(StringComparer.Ordinal);
        Assert.All(required, page => Assert.Contains(page, present));
    }

    [Theory]
    [MemberData(nameof(Pages))]
    public void Has_lang_title_main_and_skip_link(string page)
    {
        var html = AdminUiFiles.Read(page);
        Assert.Matches(HtmlLang(), html);
        var title = TitlePattern().Match(html);
        Assert.True(title.Success && title.Groups[1].Value.Trim().Length > 0, page + ": <title> missing or empty");
        Assert.Matches(MainWithId(), html);
        var main = MainWithId().Match(html).Groups[1].Value;
        Assert.Matches(new Regex("<a\\s[^>]*href=\"#" + Regex.Escape(main) + "\"[^>]*>\\s*Skip", RegexOptions.IgnoreCase), html);
        // the skip link is the first focusable element in <body>
        var body = html[html.IndexOf("<body", StringComparison.Ordinal)..];
        var firstFocusable = FirstFocusable().Match(body);
        Assert.True(firstFocusable.Success && firstFocusable.Value.Contains("href=\"#" + main + "\"", StringComparison.Ordinal), page + ": skip link must come first");
    }

    [Theory]
    [MemberData(nameof(Pages))]
    public void Has_exactly_one_h1(string page)
    {
        var html = AdminUiFiles.Read(page);
        Assert.Single(H1().Matches(html));
    }

    [Theory]
    [MemberData(nameof(Pages))]
    public void Has_no_inline_script(string page)
    {
        foreach (var tag in AdminUiFiles.Tags(AdminUiFiles.Read(page)).Where(t => t.StartsWith("<script", StringComparison.OrdinalIgnoreCase)))
            Assert.Matches(ScriptSrc(), tag);
        Assert.DoesNotMatch(InlineScriptBody(), AdminUiFiles.Read(page));
    }

    [Theory]
    [MemberData(nameof(Pages))]
    public void Has_no_inline_style_or_event_handlers(string page)
    {
        var html = AdminUiFiles.Read(page);
        Assert.DoesNotMatch(StyleElement(), html);
        foreach (var tag in AdminUiFiles.Tags(html))
        {
            Assert.DoesNotMatch(StyleAttribute(), tag);
            Assert.DoesNotMatch(HandlerAttribute(), tag);
            Assert.DoesNotMatch(JavascriptUrl(), tag);
        }
    }

    [Theory]
    [MemberData(nameof(Pages))]
    public void Loads_only_same_origin_scripts_and_styles(string page)
    {
        foreach (var tag in AdminUiFiles.Tags(AdminUiFiles.Read(page)))
        {
            foreach (Match m in SrcOrHref().Matches(tag))
            {
                var url = m.Groups[2].Value;
                if (tag.StartsWith("<script", StringComparison.OrdinalIgnoreCase) || tag.StartsWith("<link", StringComparison.OrdinalIgnoreCase))
                    Assert.True(url.StartsWith('/') && !url.StartsWith("//", StringComparison.Ordinal), page + ": not same-origin: " + url);
            }
        }
    }

    [Theory]
    [MemberData(nameof(Pages))]
    public void Every_local_href_and_src_resolves_to_a_file(string page)
    {
        foreach (var tag in AdminUiFiles.Tags(AdminUiFiles.Read(page)))
        {
            foreach (Match m in SrcOrHref().Matches(tag))
            {
                var url = m.Groups[2].Value;
                if (!url.StartsWith('/') || url.StartsWith("//", StringComparison.Ordinal)) continue;
                var path = url.Split('?', '#')[0];
                var file = Path.Combine(AdminUiFiles.WwwRoot, path.TrimStart('/').Replace('/', Path.DirectorySeparatorChar));
                // Public pages are linked by their clean address: /api-docs is served from api-docs.html.
                Assert.True(File.Exists(file) || File.Exists(file + ".html"), page + ": " + url + " does not exist under wwwroot");
            }
        }
    }

    [Theory]
    [MemberData(nameof(Pages))]
    public void Loads_its_own_page_script_after_the_core(string page)
    {
        var html = AdminUiFiles.Read(page);
        var id = BodyPage().Match(html);
        Assert.True(id.Success, page + ": <body data-page> missing");
        string[] order = ["/lib/jquery/jquery.min.js", "/lib/bootstrap/bootstrap.bundle.min.js", "/admin/js/contract.js", "/admin/js/admin.js", "/admin/js/pages/" + id.Groups[1].Value + ".js"];
        var last = -1;
        foreach (var src in order)
        {
            var at = html.IndexOf("src=\"" + src + "\"", StringComparison.Ordinal);
            Assert.True(at > last, page + ": " + src + " missing or out of order");
            last = at;
        }
    }

    [Theory]
    [MemberData(nameof(Pages))]
    public void Form_controls_in_markup_have_labels(string page)
    {
        var html = AdminUiFiles.Read(page);
        foreach (var tag in AdminUiFiles.Tags(html).Where(t => ControlTag().IsMatch(t)))
        {
            if (tag.Contains("type=\"hidden\"", StringComparison.Ordinal) || tag.Contains("type=\"submit\"", StringComparison.Ordinal)) continue;
            var id = IdAttr().Match(tag);
            Assert.True(id.Success, page + ": control without id: " + tag);
            Assert.True(html.Contains("for=\"" + id.Groups[1].Value + "\"", StringComparison.Ordinal) || tag.Contains("aria-label=", StringComparison.Ordinal),
                page + ": control without a label: " + tag);
        }
    }

    [Theory]
    [MemberData(nameof(Pages))]
    public void Ids_are_unique(string page)
    {
        var ids = AdminUiFiles.Tags(AdminUiFiles.Read(page)).Select(t => IdAttr().Match(t)).Where(m => m.Success).Select(m => m.Groups[1].Value).ToList();
        Assert.Equal(ids.Count, ids.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void Backups_page_points_to_the_runbook_and_offers_no_restore_button()
    {
        var html = AdminUiFiles.Read("backups.html");
        Assert.Contains("See docs/runbooks.md", html, StringComparison.Ordinal);
        Assert.DoesNotMatch(new Regex("<button[^>]*>[^<]*restore", RegexOptions.IgnoreCase), html);
        Assert.DoesNotContain("/restore", AdminUiFiles.Read("js/pages/backups.js"), StringComparison.Ordinal);
    }

    [GeneratedRegex("<html\\s[^>]*lang=\"[a-z]{2}(-[A-Za-z]{2})?\"")]
    private static partial Regex HtmlLang();

    [GeneratedRegex("<title>([^<]*)</title>")]
    private static partial Regex TitlePattern();

    [GeneratedRegex("<main\\s[^>]*id=\"([^\"]+)\"")]
    private static partial Regex MainWithId();

    [GeneratedRegex("<(a|button|input|select|textarea)\\s[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex FirstFocusable();

    [GeneratedRegex("<h1[\\s>]")]
    private static partial Regex H1();

    [GeneratedRegex("^<script\\s[^>]*src=\"[^\"]+\"[^>]*>$", RegexOptions.IgnoreCase)]
    private static partial Regex ScriptSrc();

    [GeneratedRegex("<script[^>]*>\\s*[^<\\s]", RegexOptions.IgnoreCase)]
    private static partial Regex InlineScriptBody();

    [GeneratedRegex("<style[\\s>]", RegexOptions.IgnoreCase)]
    private static partial Regex StyleElement();

    [GeneratedRegex("\\sstyle\\s*=", RegexOptions.IgnoreCase)]
    private static partial Regex StyleAttribute();

    [GeneratedRegex("\\son[a-z]+\\s*=", RegexOptions.IgnoreCase)]
    private static partial Regex HandlerAttribute();

    [GeneratedRegex("=\\s*\"\\s*javascript:", RegexOptions.IgnoreCase)]
    private static partial Regex JavascriptUrl();

    [GeneratedRegex("\\s(src|href)=\"([^\"]*)\"", RegexOptions.IgnoreCase)]
    private static partial Regex SrcOrHref();

    [GeneratedRegex("data-page=\"([a-z-]+)\"")]
    private static partial Regex BodyPage();

    [GeneratedRegex("^<(input|select|textarea)[\\s>]", RegexOptions.IgnoreCase)]
    private static partial Regex ControlTag();

    [GeneratedRegex("\\sid=\"([^\"]+)\"")]
    private static partial Regex IdAttr();
}

public partial class AdminScriptTests
{
    public static TheoryData<string> Scripts() => AdminUiFiles.Scripts();

    [Theory]
    [MemberData(nameof(Scripts))]
    public void Never_uses_jquery_html(string script) =>
        Assert.DoesNotMatch(JqueryHtml(), StripComments(AdminUiFiles.Read(script)));

    [Theory]
    [MemberData(nameof(Scripts))]
    public void Never_assigns_non_empty_innerHTML_or_outerHTML(string script)
    {
        foreach (Match m in HtmlAssignment().Matches(StripComments(AdminUiFiles.Read(script))))
            Assert.Matches(EmptyString(), m.Groups[2].Value);
    }

    [Theory]
    [MemberData(nameof(Scripts))]
    public void Uses_no_other_html_injection_sinks(string script)
    {
        var code = StripComments(AdminUiFiles.Read(script));
        Assert.DoesNotMatch(OtherSinks(), code);
    }

    [Theory]
    [MemberData(nameof(Scripts))]
    public void Uses_no_removed_jquery_4_utilities(string script) =>
        Assert.DoesNotMatch(RemovedJquery(), StripComments(AdminUiFiles.Read(script)));

    [Theory]
    [MemberData(nameof(Scripts))]
    public void Never_writes_secrets_or_tokens_to_storage_or_the_console(string script)
    {
        var code = StripComments(AdminUiFiles.Read(script));
        Assert.DoesNotMatch(ConsoleCall(), code);
        foreach (Match m in StorageWrite().Matches(code))
            Assert.Equal("KEY", m.Groups[1].Value); // only the theme preference key is stored
    }

    [Fact]
    public void Every_navigation_entry_points_to_an_existing_page_with_a_script()
    {
        var contract = AdminUiFiles.Read("js/contract.js");
        var entries = NavEntry().Matches(contract).ToList();
        Assert.Equal(AdminUiFiles.HtmlPages().Count(), entries.Count);
        foreach (var e in entries)
        {
            var id = e.Groups[1].Value;
            var href = e.Groups[2].Value;
            Assert.True(File.Exists(Path.Combine(AdminUiFiles.WwwRoot, href.TrimStart('/').Replace('/', Path.DirectorySeparatorChar))), href);
            Assert.True(File.Exists(Path.Combine(AdminUiFiles.AdminRoot, "js", "pages", id + ".js")), id);
            Assert.Contains("id: '" + id + "'", AdminUiFiles.Read("js/pages/" + id + ".js"), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Account_page_is_for_every_signed_in_user_and_linked_from_the_user_menu()
    {
        var contract = AdminUiFiles.Read("js/contract.js");
        Assert.Contains("{ id: 'account', href: '/admin/account.html', label: 'Your account', icon: 'UserCog', policy: 'signedIn' }", contract, StringComparison.Ordinal);
        Assert.Contains("accountPage: '/admin/account.html'", contract, StringComparison.Ordinal);
        Assert.Contains("policy: 'signedIn'", AdminUiFiles.Read("js/pages/account.js"), StringComparison.Ordinal);
        Assert.Contains("h('a', { 'class': 'dropdown-item', href: C.accountPage }, icon('UserCog'), ' Your account')", AdminUiFiles.Read("js/admin.js"), StringComparison.Ordinal);
    }

    [Fact]
    public void Users_page_is_owner_only()
    {
        Assert.Contains("id: 'users', href: '/admin/users.html', label: 'Users and API keys', icon: 'Users', policy: 'owner'", AdminUiFiles.Read("js/contract.js"), StringComparison.Ordinal);
        Assert.Contains("policy: 'owner'", AdminUiFiles.Read("js/pages/users.js"), StringComparison.Ordinal);
    }

    [Fact]
    public void Api_key_secret_is_shown_only_through_the_one_time_dialog()
    {
        var users = AdminUiFiles.Read("js/pages/users.js");
        Assert.Contains("IH.showSecretOnce(", users, StringComparison.Ordinal);
        Assert.Single(SecretRead().Matches(users));
        var core = AdminUiFiles.Read("js/admin.js");
        Assert.Contains("input.value = '';", core, StringComparison.Ordinal); // wiped when the dialog closes
    }

    [Fact]
    public void Core_sends_csrf_header_and_same_origin_credentials()
    {
        var core = AdminUiFiles.Read("js/admin.js");
        Assert.Contains("credentials: 'same-origin'", core, StringComparison.Ordinal);
        Assert.Contains("headers[C.csrfHeader] = token", core, StringComparison.Ordinal);
        Assert.Contains("csrfHeader: 'X-CSRF-Token'", AdminUiFiles.Read("js/contract.js"), StringComparison.Ordinal);
    }

    private static string StripComments(string js) => BlockComment().Replace(LineComment().Replace(js, string.Empty), string.Empty);

    [GeneratedRegex(@"\.html\s*\(")]
    private static partial Regex JqueryHtml();

    [GeneratedRegex(@"\.(innerHTML|outerHTML)\s*\+?=\s*([^;\n]*)")]
    private static partial Regex HtmlAssignment();

    [GeneratedRegex(@"^\s*(''|""""|``)\s*$")]
    private static partial Regex EmptyString();

    [GeneratedRegex(@"insertAdjacentHTML|document\.write|\beval\s*\(|new\s+Function\s*\(|\.append\(\s*['""`]\s*<|\$\(\s*['""`]\s*<|setTimeout\(\s*['""`]")]
    private static partial Regex OtherSinks();

    [GeneratedRegex(@"\$\.(trim|isArray|parseJSON|isFunction|now|type|isNumeric|isWindow|camelCase|nodeName|unique|holdReady)\s*\(")]
    private static partial Regex RemovedJquery();

    [GeneratedRegex(@"\bconsole\.(log|info|debug|warn|error|trace)\s*\(")]
    private static partial Regex ConsoleCall();

    [GeneratedRegex(@"(?:local|session)Storage\.setItem\(\s*([A-Za-z_'""]+)")]
    private static partial Regex StorageWrite();

    [GeneratedRegex(@"\{ id: '([a-z]+)', href: '([^']+)'")]
    private static partial Regex NavEntry();

    [GeneratedRegex(@"created\.secret\b(?!\s*=)")]
    private static partial Regex SecretRead();

    [GeneratedRegex(@"(?m)^\s*//.*$")]
    private static partial Regex LineComment();

    [GeneratedRegex(@"/\*.*?\*/", RegexOptions.Singleline)]
    private static partial Regex BlockComment();
}
