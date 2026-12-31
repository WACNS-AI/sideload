using IPAHub.Application.Ingestion;
using IPAHub.Application.Publication;
using IPAHub.Contracts.Admin;
using IPAHub.Infrastructure.Http;
using IPAHub.Infrastructure.Operations;
using IPAHub.Infrastructure.Settings;
using IPAHub.Infrastructure.Storage;

namespace IPAHub.UnitTests.Settings;

public sealed class SettingsRegistryTests
{
    private static readonly SettingsRegistry Registry = new(SettingsCatalog.Definitions, SettingsCatalog.Relations);

    private static SettingDefinition Def(string key) => Registry.Find(key) ?? throw new InvalidOperationException(key + " is not in the registry");

    [Fact]
    public void Catalog_has_unique_keys_and_complete_definitions()
    {
        Assert.Equal(Registry.Keys.Count, Registry.Keys.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.True(Registry.Keys.Count >= 55, $"only {Registry.Keys.Count} settings");
        foreach (var d in Registry.Definitions)
        {
            Assert.False(string.IsNullOrWhiteSpace(d.Label), d.Key);
            Assert.False(string.IsNullOrWhiteSpace(d.Description), d.Key);
            Assert.False(string.IsNullOrWhiteSpace(d.Group), d.Key);
            Assert.Contains(d.TypeName, SettingTypes.All);
            Assert.False(d.Sensitive, d.Key);
            // The default itself is always an acceptable value.
            var check = SettingsRegistry.Check(d, d.DefaultValue);
            Assert.True(check.Ok, $"{d.Key}: default {d.DefaultValue} rejected: {check.Error}");
            if (d.Type is SettingType.Int or SettingType.Long or SettingType.Double or SettingType.DurationSeconds)
            {
                Assert.NotNull(d.Min);
                Assert.NotNull(d.Max);
            }
        }
    }

    [Theory]
    [InlineData("Publication:PinnedGeneration")]
    [InlineData("Ingestion:AcceptShrink:1")]
    [InlineData("Database:ConnectionString")]
    [InlineData("Database:MigrateOnStart")]
    [InlineData("Storage:Root")]
    [InlineData("Publication:BaseUrl")]
    [InlineData("Fetcher:AllowHttp")]
    [InlineData("Fetcher:AllowPrivateHosts")]
    [InlineData("Notifications:SecretRefPrefix")]
    [InlineData("Worker:Enabled")]
    public void Internal_and_environment_only_keys_are_not_settings(string key) => Assert.Null(Registry.Find(key));

    [Fact]
    public void Defaults_come_from_the_options_classes()
    {
        Assert.Equal(new IngestionOptions().MaxResponseBytes.ToString(System.Globalization.CultureInfo.InvariantCulture), Def("Ingestion:MaxResponseBytes").DefaultValue);
        Assert.Equal("64", Def("Ingestion:MaxJsonDepth").DefaultValue);
        Assert.Equal("0.2", Def("Ingestion:MinRetainedShare").DefaultValue);
        Assert.Equal(new PublicationOptions().RepositoryName, Def("Publication:RepositoryName").DefaultValue);
        Assert.Equal(new PublicationOptions().Description, Def("Publication:Description").DefaultValue);
        Assert.Equal("", Def("Publication:IconUrl").DefaultValue);
        Assert.Equal(new FetcherOptions().UserAgent, Def("Fetcher:UserAgent").DefaultValue);
        Assert.Equal("true", Def("DownloadChecks:Enabled").DefaultValue);
        Assert.Equal("", Def("Discovery:AutoApproveHosts").DefaultValue);
        Assert.Equal(VersionedGenerationPolicy.DefaultGraceSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
            Def(VersionedGenerationPolicy.GraceSecondsSetting).DefaultValue);
        Assert.Equal(new HealthOptions().PublicationStaleHours.ToString(System.Globalization.CultureInfo.InvariantCulture), Def("Health:PublicationStaleHours").DefaultValue);
    }

    [Fact]
    public void Only_settings_read_per_use_apply_live()
    {
        var live = Registry.Definitions.Where(d => d.Live).Select(d => d.Key).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(["DownloadChecks:Enabled", "DownloadChecks:MaxPerHour"], live.Where(k => !k.StartsWith("Proxies:", StringComparison.Ordinal) && !k.StartsWith("Telegram:", StringComparison.Ordinal)));
        // Every proxy setting is read through IOptionsMonitor on each use.
        Assert.Equal(Registry.Definitions.Where(d => d.Group == SettingsCatalog.Proxies).Select(d => d.Key).Order(StringComparer.Ordinal),
            live.Where(k => k.StartsWith("Proxies:", StringComparison.Ordinal)));
        Assert.Equal(Registry.Definitions.Where(d => d.Group == SettingsCatalog.Telegram).Select(d => d.Key).Order(StringComparer.Ordinal),
            live.Where(k => k.StartsWith("Telegram:", StringComparison.Ordinal)));
        Assert.Equal(SettingApplies.Restart, Def("Ingestion:MaxJsonDepth").Applies);
        Assert.Equal(SettingApplies.Live, Def("DownloadChecks:Enabled").Applies);
    }

    [Fact]
    public void Types_are_reported_with_their_wire_names()
    {
        Assert.Equal(SettingTypes.Long, Def("Ingestion:MaxResponseBytes").TypeName);
        Assert.Equal(SettingTypes.Int, Def("Ingestion:MaxJsonDepth").TypeName);
        Assert.Equal(SettingTypes.DurationSeconds, Def("Ingestion:FetchDeadlineSeconds").TypeName);
        Assert.Equal(SettingTypes.Double, Def("Ingestion:MinRetainedShare").TypeName);
        Assert.Equal(SettingTypes.Bool, Def("DownloadChecks:Enabled").TypeName);
        Assert.Equal(SettingTypes.String, Def("Publication:RepositoryName").TypeName);
        Assert.True(Def("Publication:IconUrl").EmptyMeansNull);
        Assert.False(Def("Publication:RepositoryName").EmptyMeansNull);
        Assert.True(Def("Discovery:AutoApproveHosts").IsList);
    }

    [Theory]
    // integers and bounds (hard clamps of the ingestion limits)
    [InlineData("Ingestion:MaxJsonDepth", "64", true, "64")]
    [InlineData("Ingestion:MaxJsonDepth", " 16 ", true, "16")]
    [InlineData("Ingestion:MaxJsonDepth", "15", false, null)]
    [InlineData("Ingestion:MaxJsonDepth", "129", false, null)]
    [InlineData("Ingestion:MaxJsonDepth", "6.5", false, null)]
    [InlineData("Ingestion:MaxJsonDepth", "abc", false, null)]
    [InlineData("Ingestion:MaxJsonDepth", "", false, null)]
    [InlineData("Ingestion:MaxResponseBytes", "1048576", true, "1048576")]
    [InlineData("Ingestion:MaxResponseBytes", "1048575", false, null)]
    [InlineData("Ingestion:MaxDecompressedBytes", "268435456", true, "268435456")]
    [InlineData("Ingestion:MaxDecompressedBytes", "268435457", false, null)]
    [InlineData("Ingestion:MaxDecompressedBytes", "99999999999999999999", false, null)]
    [InlineData("Ingestion:FetchDeadlineSeconds", "300", true, "300")]
    [InlineData("Ingestion:FetchDeadlineSeconds", "4", false, null)]
    [InlineData("Ingestion:FetchDeadlineSeconds", "-1", false, null)]
    // doubles
    [InlineData("Ingestion:MinRetainedShare", "0.5", true, "0.5")]
    [InlineData("Ingestion:MinRetainedShare", "1", true, "1")]
    [InlineData("Ingestion:MinRetainedShare", "1.01", false, null)]
    [InlineData("Ingestion:MinRetainedShare", "0,5", false, null)]
    [InlineData("Ingestion:MinRetainedShare", "NaN", false, null)]
    [InlineData("Health:PublicationStaleHours", "0.1", true, "0.1")]
    [InlineData("Health:PublicationStaleHours", "0.05", false, null)]
    // booleans
    [InlineData("DownloadChecks:Enabled", "False", true, "false")]
    [InlineData("DownloadChecks:Enabled", "true", true, "true")]
    [InlineData("DownloadChecks:Enabled", "yes", false, null)]
    [InlineData("DownloadChecks:Enabled", "1", false, null)]
    // text
    [InlineData("Publication:RepositoryName", "  My Repo  ", true, "My Repo")]
    [InlineData("Publication:RepositoryName", "", false, null)]
    [InlineData("Publication:RepositoryName", "line\nbreak", false, null)]
    [InlineData("Publication:Description", "", true, "")]
    [InlineData("Publication:IconUrl", "https://cdn.example.com/icon.png", true, "https://cdn.example.com/icon.png")]
    [InlineData("Publication:IconUrl", "", true, "")]
    [InlineData("Publication:IconUrl", "http://cdn.example.com/icon.png", false, null)]
    [InlineData("Publication:IconUrl", "https://user:pw@cdn.example.com/icon.png", false, null)]
    [InlineData("Publication:IconUrl", "not a url", false, null)]
    [InlineData("Publication:RepositoryIdentifier", "com.example.repo", true, "com.example.repo")]
    [InlineData("Publication:RepositoryIdentifier", "com example", false, null)]
    [InlineData("Fetcher:UserAgent", "Sideload/2.0 (+https://example.com)", true, "Sideload/2.0 (+https://example.com)")]
    [InlineData("Fetcher:UserAgent", "bad(agent", false, null)]
    // list of host names
    [InlineData("Discovery:AutoApproveHosts", "a.example.com, B.example.com;a.example.com", true, "a.example.com,B.example.com")]
    [InlineData("Discovery:AutoApproveHosts", "", true, "")]
    [InlineData("Discovery:AutoApproveHosts", "repo.example.com.", true, "repo.example.com.")]
    [InlineData("Discovery:AutoApproveHosts", "https://example.com/path", false, null)]
    [InlineData("Discovery:AutoApproveHosts", "exa mple", true, "exa,mple")]
    [InlineData("Discovery:AutoApproveHosts", "bad_host!", false, null)]
    public void Values_are_checked_and_normalized(string key, string value, bool ok, string? normalized)
    {
        var check = SettingsRegistry.Check(Def(key), value);
        Assert.Equal(ok, check.Ok);
        Assert.Equal(normalized, check.Value);
        if (!ok) Assert.False(string.IsNullOrWhiteSpace(check.Error));
    }

    [Fact]
    public void Text_longer_than_the_limit_is_rejected()
    {
        Assert.False(SettingsRegistry.Check(Def("Publication:RepositoryName"), new string('a', 101)).Ok);
        Assert.True(SettingsRegistry.Check(Def("Publication:RepositoryName"), new string('a', 100)).Ok);
        var hosts = string.Join(",", Enumerable.Range(0, SettingsRegistry.ListMaxItems + 1).Select(i => $"h{i}.example.com"));
        Assert.False(SettingsRegistry.Check(Def("Discovery:AutoApproveHosts"), hosts).Ok);
    }

    [Theory]
    [InlineData("Ingestion:MaxJsonDepth", "1000", "128")]
    [InlineData("Ingestion:MaxJsonDepth", "1", "16")]
    [InlineData("Ingestion:MaxDecompressedBytes", "9000000000", "268435456")]
    [InlineData("Ingestion:MinRetainedShare", "7", "1")]
    public void Loading_clamps_out_of_bounds_numbers(string key, string stored, string expected)
    {
        var check = SettingsRegistry.Check(Def(key), stored, clamp: true);
        Assert.True(check.Ok);
        Assert.True(check.Clamped);
        Assert.Equal(expected, check.Value);
    }

    [Fact]
    public void Relations_between_settings_are_checked()
    {
        string? Effective(SettingDefinition d) => d.Key switch
        {
            "Ingestion:MaxDecompressedBytes" => "10485760",
            "Ingestion:MaxResponseBytes" => "5242880",
            "Ingestion:OfflineAfterFailures" => "6",
            "Ingestion:DegradedAfterFailures" => "2",
            "Publication:MaxDelaySeconds" => "600",
            "Publication:CoalesceSeconds" => "60",
            _ => d.DefaultValue,
        };

        Assert.Null(Registry.CheckRelations("Ingestion:MaxResponseBytes", "10485760", Effective));
        Assert.NotNull(Registry.CheckRelations("Ingestion:MaxResponseBytes", "10485761", Effective));
        Assert.NotNull(Registry.CheckRelations("Ingestion:MaxDecompressedBytes", "5242879", Effective));
        Assert.NotNull(Registry.CheckRelations("Ingestion:DegradedAfterFailures", "6", Effective)); // strict
        Assert.Null(Registry.CheckRelations("Ingestion:DegradedAfterFailures", "5", Effective));
        Assert.NotNull(Registry.CheckRelations("Ingestion:OfflineAfterFailures", "2", Effective));
        Assert.NotNull(Registry.CheckRelations("Publication:CoalesceSeconds", "601", Effective));
        Assert.Null(Registry.CheckRelations("Publication:CoalesceSeconds", "600", Effective));
        Assert.Null(Registry.CheckRelations("Health:IntervalSeconds", "60", Effective));
    }

    [Fact]
    public void A_duplicate_key_or_an_unknown_relation_is_a_programming_error()
    {
        var d = Def("Ingestion:MaxJsonDepth");
        Assert.Throws<ArgumentException>(() => new SettingsRegistry([d, d with { }]));
        Assert.Throws<ArgumentException>(() => new SettingsRegistry([d], [new SettingRelation(d.Key, "Nope:Missing", false)]));
    }

    [Fact]
    public void Keys_are_derived_from_the_options_property()
    {
        Assert.Equal("Retention:BatchSize", SettingDefinitions.Int<RetentionOptions>(RetentionOptions.Section, o => o.BatchSize, "g", "l", "d", 1, 2).Key);
        Assert.Throws<ArgumentException>(() =>
            SettingDefinitions.Int<RetentionOptions>(RetentionOptions.Section, o => o.BatchSize + 1, "g", "l", "d", 1, 2));
    }
}
