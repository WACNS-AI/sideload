using System.Net;
using System.Text.Json;
using IPAHub.Infrastructure.Operations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace IPAHub.UnitTests.Operations;

/// <summary>Regression: a MySQL outage raised no alert at all, because every check, the incident store and the outbox
/// need MySQL. The tracker and alerter work without it.</summary>
public sealed class DatabaseOutageTrackerTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 17, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Declares_an_outage_after_N_failures_and_ends_it_after_M_successes()
    {
        var t = new DatabaseOutageTracker(3, 2, TimeSpan.FromHours(6), TimeSpan.FromMinutes(5));
        Assert.False(t.Observe(false, T0, "timeout").WentDown);
        Assert.False(t.Observe(false, T0.AddSeconds(30), "timeout").WentDown);
        Assert.True(t.Observe(false, T0.AddSeconds(60), "mysql_unabletoconnecttohost").WentDown);
        Assert.Equal(DatabaseState.Down, t.State);
        Assert.Equal(T0, t.DownSince);

        Assert.Null(t.Observe(true, T0.AddSeconds(90)).Recovered);
        Assert.False(t.Observe(false, T0.AddSeconds(120), "timeout").WentDown); // still down, success run broken
        Assert.Null(t.Observe(true, T0.AddSeconds(150)).Recovered);
        var outage = t.Observe(true, T0.AddSeconds(180)).Recovered;
        Assert.NotNull(outage);
        Assert.Equal(T0, outage.Since);
        Assert.Equal(T0.AddSeconds(120), outage.LastFailureAt);
        Assert.Equal(T0.AddSeconds(180), outage.RecoveredAt);
        Assert.Equal("timeout", outage.LastError);
        Assert.Equal(DatabaseState.Up, t.State);
    }

    [Fact]
    public void Short_failure_runs_are_not_outages()
    {
        var t = new DatabaseOutageTracker(3, 2, TimeSpan.FromHours(6), TimeSpan.FromMinutes(5));
        for (var i = 0; i < 20; i++) Assert.False(t.Observe(i % 3 != 2, T0.AddSeconds(30 * i), "timeout").WentDown);
        Assert.Equal(DatabaseState.Up, t.State);
        Assert.Empty(t.Due(["a"], T0.AddHours(1)));
    }

    [Fact]
    public void Messages_are_rate_limited_per_channel_with_reminders_and_one_recovery()
    {
        var reminder = TimeSpan.FromHours(1);
        var t = new DatabaseOutageTracker(1, 1, reminder, TimeSpan.FromMinutes(5));
        t.Observe(false, T0, "timeout");
        var due = t.Due(["a", "b"], T0);
        Assert.All(due, d => Assert.Equal(OutageMessageKind.Down, d.Kind));
        t.Delivered("a", DatabaseState.Down, true, T0);
        t.Delivered("b", DatabaseState.Down, false, T0); // b failed: retried, but not before the interval

        Assert.Empty(t.Due(["a", "b"], T0.AddMinutes(1)));
        var retry = Assert.Single(t.Due(["a", "b"], T0.AddMinutes(5)));
        Assert.Equal(("b", OutageMessageKind.Down), (retry.ChannelKey, retry.Kind));
        t.Delivered("b", DatabaseState.Down, true, T0.AddMinutes(5));

        var remind = Assert.Single(t.Due(["a", "b"], T0.AddHours(1)));
        Assert.Equal(("a", OutageMessageKind.Reminder), (remind.ChannelKey, remind.Kind));
        t.Delivered("a", DatabaseState.Down, true, T0.AddHours(1));

        // Recovers and fails again within the rate-limit window: the flip-flop coalesces into nothing new for "a".
        t.Observe(true, T0.AddHours(1).AddMinutes(1));
        t.Observe(false, T0.AddHours(1).AddMinutes(2), "timeout");
        Assert.DoesNotContain(t.Due(["a", "b"], T0.AddHours(1).AddMinutes(3)), d => d.ChannelKey == "a");

        t.Observe(true, T0.AddHours(2));
        var rec = t.Due(["a", "b"], T0.AddHours(2));
        Assert.Equal(2, rec.Count);
        Assert.All(rec, d => Assert.Equal(OutageMessageKind.Recovered, d.Kind));
        foreach (var d in rec) t.Delivered(d.ChannelKey, d.State, true, T0.AddHours(2));
        Assert.Empty(t.Due(["a", "b"], T0.AddHours(5)));
    }

    [Fact]
    public void A_channel_never_told_about_the_outage_gets_no_recovery()
    {
        var t = new DatabaseOutageTracker(1, 1, TimeSpan.FromHours(1), TimeSpan.FromMinutes(5));
        t.Delivered("a", DatabaseState.Up, true, T0); // just sent something
        t.Observe(false, T0.AddMinutes(1), "timeout");
        Assert.Empty(t.Due(["a"], T0.AddMinutes(2))); // rate limited
        t.Observe(true, T0.AddMinutes(3));
        Assert.Empty(t.Due(["a"], T0.AddMinutes(10)));
    }
}

