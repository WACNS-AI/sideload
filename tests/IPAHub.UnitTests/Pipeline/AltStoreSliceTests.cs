using System.Text.Json;
using IPAHub.Application.Normalization;
using IPAHub.Application.Publication;
using IPAHub.Application.Publication.Exporters;
using IPAHub.Application.Sources;
using IPAHub.Application.Sources.Adapters;
using IPAHub.Domain;

namespace IPAHub.UnitTests.Pipeline;

public class AltStoreSliceTests
{
    private static JsonDocument Fixture(string name) =>
        JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "altstore", name)));

    [Fact]
    public void Detects_altstore()
    {
        using var doc = Fixture("basic.json");
        Assert.True(new AltStoreAdapter().Detect(doc.RootElement) >= 50);
    }

    [Fact]
    public void Parses_valid_entries_and_reports_invalid_ones()
    {
        using var doc = Fixture("basic.json");
        var parsed = new AltStoreAdapter().Parse(doc.RootElement, ParseLimits.Default);

        Assert.Equal("Example Source", parsed.Meta.Name);
        Assert.Equal(2, parsed.Entries.Count);
        Assert.Contains(parsed.Issues, i => i.Code == "bad_bundle_id");
        Assert.Contains(parsed.Issues, i => i.Code == "no_versions");
        Assert.Contains(parsed.Issues, i => i.Code == "not_object");

        var delta = parsed.Entries.Single(e => e.BundleId == "com.example.delta");
        Assert.Equal(2, delta.Versions.Count);
        var v = delta.Versions[0];
        Assert.Equal("1.6.2", v.VersionRaw);
        Assert.Equal("120", v.BuildRaw);
        Assert.Equal(52428800, v.SizeBytes);
        // Signed query strings are preserved exactly.
        Assert.Equal("https://dl.example.com/delta-1.6.2.ipa?token=abc&sig=1", v.DownloadUrl);
        Assert.Equal(new string('a', 64), v.Sha256Claimed);
        Assert.Equal("https://example.com/delta.png", delta.IconUrl);
        Assert.Equal(2, delta.Screenshots.Count);

        var legacy = parsed.Entries.Single(e => e.BundleId == "com.example.legacy");
        Assert.Equal("2.0", legacy.Versions.Single().VersionRaw);
        Assert.Equal(new DateTimeOffset(2025, 1, 15, 0, 0, 0, TimeSpan.Zero), legacy.Versions.Single().ReleaseDate);
    }

    [Fact]
    public void Entry_limit_is_enforced()
    {
        using var doc = Fixture("basic.json");
        var parsed = new AltStoreAdapter().Parse(doc.RootElement, ParseLimits.Default with { MaxEntries = 1 });
        Assert.Single(parsed.Entries);
        Assert.Contains(parsed.Issues, i => i.Code == "entry_limit");
    }

    [Fact]
    public void Missing_apps_is_a_format_error()
    {
        using var doc = JsonDocument.Parse("{\"name\":\"x\"}");
        Assert.Throws<SourceFormatException>(() => new AltStoreAdapter().Parse(doc.RootElement, ParseLimits.Default));
    }

    [Fact]
    public void Normalizer_keys_variants_by_name_and_hint_not_modification_guess()
    {
        var n = new ListingNormalizer(new Classifier());
        ParsedEntry E(string name, string? hint = null, ModificationType mod = ModificationType.Unknown) => new()
        {
            Name = name,
            BundleId = "com.Google.ios.youtube",
            VariantHint = hint,
            ModificationHint = mod,
            Versions = [new ParsedVersion("1.0", null, null, "https://a.example/y.ipa", null, null, null, null)],
        };

        var a = n.Normalize(E("YouTube"))!;
        var b = n.Normalize(E("YouTube"))!;
        var c = n.Normalize(E("YouTube Plus"))!;
        var d = n.Normalize(E("YouTube", "beta"))!;
        var e = n.Normalize(E("YouTube", mod: ModificationType.Modified))!;

        Assert.Equal("com.google.ios.youtube", a.CanonicalBundleId);
        Assert.Equal(a.VariantKey, b.VariantKey);
        Assert.NotEqual(a.VariantKey, c.VariantKey);
        Assert.NotEqual(a.VariantKey, d.VariantKey);
        Assert.NotEqual(a.VariantKey, e.VariantKey);
        Assert.Equal(ModificationType.Unknown, c.Modification); // a name like "Plus" never implies a mod
    }

    [Fact]
    public void Classifier_uses_hints_only()
    {
        Assert.Equal(AppCategory.Games, Classifier.FromHint("games"));
        Assert.Equal(AppCategory.Emulators, Classifier.FromHint("Emulators"));
        Assert.Equal(AppCategory.Games, Classifier.FromHint("Games & Emulators")); // first recognised word
        Assert.Equal(AppCategory.Unknown, Classifier.FromHint("weird"));
        Assert.Equal(AppCategory.Unknown, Classifier.FromHint(null));
    }

    private static CatalogSnapshot Snapshot(params ExportApp[] apps) =>
        new(7, new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero), apps, []);

    private static ExportApp App(long id, long variant, string bundle, string name, DateTimeOffset date, AppCategory cat = AppCategory.Games,
        string variantKey = "default", string? label = null) => new()
    {
        ApplicationId = id,
        VariantId = variant,
        Name = name,
        BundleId = bundle,
        Category = cat,
        VariantKey = variantKey,
        VariantLabel = label,
        UpdatedAt = date,
        Versions = [new ExportVersion(variant * 10, "1.0", "5", date, $"https://dl.example.com/{bundle}-{variant}.ipa", 1234, "15.0", null, null, 1)],
    };

    [Fact]
    public void Export_round_trips_through_the_adapter()
    {
        var d = new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);
        var snap = Snapshot(App(1, 1, "com.example.a", "Alpha", d), App(2, 2, "com.example.b", "Beta \"quoted\" <tag>", d.AddDays(1)));
        var identity = new RepositoryIdentity("Test", "com.test", "https://hub.example.com", null, "desc", null);

        using var ms = new MemoryStream();
        new AltStoreExporter().Write(ms, new ExportFilter { Key = "all" }.Apply(snap), identity, snap);
        using var doc = JsonDocument.Parse(ms.ToArray());
        var parsed = new AltStoreAdapter().Parse(doc.RootElement, ParseLimits.Default);

        Assert.Equal(2, parsed.Entries.Count);
        Assert.Empty(parsed.Issues);
        Assert.Equal("Beta \"quoted\" <tag>", parsed.Entries[0].Name); // the newer listing is first
        Assert.Equal("https://hub.example.com/repo.altstore.json", doc.RootElement.GetProperty("sourceURL").GetString());
    }

    [Fact]
    public void Export_is_deterministic()
    {
        var d = new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);
        var snap = Snapshot(App(2, 2, "com.example.b", "B", d), App(1, 1, "com.example.a", "A", d));
        var identity = new RepositoryIdentity("T", "com.t", "https://h.example", null, null, null);
        byte[] Run()
        {
            using var ms = new MemoryStream();
            new AltStoreExporter().Write(ms, new ExportFilter { Key = "all" }.Apply(snap), identity, snap);
            return ms.ToArray();
        }

        Assert.Equal(Run(), Run());
    }

    [Fact]
    public void Altstore_keeps_one_listing_per_bundle_but_full_keeps_all()
    {
        var d = new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);
        var snap = Snapshot(App(1, 1, "com.example.a", "A", d), App(1, 2, "com.example.a", "A", d.AddDays(2), variantKey: "aplus", label: "A Plus"));
        var identity = new RepositoryIdentity("T", "com.t", "https://h.example", null, null, null);
        var apps = new ExportFilter { Key = "all" }.Apply(snap);

        using var a = new MemoryStream();
        new AltStoreExporter().Write(a, apps, identity, snap);
        using var full = new MemoryStream();
        new AltStoreFullExporter().Write(full, apps, identity, snap);

        var unique = JsonDocument.Parse(a.ToArray()).RootElement.GetProperty("apps");
        Assert.Equal(1, unique.GetArrayLength());
        Assert.Equal("A (Plus)", unique[0].GetProperty("name").GetString()); // newest variant kept; only the label part that differs from the name
        Assert.Equal(2, JsonDocument.Parse(full.ToArray()).RootElement.GetProperty("apps").GetArrayLength());
    }

    [Fact]
    public void Filters_apply_category_recent_and_limit()
    {
        var now = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        var snap = Snapshot(
            App(1, 1, "com.e.a", "A", now.AddDays(-1)),
            App(2, 2, "com.e.b", "B", now.AddDays(-30), AppCategory.Utilities),
            App(3, 3, "com.e.c", "C", now.AddDays(-2)));

        Assert.Equal(["A", "C"], new ExportFilter { Key = "g", Categories = new HashSet<AppCategory> { AppCategory.Games } }.Apply(snap).Select(a => a.Name));
        Assert.Equal(["A", "C"], new ExportFilter { Key = "r", UpdatedWithinDays = 14 }.Apply(snap).Select(a => a.Name));
        Assert.Equal(["A"], new ExportFilter { Key = "m", Limit = 1 }.Apply(snap).Select(a => a.Name));
    }
}
