using IPAHub.Application.Publication;
using IPAHub.Infrastructure.Operations;
using IPAHub.Infrastructure.Settings;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace IPAHub.UnitTests.Settings;

/// <summary>The database configuration layer against an in-memory row store.</summary>
public sealed class SystemSettingsProviderTests
{
    private static readonly SettingsRegistry Registry = new(SettingsCatalog.Definitions, SettingsCatalog.Relations);

    /// <summary>SystemSettings rows in memory; <see cref="Down"/> makes every call fail like an unreachable server.</summary>
    private sealed class FakeStore : ISettingsRowStore
    {
        private readonly Dictionary<string, SettingRowData> _rows = new(StringComparer.OrdinalIgnoreCase);
        private DateTime _clock = new(2026, 12, 18, 8, 0, 0, DateTimeKind.Utc);

        public bool Down { get; set; }
        public int RowReads { get; private set; }
        public int FingerprintReads { get; private set; }

        public void Set(string key, string value)
        {
            _clock = _clock.AddSeconds(1);
            var version = _rows.TryGetValue(key, out var r) ? r.Version + 1 : 1;
            _rows[key] = new SettingRowData(key, value, version, _clock, "owner");
        }

        public void Delete(string key) => _rows.Remove(key);

        public SettingsFingerprint Fingerprint(IReadOnlyCollection<string> keys)
        {
            Fail();
            FingerprintReads++;
            var mine = _rows.Values.Where(r => keys.Contains(r.Key, StringComparer.OrdinalIgnoreCase)).ToList();
            return new SettingsFingerprint(mine.Count, mine.Count == 0 ? null : mine.Max(r => r.UpdatedAt), mine.Sum(r => (long)r.Version));
        }

        public IReadOnlyList<SettingRowData> Rows(IReadOnlyCollection<string> keys)
        {
            Fail();
            RowReads++;
            return _rows.Values.Where(r => keys.Contains(r.Key, StringComparer.OrdinalIgnoreCase)).ToList();
        }

        public Task<SettingsFingerprint> FingerprintAsync(IReadOnlyCollection<string> keys, CancellationToken ct) => Task.FromResult(Fingerprint(keys));
        public Task<IReadOnlyList<SettingRowData>> RowsAsync(IReadOnlyCollection<string> keys, CancellationToken ct) => Task.FromResult(Rows(keys));

        private void Fail()
        {
            if (Down) throw new InvalidOperationException("Unable to connect to any of the specified MySQL hosts.");
        }
    }

    /// <summary>appsettings-like lower layer, then the database layer on top (as Attach does after the host is built).</summary>
    private static (ConfigurationManager Config, SystemSettingsConfigurationProvider Layer) Build(FakeStore store, Dictionary<string, string?>? lower = null)
    {
        var config = new ConfigurationManager();
        config.AddInMemoryCollection(lower ?? new Dictionary<string, string?>
        {
            ["Ingestion:MaxJsonDepth"] = "48",
            ["Publication:RepositoryName"] = "From config",
            ["Database:ConnectionString"] = "Server=config",
        });
        ((IConfigurationBuilder)config).Add(new SystemSettingsConfigurationSource(Registry, store, NullLogger.Instance));
        return (config, SystemSettingsConfiguration.Find(config)!);
    }

    [Fact]
    public void Database_values_win_over_configuration_for_registry_keys_only()
    {
        var store = new FakeStore();
        store.Set("Ingestion:MaxJsonDepth", "100");
        store.Set("Database:ConnectionString", "Server=evil"); // not a registry key: never read
        store.Set("Publication:PinnedGeneration", "42"); // internal row: never part of the configuration

        var (config, layer) = Build(store);

        Assert.Equal("100", config["Ingestion:MaxJsonDepth"]);
        Assert.Equal("Server=config", config["Database:ConnectionString"]);
        Assert.Null(config["Publication:PinnedGeneration"]);
        Assert.Equal("From config", config["Publication:RepositoryName"]); // no row: configuration applies
        Assert.Null(config["Ingestion:MaxEntriesPerSource"]); // neither: the options default applies on binding
        Assert.Equal(new Dictionary<string, string> { ["Ingestion:MaxJsonDepth"] = "100" }, layer.StartupValues);
        Assert.False(layer.LastAttemptFailed);
    }

    [Fact]
    public async Task Refresh_reads_rows_only_when_the_fingerprint_changed_and_monitors_see_the_change()
    {
        var store = new FakeStore();
        var (config, layer) = Build(store);
        var services = new ServiceCollection();
        services.AddOptions<PublicationOptions>().Bind(config.GetSection(PublicationOptions.Section));
        services.AddSingleton<IConfiguration>(config);
        await using var sp = services.BuildServiceProvider();
        var monitor = sp.GetRequiredService<IOptionsMonitor<PublicationOptions>>();
        var changes = 0;
        using var _ = monitor.OnChange(_ => changes++);
        Assert.Equal("From config", monitor.CurrentValue.RepositoryName);

        Assert.False(await layer.RefreshAsync(CancellationToken.None));
        Assert.Equal(1, store.RowReads); // only the start-up load read rows

        store.Set("Publication:RepositoryName", "From database");
        Assert.True(await layer.RefreshAsync(CancellationToken.None));
        Assert.Equal(2, store.RowReads);
        Assert.Equal("From database", monitor.CurrentValue.RepositoryName);
        Assert.True(changes >= 1);

        // A change to a row that is not a registry key is invisible to the fingerprint.
        store.Set("Ingestion:AcceptShrink:7", "abc");
        Assert.False(await layer.RefreshAsync(CancellationToken.None));
        Assert.Equal(2, store.RowReads);

        // Reset (row deleted): back to configuration.
        store.Delete("Publication:RepositoryName");
        Assert.True(await layer.RefreshAsync(CancellationToken.None));
        Assert.Equal("From config", monitor.CurrentValue.RepositoryName);

        // The start-up snapshot does not move: it is what restart-only consumers still use.
        Assert.Empty(layer.StartupValues!);
    }

