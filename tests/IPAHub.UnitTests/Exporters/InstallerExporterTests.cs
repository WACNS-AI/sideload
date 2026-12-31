using System.Text;
using System.Text.Json;
using IPAHub.Application.Publication;
using IPAHub.Application.Publication.Exporters;
using IPAHub.Application.Sources;
using IPAHub.Application.Sources.Adapters;
using IPAHub.Contracts;
using IPAHub.Domain;
using Microsoft.Extensions.DependencyInjection;

namespace IPAHub.UnitTests.Exporters;

public class InstallerExporterTests
{
    public static TheoryData<string> AllKeys => new() { "altstore", "altstore-full", "sidestore", "livecontainer", "feather", "esign", "ksign", "scarlet" };

    public static TheoryData<string> AltStoreBased => new() { "altstore", "altstore-full", "sidestore", "livecontainer", "feather", "ksign" };

    private static ICatalogExporter Exporter(string key) => key switch
    {
        "altstore" => new AltStoreExporter(),
        "altstore-full" => new AltStoreFullExporter(),
        "sidestore" => new SideStoreExporter(),
        "livecontainer" => new LiveContainerExporter(),
        "feather" => new FeatherExporter(),
        "esign" => new ESignExporter(),
        "ksign" => new KSignExporter(),
        "scarlet" => new ScarletExporter(),
        _ => throw new ArgumentOutOfRangeException(nameof(key)),
    };

    private static List<string?> Names(JsonElement root, string array = "apps") =>
        root.GetProperty(array).EnumerateArray().Select(a => a.GetProperty("name").GetString()).ToList();

    // ------------------------------------------------------------------ golden files

    [Theory]
    [InlineData("sidestore")]
    [InlineData("livecontainer")]
    [InlineData("feather")]
    [InlineData("esign")]
    [InlineData("ksign")]
    [InlineData("scarlet")]
    public void Matches_golden(string key) => ExportFixtures.AssertGolden($"{key}.json", ExportFixtures.Export(Exporter(key)));

    // ------------------------------------------------------------------ registration

