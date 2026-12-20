using System.Text.RegularExpressions;

namespace IPAHub.UnitTests.Web;

/// <summary>
/// Public wording for unlisted sources (docs/design/unlisted-sources.md, D8): the transparency page says that unlisted
/// sources exist, are held to the same rules and are not shown publicly; no public page claims that every approved
/// source is shown or included; and the builder and source page scripts say "public" too, so the release token of the
/// site's own assets moved on with them.
/// </summary>
public sealed partial class StaticSiteTests
{
    /// <summary>The asset release token of the unlisted-sources release (builder.js and source.js changed).</summary>
    private const string UnlistedReleaseAssetToken = "20261221";

    [Fact]
    public void Transparency_page_says_unlisted_sources_exist_and_are_not_shown_publicly()
    {
        var html = Page("transparency");
        var approval = html[html.IndexOf(@"id=""approval""", StringComparison.Ordinal)..html.IndexOf(@"id=""rights""", StringComparison.Ordinal)];
        Assert.Contains(
            "<p>Some approved sources are unlisted. They pass the same review and the same rights rule as every other " +
            "source, but they are not shown on this site or in its public feeds, and their apps are available only " +
            "through a private address given out by the operator.</p>",
            approval, StringComparison.Ordinal);
    }

    [Fact]
    public void Public_pages_do_not_claim_every_approved_source_is_shown()
    {
        foreach (var name in Pages)
        {
            var html = Page(name);
            Assert.DoesNotContain("every approved source", html, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("all approved sources", html, StringComparison.OrdinalIgnoreCase);
        }
        Assert.Contains("Provenance: every public source that lists this app, and since when.", Page("app"), StringComparison.Ordinal);
        var builder = Page("builder");
        Assert.Contains("None selected means all public sources.", builder, StringComparison.Ordinal);
        Assert.Contains("or clear the selection to include all public sources.", builder, StringComparison.Ordinal);
    }

    [Fact]
    public void Public_scripts_say_public_sources_where_an_unlisted_source_would_make_approved_untrue()
    {
        var builder = File.ReadAllText(Path.Combine(WebRoot, "js", "pages", "builder.js"));
        Assert.Contains("' from all public sources'", builder, StringComparison.Ordinal);
        Assert.Contains("'All public sources'", builder, StringComparison.Ordinal);
        Assert.DoesNotContain("all approved sources", builder, StringComparison.OrdinalIgnoreCase);
        var source = File.ReadAllText(Path.Combine(WebRoot, "js", "pages", "source.js"));
        Assert.Contains("'It is not a public source, or it has been retired.'", source, StringComparison.Ordinal);
        Assert.DoesNotContain("not an approved source", source, StringComparison.Ordinal);
    }

    [Fact]
    public void Public_pages_keep_the_release_token_of_the_unlisted_release()
    {
        foreach (var name in Pages)
        {
            var tokens = Regex.Matches(RawPage(name), @"\s(?:src|href)=""/(?:js|css)/[^""?#]+\?v=(?<v>[^""#]*)""")
                .Select(m => m.Groups["v"].Value).Distinct(StringComparer.Ordinal).ToList();
            Assert.Equal(new[] { UnlistedReleaseAssetToken }, tokens);
        }
    }
}
