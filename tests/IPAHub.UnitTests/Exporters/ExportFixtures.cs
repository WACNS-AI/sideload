using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using IPAHub.Application.Publication;
using IPAHub.Domain;

namespace IPAHub.UnitTests.Exporters;

/// <summary>A small synthetic catalog shared by the exporter tests, plus helpers to run an exporter and compare JSON.</summary>
internal static class ExportFixtures
{
    public static readonly DateTimeOffset Now = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    public static RepositoryIdentity Identity { get; } = new("IPAHub Test", "com.ipahub.test", "https://hub.example.com",
        "https://hub.example.com/icon.png", "Test repository", "https://hub.example.com");

    public static RepositoryIdentity IdentityWithoutIcon { get; } = Identity with { IconUrl = null };

    private static DateTimeOffset D(int month, int day) => new(2026, month, day, 8, 30, 0, TimeSpan.Zero);

    /// <summary>
    /// Five listings: a fully described emulator with two versions; two variants of one bundle ID (the modified one
    /// updated more recently); a utility with no icon, no release date (only the date it was first seen) and no size;
    /// and a game with no icon but a dated version.
    /// </summary>
    public static IReadOnlyList<ExportApp> Apps { get; } =
    [
        new()
        {
            ApplicationId = 1,
            VariantId = 10,
            Name = "Delta",
            BundleId = "com.example.Delta",
            Developer = "Riley",
            Subtitle = "Classic games",
            Description = "A multi-system emulator.",
            IconUrl = "https://cdn.example.com/delta.png",
            Category = AppCategory.Emulators,
            Modification = ModificationType.OpenSource,
            Verified = true,
            QualityScore = 92,
            Screenshots = ["https://cdn.example.com/delta-1.png", "https://cdn.example.com/delta-2.png"],
            SourceIds = [1],
            UpdatedAt = D(11, 20),
            Versions =
            [
                new ExportVersion(101, "1.6.2", "120", D(11, 20), "https://dl.example.com/delta-1.6.2.ipa?token=abc&sig=1", 52428800, "15.0",
                    new string('a', 64), "Bug fixes.", 1),
                new ExportVersion(100, "1.6.1", "119", D(10, 2), "https://dl.example.com/delta-1.6.1.ipa", 52000000, "15.0", null, null, 1),
            ],
        },
        new()
        {
            ApplicationId = 2,
            VariantId = 20,
            Name = "YouTube",
            BundleId = "com.google.ios.youtube",
            IconUrl = "https://cdn.example.com/yt.png",
            Category = AppCategory.Apps,
            Modification = ModificationType.Original,
            QualityScore = 75,
            SourceIds = [1],
            UpdatedAt = D(11, 10),
            Versions = [new ExportVersion(200, "19.45.4", null, D(11, 10), "https://dl.example.com/yt-19.45.4.ipa", null, "16.0", null, null, 1)],
        },
        new()
        {
            ApplicationId = 2,
            VariantId = 21,
            Name = "YouTube",
            BundleId = "com.google.ios.youtube",
            Developer = "qnblackcat",
            IconUrl = "https://cdn.example.com/uyou.png",
            Category = AppCategory.Apps,
            VariantKey = "uyou",
            VariantLabel = "uYou+",
            Modification = ModificationType.Modified,
            QualityScore = 61,
            SourceIds = [2],
            UpdatedAt = D(11, 25),
            Versions = [new ExportVersion(210, "19.45.4", "3.0.1", D(11, 25), "https://dl.example.com/uyou-3.0.1.ipa", 98000000, null, null,
                "Updated to 19.45.4.", 2)],
        },
        new()
        {
            ApplicationId = 3,
            VariantId = 30,
            Name = "No Icon Tool",
            BundleId = "com.example.noicon",
            Category = AppCategory.Utilities,
            SourceIds = [2],
            UpdatedAt = D(9, 1),
            Versions = [new ExportVersion(300, "0.9", null, null, "https://dl.example.com/noicon.ipa", null, null, null, null, 2, FirstSeenAt: D(9, 1))],
        },
        new()
        {
            ApplicationId = 4,
            VariantId = 40,
            Name = "Pixel Quest",
            BundleId = "com.example.pixelquest",
            Developer = "Pixel Co",
            Category = AppCategory.Games,
            SourceIds = [1, 2],
            UpdatedAt = D(11, 5),
            Versions = [new ExportVersion(400, "2.0", "45", D(11, 5), "https://dl.example.com/pixel-2.0.ipa", 1234, "14.0", null, null, 1)],
        },
    ];

    public static CatalogSnapshot Snapshot(IReadOnlyList<ExportApp>? apps = null) => new(7, Now, apps ?? Apps, []);

    /// <summary>The apps every edition "all" would contain, in the order the publication passes them.</summary>
    public static IReadOnlyList<ExportApp> Ordered(CatalogSnapshot? snapshot = null) =>
        new ExportFilter { Key = "all" }.Apply(snapshot ?? Snapshot());

    public static byte[] Export(ICatalogExporter exporter, IReadOnlyList<ExportApp>? apps = null, RepositoryIdentity? identity = null)
    {
        var snapshot = Snapshot(apps);
        using var ms = new MemoryStream();
        exporter.Write(ms, new ExportFilter { Key = "all" }.Apply(snapshot), identity ?? Identity, snapshot);
        return ms.ToArray();
    }

    public static JsonElement Parse(byte[] bytes)
    {
        using var doc = JsonDocument.Parse(bytes);
        return doc.RootElement.Clone();
    }

    private static string GoldenDir([CallerFilePath] string here = "") => Path.Combine(Path.GetDirectoryName(here)!, "Golden");

    /// <summary>
    /// Compares output with Golden/{name} structurally (parsed JSON, property order ignored, array order kept).
    /// Set IPAHUB_UPDATE_GOLDEN=1 to rewrite the file; review the diff before committing it.
    /// </summary>
    public static void AssertGolden(string name, byte[] actual)
    {
        var path = Path.Combine(GoldenDir(), name);
        var actualNode = JsonNode.Parse(actual);
        if (Environment.GetEnvironmentVariable("IPAHUB_UPDATE_GOLDEN") == "1")
        {
            Directory.CreateDirectory(GoldenDir());
            File.WriteAllText(path, actualNode!.ToJsonString(new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            }) + "\n", new UTF8Encoding(false));
        }

        Assert.True(File.Exists(path), $"Golden file missing: {path}");
        var expectedNode = JsonNode.Parse(File.ReadAllBytes(path));
        if (!JsonNode.DeepEquals(expectedNode, actualNode))
            Assert.Fail($"Output differs from {name}.\nExpected:\n{expectedNode!.ToJsonString()}\nActual:\n{actualNode!.ToJsonString()}");
    }
}
