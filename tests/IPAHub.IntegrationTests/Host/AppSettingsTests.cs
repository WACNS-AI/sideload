using System.Reflection;
using System.Text.Json;
using IPAHub.Application.Ingestion;
using IPAHub.Application.Publication;
using IPAHub.Application.Publication.Custom;
using IPAHub.Host.Security;
using IPAHub.Host.Workers;
using IPAHub.Infrastructure.Admin;
using IPAHub.Infrastructure.Http;
using IPAHub.Infrastructure.Operations;
using IPAHub.Infrastructure.Persistence;
using IPAHub.Infrastructure.ReadModels;
using IPAHub.Infrastructure.Storage;
using IPAHub.IntegrationTests.Infrastructure;
using Microsoft.Extensions.Configuration;

namespace IPAHub.IntegrationTests.Host;

/// <summary>
/// The shipped src/IPAHub.Host/appsettings.json lists every configuration key the code reads, with exactly the
/// defaults of the Options classes, and no secrets. The README configuration table names every key of the file.
/// </summary>
public sealed class AppSettingsTests
{
    /// <summary>Configuration section → Options class bound from it.</summary>
    public static readonly IReadOnlyDictionary<string, Type> Sections = new Dictionary<string, Type>
    {
        [DatabaseOptions.Section] = typeof(DatabaseOptions),
        [StorageOptions.Section] = typeof(StorageOptions),
        [FetcherOptions.Section] = typeof(FetcherOptions),
        [IngestionOptions.Section] = typeof(IngestionOptions),
        [CatalogOptions.Section] = typeof(CatalogOptions),
        [PublicationOptions.Section] = typeof(PublicationOptions),
        [CustomRepoOptions.Section] = typeof(CustomRepoOptions),
        [WorkerOptions.Section] = typeof(WorkerOptions),
        [DiscoveryOptions.Section] = typeof(DiscoveryOptions),
        [DownloadCheckOptions.Section] = typeof(DownloadCheckOptions),
        [RetentionOptions.Section] = typeof(RetentionOptions),
        [HealthOptions.Section] = typeof(HealthOptions),
        [DatabaseAlertOptions.Section] = typeof(DatabaseAlertOptions),
        [NotificationOptions.Section] = typeof(NotificationOptions),
        [MetricsOptions.Section] = typeof(MetricsOptions),
        [SecurityOptions.Section] = typeof(SecurityOptions),
        [AdminBootstrapOptions.Section] = typeof(AdminBootstrapOptions),
        ["Admin:SystemMetrics"] = typeof(SystemMetricsOptions),
        [ReportOptions.Section] = typeof(ReportOptions),
        [ReadModelOptions.Section] = typeof(ReadModelOptions),
    };

    /// <summary>Options properties deliberately absent from the file: secrets, values computed at run time, and optional
    /// URLs whose absence (null) means "not configured" (an empty string would be written into exports).</summary>
    private static readonly HashSet<string> Omitted = new(StringComparer.OrdinalIgnoreCase)
    {
        "Admin:InitialPassword", "Reports:Salt", "Worker:WorkerId", "Publication:IconUrl", "Publication:Website",
    };

    /// <summary>Keys read directly through IConfiguration rather than an Options class.</summary>
    private static readonly HashSet<string> DirectKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "Database:MigrateOnStart", "ForwardedHeaders:KnownNetworks", "AllowedHosts", VersionedGenerationPolicy.GraceSecondsSetting,
    };

    private static string AppSettingsPath => RepoPaths.File("src", "IPAHub.Host", "appsettings.json");

    private static IConfiguration Load() => new ConfigurationBuilder().AddJsonFile(AppSettingsPath, optional: false).Build();

    private static string Json(object value) => JsonSerializer.Serialize(value, value.GetType());

    private static IEnumerable<PropertyInfo> Settable(Type t) =>
        t.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.CanWrite && p.GetSetMethod() is not null);

    /// <summary>Leaf keys of the JSON file (an array counts as one leaf), with ":" separators.</summary>
    private static List<string> LeafKeys()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(AppSettingsPath));
        var keys = new List<string>();
        void Walk(JsonElement e, string prefix)
        {
            if (e.ValueKind == JsonValueKind.Object && !(prefix == "Serilog"))
                foreach (var p in e.EnumerateObject()) Walk(p.Value, prefix.Length == 0 ? p.Name : prefix + ":" + p.Name);
            else keys.Add(prefix);
        }

        Walk(doc.RootElement, "");
        return keys;
    }

    [Fact]
    public void Every_options_section_binds_to_the_code_defaults()
    {
        var config = Load();
        foreach (var (section, type) in Sections)
        {
            var defaults = Activator.CreateInstance(type)!;
            var bound = Activator.CreateInstance(type)!;
            config.GetSection(section).Bind(bound);
            Assert.True(Json(defaults) == Json(bound), $"{section}: appsettings.json {Json(bound)} differs from the code defaults {Json(defaults)}");
        }

        Assert.True(config.GetValue<bool>("Database:MigrateOnStart"));
        Assert.Equal(VersionedGenerationPolicy.DefaultGraceSeconds, config.GetValue<int?>(VersionedGenerationPolicy.GraceSecondsSetting));
        Assert.Empty(config.GetSection("ForwardedHeaders:KnownNetworks").Get<string[]>() ?? []);
    }

    [Fact]
    public void Every_options_property_is_listed_unless_deliberately_omitted()
    {
        var keys = LeafKeys().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var missing = Sections
            .SelectMany(s => Settable(s.Value).Select(p => s.Key + ":" + p.Name))
            .Where(k => !Omitted.Contains(k) && !keys.Contains(k) && !Sections.ContainsKey(k))
            .ToList();
        Assert.True(missing.Count == 0, "Missing from appsettings.json: " + string.Join(", ", missing));
    }

    [Fact]
    public void Every_key_in_the_file_is_read_by_the_code()
    {
        var known = Sections
            .SelectMany(s => Settable(s.Value).Select(p => s.Key + ":" + p.Name))
            .Concat(DirectKeys)
            .Append("Serilog")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var unknown = LeafKeys().Where(k => !known.Contains(k)).ToList();
        Assert.True(unknown.Count == 0, "Keys nothing reads: " + string.Join(", ", unknown));
    }

    [Fact]
    public void Shipped_repository_identity_is_sideload()
    {
        var config = Load();
        Assert.Equal("Sideload", config["Publication:RepositoryName"]);
        Assert.Equal("com.wacns.sideload", config["Publication:RepositoryIdentifier"]);
    }

    [Fact]
    public void No_secrets_are_shipped()
    {
        var config = Load();
        Assert.True(string.IsNullOrEmpty(config["Database:ConnectionString"]));
        foreach (var key in Omitted) Assert.Null(config[key]);
        foreach (var file in Directory.GetFiles(RepoPaths.File("src", "IPAHub.Host"), "appsettings*.json"))
        {
            var text = File.ReadAllText(file);
            Assert.DoesNotContain("InitialPassword", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Salt", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("TUNNEL", text, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void Readme_configuration_table_names_every_key()
    {
        var readme = File.ReadAllText(RepoPaths.File("README.md"));
        var expected = LeafKeys().Where(k => k != "Serilog")
            .Concat(Omitted)
            .Append("APP_COMMIT")
            .ToList();
        var missing = expected.Where(k => !readme.Contains("| `" + k + "`", StringComparison.Ordinal)).ToList();
        Assert.True(missing.Count == 0, "Not in the README configuration table: " + string.Join(", ", missing));
    }
}