public sealed class MySqlDatabaseProbeTests
{
    [Fact]
    public async Task Unreachable_database_is_reported_as_a_short_code_without_secrets()
    {
        var db = new IPAHub.Infrastructure.Persistence.Db(Options.Create(new IPAHub.Infrastructure.Persistence.DatabaseOptions
        {
            ConnectionString = "Server=127.0.0.1;Port=1;User ID=ipahub;Password=hunter2;Database=ipahub;Connection Timeout=3;Pooling=false",
        }));
        var started = DateTime.UtcNow;
        var error = await new MySqlDatabaseProbe(db).ProbeAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
        Assert.NotNull(error);
        Assert.InRange(DateTime.UtcNow - started, TimeSpan.Zero, TimeSpan.FromSeconds(30));
        Assert.DoesNotContain("hunter2", error, StringComparison.Ordinal);
        Assert.DoesNotContain("Server=", error, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("127.0.0.1", error, StringComparison.Ordinal);
        Assert.True(error.Length <= 64, error);
    }
}

public sealed class DatabaseOutageAlerterTests
{
    private const string Token = "123456789:AAH-abcdefghijklmnopqrstuvwxyz0123456";
    private const string Hook = "https://discord.com/api/webhooks/1234567890/abcdefghijklmnopqrstuvwxyz_ABCDEFG";

    private sealed class FakeProbe : IDatabaseProbe
    {
        public string? Next { get; set; }
        public Task<string?> ProbeAsync(TimeSpan timeout, CancellationToken ct) => Task.FromResult(Next);
    }

    private sealed class FakeStore : IDatabaseAlertStore
    {
        public bool Broken { get; set; }
        public IReadOnlyList<DatabaseAlertChannel> Channels { get; set; } = [];
        public List<DatabaseOutage> Recorded { get; } = [];
        public int ChannelReads { get; private set; }

        public Task<IReadOnlyList<DatabaseAlertChannel>> ListAlertChannelsAsync(CancellationToken ct)
        {
            if (Broken) throw new InvalidOperationException("db down");
            ChannelReads++;
            return Task.FromResult(Channels);
        }

        public Task RecordOutageAsync(DatabaseOutage outage, CancellationToken ct)
        {
            if (Broken) throw new InvalidOperationException("db down");
            Recorded.Add(outage);
            return Task.CompletedTask;
        }
    }

