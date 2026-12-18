using System.Net;
using IPAHub.Host;
using IPAHub.Host.Security;
using IPAHub.Host.Workers;
using IPAHub.Infrastructure.Operations;
using IPAHub.Infrastructure.Persistence;
using IPAHub.Infrastructure.Settings;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using MySqlConnector;

namespace IPAHub.IntegrationTests.Settings;

/// <summary>
/// Regression: the start-up database-unreachable alert only ran when Database:MigrateOnStart was true, and production
/// sets it to false, so a database that stayed down after a reboot was reported nowhere but in the container log. Now the
/// whole start-up (migrations when enabled, the settings layer, the start-up tasks) is covered. No database needed: the
/// connection goes to a closed local port.
/// </summary>
public sealed class StartupSequenceTests : IDisposable
{
    private const string Token = "123456789:AAH-abcdefghijklmnopqrstuvwxyz0123456";

    private sealed class RecordingHandler(HttpStatusCode status) : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Add(request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken));
            return new HttpResponseMessage(status);
        }
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class NoProbe : IDatabaseProbe
    {
        public Task<string?> ProbeAsync(TimeSpan timeout, CancellationToken ct) => throw new InvalidOperationException("not used at start-up");
    }

    private sealed class NoStore : IDatabaseAlertStore
    {
        public Task<IReadOnlyList<DatabaseAlertChannel>> ListAlertChannelsAsync(CancellationToken ct) => throw new InvalidOperationException("no database");
        public Task RecordOutageAsync(DatabaseOutage outage, CancellationToken ct) => throw new InvalidOperationException("no database");
    }

    /// <summary>Like OwnerBootstrap: the first database access of a start without migrations.</summary>
    private sealed class DatabaseStartupTask(Db db) : IStartupTask
    {
        public int Runs;

        public async Task RunAsync(CancellationToken ct)
        {
            Runs++;
            await using var c = await db.OpenAsync(ct);
        }
    }

    private sealed class NoopStartupTask : IStartupTask
    {
        public Task RunAsync(CancellationToken ct) => Task.CompletedTask;
    }

    private readonly string _root = Path.Combine(Path.GetTempPath(), "ipahub-startup-seq-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 18, 9, 0, 0, TimeSpan.Zero));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private ServiceProvider Services(RecordingHandler handler, bool databaseTask = true)
    {
        var config = new ConfigurationManager();
        config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Notifications:Telegram:Ops"] = Token,
            ["Health:DatabaseAlerts:Enabled"] = "true",
            ["Health:DatabaseAlerts:ReminderMinutes"] = "60",
            ["Health:DatabaseAlerts:Channels:0:Kind"] = "Telegram",
            ["Health:DatabaseAlerts:Channels:0:SecretRef"] = "Notifications:Telegram:Ops",
            ["Health:DatabaseAlerts:Channels:0:Target"] = "-100123",
            ["Worker:Enabled"] = "true",
            ["Storage:Root"] = _root,
            // Nothing listens on port 1: the connection is refused at once.
            ["Database:ConnectionString"] = "Server=127.0.0.1;Port=1;Database=ipahub;User ID=ipahub;Password=hunter2;Connect Timeout=5;Pooling=false",
        });
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddLogging();
        services.AddOptions<DatabaseOptions>().Bind(config.GetSection(DatabaseOptions.Section));
        services.AddOptions<DatabaseAlertOptions>().Bind(config.GetSection(DatabaseAlertOptions.Section));
        services.AddOptions<NotificationOptions>().Bind(config.GetSection(NotificationOptions.Section));
        services.AddOptions<WorkerOptions>().Bind(config.GetSection(WorkerOptions.Section));
        services.AddSingleton<TimeProvider>(_clock);
        services.AddSingleton<Db>();
        services.AddSingleton(sp => new MigrationRunner(sp.GetRequiredService<Db>(), NullLogger<MigrationRunner>.Instance));
        services.AddSingleton<IHttpClientFactory>(new Factory(handler));
        services.AddSingleton<NotificationSender>();
        services.AddSingleton<IDatabaseProbe, NoProbe>();
        services.AddSingleton<IDatabaseAlertStore, NoStore>();
        services.AddSingleton<DatabaseOutageAlerter>();
        services.AddSingleton(new SettingsRegistry(SettingsCatalog.Definitions.Concat(HostSettingDefinitions.All), SettingsCatalog.Relations));
        if (databaseTask) services.AddSingleton<DatabaseStartupTask>().AddSingleton<IStartupTask>(sp => sp.GetRequiredService<DatabaseStartupTask>());
        else services.AddSingleton<IStartupTask, NoopStartupTask>();
        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task Without_start_up_migrations_an_unreachable_database_still_alerts_and_the_process_exits()
    {
        var handler = new RecordingHandler(HttpStatusCode.OK);
        await using var sp = Services(handler);
        var stamp = HostSetup.StartupAlertStampPath(sp.GetRequiredService<IConfiguration>());

        var ex = await Assert.ThrowsAsync<MySqlException>(() => sp.StartUpAsync(migrate: false, stamp, CancellationToken.None));
        Assert.Equal(MySqlErrorCode.UnableToConnectToHost, ex.ErrorCode); // the original error is rethrown
        Assert.Equal(1, sp.GetRequiredService<DatabaseStartupTask>().Runs);
        var body = Assert.Single(handler.Bodies);
        Assert.Contains("Database unreachable at start-up", body, StringComparison.Ordinal);
        Assert.DoesNotContain("hunter2", body, StringComparison.Ordinal);
        Assert.Equal(_clock.GetUtcNow(), StartupAlertStamp.Read(stamp));

        // The settings layer was attached and did not fail the start: configuration and defaults apply.
        var layer = SystemSettingsConfiguration.Find(sp.GetRequiredService<IConfiguration>());
        Assert.NotNull(layer);
        Assert.Null(layer.StartupValues);
        Assert.True(layer.LastAttemptFailed);

        // A restart loop within the reminder window stays quiet.
        _clock.Advance(TimeSpan.FromMinutes(10));
        await Assert.ThrowsAsync<MySqlException>(() => sp.StartUpAsync(migrate: false, stamp, CancellationToken.None));
        Assert.Single(handler.Bodies);
    }

    [Fact]
    public async Task A_start_that_gets_through_without_migrations_sends_the_recovery()
    {
        var handler = new RecordingHandler(HttpStatusCode.OK);
        await using var sp = Services(handler, databaseTask: false);
        var stamp = HostSetup.StartupAlertStampPath(sp.GetRequiredService<IConfiguration>());
        StartupAlertStamp.Write(stamp, _clock.GetUtcNow().AddMinutes(-5));

        await sp.StartUpAsync(migrate: false, stamp, CancellationToken.None);

        var body = Assert.Single(handler.Bodies);
        Assert.Contains("Database reachable again", body, StringComparison.Ordinal);
        Assert.Null(StartupAlertStamp.Read(stamp));
    }

    [Fact]
    public async Task With_migrations_the_migration_failure_alerts_once()
    {
        var handler = new RecordingHandler(HttpStatusCode.OK);
        await using var sp = Services(handler);
        var stamp = HostSetup.StartupAlertStampPath(sp.GetRequiredService<IConfiguration>());

        await Assert.ThrowsAsync<MySqlException>(() => sp.StartUpAsync(migrate: true, stamp, CancellationToken.None));
        Assert.Single(handler.Bodies);
        Assert.Equal(0, sp.GetRequiredService<DatabaseStartupTask>().Runs); // migrations failed first
    }

    [Fact]
    public void The_alert_stamp_lives_under_the_storage_root_not_the_temp_directory()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Storage:Root"] = _root }).Build();
        var path = HostSetup.StartupAlertStampPath(config);
        Assert.Equal(Path.Combine(Path.GetFullPath(_root), HostSetup.StartupAlertFileName), path);
        Assert.True(Directory.Exists(_root));
    }

    [Fact]
    public void Host_settings_take_their_defaults_from_the_options_classes()
    {
        var registry = new SettingsRegistry(SettingsCatalog.Definitions.Concat(HostSettingDefinitions.All), SettingsCatalog.Relations);
        Assert.Equal(new WorkerOptions().Concurrency.ToString(System.Globalization.CultureInfo.InvariantCulture), registry.Find("Worker:Concurrency")!.DefaultValue);
        Assert.Equal(new WorkerOptions().LeaseSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture), registry.Find("Worker:LeaseSeconds")!.DefaultValue);
        Assert.Equal(SecurityOptions.DefaultTotpIssuer, registry.Find("Security:TotpIssuer")!.DefaultValue);
        Assert.Null(registry.Find("Worker:Enabled"));
        Assert.Null(registry.Find("Worker:WorkerId"));
        Assert.Null(registry.Find("Security:MaxSessionHours"));
        Assert.False(SettingsRegistry.Check(registry.Find("Security:TotpIssuer")!, "Bad:Issuer").Ok);
        foreach (var d in HostSettingDefinitions.All) Assert.True(SettingsRegistry.Check(d, d.DefaultValue).Ok, d.Key);
    }
}
