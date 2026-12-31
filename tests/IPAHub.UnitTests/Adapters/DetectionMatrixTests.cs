using System.Text.Json;
using IPAHub.Application.Sources;
using IPAHub.Application.Sources.Adapters;
using IPAHub.Domain;
using Microsoft.Extensions.DependencyInjection;

namespace IPAHub.UnitTests.Adapters;

public class DetectionMatrixTests
{
    public static TheoryData<string, string, SourceFormat> Fixtures => new()
    {
        { "altstore", "basic.json", SourceFormat.AltStore },
        { "esign", "basic.json", SourceFormat.ESign },
        { "scarlet", "basic.json", SourceFormat.Scarlet },
        { "github", "releases.json", SourceFormat.GitHubReleases },
        { "gitlab", "releases.json", SourceFormat.GitLabReleases },
    };

    [Theory]
    [MemberData(nameof(Fixtures))]
    public void Each_fixture_is_detected_as_its_own_format_and_only_that(string folder, string file, SourceFormat expected)
    {
        using var doc = AdapterFixtures.Load(folder, file);
        foreach (var adapter in AdapterFixtures.All())
        {
            var score = adapter.Detect(doc.RootElement);
            Assert.InRange(score, 0, 100);
            if (adapter.Format == expected) Assert.True(score >= AdapterRegistry.MinConfidence, $"{adapter.Format} scored {score} on its own fixture");
            else Assert.True(score < AdapterRegistry.MinConfidence, $"{adapter.Format} scored {score} on the {expected} fixture");
        }

        Assert.Equal(expected, AdapterFixtures.Registry().Detect(doc.RootElement)?.Format);
    }

    [Theory]
    [MemberData(nameof(Fixtures))]
    public void Registry_parses_unknown_format_via_detection(string folder, string file, SourceFormat expected)
    {
        using var doc = AdapterFixtures.Load(folder, file);
        var parsed = AdapterFixtures.Registry().Parse(SourceFormat.Unknown, doc.RootElement, ParseLimits.Default, AdapterFixtures.GitHubContext);
        Assert.Equal(expected, parsed.Format);
        Assert.NotEmpty(parsed.Entries);
    }

    [Fact]
    public void Flat_document_with_source_url_is_esign_bare_flat_is_altstore_legacy()
    {
        const string app = """
            {"name":"A","bundleIdentifier":"org.example.a","developerName":"D","subtitle":"S","localizedDescription":"L",
             "iconURL":"https://x.example.org/i.png","category":"Tweaked","beta":true,"tintColor":"ff0000","patreon":{"pledge":1},
             "screenshotURLs":["https://x.example.org/s.png"],"version":"1","versionDate":"2026-01-01","versionDescription":"C",
             "downloadURL":"https://x.example.org/a.ipa","size":5,"minOSVersion":"15.0","sha256":"ABABABABABABABABABABABABABABABABABABABABABABABABABABABABABABABAB"}
            """;
        using var esign = AdapterFixtures.Json($$"""{"name":"R","identifier":"org.example.r","sourceURL":"https://x.example.org/r.json","apps":[{{app}}]}""");
        using var legacy = AdapterFixtures.Json($$"""{"name":"R","identifier":"org.example.r","apps":[{{app}}]}""");
        var reg = AdapterFixtures.Registry();
        Assert.Equal(SourceFormat.ESign, reg.Detect(esign.RootElement)?.Format);
        Assert.Equal(SourceFormat.AltStore, reg.Detect(legacy.RootElement)?.Format);

        // Either way the entry is read the same: a mis-detection loses nothing.
        var a = new AltStoreAdapter().Parse(esign.RootElement, ParseLimits.Default).Entries.Single();
        var e = new ESignAdapter().Parse(esign.RootElement, ParseLimits.Default).Entries.Single();
        Assert.Equal(JsonSerializer.Serialize(a), JsonSerializer.Serialize(e));
        Assert.Equal(ModificationType.Modified, a.ModificationHint);
        Assert.Equal("beta", a.VariantHint);
        Assert.Contains("patreon", a.RawJson);
        Assert.NotNull(a.Versions.Single().Sha256Claimed);
    }

    [Fact]
    public void A_versions_array_anywhere_means_altstore()
    {
        using var doc = AdapterFixtures.Json("""
            {"name":"R","sourceURL":"https://x.example.org/r.json","apps":[
              {"name":"A","bundleIdentifier":"org.example.a","version":"1","downloadURL":"https://x.example.org/a.ipa"},
              {"name":"B","bundleIdentifier":"org.example.b","versions":[{"version":"1","downloadURL":"https://x.example.org/b.ipa"}]}]}
            """);
        Assert.Equal(SourceFormat.AltStore, AdapterFixtures.Registry().Detect(doc.RootElement)?.Format);
    }

