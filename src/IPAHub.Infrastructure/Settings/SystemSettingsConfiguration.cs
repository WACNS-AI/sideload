using IPAHub.Infrastructure.Operations;
using IPAHub.Infrastructure.Persistence;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace IPAHub.Infrastructure.Settings;

/// <summary>Adds <see cref="SystemSettingsConfigurationProvider"/> to a configuration builder.</summary>
public sealed class SystemSettingsConfigurationSource(SettingsRegistry registry, ISettingsRowStore store, ILogger? logger = null, TimeProvider? clock = null)
    : IConfigurationSource
{
    public IConfigurationProvider Build(IConfigurationBuilder builder)
    {
        // A ConfigurationManager is both the builder and the root, so the provider can see the layers below it (needed to
        // replace a list setting completely). A plain ConfigurationBuilder has no root yet: lists are then only added to.
        var root = builder as IConfigurationRoot;
        return new SystemSettingsConfigurationProvider(registry, store, logger ?? NullLogger.Instance, clock ?? TimeProvider.System,
            () => root?.Providers.Where(p => p is not SystemSettingsConfigurationProvider) ?? []);
    }
}

/// <summary>
/// The database layer of the configuration: SystemSettings rows of registry keys, placed on top of appsettings and the
/// environment, so a database value wins for those keys only (no other key is ever read from the database).
/// <para>
/// <see cref="Load"/> (start-up) never throws: when the database cannot be reached it logs and leaves the layer empty,
/// so configuration and code defaults apply. <see cref="RefreshAsync"/> (every
/// <see cref="SystemSettingsConfiguration.RefreshInterval"/>) first compares a cheap fingerprint (COUNT, MAX(UpdatedAt),
/// SUM(Version)) and reads the rows only when it changed; a changed layer fires the reload token, so IOptionsMonitor and
/// IOptionsSnapshot consumers see the new values. During a database outage the last values stay in place.
/// </para>
/// <para>
/// Rows are checked against the registry: a value that does not parse is ignored (logged by key, never by value); a
/// number outside its bounds is clamped to the nearest bound. An empty value of a nullable text option means "not set".
/// A list value replaces the whole list of the lower layers.
/// </para>
/// <para>
/// After start-up only live settings (<see cref="SettingDefinition.Live"/>) follow the database; restart-only settings
/// keep their <see cref="StartupValues"/> value in the layer until the process restarts.
/// </para>
/// </summary>
public sealed class SystemSettingsConfigurationProvider : ConfigurationProvider, IDisposable
{
    private readonly SettingsRegistry _registry;
    private readonly ISettingsRowStore _store;
    private readonly ILogger _log;
    private readonly TimeProvider _clock;
    private readonly Func<IEnumerable<IConfigurationProvider>> _lowerLayers;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private SettingsFingerprint? _fingerprint;
    private IReadOnlyDictionary<string, string> _values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    private bool _failing;
    private bool _startupAttempted;

    public SystemSettingsConfigurationProvider(SettingsRegistry registry, ISettingsRowStore store, ILogger logger, TimeProvider clock,
        Func<IEnumerable<IConfigurationProvider>> lowerLayers)
    {
        _registry = registry;
        _store = store;
        _log = logger;
        _clock = clock;
        _lowerLayers = lowerLayers;
        CreatedAt = clock.GetUtcNow();
    }

    /// <summary>When the provider was created (process start-up).</summary>
    public DateTimeOffset CreatedAt { get; }

    /// <summary>The normalized database values of the first successful load, which the process started with; null while
    /// the start-up load has failed (the process then runs on configuration and defaults).</summary>
    public IReadOnlyDictionary<string, string>? StartupValues { get; private set; }

    /// <summary>Normalized valid database values as last read, by key. Restart-only values among them reach the
    /// configuration only after a restart (see <see cref="StartupValues"/>).</summary>
    public IReadOnlyDictionary<string, string> Values => _values;

    /// <summary>Whether the last load or refresh failed.</summary>
    public bool LastAttemptFailed => _failing;

    /// <summary>When the layer last read the database successfully.</summary>
    public DateTimeOffset? LastLoadedAt { get; private set; }

