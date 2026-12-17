using System.Net;
using System.Text.Json;
using Dapper;
using IPAHub.Domain;
using IPAHub.Host.Operations;
using IPAHub.Infrastructure.Operations;
using IPAHub.Infrastructure.Persistence;
using IPAHub.IntegrationTests.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace IPAHub.IntegrationTests.Operations;

/// <summary>Health conditions are global (dead jobs, disk, backups), so this class has its own database.</summary>
public sealed class HealthAndNotificationTests(MySqlFixture db) : IClassFixture<MySqlFixture>, IDisposable
{
    private const string Token = "123456789:AAH-abcdefghijklmnopqrstuvwxyz0123456";
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 17, 9, 0, 0, TimeSpan.Zero));
    private readonly FakeDisk _disk = new(40);
    private readonly ServiceProvider _metricsServices = new ServiceCollection().AddMetrics().BuildServiceProvider();

    public void Dispose() => _metricsServices.Dispose();

    private OperationsMetrics Metrics() => new(_metricsServices.GetRequiredService<System.Diagnostics.Metrics.IMeterFactory>());

    private HealthMonitor Monitor(string environment = "Testing") => new(db.Db, _disk, new IncidentStore(db.Db, NullLogger<IncidentStore>.Instance),
        new FakeEnvironment(environment), Options.Create(new HealthOptions { OpenAfterEvaluations = 1, ResolveAfterEvaluations = 1 }), _clock,
        NullLogger<HealthMonitor>.Instance);

    private async Task<T> Scalar<T>(string sql, object? p = null)
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        return (await c.ExecuteScalarAsync<T>(sql, p))!;
    }

    private async Task Exec(string sql, object? p = null)
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        await c.ExecuteAsync(sql, p);
    }

    private async Task<long> ChannelAsync(string kind, string secretRef, string? target, bool enabled, params (string Event, string? Filter)[] subs)
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        var id = await c.ExecuteScalarAsync<long>("""
            INSERT INTO NotificationChannels (Kind, Name, SecretRef, Target, IsEnabled, CreatedAt) VALUES (@kind, @kind, @secretRef, @target, @enabled, @now);
            SELECT LAST_INSERT_ID();
            """, new { kind, secretRef, target, enabled, now = _clock.GetUtcNow().UtcDateTime });
        foreach (var (ev, filter) in subs)
            await c.ExecuteAsync("""
                INSERT INTO Subscriptions (ChannelId, EventType, FilterJson, IsEnabled, CreatedAt) VALUES (@id, @ev, @filter, 1, @now)
                """, new { id, ev, filter, now = _clock.GetUtcNow().UtcDateTime });
        return id;
    }

    /// <summary>All incident scenarios run in one test because health is evaluated over the whole database.</summary>
    [MySqlFact]
    public async Task Incidents_open_dedupe_escalate_and_auto_resolve_with_notifications()
    {
        var subscribed = await ChannelAsync("Telegram", "Notifications:Telegram:Main", "-100", true, (NotificationEvents.IncidentOpened, null));
        var everything = await ChannelAsync("Discord", "Notifications:Discord:Ops", null, true, (NotificationEvents.AnyIncident, null));
        var majorOnly = await ChannelAsync("Discord", "Notifications:Discord:Major", null, true, ("*", "{\"minSeverity\":\"Major\"}"));
        var disabled = await ChannelAsync("Telegram", "Notifications:Telegram:Off", "-1", false, (NotificationEvents.IncidentOpened, null));

        // Nothing wrong yet (Testing environment: an empty backup table is not an incident).
        var quiet = await Monitor().RunAsync(CancellationToken.None);
        Assert.Empty(quiet.Opened);

        // 1. A source with 6 consecutive failures.
        var failing = await OpsTestData.SourceAsync(db.Db, _clock.GetUtcNow(), status: SourceStatus.Offline, failures: 6);
        var r1 = await Monitor().RunAsync(CancellationToken.None);
        var incidentId = Assert.Single(r1.Opened);
        Assert.Equal(1, await Scalar<int>("SELECT COUNT(*) FROM Incidents WHERE DedupKey = @k AND State = 'Open'", new { k = $"source_failing:{failing}" }));
        List<(long ChannelId, string Title, string Body)> outbox;
        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
            outbox = (await c.QueryAsync<(long ChannelId, string Title, string Body)>(
                "SELECT ChannelId, Title, Body FROM NotificationOutbox WHERE DedupKey LIKE 'incident:%' ORDER BY ChannelId")).ToList();
        Assert.Equal([subscribed, everything], outbox.Select(o => o.ChannelId).ToArray()); // not the Major-only or disabled channel
        Assert.DoesNotContain("Test source", outbox[0].Body, StringComparison.Ordinal); // names stay private
        Assert.Contains($"Source #{failing}", outbox[0].Title, StringComparison.Ordinal);

        // 2. Still failing: same incident, refreshed, no new notification.
        _clock.Advance(TimeSpan.FromMinutes(5));
        var r2 = await Monitor().RunAsync(CancellationToken.None);
        Assert.Empty(r2.Opened);
        Assert.Equal(_clock.GetUtcNow().UtcDateTime, await Scalar<DateTime>("SELECT LastSeenAt FROM Incidents WHERE Id = @incidentId", new { incidentId }));
        Assert.Equal(2, await Scalar<int>("SELECT COUNT(*) FROM NotificationOutbox WHERE DedupKey LIKE 'incident:%'"));

        // 3. Disk pressure: Major, then escalation to Critical, then cleared. An unmeasurable disk resolves nothing.
        _disk.UsedPercent = 90;
        var r3 = await Monitor().RunAsync(CancellationToken.None);
        var diskId = Assert.Single(r3.Opened);
        Assert.Equal("Major", await Scalar<string>("SELECT Severity FROM Incidents WHERE Id = @diskId", new { diskId }));
        Assert.Equal(1, await Scalar<int>("SELECT COUNT(*) FROM NotificationOutbox WHERE ChannelId = @majorOnly", new { majorOnly }));

        _disk.UsedPercent = 97;
        var r4 = await Monitor().RunAsync(CancellationToken.None);
        Assert.Equal(diskId, Assert.Single(r4.Escalated));
        Assert.Equal("Critical", await Scalar<string>("SELECT Severity FROM Incidents WHERE Id = @diskId", new { diskId }));

        _disk.UsedPercent = null;
        Assert.Empty((await Monitor().RunAsync(CancellationToken.None)).Resolved);

        _disk.UsedPercent = 50;
        Assert.Equal(diskId, Assert.Single((await Monitor().RunAsync(CancellationToken.None)).Resolved));

        // 4. The source recovers: auto-resolved, and channels subscribed to resolutions are told.
        await Exec("UPDATE Sources SET ConsecutiveFailures = 0, Status = 'Active' WHERE Id = @failing", new { failing });
        var r5 = await Monitor().RunAsync(CancellationToken.None);
        Assert.Equal(incidentId, Assert.Single(r5.Resolved));
        Assert.Equal("Resolved", await Scalar<string>("SELECT State FROM Incidents WHERE Id = @incidentId", new { incidentId }));
        Assert.Equal(1, await Scalar<int>(
            "SELECT COUNT(*) FROM NotificationOutbox WHERE ChannelId = @everything AND EventType = 'incident.resolved' AND DedupKey = @k",
            new { everything, k = $"incident:{incidentId}:resolved" }));
        Assert.Equal(0, await Scalar<int>("SELECT COUNT(*) FROM NotificationOutbox WHERE ChannelId = @disabled", new { disabled }));

        // 5. It fails again: a new incident (new id) notifies again.
        await Exec("UPDATE Sources SET ConsecutiveFailures = 7 WHERE Id = @failing", new { failing });
        var r6 = await Monitor().RunAsync(CancellationToken.None);
        Assert.NotEqual(incidentId, Assert.Single(r6.Opened));

        // 6. Dead jobs and a stale publication.
        await Exec("""
            INSERT INTO ScheduledJobs (JobType, IdempotencyKey, State, DueAt, CreatedAt, UpdatedAt) VALUES ('Publish', 'dead-1', 'Dead', @t, @t, @t)
            """, new { t = _clock.GetUtcNow().UtcDateTime });
        await Exec("UPDATE CatalogState SET DirtySince = @t WHERE Id = 1", new { t = _clock.GetUtcNow().UtcDateTime.AddHours(-3) });
        var r7 = await Monitor().RunAsync(CancellationToken.None);
        Assert.Equal(2, r7.Opened.Count);
        Assert.Equal(1, await Scalar<int>("SELECT COUNT(*) FROM Incidents WHERE Kind = 'dead_jobs' AND State = 'Open'"));
        Assert.Equal(1, await Scalar<int>("SELECT COUNT(*) FROM Incidents WHERE Kind = 'publication_stale' AND State = 'Open'"));

        // A publication happened 10 minutes ago: no longer stale.
        await Exec("""
            INSERT INTO Publications (CatalogRevision, State, Generation, CreatedAt, CompletedAt) VALUES (1, 'Current', @g, @t, @t)
            """, new { g = "g-" + Guid.NewGuid().ToString("N")[..8], t = _clock.GetUtcNow().UtcDateTime.AddMinutes(-10) });
        await Monitor().RunAsync(CancellationToken.None);
        Assert.Equal(0, await Scalar<int>("SELECT COUNT(*) FROM Incidents WHERE Kind = 'publication_stale' AND State = 'Open'"));

        // 7. Backups: an empty table is an incident in Production only; a recent success clears it.
        var prod = await Monitor("Production").RunAsync(CancellationToken.None);
        Assert.Single(prod.Opened);
        Assert.Equal("No successful backup recorded", await Scalar<string>("SELECT Title FROM Incidents WHERE Kind = 'backup_stale' AND State = 'Open'"));
        await Exec("""
            INSERT INTO BackupHistory (StartedAt, FinishedAt, State) VALUES (@t, @t, 'Succeeded')
            """, new { t = _clock.GetUtcNow().UtcDateTime.AddHours(-40) });
        await Monitor("Production").RunAsync(CancellationToken.None);
        Assert.StartsWith("Last successful backup is 40", await Scalar<string>("SELECT Title FROM Incidents WHERE Kind = 'backup_stale' AND State = 'Open'"),
            StringComparison.Ordinal);
        await Exec("INSERT INTO BackupHistory (StartedAt, FinishedAt, State) VALUES (@t, @t, 'Succeeded')", new { t = _clock.GetUtcNow().UtcDateTime.AddHours(-1) });
        await Monitor("Production").RunAsync(CancellationToken.None);
        Assert.Equal(0, await Scalar<int>("SELECT COUNT(*) FROM Incidents WHERE Kind = 'backup_stale' AND State = 'Open'"));

        // At most one open incident per key, always.
        Assert.Equal(0, await Scalar<int>("SELECT COUNT(*) FROM (SELECT DedupKey FROM Incidents WHERE State = 'Open' GROUP BY DedupKey HAVING COUNT(*) > 1) d"));
    }

    private sealed class HandlerRecorder(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<(Uri Uri, string Body)> Requests { get; } = [];
        public Func<HttpRequestMessage, HttpResponseMessage> Respond { get; set; } = respond;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request.RequestUri!, await request.Content!.ReadAsStringAsync(cancellationToken)));
            return Respond(request);
        }
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private NotificationDispatcher Dispatcher(HandlerRecorder handler, Dictionary<string, string?> secrets) => new(db.Db,
        new NotificationSender(new Factory(handler), new ConfigurationBuilder().AddInMemoryCollection(secrets).Build(),
            Options.Create(new NotificationOptions())),
        Metrics(), Options.Create(new NotificationOptions()), _clock, NullLogger<NotificationDispatcher>.Instance);

    private async Task<long> OutboxAsync(long channelId, string body)
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        return await c.ExecuteScalarAsync<long>("""
            INSERT INTO NotificationOutbox (ChannelId, DedupKey, EventType, Title, Body, State, Attempts, NextAttemptAt, CreatedAt)
            VALUES (@channelId, @k, 'incident.opened', 'T', @body, 'Pending', 0, @t, @t);
            SELECT LAST_INSERT_ID();
            """, new { channelId, k = Guid.NewGuid().ToString("N"), body, t = _clock.GetUtcNow().UtcDateTime });
    }

    private sealed class OutboxRow
    {
        public string State { get; set; } = "";
        public int Attempts { get; set; }
        public string? LastError { get; set; }
        public DateTime NextAttemptAt { get; set; }
        public DateTime? SentAt { get; set; }
    }

    private async Task<OutboxRow> OutboxRowAsync(long id)
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        return await c.QuerySingleAsync<OutboxRow>("SELECT State, Attempts, LastError, NextAttemptAt, SentAt FROM NotificationOutbox WHERE Id = @id", new { id });
    }

    [MySqlFact]
    public async Task Outbox_delivery_sends_retries_with_backoff_and_gives_up()
    {
        _clock.Advance(TimeSpan.FromDays(20));
        var secrets = new Dictionary<string, string?>
        {
            ["Notifications:Telegram:Delivery"] = Token,
            ["Notifications:Discord:Bad"] = "https://hooks.evil.example/api/webhooks/1/abcdefghijklmnopqrstuvwxyz",
        };
        var telegram = await ChannelAsync("Telegram", "Notifications:Telegram:Delivery", "-100777", true);
        var bad = await ChannelAsync("Discord", "Notifications:Discord:Bad", null, true);
        var ok = await OutboxAsync(telegram, "Disk 90% used, see https://cdn.example.com/x?sig=SECRET");
        var misconfigured = await OutboxAsync(bad, "x");

        var handler = new HandlerRecorder(_ => new HttpResponseMessage(HttpStatusCode.OK));
        var drained = await Dispatcher(handler, secrets).DrainAsync(CancellationToken.None);
        Assert.Equal(1, drained.Sent);

        var (uri, body) = Assert.Single(handler.Requests); // nothing was sent to the non-allowlisted host
        Assert.Equal("api.telegram.org", uri.Host);
        using (var doc = JsonDocument.Parse(body))
        {
            Assert.Equal("-100777", doc.RootElement.GetProperty("chat_id").GetString());
            Assert.DoesNotContain("SECRET", doc.RootElement.GetProperty("text").GetString(), StringComparison.Ordinal);
        }

        var sent = await OutboxRowAsync(ok);
        Assert.Equal("Sent", sent.State);
        Assert.Equal(_clock.GetUtcNow().UtcDateTime, sent.SentAt);
        var mis = await OutboxRowAsync(misconfigured);
        Assert.Equal("Pending", mis.State);
        Assert.Equal("secret_invalid", mis.LastError);
        Assert.Equal(_clock.GetUtcNow().UtcDateTime.AddMinutes(1), mis.NextAttemptAt);

        // Provider errors back off exponentially and stop after 8 attempts; errors never contain the token.
        var flaky = await OutboxAsync(telegram, "flaky");
        handler.Respond = _ => new HttpResponseMessage(HttpStatusCode.InternalServerError);
        var expectedDelay = TimeSpan.FromMinutes(1);
        for (var attempt = 1; attempt <= 8; attempt++)
        {
            await Dispatcher(handler, secrets).DrainAsync(CancellationToken.None);
            var row = await OutboxRowAsync(flaky);
            Assert.Equal(attempt, row.Attempts);
            Assert.Equal("http_500", row.LastError);
            if (attempt < 8)
            {
                Assert.Equal("Pending", row.State);
                Assert.Equal(_clock.GetUtcNow().UtcDateTime + expectedDelay, row.NextAttemptAt);
                _clock.Advance(expectedDelay);
                expectedDelay *= 2;
            }
            else
            {
                Assert.Equal("Failed", row.State);
            }
        }

        var before = handler.Requests.Count;
        _clock.Advance(TimeSpan.FromDays(1));
        await Dispatcher(handler, secrets).DrainAsync(CancellationToken.None);
        Assert.DoesNotContain(handler.Requests.Skip(before), r => r.Body.Contains("flaky", StringComparison.Ordinal));
        Assert.DoesNotContain(Token, (await OutboxRowAsync(flaky)).LastError!, StringComparison.Ordinal);
    }

    [MySqlFact]
    public async Task Health_task_samples_metrics_and_enqueues_delivery_while_messages_are_due()
    {
        _clock.Advance(TimeSpan.FromDays(40));
        var queue = new JobQueue(db.Db);
        var store = new OperationsStore(db.Db, new ConfigurationBuilder().Build());
        var metrics = Metrics();
        var handler = new HandlerRecorder(_ => new HttpResponseMessage(HttpStatusCode.OK));
        using var sampler = new MetricsSampler(db.Db, metrics, _disk);
        var task = new HealthMonitorTask(Monitor(), sampler, Dispatcher(handler, new Dictionary<string, string?>()), queue, store, Options.Create(new HealthOptions()),
            _clock, NullLogger<HealthMonitorTask>.Instance);

        var channel = await ChannelAsync("Telegram", "Notifications:Telegram:None", "-1", true);
        await OutboxAsync(channel, "due");
        await task.TickAsync(_clock.GetUtcNow(), CancellationToken.None);

        var job = (await store.FindJobsAsync([OperationsKeys.NotificationDrain], CancellationToken.None))[OperationsKeys.NotificationDrain];
        Assert.Equal(JobState.Pending, job.State);
        Assert.NotNull(metrics.Snapshot);
        Assert.Equal(40, metrics.Snapshot.DiskUsedPercent);
        Assert.True(metrics.Snapshot.OpenIncidents >= 0);

        // Throttled: a second tick within the interval does nothing (and does not fail).
        await task.TickAsync(_clock.GetUtcNow().AddSeconds(5), CancellationToken.None);
    }
}
