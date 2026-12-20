using System.Text.RegularExpressions;

namespace IPAHub.UnitTests.Web;

/// <summary>
/// The operator documents describe unlisted sources and their private feeds (docs/design/unlisted-sources.md): the API
/// contract names the secret route, both feed-token endpoints, the visibility field, the audit actions and the rate-limit
/// keys; the runbooks warn before an image rollback; and the relative links of the documents this release touched resolve.
/// </summary>
public sealed partial class UnlistedSourcesDocumentationTests
{
    private static readonly string Root = FindRoot();

    private static string FindRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "IPAHub.slnx"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("IPAHub.slnx not found above " + AppContext.BaseDirectory);
    }

    private static string Read(string relative) => File.ReadAllText(Path.Combine(Root, relative)).Replace("\r\n", "\n");

    private static string Section(string text, string heading)
    {
        var start = text.IndexOf("\n" + heading + "\n", StringComparison.Ordinal);
        Assert.True(start >= 0, "missing heading: " + heading);
        var end = text.IndexOf("\n## ", start + heading.Length + 1, StringComparison.Ordinal);
        return end < 0 ? text[start..] : text[start..end];
    }

    [Fact]
    public void Api_contract_names_the_private_route_the_token_endpoints_and_visibility()
    {
        var contract = Read("docs/api-contract.md");
        Assert.Contains("| GET, HEAD | /private/{token}/{installer}.json |", contract, StringComparison.Ordinal);
        Assert.Contains("| POST | /admin/sources/{id}/feed-token | admin.owner |", contract, StringComparison.Ordinal);
        Assert.Contains("| POST | /admin/sources/{id}/feed-token/revoke | admin.operate |", contract, StringComparison.Ordinal);
        Assert.Contains("`visibility`", contract, StringComparison.Ordinal);
        Assert.Contains("`privateFeed`", contract, StringComparison.Ordinal);
        Assert.Contains("`{\"type\":\"about:blank\",\"title\":\"Not found\",\"status\":404}`", contract, StringComparison.Ordinal);
        Assert.Contains("`Cache-Control: private, no-store`", contract, StringComparison.Ordinal);
        Assert.Contains("**not in the OpenAPI document**", contract, StringComparison.Ordinal);
        foreach (var action in new[] { "source.feed_token.create", "source.feed_token.rotate", "source.feed_token.revoke" })
            Assert.Contains("`" + action + "`", contract, StringComparison.Ordinal);
        foreach (var key in new[] { "RateLimits:PrivateFeedPerMinute", "RateLimits:PrivateFeedFailuresPerWindow", "RateLimits:PrivateFeedFailureWindowMinutes" })
        {
            Assert.Contains("`" + key + "`", contract, StringComparison.Ordinal);
            Assert.Contains("| `" + key + "` |", Read("README.md"), StringComparison.Ordinal);
        }
        Assert.Contains("answer for the id of an unlisted source exactly as for an id that does not exist", contract, StringComparison.Ordinal);
    }

    [Fact]
    public void Runbooks_warn_before_rolling_the_image_back_and_cover_a_leaked_address()
    {
        var runbooks = Read("docs/runbooks.md");
        var badDeploy = Section(runbooks, "## Bad deploy");
        const string warning = "**Before rolling the image back to a build older than the unlisted-sources release, disable every Unlisted source.**";
        Assert.Contains(warning, badDeploy, StringComparison.Ordinal);
        Assert.True(badDeploy.IndexOf(warning, StringComparison.Ordinal) < badDeploy.IndexOf("rollback.sh sha-", StringComparison.Ordinal),
            "the warning must come before the rollback command");
        Assert.Contains("visibility=Unlisted", badDeploy, StringComparison.Ordinal);

        var leaked = Section(runbooks, "## A private feed address leaked");
        Assert.Contains("POST /api/v1/admin/sources/{id}/feed-token", leaked, StringComparison.Ordinal);
        Assert.Contains("**Rotate**", leaked, StringComparison.Ordinal);
    }

    [Fact]
    public void Policy_documents_state_the_visibility_condition()
    {
        Assert.Contains("## Unlisted sources", Read("docs/privacy-and-rights.md"), StringComparison.Ordinal);
        Assert.Contains("visibility `Listed`", Read("AGENTS.md"), StringComparison.Ordinal);
        Assert.Contains("## Private feed tokens", Read("docs/security.md"), StringComparison.Ordinal);
        Assert.Contains("## Private feeds (unlisted sources)", Read("docs/compatibility.md"), StringComparison.Ordinal);
        Assert.Contains("### 2.3.9 Unlisted sources and private feed addresses", Read("docs/admin-guide/02-sources.md"), StringComparison.Ordinal);
        Assert.Contains("cannot be created with an API key", Read("docs/agent-instructions-add-sources.md"), StringComparison.Ordinal);
    }

    public static TheoryData<string> LinkedDocuments() => new(new[]
    {
        "README.md", "AGENTS.md", "docs/design/unlisted-sources.md", "docs/api-contract.md", "docs/admin-guide/02-sources.md",
        "docs/privacy-and-rights.md", "docs/security.md", "docs/runbooks.md", "docs/compatibility.md",
        "docs/agent-instructions-add-sources.md",
    });

    [Theory]
    [MemberData(nameof(LinkedDocuments))]
    public void Relative_links_resolve(string document)
    {
        var text = Read(document);
        var folder = Path.GetDirectoryName(Path.Combine(Root, document))!;
        var missing = new List<string>();
        foreach (Match m in MarkdownLink().Matches(text))
        {
            var target = m.Groups["t"].Value;
            if (target.Contains("://", StringComparison.Ordinal) || target.StartsWith('#') || target.StartsWith("mailto:", StringComparison.Ordinal)) continue;
            var path = target.Split('#')[0];
            if (path.Length == 0) continue;
            var full = Path.GetFullPath(Path.Combine(folder, path));
            if (!File.Exists(full) && !Directory.Exists(full)) missing.Add(target);
        }
        Assert.True(missing.Count == 0, document + " links to missing files: " + string.Join(", ", missing));
    }

    [GeneratedRegex(@"\]\((?<t>[^)\s]+)\)")]
    private static partial Regex MarkdownLink();
}