    /// <summary>Synchronous load at start-up (and on IConfigurationRoot.Reload). Never throws.</summary>
    public override void Load()
    {
        _gate.Wait();
        var startup = !_startupAttempted;
        _startupAttempted = true;
        try
        {
            var fingerprint = _store.Fingerprint(_registry.Keys);
            Apply(fingerprint, _store.Rows(_registry.Keys), notify: false, startup);
        }
        catch (Exception ex)
        {
            Failed(ex, startup);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Re-reads the rows when the fingerprint changed. Returns true when the layer changed. Never throws except
    /// on cancellation.</summary>
    public async Task<bool> RefreshAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var fingerprint = await _store.FingerprintAsync(_registry.Keys, ct);
            if (!_failing && _fingerprint is not null && fingerprint == _fingerprint) return false;
            var rows = await _store.RowsAsync(_registry.Keys, ct);
            return Apply(fingerprint, rows, notify: true, startup: false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            Failed(ex, startup: false);
            return false;
        }
        finally
        {
            _gate.Release();
        }
    }

    private bool Apply(SettingsFingerprint fingerprint, IReadOnlyList<SettingRowData> rows, bool notify, bool startup)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            if (_registry.Find(row.Key) is not { } d) continue;
            var check = SettingsRegistry.Check(d, row.Value, clamp: true);
            if (!check.Ok)
            {
                _log.LogWarning("Setting {Key}: the database value is not valid and is ignored; configuration or the default applies", d.Key);
                continue;
            }

            if (check.Clamped) _log.LogWarning("Setting {Key}: the database value is out of bounds and was clamped to {Value}", d.Key, check.Value);
            values[d.Key] = check.Value!;
        }

        if (_failing) _log.LogInformation("System settings read from the database again ({Count} values)", values.Count);
        _failing = false;
        _fingerprint = fingerprint;
        LastLoadedAt = _clock.GetUtcNow();
        if (startup) StartupValues = values;

        // Live settings take the database value as it is now. A restart-only setting keeps the value the process started
        // with (or stays out of the layer when it had none, or when the start-up load failed) until the next restart, so a
        // consumer that first reads its options after start-up sees the same value as one that read them at start-up,
        // and the settings page's "restart pending" stays true until the restart.
        var data = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in _registry.Definitions)
        {
            var value = startup || d.Live ? values.GetValueOrDefault(d.Key) : StartupValues?.GetValueOrDefault(d.Key);
            if (value is not null) Emit(d, value, data);
        }

        var changed = !SameData(Data, data);
        _values = values;
        if (!changed) return false;
        Data = data;
        if (notify) OnReload();
        return true;
    }

    private void Emit(SettingDefinition d, string value, Dictionary<string, string?> data)
    {
        if (!d.IsList)
        {
            data[d.Key] = value.Length == 0 && d.EmptyMeansNull ? null : value;
            return;
        }

        var items = SettingsRegistry.SplitList(value);
        for (var i = 0; i < items.Count; i++) data[$"{d.Key}:{i}"] = items[i];
        // Lower layers may list more items; configuration merges arrays by index, so blank out the extra indexes.
        var lowerCount = SettingsLayers.LowerListIndexes(_lowerLayers(), d.Key).DefaultIfEmpty(-1).Max() + 1;
        for (var i = items.Count; i < lowerCount; i++) data[$"{d.Key}:{i}"] = "";
    }

    private void Failed(Exception ex, bool startup)
    {
        var category = DatabaseOutageAlerter.UnreachableCategory(ex) ?? ex.GetType().Name;
        if (startup)
            _log.LogWarning("System settings could not be read from the database at start-up ({Category}); configuration and defaults apply",
                category);
        else if (!_failing)
            _log.LogWarning("System settings could not be refreshed from the database ({Category}); the last values stay in place", category);
        _failing = true;
    }

    private static bool SameData(IDictionary<string, string?> a, Dictionary<string, string?> b) =>
        a.Count == b.Count && a.All(kv => b.TryGetValue(kv.Key, out var v) && string.Equals(v, kv.Value, StringComparison.Ordinal));

    public void Dispose() => _gate.Dispose();
}

