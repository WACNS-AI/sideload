using System.Text.Json;
using IPAHub.Application.Sources;
using IPAHub.Contracts.Admin;
using IPAHub.Domain;
using IPAHub.Infrastructure.Admin;

namespace IPAHub.UnitTests.Admin;

public class SourceSettingsTests
{
    [Fact]
    public void Null_means_unchanged_and_blank_or_empty_object_clears()
    {
        Assert.False(SourceSettings.Check(null).Provided);
        foreach (var clear in new[] { "", "   ", "{}" })
        {
            var r = SourceSettings.Check(clear);
            Assert.True(r.Provided);
            Assert.Null(r.Json);
            Assert.Null(r.Error);
        }
    }

    [Fact]
    public void Valid_settings_are_normalized_in_documented_key_order()
    {
        var r = SourceSettings.Check("""
            { "assetPattern": " App-*.ipa ", "includePrereleases": false, "modification": "opensource", "category": "developertools",
              "iconUrl": "HTTPS://CDN.Example.com/i.png", "developer": "Dev", "name": " Example ", "bundleId": "com.example.app" }
            """);
        Assert.Null(r.Error);
        Assert.Equal(
            """{"bundleId":"com.example.app","name":"Example","developer":"Dev","iconUrl":"https://cdn.example.com/i.png","category":"DeveloperTools","modification":"OpenSource","includePrereleases":false,"assetPattern":"App-*.ipa"}""",
            r.Json);

        // The adapter reads exactly what the admin API stored.
        var ctx = AdapterContext.FromSettings(r.Json);
        Assert.Equal("com.example.app", ctx.BundleId);
        Assert.Equal("Example", ctx.Name);
        Assert.Equal(ModificationType.OpenSource, ctx.Modification);
        Assert.False(ctx.IncludePrereleases);
        Assert.Equal("App-*.ipa", ctx.AssetPattern);
    }

    [Fact]
    public void Every_setting_the_adapter_reads_is_accepted_and_read_back()
    {
        // The adapter (AdapterContext.FromSettings) is the source of truth: each accepted key must reach it.
        var r = SourceSettings.Check("""
            { "bundleId": "com.example.app", "name": "Example", "developer": "Dev", "subtitle": "Short line",
              "description": "First line.\nSecond\tline.", "iconUrl": "https://cdn.example.com/i.png", "category": "utilities",
              "modification": "OpenSource", "includePrereleases": false, "assetPattern": "App-*.ipa" }
            """);
        Assert.Null(r.Error);
        Assert.Equal(SourceSettingsKeys.All, JsonDocument.Parse(r.Json!).RootElement.EnumerateObject().Select(p => p.Name).ToList());

        var ctx = AdapterContext.FromSettings(r.Json);
        Assert.Equal("com.example.app", ctx.BundleId);
        Assert.Equal("Example", ctx.Name);
        Assert.Equal("Dev", ctx.Developer);
        Assert.Equal("Short line", ctx.Subtitle);
        Assert.Equal("First line.\nSecond\tline.", ctx.Description);
        Assert.Equal("https://cdn.example.com/i.png", ctx.IconUrl);
        Assert.Equal("Utilities", ctx.Category);
        Assert.Equal(ModificationType.OpenSource, ctx.Modification);
        Assert.False(ctx.IncludePrereleases);
        Assert.Equal("App-*.ipa", ctx.AssetPattern);
    }

    [Fact]
    public void Subtitle_follows_the_adapter_length()
    {
        Assert.Null(SourceSettings.Check(JsonSerializer.Serialize(new Dictionary<string, string> { ["subtitle"] = new('x', 300) })).Error);
        Assert.Contains("300", SourceSettings.Check(JsonSerializer.Serialize(new Dictionary<string, string> { ["subtitle"] = new('x', 301) })).Error,
            StringComparison.Ordinal);
    }