    [Fact]
    public async Task An_unreachable_database_at_start_up_does_not_fail_and_later_refreshes_recover()
    {
        var store = new FakeStore { Down = true };
        store.Down = false;
        store.Set("Ingestion:MaxJsonDepth", "100");
        store.Down = true;

        var (config, layer) = Build(store); // must not throw

        Assert.Equal("48", config["Ingestion:MaxJsonDepth"]); // configuration and defaults apply
        Assert.Null(layer.StartupValues);
        Assert.True(layer.LastAttemptFailed);
        Assert.False(await layer.RefreshAsync(CancellationToken.None)); // still down: no exception, nothing changes

        store.Down = false;
        Assert.True(await layer.RefreshAsync(CancellationToken.None));
        Assert.Equal("100", config["Ingestion:MaxJsonDepth"]);
        Assert.False(layer.LastAttemptFailed);
        Assert.Null(layer.StartupValues); // the process did not start with the database values
    }

    [Fact]
    public async Task During_an_outage_the_last_values_stay_in_place()
    {
        var store = new FakeStore();
        store.Set("Ingestion:MaxJsonDepth", "100");
        var (config, layer) = Build(store);
        store.Down = true;
        Assert.False(await layer.RefreshAsync(CancellationToken.None));
        Assert.Equal("100", config["Ingestion:MaxJsonDepth"]);
        Assert.True(layer.LastAttemptFailed);
    }

    [Fact]
    public void Invalid_rows_are_ignored_and_out_of_bounds_numbers_are_clamped()
    {
        var store = new FakeStore();
        store.Set("Ingestion:MaxJsonDepth", "100000");          // clamped to 128
        store.Set("Ingestion:MaxResponseBytes", "twenty");      // ignored
        store.Set("DownloadChecks:Enabled", "FALSE");           // normalized
        var (config, layer) = Build(store);

        Assert.Equal("128", config["Ingestion:MaxJsonDepth"]);
        Assert.Null(config["Ingestion:MaxResponseBytes"]);
        Assert.Equal("false", config["DownloadChecks:Enabled"]);
        Assert.False(layer.Values.ContainsKey("Ingestion:MaxResponseBytes"));
    }

    [Fact]
    public void An_empty_nullable_text_means_not_set_even_when_configuration_sets_it()
    {
        var store = new FakeStore();
        store.Set("Publication:IconUrl", "");
        store.Set("Publication:Description", "");
        var (config, _) = Build(store, new Dictionary<string, string?>
        {
            ["Publication:IconUrl"] = "https://config.example.com/icon.png",
            ["Publication:Description"] = "From config",
        });
        var bound = config.GetSection(PublicationOptions.Section).Get<PublicationOptions>()!;
        Assert.Null(bound.IconUrl);
        Assert.Null(bound.Description);
    }

    [Fact]
    public void A_list_from_the_database_replaces_the_whole_configured_list()
    {
        var store = new FakeStore();
        store.Set("Discovery:AutoApproveHosts", "only.example.com");
        var (config, _) = Build(store, new Dictionary<string, string?>
        {
            ["Discovery:AutoApproveHosts:0"] = "a.example.com",
            ["Discovery:AutoApproveHosts:1"] = "b.example.com",
            ["Discovery:AutoApproveHosts:2"] = "c.example.com",
        });
        var hosts = config.GetSection(DiscoveryOptions.Section).Get<DiscoveryOptions>()!.AutoApproveHosts;
        Assert.Equal("only.example.com", hosts[0]);
        Assert.All(hosts.Skip(1), h => Assert.True(string.IsNullOrEmpty(h)));
        Assert.DoesNotContain("b.example.com", hosts);

        var lower = SettingsLayers.LowerValue(config, Registry.Find("Discovery:AutoApproveHosts")!);
        Assert.Equal("a.example.com,b.example.com,c.example.com", lower);
    }

    [Fact]
    public void Lower_values_skip_the_database_layer()
    {
        var store = new FakeStore();
        store.Set("Ingestion:MaxJsonDepth", "100");
        var (config, _) = Build(store);
        Assert.Equal("48", SettingsLayers.LowerValue(config, Registry.Find("Ingestion:MaxJsonDepth")!));
        Assert.Null(SettingsLayers.LowerValue(config, Registry.Find("Ingestion:MaxEntriesPerSource")!));
    }

    [Fact]
    public void Startup_failure_is_logged_with_a_category_never_the_connection_details()
    {
        var store = new FakeStore { Down = true };
        var log = new ListLogger();
        var config = new ConfigurationManager();
        ((IConfigurationBuilder)config).Add(new SystemSettingsConfigurationSource(Registry, store, log));
        var message = Assert.Single(log.Messages);
        Assert.Contains("configuration and defaults apply", message, StringComparison.Ordinal);
        Assert.DoesNotContain("MySQL hosts", message, StringComparison.Ordinal);
    }

    private sealed class ListLogger : Microsoft.Extensions.Logging.ILogger
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Messages.Add(formatter(state, exception));
    }
}