    private sealed class Monitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value;
        public T Get(string? name) => value;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }

    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 17, 9, 0, 0, TimeSpan.Zero));
    private readonly FakeProbe _probe = new();
    private readonly FakeStore _store = new();

    private DatabaseOutageAlerter Alerter(NotificationSenderTests.RecordingHandler handler, DatabaseAlertOptions o) => new(
        _probe, _store,
        new NotificationSender(new NotificationSenderTests.Factory(handler), new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Notifications:Telegram:Ops"] = Token,
            ["Notifications:Discord:Ops"] = Hook,
            ["Database:ConnectionString"] = "Server=db;Password=hunter2",
        }).Build(), Options.Create(new NotificationOptions())),
        new Monitor<DatabaseAlertOptions>(o), _clock, NullLogger<DatabaseOutageAlerter>.Instance);

    [Fact]
    public async Task Database_outage_notifies_configured_and_cached_channels_directly_and_records_the_incident_afterwards()
    {
        var h = new NotificationSenderTests.RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        _store.Channels = [new DatabaseAlertChannel { Kind = "Discord", SecretRef = "Notifications:Discord:Ops" }];
        var alerter = Alerter(h, new DatabaseAlertOptions
        {
            FailuresToAlert = 3,
            SuccessesToRecover = 2,
            Channels = [new DatabaseAlertChannel { Kind = "Telegram", SecretRef = "Notifications:Telegram:Ops", Target = "-100123" }],
        });

        // Up: the database channel list is cached while it is reachable.
        await alerter.ProbeOnceAsync(CancellationToken.None);
        Assert.Equal(1, _store.ChannelReads);
        Assert.Empty(h.Requests);

        // Down: nothing in the database can be read any more.
        _store.Broken = true;
        _probe.Next = "mysql_unabletoconnecttohost";
        for (var i = 0; i < 2; i++)
        {
            _clock.Advance(TimeSpan.FromSeconds(30));
            await alerter.ProbeOnceAsync(CancellationToken.None);
        }

        Assert.Empty(h.Requests);
        _clock.Advance(TimeSpan.FromSeconds(30));
        var r = await alerter.ProbeOnceAsync(CancellationToken.None);
        Assert.Equal(DatabaseState.Down, r.State);
        Assert.Equal(2, r.Sent);
        Assert.Equal(["api.telegram.org", "discord.com"], h.Requests.Select(x => x.Uri.Host).Order().ToArray());
        var telegram = h.Requests.Single(x => x.Uri.Host == "api.telegram.org").Body;
        using (var doc = JsonDocument.Parse(telegram))
        {
            var text = doc.RootElement.GetProperty("text").GetString()!;
            Assert.Contains("Critical incident open: Database unreachable", text, StringComparison.Ordinal);
            Assert.Contains("database_unavailable", text, StringComparison.Ordinal);
            Assert.DoesNotContain("hunter2", text, StringComparison.Ordinal);
            Assert.DoesNotContain("Server=", text, StringComparison.Ordinal);
        }

        // Still down: no repeat within the reminder interval.
        for (var i = 0; i < 10; i++)
        {
            _clock.Advance(TimeSpan.FromSeconds(30));
            await alerter.ProbeOnceAsync(CancellationToken.None);
        }

        Assert.Equal(2, h.Requests.Count);

        // Back: two good probes, then one recovery message per channel; the outage is recorded once writes work.
        _probe.Next = null;
        _clock.Advance(TimeSpan.FromSeconds(30));
        await alerter.ProbeOnceAsync(CancellationToken.None);
        Assert.Equal(2, h.Requests.Count);
        _clock.Advance(TimeSpan.FromSeconds(30));
        var back = await alerter.ProbeOnceAsync(CancellationToken.None);
        Assert.Equal(DatabaseState.Up, back.State);
        Assert.Equal(4, h.Requests.Count);
        Assert.Contains("Database reachable again", h.Requests[^1].Body, StringComparison.Ordinal);
        Assert.Empty(_store.Recorded); // store still failing: kept for later

        _store.Broken = false;
        _clock.Advance(TimeSpan.FromSeconds(30));
        await alerter.ProbeOnceAsync(CancellationToken.None);
        var outage = Assert.Single(_store.Recorded);
        Assert.Equal("mysql_unabletoconnecttohost", outage.LastError);
        Assert.True(outage.RecoveredAt > outage.Since);
        _clock.Advance(TimeSpan.FromSeconds(30));
        await alerter.ProbeOnceAsync(CancellationToken.None);
        Assert.Single(_store.Recorded);
        Assert.Equal(4, h.Requests.Count);
    }

    [Fact]
    public async Task Failed_delivery_is_retried_after_the_rate_limit_interval()
    {
        var fail = true;
        var h = new NotificationSenderTests.RecordingHandler(_ => new HttpResponseMessage(fail ? HttpStatusCode.BadGateway : HttpStatusCode.OK));
        var alerter = Alerter(h, new DatabaseAlertOptions
        {
            FailuresToAlert = 1,
            MinMessageIntervalSeconds = 300,
            UseDatabaseChannels = false,
            Channels = [new DatabaseAlertChannel { Kind = "Telegram", SecretRef = "Notifications:Telegram:Ops", Target = "-100123" }],
        });
        _probe.Next = "timeout";
        Assert.Equal(1, (await alerter.ProbeOnceAsync(CancellationToken.None)).Failed);
        _clock.Advance(TimeSpan.FromSeconds(30));
        await alerter.ProbeOnceAsync(CancellationToken.None);
        Assert.Single(h.Requests);

        fail = false;
        _clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(1, (await alerter.ProbeOnceAsync(CancellationToken.None)).Sent);
        Assert.Equal(2, h.Requests.Count);
    }

    [Fact]
    public async Task Without_channels_it_only_tracks_state()
    {
        var h = new NotificationSenderTests.RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        var alerter = Alerter(h, new DatabaseAlertOptions { FailuresToAlert = 1 });
        _probe.Next = "timeout";
        Assert.Equal(DatabaseState.Down, (await alerter.ProbeOnceAsync(CancellationToken.None)).State);
        Assert.Empty(h.Requests);
    }
    /// <summary>Regression: when MySQL was unreachable at process start the migrations failed before the probe loop ever
    /// ran, so nobody was told. The start-up alert uses configuration channels only.</summary>
    [Fact]
    public async Task Startup_alert_goes_to_configuration_channels_only_with_fixed_text()
    {
        var h = new NotificationSenderTests.RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        _store.Broken = true;
        _store.Channels = [new DatabaseAlertChannel { Kind = "Discord", SecretRef = "Notifications:Discord:Ops" }];
        var alerter = Alerter(h, new DatabaseAlertOptions
        {
            Channels =
            [
                new DatabaseAlertChannel { Kind = "Telegram", SecretRef = "Notifications:Telegram:Ops", Target = "-100123" },
                new DatabaseAlertChannel { Kind = "Telegram", SecretRef = "Notifications:Telegram:Ops", Target = "-100123" }, // duplicate
            ],
        });

        var r = await alerter.AlertStartupAsync(OutageMessageKind.Down, "mysql_unabletoconnecttohost", CancellationToken.None);
        Assert.Equal(1, r.Sent);
        Assert.Equal(0, r.Failed);
        Assert.Equal(DatabaseState.Down, r.State);
        var (uri, body) = Assert.Single(h.Requests);
        Assert.Equal("api.telegram.org", uri.Host);
        Assert.Equal(0, _store.ChannelReads);
        using (var doc = JsonDocument.Parse(body))
        {
            var text = doc.RootElement.GetProperty("text").GetString()!;
            Assert.Contains("Database unreachable at start-up (mysql_unabletoconnecttohost)", text, StringComparison.Ordinal);
            Assert.DoesNotContain("hunter2", text, StringComparison.Ordinal);
            Assert.DoesNotContain("Server=", text, StringComparison.Ordinal);
        }

        var back = await alerter.AlertStartupAsync(OutageMessageKind.Recovered, null, CancellationToken.None);
        Assert.Equal(DatabaseState.Up, back.State);
        Assert.Equal(2, h.Requests.Count);
        Assert.Contains("Database reachable again", h.Requests[^1].Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Startup_alert_does_nothing_when_database_alerts_are_disabled_and_counts_failed_deliveries()
    {
        var h = new NotificationSenderTests.RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.BadGateway));
        var channel = new DatabaseAlertChannel { Kind = "Telegram", SecretRef = "Notifications:Telegram:Ops", Target = "-100123" };
        var off = await Alerter(h, new DatabaseAlertOptions { Enabled = false, Channels = [channel] })
            .AlertStartupAsync(OutageMessageKind.Down, "timeout", CancellationToken.None);
        Assert.Equal((0, 0), (off.Sent, off.Failed));
        Assert.Empty(h.Requests);

        var failed = await Alerter(h, new DatabaseAlertOptions { Channels = [channel] }).AlertStartupAsync(OutageMessageKind.Down, "timeout", CancellationToken.None);
        Assert.Equal((0, 1), (failed.Sent, failed.Failed));
    }

    private static MySqlConnector.MySqlException MySqlError(MySqlConnector.MySqlErrorCode code) =>
        (MySqlConnector.MySqlException)Activator.CreateInstance(typeof(MySqlConnector.MySqlException),
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic, null, [code, "Server=db;Password=hunter2"], null)!;

    [Fact]
    public void Unreachable_category_names_connection_failures_only()
    {
        Assert.Equal("mysql_unabletoconnecttohost", DatabaseOutageAlerter.UnreachableCategory(MySqlError(MySqlConnector.MySqlErrorCode.UnableToConnectToHost)));
        Assert.Equal("mysql_accessdenied", DatabaseOutageAlerter.UnreachableCategory(MySqlError(MySqlConnector.MySqlErrorCode.AccessDenied)));
        Assert.Equal("mysql_connectioncounterror", DatabaseOutageAlerter.UnreachableCategory(MySqlError(MySqlConnector.MySqlErrorCode.ConnectionCountError)));
        Assert.Equal("socket", DatabaseOutageAlerter.UnreachableCategory(new InvalidOperationException("wrapped", new System.Net.Sockets.SocketException())));
        Assert.Equal("timeout", DatabaseOutageAlerter.UnreachableCategory(new AggregateException(new ArgumentException("x"), new TimeoutException())));

        // The database answered: a failing statement or an ungranted lock is not an outage.
        Assert.Null(DatabaseOutageAlerter.UnreachableCategory(MySqlError(MySqlConnector.MySqlErrorCode.ParseError)));
        Assert.Null(DatabaseOutageAlerter.UnreachableCategory(MySqlError(MySqlConnector.MySqlErrorCode.LockDeadlock)));
        Assert.Null(DatabaseOutageAlerter.UnreachableCategory(new InvalidOperationException("Could not take the migration lock within 300 s.")));
        Assert.Null(DatabaseOutageAlerter.UnreachableCategory(null));
    }
}

