using IPAHub.Application.Sources;
using IPAHub.Application.Sources.Adapters;
using IPAHub.Domain;

namespace IPAHub.UnitTests.Adapters;

public class GitLabReleasesAdapterTests
{
    private static ParsedSource Parse(AdapterContext? ctx)
    {
        using var doc = AdapterFixtures.Load("gitlab", "releases.json");
        return new GitLabReleasesAdapter().Parse(doc.RootElement, ParseLimits.Default, ctx);
    }

    [Fact]
    public void Missing_bundle_id_is_a_clear_format_error()
    {
        var ex = Assert.Throws<SourceFormatException>(() => Parse(null));
        Assert.Contains("GitLab", ex.Message);
        Assert.Contains("bundle ID", ex.Message);
    }

    [Fact]
    public void Releases_map_to_versions()
    {
        var p = Parse(AdapterFixtures.GitHubContext);
        Assert.Equal((SourceFormat.GitLabReleases, "gitlab-releases/1"), (p.Format, p.AdapterVersion));
        var app = Assert.Single(p.Entries);
        Assert.Equal(("Sample App", "org.example.sampleapp", null), (app.Name, app.BundleId, app.VariantHint));
        Assert.Contains("https://gitlab.com/example-org/app/-/releases/v2.0.0", app.RawJson);
        Assert.Equal(["v2.0.0", "v1.1.0", "v1.0.0"], app.Versions.Select(v => v.VersionRaw));

        var v2 = app.Versions[0];
        // The address decides what a link is, whatever its name says; .ipa.sha256 is not an app file.
        Assert.Equal("https://gitlab.com/api/v4/projects/1/packages/generic/app/v2/App.IPA", v2.DownloadUrl);
        Assert.Equal(new DateTimeOffset(2026, 11, 1, 12, 0, 0, TimeSpan.Zero), v2.ReleaseDate);
        Assert.Equal("## Changes\n- Rewrote sync.", v2.Changelog);
        Assert.Equal((null, null), (v2.SizeBytes, v2.Sha256Claimed));
        Assert.Equal(new DateTimeOffset(2026, 10, 1, 8, 0, 0, TimeSpan.Zero), app.Versions[1].ReleaseDate);

        Assert.Contains(p.Issues, i => i.Code == "multiple_ipa_assets" && i.Path == "[1]");
        Assert.Contains(p.Issues, i => i.Code == "drafts_skipped" && i.Message.Contains("upcoming", StringComparison.Ordinal));
        Assert.Contains(p.Issues, i => i.Code == "no_ipa_asset" && i.Message.StartsWith("1 ", StringComparison.Ordinal));
    }

    [Fact]
    public void Uploads_in_the_notes_count_only_when_they_are_the_projects_own()
    {
        var versions = Assert.Single(Parse(AdapterFixtures.GitHubContext).Entries).Versions;
        Assert.Equal("https://gitlab.com/example-org/app/uploads/0123abcd/App.ipa", versions[1].DownloadUrl);
        Assert.Equal("https://gitlab.com/-/project/1/uploads/0123abcd/App-1.0.ipa", versions[2].DownloadUrl);
    }

    [Fact]
    public void Asset_pattern_picks_the_file()
    {
        var p = Parse(AdapterFixtures.GitHubContext with { AssetPattern = "*NoExtensions.ipa" });
        var v = Assert.Single(Assert.Single(p.Entries).Versions);
        Assert.EndsWith("/App-NoExtensions.ipa", v.DownloadUrl);
        Assert.DoesNotContain(p.Issues, i => i.Code == "multiple_ipa_assets");
    }
}
