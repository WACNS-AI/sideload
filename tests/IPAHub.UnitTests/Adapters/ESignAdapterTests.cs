using IPAHub.Application.Sources;
using IPAHub.Application.Sources.Adapters;
using IPAHub.Domain;

namespace IPAHub.UnitTests.Adapters;

public class ESignAdapterTests
{
    private static ParsedSource Parse(ParseLimits? limits = null)
    {
        using var doc = AdapterFixtures.Load("esign", "basic.json");
        return new ESignAdapter().Parse(doc.RootElement, limits ?? ParseLimits.Default);
    }

    [Fact]
    public void Reads_source_meta_and_linked_sources()
    {
        var p = Parse();
        Assert.Equal(SourceFormat.ESign, p.Format);
        Assert.Equal("Synthetic ESign Repo", p.Meta.Name);
        Assert.Equal("org.example.esign-repo", p.Meta.Identifier);
        Assert.Equal("https://repo.example.org/icon.png", p.Meta.IconUrl);
        Assert.Equal(["https://other.example.net/apps.json", "https://third.example.net/repo.json"], p.LinkedSources);
    }

    [Fact]
    public void Maps_flat_fields_including_down_and_string_size()
    {
        var p = Parse();
        var e = p.Entries.First(x => x.BundleId == "org.example.pixelpainter");
        Assert.Equal("Pixel Painter", e.Name);
        Assert.Equal("Example Studio", e.Developer);
        Assert.Equal("A synthetic drawing app.", e.Description);
        Assert.Equal("https://cdn.example.org/icons/pixelpainter.png", e.IconUrl);
        Assert.Equal("Utilities", e.CategoryHint);
        Assert.Equal(ModificationType.Unknown, e.ModificationHint);
        var v = Assert.Single(e.Versions);
        Assert.Equal("3.2.1", v.VersionRaw);
        Assert.Equal(new DateTimeOffset(2026, 9, 14, 0, 0, 0, TimeSpan.Zero), v.ReleaseDate);
        Assert.Equal(73400320, v.SizeBytes);
        // Signed query string preserved byte for byte.
        Assert.Equal("https://cdn.example.org/ipa/pixelpainter-3.2.1.ipa?expires=99&sig=xyz", v.DownloadUrl);
        Assert.Equal("Fixed brush lag.", v.Changelog);
        Assert.Contains("\"lock\"", e.RawJson);
    }

    [Fact]
    public void Unknown_values_stay_null_never_invented()
    {
        var e = Parse().Entries.Single(x => x.BundleId == "org.example.retrorunner");
        var v = Assert.Single(e.Versions);
        Assert.Null(v.SizeBytes);      // negative size
        Assert.Null(v.ReleaseDate);    // 1999 is before iOS apps existed
        Assert.Null(v.MinOS);
        Assert.Null(v.Sha256Claimed);
        Assert.Null(e.IconUrl);        // http icon rejected
        Assert.Equal("Games", e.CategoryHint); // numeric "type" code is not a category
        Assert.Equal("Example Games", e.Developer);
    }

    [Fact]
    public void Explicit_tweaked_category_marks_modified_and_screenshots_are_filtered()
    {
        var e = Parse().Entries.Single(x => x.BundleId == "org.example.tweakbox");
        Assert.Equal(ModificationType.Modified, e.ModificationHint);
        Assert.Equal(["https://cdn.example.org/s/1.png"], e.Screenshots);
        Assert.Equal(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), e.Versions[0].ReleaseDate);
    }

    [Fact]
    public void Unsafe_links_and_invalid_entries_are_reported_not_thrown()
    {
        var p = Parse();
        Assert.DoesNotContain(p.Entries, e => e.BundleId is "org.example.script" or "org.example.userinfo" or "org.example.http");
        Assert.Equal(3, p.Issues.Count(i => i.Code == "no_versions"));
        Assert.Contains(p.Issues, i => i.Code == "bad_bundle_id");
        Assert.Contains(p.Issues, i => i.Code == "missing_name");
        Assert.Contains(p.Issues, i => i.Code == "not_object");
    }

    [Fact]
    public void Duplicate_bundle_ids_are_kept_and_reported()
    {
        var p = Parse();
        Assert.Equal(2, p.Entries.Count(e => e.BundleId == "org.example.pixelpainter"));
        Assert.Contains(p.Issues, i => i.Code == "duplicate_bundle_id" && i.Message.Contains("org.example.pixelpainter"));
    }

    [Fact]
    public void Reads_a_versions_array_when_present()
    {
        using var doc = AdapterFixtures.Json("""
            {"apps":[{"name":"A","bundleIdentifier":"org.example.a","versions":[
              {"version":"2","date":"2026-01-02","down":"https://x.example.org/2.ipa","size":10},
              {"version":"1","downloadURL":"https://x.example.org/1.ipa"},
              {"version":"0"}]}]}
            """);
        var p = new ESignAdapter().Parse(doc.RootElement, ParseLimits.Default);
        var e = Assert.Single(p.Entries);
        Assert.Equal(["2", "1"], e.Versions.Select(v => v.VersionRaw));
        Assert.Contains(p.Issues, i => i.Code == "bad_version");
    }

    [Fact]
    public void Root_without_apps_is_a_format_error()
    {
        using var doc = AdapterFixtures.Json("""{"name":"x"}""");
        Assert.Throws<SourceFormatException>(() => new ESignAdapter().Parse(doc.RootElement, ParseLimits.Default));
        using var arr = AdapterFixtures.Json("[]");
        Assert.Throws<SourceFormatException>(() => new ESignAdapter().Parse(arr.RootElement, ParseLimits.Default));
    }
}