public sealed class StartupAlertStampTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), "ipahub-stamp-test-" + Guid.NewGuid().ToString("N") + ".stamp");
    private static readonly DateTimeOffset T0 = new(2026, 12, 17, 9, 0, 0, TimeSpan.Zero);

    public void Dispose() => StartupAlertStamp.Clear(_path);

    [Fact]
    public void A_restart_loop_alerts_once_per_window()
    {
        var window = TimeSpan.FromHours(6);
        Assert.Null(StartupAlertStamp.Read(_path));
        Assert.True(StartupAlertStamp.DownAlertDue(_path, T0, window));

        StartupAlertStamp.Write(_path, T0);
        Assert.Equal(T0, StartupAlertStamp.Read(_path));
        Assert.False(StartupAlertStamp.DownAlertDue(_path, T0.AddMinutes(1), window));
        Assert.False(StartupAlertStamp.DownAlertDue(_path, T0.AddHours(5.9), window));
        Assert.True(StartupAlertStamp.DownAlertDue(_path, T0.AddHours(6), window));
        Assert.True(StartupAlertStamp.DownAlertDue(_path, T0.AddHours(-1), window)); // clock went back: alert rather than stay silent

        StartupAlertStamp.Clear(_path);
        Assert.Null(StartupAlertStamp.Read(_path));
        StartupAlertStamp.Clear(_path); // idempotent
    }

    [Fact]
    public void A_corrupt_stamp_counts_as_none()
    {
        File.WriteAllText(_path, "not a time");
        Assert.Null(StartupAlertStamp.Read(_path));
        Assert.True(StartupAlertStamp.DownAlertDue(_path, T0, TimeSpan.FromHours(6)));
    }
}