/// <summary>Reads configuration values below the database layer (appsettings, environment, command line).</summary>
public static class SettingsLayers
{
    /// <summary>The value of <paramref name="d"/> from the layers below the database, or null when none sets it. A list
    /// is returned comma-separated.</summary>
    public static string? LowerValue(IConfiguration config, SettingDefinition d)
    {
        if (config is not IConfigurationRoot root)
            return d.IsList ? JoinList(config.GetSection(d.Key).GetChildren().Select(c => c.Value)) : config[d.Key];
        var providers = root.Providers.Where(p => p is not SystemSettingsConfigurationProvider).ToList();
        if (!d.IsList)
        {
            for (var i = providers.Count - 1; i >= 0; i--)
                if (providers[i].TryGet(d.Key, out var value))
                    return value;
            return null;
        }

        var indexes = LowerListIndexes(providers, d.Key).ToList();
        if (indexes.Count == 0) return AnySets(providers, d.Key) ? "" : null;
        var items = new List<string?>();
        foreach (var index in indexes.Order())
        {
            string? item = null;
            for (var i = providers.Count - 1; i >= 0; i--)
                if (providers[i].TryGet($"{d.Key}:{index}", out item))
                    break;
            items.Add(item);
        }

        return JoinList(items);
    }

    /// <summary>Numeric child indexes of a list key across <paramref name="providers"/>.</summary>
    public static IEnumerable<int> LowerListIndexes(IEnumerable<IConfigurationProvider> providers, string key) =>
        providers.SelectMany(p => p.GetChildKeys([], key))
            .Select(k => int.TryParse(k, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var i) ? i : -1)
            .Where(i => i >= 0)
            .Distinct();

    private static bool AnySets(IEnumerable<IConfigurationProvider> providers, string key) => providers.Any(p => p.TryGet(key, out _));

    private static string JoinList(IEnumerable<string?> items) =>
        string.Join(",", items.Where(i => !string.IsNullOrWhiteSpace(i)).Select(i => i!.Trim()));
}

/// <summary>Attaches the database layer to the application's configuration at start-up and finds it later.</summary>
public static class SystemSettingsConfiguration
{
    /// <summary>How often the database layer checks for changed rows.</summary>
    public static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(15);

    /// <summary>The database layer of <paramref name="config"/>, or null when it has none.</summary>
    public static SystemSettingsConfigurationProvider? Find(IConfiguration config) =>
        (config as IConfigurationRoot)?.Providers.OfType<SystemSettingsConfigurationProvider>().FirstOrDefault();

    /// <summary>
    /// Adds the database layer on top of every configuration source of the application (call after the host is built,
    /// so it lies above test and command-line sources too) and loads it synchronously, bounded by
    /// <see cref="MySqlSettingsRowStore.ConnectTimeoutSeconds"/>. Never throws for an unreachable database. Returns the
    /// layer, or null when the configuration cannot take one (not a ConfigurationManager, or no connection string).
    /// </summary>
    public static SystemSettingsConfigurationProvider? Attach(IServiceProvider services)
    {
        var log = services.GetService<ILoggerFactory>()?.CreateLogger(typeof(SystemSettingsConfiguration).FullName!) ?? NullLogger.Instance;
        var config = services.GetRequiredService<IConfiguration>();
        if (Find(config) is { } existing) return existing;
        var registry = services.GetService<SettingsRegistry>();
        if (registry is null || config is not IConfigurationBuilder builder)
        {
            log.LogWarning("System settings layer not attached: the configuration is not a configuration manager or no settings registry is registered");
            return null;
        }

        ISettingsRowStore store;
        try
        {
            store = services.GetService<ISettingsRowStore>() ?? new MySqlSettingsRowStore(services.GetRequiredService<Db>());
        }
        catch (InvalidOperationException)
        {
            log.LogWarning("System settings layer not attached: Database:ConnectionString is not set");
            return null;
        }

        builder.Add(new SystemSettingsConfigurationSource(registry, store, services.GetService<ILoggerFactory>()?.CreateLogger<SystemSettingsConfigurationProvider>(),
            services.GetService<TimeProvider>()));
        return Find(config);
    }
}
