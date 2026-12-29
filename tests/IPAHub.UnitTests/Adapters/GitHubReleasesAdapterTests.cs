using IPAHub.Application.Sources;
using IPAHub.Application.Sources.Adapters;
using IPAHub.Domain;

namespace IPAHub.UnitTests.Adapters;

public class GitHubReleasesAdapterTests
{
    private static ParsedSource Parse(AdapterContext? ctx, ParseLimits? limits = null)
    {
        using var doc = AdapterFixtures.Load("github", "releases.json");
        return new GitHubReleasesAdapter().Parse(doc.RootElement, limits ?? ParseLimits.Default, ctx);
    }

    [Fact]
    public void Missing_bundle_id_is_a_clear_format_error()
    {
        var ex = Assert.Throws<SourceFormatException>(() => Parse(null));
        Assert.Contains("bundle ID", ex.Message);
        Assert.Throws<SourceFormatException>(() => Parse(new AdapterContext { Name = "X", BundleId = "not valid" }));
    }

    [Fact]
    public void Missing_name_falls_back_to_source_name_else_fails()
    {
        Assert.Throws<SourceFormatException>(() => Parse(new AdapterContext { BundleId = "org.example.sampleapp" }));
        var p = Parse(new AdapterContext { BundleId = "org.example.sampleapp", SourceName = "Registered Name" });
        Assert.All(p.Entries, e => Assert.Equal("Registered Name", e.Name));
    }

    [Fact]
    public void Stable_releases_map_to_versions()
    {
        var p = Parse(AdapterFixtures.GitHubContext);
        Assert.Equal(SourceFormat.GitHubReleases, p.Format);
        var stable = p.Entries.Single(e => e.VariantHint is null);
        Assert.Equal("Sample App", stable.Name);
        Assert.Equal("org.example.sampleapp", stable.BundleId);
        Assert.Equal("Example Org", stable.Developer);
        Assert.Equal("https://example.org/icon.png", stable.IconUrl);
        Assert.Equal(["v2.0.0", "v1.9.0"], stable.Versions.Select(v => v.VersionRaw));

        var v2 = stable.Versions[0];
        Assert.Equal(new DateTimeOffset(2026, 11, 1, 12, 0, 0, TimeSpan.Zero), v2.ReleaseDate);
        // First .ipa in asset order (extension matched case-insensitively), never a guess between them.
        Assert.Equal("https://github.com/example-org/sample-app/releases/download/v2.0.0/SampleApp-NoExtensions.IPA", v2.DownloadUrl);
        Assert.Equal(29000000, v2.SizeBytes);
        Assert.Null(v2.Sha256Claimed);
        Assert.Equal("## Changes\n- Rewrote sync.", v2.Changelog);
        Assert.Null(v2.BuildRaw);
        Assert.Null(v2.MinOS);

        var v19 = stable.Versions[1];
        Assert.Equal(new DateTimeOffset(2026, 10, 1, 8, 0, 0, TimeSpan.Zero), v19.ReleaseDate); // bad published_at → created_at
        Assert.Null(v19.SizeBytes);
        Assert.Null(v19.Sha256Claimed); // md5 digest is not a sha256
        Assert.Null(v19.Changelog);

        Assert.Contains(p.Issues, i => i.Code == "multiple_ipa_assets" && i.Path == "[2]");
        Assert.Contains(p.Issues, i => i.Code == "drafts_skipped");
        Assert.Contains(p.Issues, i => i.Code == "no_ipa_asset" && i.Message.StartsWith("2 ", StringComparison.Ordinal)); // .txt only, http only
        Assert.Contains(p.Issues, i => i.Code == "not_object");
        Assert.DoesNotContain(p.Entries.SelectMany(e => e.Versions), v => v.VersionRaw == "v2.1.0-draft");
        Assert.Empty(p.LinkedSources);
    }

    [Theory]
    [InlineData("https://github.com/example-org/app/releases/tag/v1", "https://github.com/example-org.png")]
    [InlineData("https://example.com/example-org/app/releases/tag/v1", null)]
    [InlineData("https://github.com/a%20b/app/releases/tag/v1", null)]
    [InlineData("https://github.com/", null)]
    [InlineData(null, null)]
    public void Without_a_configured_icon_the_repository_owners_picture_is_used(string? htmlUrl, string? icon)
    {
        var json = System.Text.Json.JsonSerializer.Serialize(new
        {
            tag_name = "v1", html_url = htmlUrl,
            assets = new[] { new { name = "a.ipa", browser_download_url = "https://github.com/example-org/app/releases/download/v1/a.ipa" } },
        });
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        ParsedSource With(string? configured) => new GitHubReleasesAdapter().Parse(doc.RootElement, ParseLimits.Default,
            new AdapterContext { BundleId = "org.example.app", Name = "App", IconUrl = configured });

        Assert.Equal((icon, icon), (With(null).Meta.IconUrl, Assert.Single(With(null).Entries).IconUrl));
        Assert.Equal("https://example.org/own.png", With("https://example.org/own.png").Meta.IconUrl);
    }