    [Fact]
    public void The_documented_keys_are_exactly_the_accepted_keys()
    {
        var doc = File.ReadAllText(Path.Combine(AdminUi.AdminUiFiles.RepoRoot, "docs", "formats", "source-formats.md"));
        var section = doc[doc.IndexOf("### Source settings", StringComparison.Ordinal)..];
        var example = section[(section.IndexOf("```json", StringComparison.Ordinal) + 7)..];
        example = example[..example.IndexOf("```", StringComparison.Ordinal)];
        Assert.Equal(SourceSettingsKeys.All, JsonDocument.Parse(example).RootElement.EnumerateObject().Select(p => p.Name).ToList());
        Assert.Null(SourceSettings.Check(example).Error);
        foreach (var key in SourceSettingsKeys.All) Assert.Contains($"| `{key}` |", section, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"appName":"x"}""", "Unknown settings key")]
    [InlineData("""{"adapter":{"bundleId":"com.example.app"}}""", "Unknown settings key")]
    [InlineData("""{"subtitle":"line\nbreak"}""", "control characters")]
    [InlineData("""{"description":"bell\u0007"}""", "control characters")]
    [InlineData("""{"BundleId":"com.example.app"}""", "Unknown settings key")]
    [InlineData("""{"bundleId":"com.a.b","bundleId":"com.c.d"}""", "more than once")]
    [InlineData("""{"bundleId":7}""", "non-empty string")]
    [InlineData("""{"name":"  "}""", "non-empty string")]
    [InlineData("""{"name":null}""", "non-empty string")]
    [InlineData("""{"includePrereleases":"false"}""", "true or false")]
    [InlineData("""{"bundleId":"no dots"}""", "bundle identifier")]
    [InlineData("""{"iconUrl":"http://example.com/i.png"}""", "https")]
    [InlineData("""{"category":"Weapons"}""", "category must be one of")]
    [InlineData("""{"modification":"1"}""", "modification must be one of")]
    [InlineData("""{"developer":"line\nbreak"}""", "control characters")]
    [InlineData("""["a"]""", "JSON object")]
    [InlineData("""{"name":"x",}""", "valid JSON")]
    [InlineData("""{"name":{"nested":1}}""", "non-empty string")]
    public void Invalid_settings_are_rejected(string json, string message)
    {
        var r = SourceSettings.Check(json);
        Assert.True(r.Provided);
        Assert.NotNull(r.Error);
        Assert.Contains(message, r.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void Size_is_limited_in_utf8_bytes()
    {
        // 1500 three-byte characters: 4500 bytes but far fewer chars than the limit.
        var big = "{\"name\":\"" + new string('€', 1500) + "\"}";
        Assert.True(big.Length < AdminLimits.SourceSettingsMaxBytes);
        Assert.Contains("bytes", SourceSettings.Check(big).Error, StringComparison.Ordinal);
        Assert.Contains("characters", SourceSettings.Check(JsonSerializer.Serialize(new Dictionary<string, string> { ["name"] = new('x', 201) })).Error,
            StringComparison.Ordinal);
    }

    [Fact]
    public void Audit_view_redacts_the_icon_url_and_comparison_ignores_key_order_and_spacing()
    {
        var view = SourceSettings.AuditView("""{"iconUrl":"https://cdn.example.com/i.png?token=secret","includePrereleases":true}""")!;
        Assert.DoesNotContain("secret", (string)view["iconUrl"]!, StringComparison.Ordinal);
        Assert.Equal(true, view["includePrereleases"]);
        Assert.Null(SourceSettings.AuditView(null));

        Assert.True(SourceSettings.SameSettings("""{"name": "A", "bundleId": "com.a.b"}""", """{"bundleId":"com.a.b","name":"A"}"""));
        Assert.False(SourceSettings.SameSettings("""{"name":"A"}""", """{"name":"B"}"""));
        Assert.False(SourceSettings.SameSettings("""{"iconUrl":"https://x.example.com/a?s=1"}""", """{"iconUrl":"https://x.example.com/a?s=2"}"""));
        Assert.True(SourceSettings.SameSettings(null, null));
        Assert.False(SourceSettings.SameSettings(null, """{"name":"A"}"""));
    }

    [Fact]
    public void Filter_helpers_match_case_insensitively_and_return_canonical_spellings()
    {
        Assert.True(AdminValidation.TryOneOf(null, ReportStates.All, out var none));
        Assert.Null(none);
        Assert.True(AdminValidation.TryOneOf(" dismissed ", ReportStates.All, out var state));
        Assert.Equal("Dismissed", state);
        Assert.False(AdminValidation.TryOneOf("Closed", ReportStates.All, out _));
        Assert.Equal("Telegram", AdminValidation.Canonical("telegram", NotificationChannelKinds.All));
        Assert.Equal("pager", AdminValidation.Canonical("pager", NotificationChannelKinds.All));
    }

    [Fact]
    public void Eligibility_counts_list_every_state()
    {
        var counts = AdminCatalogService.EligibilityCounts([("Eligible", 2), ("Excluded", 1), ("Eligible", 3), ("Bogus", 9)]);
        Assert.Equal(ListingEligibilities.All.Order(), counts.Keys.Order());
        Assert.Equal(5, counts["Eligible"]);
        Assert.Equal(1, counts["Excluded"]);
        Assert.Equal(0, counts["TakenDown"]);
    }
}