    [Theory]
    [InlineData("Apps")]
    [InlineData("apps")]
    public void Scarlet_section_named_apps_is_still_scarlet(string section)
    {
        using var doc = AdapterFixtures.Json($$"""
            {"META":{"repoName":"S"},"{{section}}":[{"name":"A","version":"1","down":"https://s.example.org/a.ipa","dev":"D","bundleID":"org.example.a"}]}
            """);
        Assert.Equal(SourceFormat.Scarlet, AdapterFixtures.Registry().Detect(doc.RootElement)?.Format);
        var p = new ScarletAdapter().Parse(doc.RootElement, ParseLimits.Default);
        Assert.Equal(section, Assert.Single(p.Entries).CategoryHint);
    }

    [Fact]
    public void Empty_altstore_source_is_detected()
    {
        using var doc = AdapterFixtures.Json("""{"name":"Empty","identifier":"org.example.empty","apps":[]}""");
        Assert.Equal(SourceFormat.AltStore, AdapterFixtures.Registry().Detect(doc.RootElement)?.Format);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("42")]
    [InlineData("\"apps\"")]
    [InlineData("""{"apps":"nope"}""")]
    [InlineData("""{"apps":[1,2,3]}""")]
    [InlineData("""[{"name":"x"}]""")]
    [InlineData("""{"data":{"items":[]}}""")]
    public void Unrecognised_documents_detect_nothing(string json)
    {
        using var doc = AdapterFixtures.Json(json);
        Assert.Null(AdapterFixtures.Registry().Detect(doc.RootElement));
        Assert.Throws<SourceFormatException>(() => AdapterFixtures.Registry().Parse(SourceFormat.Unknown, doc.RootElement, ParseLimits.Default));
    }

    private sealed class FixedScore(SourceFormat format, int score) : ISourceAdapter
    {
        public SourceFormat Format => format;
        public string Version => "test";
        public int Detect(JsonElement root) => score;
        public ParsedSource Parse(JsonElement root, ParseLimits limits, AdapterContext? context = null) =>
            new(format, "test", new ParsedSourceMeta(null, null, null, null, null, null), [], [], []);
    }

    [Fact]
    public void Ties_use_fixed_format_order_not_registration_order()
    {
        using var doc = AdapterFixtures.Json("{}");
        var a = new AdapterRegistry([new FixedScore(SourceFormat.GitHubReleases, 70), new FixedScore(SourceFormat.Scarlet, 70), new FixedScore(SourceFormat.AltStore, 70)]);
        var b = new AdapterRegistry([new FixedScore(SourceFormat.AltStore, 70), new FixedScore(SourceFormat.Scarlet, 70), new FixedScore(SourceFormat.GitHubReleases, 70)]);
        Assert.Equal(SourceFormat.AltStore, a.Detect(doc.RootElement)?.Format);
        Assert.Equal(SourceFormat.AltStore, b.Detect(doc.RootElement)?.Format);
    }

    [Fact]
    public void Never_picks_below_fifty()
    {
        using var doc = AdapterFixtures.Json("{}");
        Assert.Null(new AdapterRegistry([new FixedScore(SourceFormat.AltStore, 49), new FixedScore(SourceFormat.ESign, 12)]).Detect(doc.RootElement));
        Assert.Equal(SourceFormat.ESign,
            new AdapterRegistry([new FixedScore(SourceFormat.AltStore, 49), new FixedScore(SourceFormat.ESign, 50)]).Detect(doc.RootElement)?.Format);
    }

    [Fact]
    public void Declared_format_without_adapter_is_a_clear_error()
    {
        using var doc = AdapterFixtures.Json("{}");
        var ex = Assert.Throws<SourceFormatException>(() => new AdapterRegistry([new AltStoreAdapter()]).Parse(SourceFormat.Scarlet, doc.RootElement, ParseLimits.Default));
        Assert.Contains("Scarlet", ex.Message);
    }

    [Fact]
    public void Di_registration_includes_all_adapters()
    {
        var services = new ServiceCollection();
        services.AddSingleton<ISourceAdapter, AltStoreAdapter>();
        services.AddSourceAdapters();
        services.AddSingleton<AdapterRegistry>();
        using var sp = services.BuildServiceProvider();
        var reg = sp.GetRequiredService<AdapterRegistry>();
        Assert.Equal([SourceFormat.AltStore, SourceFormat.ESign, SourceFormat.Scarlet, SourceFormat.GitHubReleases, SourceFormat.GitLabReleases, SourceFormat.Telegram], reg.All.Select(a => a.Format));
    }
}