    [Fact]
    public void Every_edition_and_installer_key_resolves_to_a_registered_exporter()
    {
        var services = new ServiceCollection();
        services.AddSingleton<ICatalogExporter, AltStoreExporter>();
        services.AddSingleton<ICatalogExporter, AltStoreFullExporter>();
        services.AddCatalogExporters();
        services.AddCatalogExporters(); // idempotent
        using var sp = services.BuildServiceProvider();
        var exporters = sp.GetServices<ICatalogExporter>().ToList();
        var keys = exporters.Select(e => e.Key).ToList();

        Assert.Equal(keys.Count, keys.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        foreach (var edition in new DefaultEditionCatalog().Editions) Assert.Contains(edition.ExporterKey, keys);
        foreach (var installer in InstallerKeys.All) Assert.Contains(installer, keys);
        Assert.All(exporters, e => Assert.False(string.IsNullOrWhiteSpace(e.AdapterVersion)));
    }

    [Fact]
    public void Installer_editions_are_published_under_their_key()
    {
        var editions = new DefaultEditionCatalog().Editions;
        foreach (var installer in InstallerKeys.All)
        {
            var ed = Assert.Single(editions, e => e.Path == $"repo.{installer}.json");
            Assert.Equal(installer, ed.ExporterKey);
            Assert.Equal("all", ed.Filter.Key);
        }
    }

    // ------------------------------------------------------------------ determinism, encoding

    [Theory]
    [MemberData(nameof(AllKeys))]
    public void Output_is_deterministic_and_independent_of_snapshot_order(string key)
    {
        var a = ExportFixtures.Export(Exporter(key));
        var b = ExportFixtures.Export(Exporter(key));
        var shuffled = ExportFixtures.Export(Exporter(key), ExportFixtures.Apps.Reverse().ToList());
        Assert.Equal(a, b);
        Assert.Equal(a, shuffled);
    }

    [Theory]
    [MemberData(nameof(AllKeys))]
    public void Output_is_utf8_without_bom(string key)
    {
        var bytes = ExportFixtures.Export(Exporter(key));
        Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF);
        var text = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes);
        Assert.StartsWith("{", text, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(AllKeys))]
    public void Hostile_strings_round_trip_exactly(string key)
    {
        const string hostile = "Evil \"quoted\" </script><script>alert(1)</script> \\ \u202Eslrifeht\u202C \u200F\u05E9\u05DC\u05D5\u05DD \u0000\u001f \U0001F600 \u2028\u2029 ' & <";
        var app = ExportFixtures.Apps[0] with
        {
            Name = hostile,
            Description = hostile,
            Developer = hostile,
            Versions = [ExportFixtures.Apps[0].Versions[0] with { Changelog = hostile }],
        };
        var bytes = ExportFixtures.Export(Exporter(key), [app], ExportFixtures.Identity with { Name = hostile });
        var text = Encoding.UTF8.GetString(bytes);
        Assert.DoesNotContain("\u0000", text, StringComparison.Ordinal); // control characters are escaped
        Assert.DoesNotContain("\u2028", text, StringComparison.Ordinal);

        var root = ExportFixtures.Parse(bytes);
        var appElement = key == "scarlet" ? root.GetProperty("Emulators")[0] : root.GetProperty("apps")[0];
        Assert.Equal(hostile, appElement.GetProperty("name").GetString());
        var descKey = key switch { "scarlet" => "description", _ => "localizedDescription" };
        Assert.Equal(hostile, appElement.GetProperty(descKey).GetString());
        var repoName = key == "scarlet" ? root.GetProperty("META").GetProperty("repoName") : root.GetProperty("name");
        Assert.Equal(hostile, repoName.GetString());
    }

    [Theory]
    [MemberData(nameof(AllKeys))]
    public void Empty_catalog_is_valid_json(string key)
    {
        var root = ExportFixtures.Parse(ExportFixtures.Export(Exporter(key), []));
        Assert.Equal(JsonValueKind.Object, root.ValueKind);
        if (key == "scarlet")
        {
            Assert.Equal("IPAHub Test", root.GetProperty("META").GetProperty("repoName").GetString());
            Assert.Single(root.EnumerateObject()); // no empty sections
        }
        else
        {
            Assert.Equal(0, root.GetProperty("apps").GetArrayLength());
        }
    }

    // ------------------------------------------------------------------ bundle-ID uniqueness and variants

    [Fact]
    public void Sidestore_keeps_one_variant_per_bundle_id()
    {
        var root = ExportFixtures.Parse(ExportFixtures.Export(new SideStoreExporter()));
        var youtube = root.GetProperty("apps").EnumerateArray()
            .Where(a => a.GetProperty("bundleIdentifier").GetString() == "com.google.ios.youtube").ToList();
        var only = Assert.Single(youtube);
        Assert.Equal("YouTube (uYou+)", only.GetProperty("name").GetString());
        var bundles = root.GetProperty("apps").EnumerateArray().Select(a => a.GetProperty("bundleIdentifier").GetString()!.ToLowerInvariant()).ToList();
        Assert.Equal(bundles.Count, bundles.Distinct().Count());
    }

    [Theory]
    [InlineData("livecontainer")]
    [InlineData("feather")]
    [InlineData("ksign")]
    [InlineData("esign")]
    public void Formats_that_allow_duplicate_bundle_ids_keep_every_variant_with_distinct_names(string key)
    {
        var root = ExportFixtures.Parse(ExportFixtures.Export(Exporter(key)));
        var youtube = root.GetProperty("apps").EnumerateArray()
            .Where(a => a.GetProperty("bundleIdentifier").GetString() == "com.google.ios.youtube")
            .Select(a => a.GetProperty("name").GetString()).ToList();
        Assert.Equal(["YouTube (uYou+)", "YouTube"], youtube);
    }

    [Fact]
    public void Scarlet_keeps_every_variant_with_distinct_names()
    {
        var root = ExportFixtures.Parse(ExportFixtures.Export(new ScarletExporter()));
        var all = root.EnumerateObject().Where(p => p.Name != "META").SelectMany(p => p.Value.EnumerateArray())
            .Where(a => a.GetProperty("bundleID").GetString() == "com.google.ios.youtube")
            .Select(a => a.GetProperty("name").GetString()).ToList();
        Assert.Equal(2, all.Count);
        Assert.Contains("YouTube", all);
        Assert.Contains("YouTube (uYou+)", all);
    }

    // ------------------------------------------------------------------ unknown values are never invented

    [Theory]
    [InlineData("altstore")]
    [InlineData("altstore-full")]
    [InlineData("sidestore")]
    public void Date_required_formats_write_the_release_date_else_the_first_seen_date_and_never_invent_one(string key)
    {
        var root = ExportFixtures.Parse(ExportFixtures.Export(Exporter(key)));
        foreach (var app in root.GetProperty("apps").EnumerateArray())
        {
            Assert.True(app.TryGetProperty("versionDate", out _));
            foreach (var v in app.GetProperty("versions").EnumerateArray())
                Assert.True(v.TryGetProperty("date", out _));
        }

        // No release date: the date the catalog first saw the build stands in.
        var tool = root.GetProperty("apps").EnumerateArray().Single(a => a.GetProperty("name").GetString() == "No Icon Tool");
        Assert.Equal("2026-09-01T08:30:00Z", tool.GetProperty("versions")[0].GetProperty("date").GetString());
        Assert.Equal("2026-09-01T08:30:00Z", tool.GetProperty("versionDate").GetString());

        // A release date wins over the first-seen date.
        var delta = ExportFixtures.Apps[0];
        var seenLater = delta with { Versions = [delta.Versions[0] with { FirstSeenAt = delta.Versions[0].ReleaseDate!.Value.AddDays(3) }] };
        var released = ExportFixtures.Parse(ExportFixtures.Export(Exporter(key), [seenLater])).GetProperty("apps")[0];
        Assert.Equal("2026-11-20T08:30:00Z", released.GetProperty("versions")[0].GetProperty("date").GetString());

        // Neither date known: the version is left out; a listing with no dated version is left out.
        var mixed = delta with { Versions = [delta.Versions[0], delta.Versions[1] with { ReleaseDate = null, FirstSeenAt = null }] };
        var one = ExportFixtures.Parse(ExportFixtures.Export(Exporter(key), [mixed]));
        Assert.Equal(["1.6.2"], one.GetProperty("apps")[0].GetProperty("versions").EnumerateArray().Select(v => v.GetProperty("version").GetString()));
        var undated = ExportFixtures.Apps[3] with { Versions = [ExportFixtures.Apps[3].Versions[0] with { FirstSeenAt = null }] };
        Assert.Equal(0, ExportFixtures.Parse(ExportFixtures.Export(Exporter(key), [undated])).GetProperty("apps").GetArrayLength());
    }

    [Theory]
    [InlineData("livecontainer")]
    [InlineData("feather")]
    [InlineData("ksign")]
    public void Date_optional_formats_write_only_a_known_release_date(string key)
    {
        var root = ExportFixtures.Parse(ExportFixtures.Export(Exporter(key)));
        var tool = root.GetProperty("apps").EnumerateArray().Single(a => a.GetProperty("name").GetString() == "No Icon Tool");
        Assert.False(tool.GetProperty("versions")[0].TryGetProperty("date", out _)); // first seen is not a release date
        Assert.False(tool.TryGetProperty("versionDate", out _));
        var undated = ExportFixtures.Apps[3] with { Versions = [ExportFixtures.Apps[3].Versions[0] with { FirstSeenAt = null }] };
        Assert.Equal(1, ExportFixtures.Parse(ExportFixtures.Export(Exporter(key), [undated])).GetProperty("apps").GetArrayLength());
    }

    [Theory]
    [InlineData("altstore")]
    [InlineData("altstore-full")]
    public void Altstore_writes_an_icon_and_a_date_on_every_listing_because_its_decoder_requires_them(string key)
    {
        foreach (var identity in new[] { ExportFixtures.Identity, ExportFixtures.IdentityWithoutIcon })
        {
            var root = ExportFixtures.Parse(ExportFixtures.Export(Exporter(key), identity: identity));
            Assert.Equal(ExportFixtures.Apps.Count - (key == "altstore" ? 1 : 0), root.GetProperty("apps").GetArrayLength());
            Assert.All(root.GetProperty("apps").EnumerateArray(), a =>
            {
                Assert.False(string.IsNullOrEmpty(a.GetProperty("iconURL").GetString()));
                Assert.All(a.GetProperty("versions").EnumerateArray(), v => Assert.False(string.IsNullOrEmpty(v.GetProperty("date").GetString())));
            });
        }
    }

    [Theory]
    [InlineData("altstore")]
    [InlineData("altstore-full")]
    [InlineData("sidestore")]
    [InlineData("feather")]
    public void Icon_required_formats_use_the_repository_icon_or_the_placeholder(string key)
    {
        var withRepoIcon = ExportFixtures.Parse(ExportFixtures.Export(Exporter(key)));
        var pixel = withRepoIcon.GetProperty("apps").EnumerateArray().Single(a => a.GetProperty("name").GetString() == "Pixel Quest");
        Assert.Equal(ExportFixtures.Identity.IconUrl, pixel.GetProperty("iconURL").GetString());

        // No repository icon: the listing stays, with the absolute placeholder URL under the base URL.
        var without = ExportFixtures.Parse(ExportFixtures.Export(Exporter(key), identity: ExportFixtures.IdentityWithoutIcon));
        var placeholder = without.GetProperty("apps").EnumerateArray().Single(a => a.GetProperty("name").GetString() == "Pixel Quest");
        Assert.Equal("https://hub.example.com/img/app-placeholder.png", placeholder.GetProperty("iconURL").GetString());
        Assert.All(without.GetProperty("apps").EnumerateArray(), a => Assert.False(string.IsNullOrEmpty(a.GetProperty("iconURL").GetString())));

        // Apps that have an icon keep their own.
        var withIcon = ExportFixtures.Apps.First(a => !string.IsNullOrEmpty(a.IconUrl));
        var own = without.GetProperty("apps").EnumerateArray().First(a => a.GetProperty("bundleIdentifier").GetString() == withIcon.BundleId);
        Assert.NotEqual("https://hub.example.com/img/app-placeholder.png", own.GetProperty("iconURL").GetString());
    }

    [Theory]
    [InlineData("altstore", "iconURL")]
    [InlineData("altstore-full", "iconURL")]
    [InlineData("sidestore", "iconURL")]
    [InlineData("livecontainer", "iconURL")]
    [InlineData("feather", "iconURL")]
    [InlineData("ksign", "iconURL")]
    [InlineData("esign", "sourceicon")]
    [InlineData("scarlet", "repoIcon")]
    public void Repository_without_an_icon_uses_the_logo_and_a_private_feed_its_first_listing_with_one(string key, string field)
    {
        string? Icon(IReadOnlyList<ExportApp> apps, RepositoryIdentity identity)
        {
            var root = ExportFixtures.Parse(ExportFixtures.Export(Exporter(key), apps, identity));
            if (key == "scarlet") root = root.GetProperty("META");
            return root.TryGetProperty(field, out var v) ? v.GetString() : null;
        }

        var noIcon = ExportFixtures.Apps.First(a => string.IsNullOrEmpty(a.IconUrl));
        IReadOnlyList<ExportApp> apps = [noIcon, .. ExportFixtures.Apps];
        const string logo = "https://hub.example.com/img/logo-512.png";
        Assert.Equal(logo, Icon(apps, ExportFixtures.IdentityWithoutIcon));
        Assert.Equal(logo, Icon([noIcon], ExportFixtures.IdentityWithoutIcon));
        Assert.Equal(ExportFixtures.Identity.IconUrl, Icon(apps, ExportFixtures.Identity));

        var ownIcon = ExportFixtures.IdentityWithoutIcon with { IconFromListings = true };
        Assert.Equal("https://cdn.example.com/delta.png", Icon(apps, ownIcon));
        // The order of the feed (most recently updated first) does not decide the icon, so an app update never changes it.
        Assert.Equal("https://cdn.example.com/delta.png", Icon(apps.Reverse().ToList(), ownIcon));
        Assert.Null(Icon([noIcon], ownIcon));
        Assert.Equal(ExportFixtures.Identity.IconUrl, Icon(apps, ExportFixtures.Identity with { IconFromListings = true }));
    }

    [Fact]
    public void Placeholder_icon_url_is_absolute_under_the_base_url()
    {
        var identity = ExportFixtures.IdentityWithoutIcon with { BaseUrl = "https://hub.example.com/" };
        Assert.Equal("https://hub.example.com/img/app-placeholder.png", ExportJson.PlaceholderIconUrl(identity));
    }

    [Theory]
    [InlineData("livecontainer")]
    [InlineData("ksign")]
    [InlineData("esign")]
    public void Icon_optional_formats_omit_an_unknown_icon(string key)
    {
        var root = ExportFixtures.Parse(ExportFixtures.Export(Exporter(key), identity: ExportFixtures.IdentityWithoutIcon));
        var pixel = root.GetProperty("apps").EnumerateArray().Single(a => a.GetProperty("name").GetString() == "Pixel Quest");
        Assert.False(pixel.TryGetProperty("iconURL", out _));
    }

    [Theory]
    [InlineData("altstore", true)]
    [InlineData("sidestore", true)]
    [InlineData("livecontainer", false)]
    [InlineData("feather", false)]
    [InlineData("ksign", false)]
    public void Unknown_size_follows_the_format_convention(string key, bool zero)
    {
        // YouTube's default variant has no known size.
        var yt = ExportFixtures.Parse(ExportFixtures.Export(Exporter(key), [ExportFixtures.Apps[1]])).GetProperty("apps")[0];
        var v = yt.GetProperty("versions")[0];
        if (zero)
        {
            Assert.Equal(0, v.GetProperty("size").GetInt64());
            Assert.Equal(0, yt.GetProperty("size").GetInt64());
        }
        else
        {
            Assert.False(v.TryGetProperty("size", out _));
            Assert.False(yt.TryGetProperty("size", out _));
        }
    }

    [Fact]
    public void Esign_writes_known_size_as_string_and_omits_unknown_size_and_date()
    {
        var root = ExportFixtures.Parse(ExportFixtures.Export(new ESignExporter()));
        var apps = root.GetProperty("apps").EnumerateArray().ToDictionary(a => a.GetProperty("name").GetString()!);
        Assert.Equal("52428800", apps["Delta"].GetProperty("size").GetString());
        Assert.Equal("2026-11-20", apps["Delta"].GetProperty("versionDate").GetString());
        Assert.False(apps["YouTube"].TryGetProperty("size", out _));
        Assert.False(apps["No Icon Tool"].TryGetProperty("versionDate", out _));
        Assert.Equal("https://hub.example.com/repo.esign.json", root.GetProperty("sourceURL").GetString());
    }

    [Fact]
    public void Scarlet_maps_categories_to_sections()
    {
        var root = ExportFixtures.Parse(ExportFixtures.Export(new ScarletExporter()));
        Assert.Equal(["META", "Games", "Emulators", "Tweaked", "Other"], root.EnumerateObject().Select(p => p.Name).ToList());
        Assert.Equal(["Pixel Quest"], Names(root, "Games"));
        Assert.Equal(["Delta"], Names(root, "Emulators"));
        Assert.Equal(["YouTube (uYou+)"], Names(root, "Tweaked"));
        Assert.Equal(["YouTube", "No Icon Tool"], Names(root, "Other"));
        Assert.All(ScarletExporter.Sections, s => Assert.Contains(s, new[] { "Games", "Emulators", "Tweaked", "Other" }));
    }

    [Fact]
    public void Source_url_can_be_overridden_for_custom_repositories()
    {
        var snapshot = ExportFixtures.Snapshot();
        foreach (var exporter in new ISourceUrlExporter[] { new AltStoreExporter(), new SideStoreExporter(), new ESignExporter(), new KSignExporter() })
        {
            using var ms = new MemoryStream();
            exporter.Write(ms, ExportFixtures.Ordered(), ExportFixtures.Identity, snapshot, "https://hub.example.com/custom/x.json?limit=5");
            Assert.Equal("https://hub.example.com/custom/x.json?limit=5", ExportFixtures.Parse(ms.ToArray()).GetProperty("sourceURL").GetString());
        }
    }

    // ------------------------------------------------------------------ AltStore adapter round trip

    [Theory]
    [MemberData(nameof(AltStoreBased))]
    public void Round_trips_through_the_altstore_adapter(string key)
    {
        var bytes = ExportFixtures.Export(Exporter(key));
        using var doc = JsonDocument.Parse(bytes);
        var adapter = new AltStoreAdapter();
        Assert.True(adapter.Detect(doc.RootElement) >= 50);
        var parsed = adapter.Parse(doc.RootElement, ParseLimits.Default);
        // Formats that keep every variant list a bundle ID more than once; the adapter reports that as information only.
        Assert.DoesNotContain(parsed.Issues, i => i.Code != "duplicate_bundle_id");
        Assert.Equal("IPAHub Test", parsed.Meta.Name);
        Assert.Equal("v2", parsed.Meta.SchemaVersion);

        var delta = parsed.Entries.Single(e => e.BundleId == "com.example.Delta");
        Assert.Equal("Delta", delta.Name);
        Assert.Equal("Riley", delta.Developer);
        Assert.Equal(AppCategory.Games.ToString().ToLowerInvariant(), delta.CategoryHint);
        Assert.Equal(2, delta.Versions.Count);
        var v = delta.Versions[0];
        Assert.Equal("1.6.2", v.VersionRaw);
        Assert.Equal("120", v.BuildRaw);
        Assert.Equal(new DateTimeOffset(2026, 11, 20, 8, 30, 0, TimeSpan.Zero), v.ReleaseDate);
        Assert.Equal("https://dl.example.com/delta-1.6.2.ipa?token=abc&sig=1", v.DownloadUrl);
        Assert.Equal(52428800, v.SizeBytes);
        Assert.Equal("15.0", v.MinOS);
        Assert.Equal(new string('a', 64), v.Sha256Claimed);
        Assert.Equal("Bug fixes.", v.Changelog);
        Assert.Equal(2, delta.Screenshots.Count);

        // Unknown size stays unknown after the round trip (0 and absent both read back as null).
        var youtube = parsed.Entries.Where(e => e.BundleId == "com.google.ios.youtube").ToList();
        Assert.NotEmpty(youtube);
        Assert.All(parsed.Entries.SelectMany(e => e.Versions), pv => Assert.True(pv.SizeBytes is null or > 0));
        if (key != "sidestore" && key != "altstore")
            Assert.Null(youtube.Single(e => e.Name == "YouTube").Versions[0].SizeBytes);
    }
}
