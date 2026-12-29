using IPAHub.Application.Sources;
using IPAHub.Application.Sources.Adapters;
using IPAHub.Domain;

namespace IPAHub.UnitTests.Adapters;

public class ScarletAdapterTests
{
    private static ParsedSource Parse(ParseLimits? limits = null)
    {
        using var doc = AdapterFixtures.Load("scarlet", "basic.json");
        return new ScarletAdapter().Parse(doc.RootElement, limits ?? ParseLimits.Default);
    }

    [Fact]
    public void Reads_meta()
    {
        var p = Parse();
        Assert.Equal(SourceFormat.Scarlet, p.Format);
        Assert.Equal("Synthetic Scarlet Repo", p.Meta.Name);
        Assert.Equal("https://scarlet.example.org/icon.png", p.Meta.IconUrl);
    }

    [Fact]
    public void Maps_item_fields()
    {
        var e = Parse().Entries.Single(x => x.BundleId == "org.example.arcadeemu");
        Assert.Equal("Arcade Emu Sample", e.Name);
        Assert.Equal("Open Emu Folks", e.Developer);
        Assert.Equal("A synthetic emulator.", e.Description);
        Assert.Equal("https://scarlet.example.org/icons/emu.png", e.IconUrl);
        Assert.Equal("Emulators", e.CategoryHint);
        Assert.Equal(ModificationType.Unknown, e.ModificationHint);
        Assert.Equal("Emulators/org.example.arcadeemu", e.ExternalEntryId);
        var v = Assert.Single(e.Versions);
        Assert.Equal("0.9.2", v.VersionRaw);
        Assert.Equal("https://files.example.org/emu-0.9.2.ipa", v.DownloadUrl);
        Assert.Null(v.ReleaseDate);
        Assert.Null(v.SizeBytes);
        Assert.Contains("enableBackup", e.RawJson);
    }

    [Fact]
    public void Tweaked_section_marks_modified_and_uses_item_category()
    {
        var p = Parse();
        var chat = p.Entries.Single(x => x.BundleId == "org.example.chat" && x.ModificationHint == ModificationType.Modified);
        Assert.Equal("Social", chat.CategoryHint);
        Assert.Equal(["Tweaked", "Social"], chat.Tags);
        Assert.Equal(2, chat.Screenshots.Count); // data: URL rejected
        Assert.Contains("banner", chat.RawJson);

        var tube = p.Entries.Single(x => x.BundleId == "org.example.videotube");
        Assert.Equal(ModificationType.Modified, tube.ModificationHint);
        Assert.Equal("Tweaked", tube.CategoryHint); // no item category: the section is the hint
    }

    [Theory]
    [InlineData("apps", "2", "Games")]
    [InlineData("apps", "\"2\"", "Games")]
    [InlineData("apps", "1", "apps")]
    [InlineData("apps", "3", "apps")]
    [InlineData("apps", "null", "apps")]
    [InlineData("Utilities", "2", "Utilities")]
    public void Type_2_marks_a_game_only_in_the_generic_apps_section(string section, string type, string hint)
    {
        using var doc = System.Text.Json.JsonDocument.Parse($$"""
            {"META":{"repoName":"R"},"{{section}}":[{"name":"A","bundleID":"org.example.a","version":"1","type":{{type}},"down":"https://x.example.org/a.ipa"}]}
            """);
        Assert.Equal(hint, Assert.Single(new ScarletAdapter().Parse(doc.RootElement, ParseLimits.Default).Entries).CategoryHint);
    }

    [Fact]
    public void App_names_never_set_modification()
    {
        var e = Parse().Entries.Single(x => x.BundleId == "org.example.hackedname");
        Assert.Equal(ModificationType.Unknown, e.ModificationHint);
        Assert.Equal("Games", e.CategoryHint);
    }

    [Fact]
    public void Reads_versions_array_and_drops_bad_values()
    {
        var p = Parse();
        var e = p.Entries.Single(x => x.BundleId == "org.example.blockdrop");
        Assert.Equal(["2.4", "2.3"], e.Versions.Select(v => v.VersionRaw));
        Assert.Equal(1048576, e.Versions[0].SizeBytes);
        Assert.Equal(new DateTimeOffset(2026, 10, 10, 0, 0, 0, TimeSpan.Zero), e.Versions[0].ReleaseDate);
        Assert.Equal("New levels.", e.Versions[0].Changelog);
        Assert.Null(e.Versions[1].SizeBytes);
        Assert.Null(e.Versions[1].ReleaseDate);
        Assert.Contains(p.Issues, i => i.Code == "bad_version" && i.Path.StartsWith("Games[0]", StringComparison.Ordinal));
    }

    [Fact]
    public void Invalid_items_and_duplicates_are_reported()
    {
        var p = Parse();
        Assert.Contains(p.Issues, i => i.Code == "bad_bundle_id");
        Assert.Contains(p.Issues, i => i.Code == "no_versions" && i.Path == "Other[1]");
        Assert.Contains(p.Issues, i => i.Code == "not_object" && i.Path == "Other[2]");
        Assert.Contains(p.Issues, i => i.Code == "duplicate_bundle_id");
        Assert.Equal(2, p.Entries.Count(e => e.BundleId == "org.example.chat"));
        Assert.Equal(6, p.Entries.Count);
    }

    [Fact]
    public void Entry_limit_counts_across_sections()
    {
        var p = Parse(ParseLimits.Default with { MaxEntries = 3 });
        Assert.Equal(3, p.Entries.Count);
        Assert.Single(p.Issues, i => i.Code == "entry_limit");
    }

    [Fact]
    public void Document_without_meta_or_sections_is_a_format_error()
    {
        using var doc = AdapterFixtures.Json("""{"name":"x","count":3}""");
        Assert.Throws<SourceFormatException>(() => new ScarletAdapter().Parse(doc.RootElement, ParseLimits.Default));
        using var arr = AdapterFixtures.Json("[1]");
        Assert.Throws<SourceFormatException>(() => new ScarletAdapter().Parse(arr.RootElement, ParseLimits.Default));
    }

    [Fact]
    public void Linked_sources_from_root_and_meta()
    {
        using var doc = AdapterFixtures.Json("""
            {"META":{"repoName":"R","repos":["https://a.example.org/r.json"]},"sources":[{"url":"https://b.example.org/s.json"},"ftp://x"]}
            """);
        var p = new ScarletAdapter().Parse(doc.RootElement, ParseLimits.Default);
        Assert.Equal(["https://b.example.org/s.json", "https://a.example.org/r.json"], p.LinkedSources);
        Assert.Empty(p.Entries);
    }
}
