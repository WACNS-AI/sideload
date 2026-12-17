using System.Net;
using IPAHub.Host.Operations;
using IPAHub.Host.Workers;
using IPAHub.Infrastructure.Operations;
using IPAHub.Infrastructure.Persistence;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using MySqlConnector;

namespace IPAHub.IntegrationTests.Operations;

/// <summary>Regression: when MySQL was unreachable at process start the migrations failed before
/// <see cref="DatabaseOutageService"/> ever ran, so no alert was sent. No database needed: the connection goes to a
/// closed local port.</summary>
public sealed class StartupDatabaseAlertTests : IDisposable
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

    private readonly string _stamp = Path.Combine(Path.GetTempPath(), "ipahub-startup-alert-test-" + Guid.NewGuid().ToString("N") + ".stamp");
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 17, 9, 0, 0, TimeSpan.Zero));

    public void Dispose() => StartupAlertStamp.Clear(_stamp);

    private ServiceProvider Services(RecordingHandler handler, bool workerEnabled = true, bool alertsEnabled = true)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Notifications:Telegram:Ops"] = Token,
            ["Health:DatabaseAlerts:Enabled"] = alertsEnabled ? "true" : "false",
            ["Health:DatabaseAlerts:ReminderMinutes"] = "60",
            ["Health:DatabaseAlerts:Channels:0:Kind"] = "Telegram",
            ["Health:DatabaseAlerts:Channels:0:SecretRef"] = "Notifications:Telegram:Ops",
            ["Health:DatabaseAlerts:Channels:0:Target"] = "-100123",
            ["Worker:Enabled"] = workerEnabled ? "true" : "false",
            // Nothing listens on port 1: the connection is refused at once.
            ["Database:ConnectionString"] = "Server=127.0.0.1;Port=1;Database=ipahub;User ID=ipahub;Password=hunter2;Connect Timeout=5;Pooling=false",
        }).Build();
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
        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task Unreachable_database_at_start_up_alerts_once_per_window_and_rethrows()
    {
        var handler = new RecordingHandler(HttpStatusCode.OK);
        await using var sp = Services(handler);

        var ex = await Assert.ThrowsAsync<MySqlException>(() => StartupDatabaseAlert.MigrateOrAlertAsync(sp, CancellationToken.None, _stamp));
        Assert.Equal(MySqlErrorCode.UnableToConnectToHost, ex.ErrorCode); // the original error, not the alert's
        var body = Assert.Single(handler.Bodies);
        Assert.Contains("Database unreachable at start-up (mysql_unabletoconnecttohost)", body, StringComparison.Ordinal);
        Assert.DoesNotContain("hunter2", body, StringComparison.Ordinal);
        Assert.DoesNotContain("127.0.0.1", body, StringComparison.Ordinal);
        Assert.Equal(_clock.GetUtcNow(), StartupAlertStamp.Read(_stamp));

        // A restart loop: the next starts within the reminder window stay quiet.
        _clock.Advance(TimeSpan.FromMinutes(10));
        await Assert.ThrowsAsync<MySqlException>(() => StartupDatabaseAlert.MigrateOrAlertAsync(sp, CancellationToken.None, _stamp));
        Assert.Single(handler.Bodies);

        // After the window, one reminder.
        _clock.Advance(TimeSpan.FromMinutes(60));
        await Assert.ThrowsAsync<MySqlException>(() => StartupDatabaseAlert.MigrateOrAlertAsync(sp, CancellationToken.None, _stamp));
        Assert.Equal(2, handler.Bodies.Count);

        // The first start that gets through sends the recovery and forgets the stamp.
        var back = await StartupDatabaseAlert.TryAlertAsync(sp, OutageMessageKind.Recovered, null, _stamp, CancellationToken.None);
        Assert.NotNull(back);
        Assert.Equal(1, back.Sent);
        Assert.Contains("Database reachable again", handler.Bodies[^1], StringComparison.Ordinal);
        Assert.Null(StartupAlertStamp.Read(_stamp));

        // Without a previous start-up alert a successful start sends nothing.
        Assert.Null(await StartupDatabaseAlert.TryAlertAsync(sp, OutageMessageKind.Recovered, null, _stamp, CancellationToken.None));
        Assert.Equal(3, handler.Bodies.Count);
    }

    [Fact]
    public async Task Failed_recovery_delivery_keeps_the_stamp_for_the_next_start()
    {
        var handler = new RecordingHandler(HttpStatusCode.BadGateway);
        await using var sp = Services(handler);
        StartupAlertStamp.Write(_stamp, _clock.GetUtcNow());
        var r = await StartupDatabaseAlert.TryAlertAsync(sp, OutageMessageKind.Recovered, null, _stamp, CancellationToken.None);
        Assert.NotNull(r);
        Assert.Equal(1, r.Failed);
        Assert.NotNull(StartupAlertStamp.Read(_stamp));
    }

    [Fact]
    public async Task Failed_down_delivery_is_retried_after_the_minimum_interval_not_the_whole_window()
    {
        var handler = new RecordingHandler(HttpStatusCode.BadGateway);
        await using var sp = Services(handler);
        await Assert.ThrowsAsync<MySqlException>(() => StartupDatabaseAlert.MigrateOrAlertAsync(sp, CancellationToken.None, _stamp));
        Assert.Single(handler.Bodies);

        // MinMessageIntervalSeconds is 300 by default: quiet before, retried after; the reminder window is 60 minutes.
        _clock.Advance(TimeSpan.FromMinutes(4));
        await Assert.ThrowsAsync<MySqlException>(() => StartupDatabaseAlert.MigrateOrAlertAsync(sp, CancellationToken.None, _stamp));
        Assert.Single(handler.Bodies);
        _clock.Advance(TimeSpan.FromMinutes(1));
        await Assert.ThrowsAsync<MySqlException>(() => StartupDatabaseAlert.MigrateOrAlertAsync(sp, CancellationToken.None, _stamp));
        Assert.Equal(2, handler.Bodies.Count);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task No_alert_without_background_work_or_with_alerts_disabled(bool workerEnabled, bool alertsEnabled)
    {
        var handler = new RecordingHandler(HttpStatusCode.OK);
        await using var sp = Services(handler, workerEnabled, alertsEnabled);
        await Assert.ThrowsAsync<MySqlException>(() => StartupDatabaseAlert.MigrateOrAlertAsync(sp, CancellationToken.None, _stamp));
        Assert.Empty(handler.Bodies);
        Assert.Null(StartupAlertStamp.Read(_stamp));
    }
}