    [Fact]
    public void Prereleases_are_a_beta_variant_with_digest()
    {
        var beta = Parse(AdapterFixtures.GitHubContext).Entries.Single(e => e.VariantHint == GitHubReleasesAdapter.BetaVariant);
        var v = Assert.Single(beta.Versions);
        Assert.Equal("v2.1.0-beta.1", v.VersionRaw);
        Assert.Equal(new string('b', 64), v.Sha256Claimed);
        Assert.Equal(31457280, v.SizeBytes);
        Assert.Equal("Beta: new settings screen.", v.Changelog);
        Assert.Equal("org.example.sampleapp#beta", beta.ExternalEntryId);
    }

    [Fact]
    public void Prereleases_can_be_excluded()
    {
        var p = Parse(AdapterFixtures.GitHubContext with { IncludePrereleases = false });
        Assert.Single(p.Entries);
        Assert.Null(p.Entries[0].VariantHint);
    }

    [Fact]
    public void Asset_pattern_picks_the_asset()
    {
        var p = Parse(AdapterFixtures.GitHubContext with { AssetPattern = "SampleApp.ipa" });
        var v2 = p.Entries.Single(e => e.VariantHint is null).Versions[0];
        Assert.Equal("https://github.com/example-org/sample-app/releases/download/v2.0.0/SampleApp.ipa", v2.DownloadUrl);
        Assert.Equal(new string('a', 64), v2.Sha256Claimed);
        Assert.DoesNotContain(p.Issues, i => i.Code == "multiple_ipa_assets");
    }

    [Fact]
    public void Settings_modification_and_category_are_applied()
    {
        var p = Parse(AdapterFixtures.GitHubContext with { Modification = ModificationType.OpenSource, Category = "Utilities" });
        Assert.All(p.Entries, e =>
        {
            Assert.Equal(ModificationType.OpenSource, e.ModificationHint);
            Assert.Equal("Utilities", e.CategoryHint);
        });
    }

    [Fact]
    public void Single_release_object_is_accepted()
    {
        using var doc = AdapterFixtures.Json("""
            {"tag_name":"1.0","published_at":"2026-05-05T00:00:00Z","assets":[{"name":"a.ipa","size":3,"browser_download_url":"https://github.com/o/r/releases/download/1.0/a.ipa"}]}
            """);
        var p = new GitHubReleasesAdapter().Parse(doc.RootElement, ParseLimits.Default, AdapterFixtures.GitHubContext);
        Assert.Equal("1.0", Assert.Single(Assert.Single(p.Entries).Versions).VersionRaw);
    }

    [Fact]
    public void Version_limit_is_per_variant()
    {
        var p = Parse(AdapterFixtures.GitHubContext, ParseLimits.Default with { MaxVersionsPerEntry = 1 });
        Assert.All(p.Entries, e => Assert.Single(e.Versions));
        Assert.Contains(p.Issues, i => i.Code == "version_limit");
    }

    [Fact]
    public void Non_release_roots_are_format_errors()
    {
        using var doc = AdapterFixtures.Json("""{"apps":[]}""");
        Assert.Throws<SourceFormatException>(() => new GitHubReleasesAdapter().Parse(doc.RootElement, ParseLimits.Default, AdapterFixtures.GitHubContext));
        using var str = AdapterFixtures.Json("\"x\"");
        Assert.Throws<SourceFormatException>(() => new GitHubReleasesAdapter().Parse(str.RootElement, ParseLimits.Default, AdapterFixtures.GitHubContext));
    }

    [Fact]
    public void Empty_release_list_has_no_entries()
    {
        using var doc = AdapterFixtures.Json("[]");
        var p = new GitHubReleasesAdapter().Parse(doc.RootElement, ParseLimits.Default, AdapterFixtures.GitHubContext);
        Assert.Empty(p.Entries);
        Assert.Empty(p.Issues);
    }
}
