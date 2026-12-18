using System.Text.Json;
using Dapper;
using IPAHub.Domain;
using IPAHub.Infrastructure.Operations;
using IPAHub.Infrastructure.Persistence;
using IPAHub.IntegrationTests.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace IPAHub.IntegrationTests.Operations;

/// <summary>Failing sources as ingestion leaves them: the last success, then failed fetches (history rows), the last one
/// <c>lastFetchAgo</c> ago (a source broken for weeks is still retried about daily, so its LastFetchAt is recent).</summary>
internal sealed class FailingSources(Db db, FakeTimeProvider clock)
{
    public async Task<long> AddAsync(TimeSpan failingFor, TimeSpan lastFetchAgo, bool history = true)
    {
        var now = clock.GetUtcNow();
        var firstFailure = now - failingFor;
        var lastSuccess = firstFailure - TimeSpan.FromMinutes(30);
        var id = await OpsTestData.SourceAsync(db, now, status: SourceStatus.Offline, failures: 7, lastSuccess: lastSuccess);
        await using var c = await db.OpenAsync(CancellationToken.None);
        await c.ExecuteAsync("UPDATE Sources SET LastFetchAt = @at WHERE Id = @id", new { id, at = (now - lastFetchAgo).UtcDateTime });
        if (!history) return id; // pruned by retention, or never recorded
        await c.ExecuteAsync("""
            INSERT INTO SourceFetchHistory (SourceId, StartedAt, DurationMs, Result) VALUES
              (@id, @lastSuccess, 10, 'Changed'), (@id, @firstFailure, 10, 'TransientFailure'), (@id, @lastFetch, 10, 'TransientFailure')
            """, new { id, lastSuccess = lastSuccess.UtcDateTime, firstFailure = firstFailure.UtcDateTime, lastFetch = (now - lastFetchAgo).UtcDateTime });
        return id;
    }
}

/// <summary>
/// Regression: one incident and one notification per failing source, so a shared outage (DNS, egress) sent one message per
/// source and channel when it began and again when it ended. Health is evaluated over the whole database, so this class
/// has its own (class fixture) and one test.
/// </summary>
public sealed class SourceFailureAggregationTests(MySqlFixture db) : IClassFixture<MySqlFixture>
{
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 18, 9, 0, 0, TimeSpan.Zero));

    internal static HealthMonitor Monitor(MySqlFixture db, FakeTimeProvider clock) => new(db.Db, new FakeDisk(40),
        new IncidentStore(db.Db, NullLogger<IncidentStore>.Instance), new FakeEnvironment("Testing"),
        Options.Create(new HealthOptions { OpenAfterEvaluations = 1, ResolveAfterEvaluations = 1 }), clock, NullLogger<HealthMonitor>.Instance,
        Options.Create(new SourceFailureAggregationOptions { MaxSeparateIncidents = 3, WindowHours = 12 }));

    private HealthMonitor Monitor() => Monitor(db, _clock);

    internal static async Task SubscribeAsync(MySqlFixture db, DateTimeOffset now)
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        await c.ExecuteAsync("""
            INSERT INTO NotificationChannels (Kind, Name, SecretRef, Target, IsEnabled, CreatedAt) VALUES ('Telegram', 'ops', 'Notifications:Telegram:Ops', '-1', 1, @now);
            INSERT INTO Subscriptions (ChannelId, EventType, FilterJson, IsEnabled, CreatedAt) VALUES (LAST_INSERT_ID(), '*', NULL, 1, @now)
            """, new { now = now.UtcDateTime });
    }

    internal static async Task<int> MessagesAsync(MySqlFixture db)
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        return await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM NotificationOutbox WHERE DedupKey LIKE 'incident:%'");
    }

    internal static async Task<string[]> OpenKeysAsync(MySqlFixture db)
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        return (await c.QueryAsync<string>("SELECT DedupKey FROM Incidents WHERE Kind = 'source_failing' AND State = 'Open' ORDER BY DedupKey"))
            .ToArray();
    }

    internal static string Key(long id) => $"source_failing:{id}";

    internal static string[] Keys(params string[] keys) => keys.Order(StringComparer.Ordinal).ToArray();

    [MySqlFact]
    public async Task Many_sources_failing_at_once_become_one_incident_and_fan_out_is_bounded()
    {
        var sources = new FailingSources(db.Db, _clock);
        await SubscribeAsync(db, _clock.GetUtcNow());

        // Up to the limit: one incident per source, as before.
        var a = await sources.AddAsync(TimeSpan.FromHours(3), TimeSpan.FromMinutes(20));
        var b = await sources.AddAsync(TimeSpan.FromHours(4), TimeSpan.FromMinutes(30));
        await Monitor().RunAsync(CancellationToken.None);
        Assert.Equal(Keys(Key(a), Key(b)), await OpenKeysAsync(db));
        Assert.Equal(2, await MessagesAsync(db));

        // The network breaks: four more sources fail (6 > 3 started within the window). One aggregate incident opens; the
        // sources already reported keep their incidents (no premature "resolved"); the new ones get none of their own.
        var more = new List<long>();
        for (var i = 0; i < 4; i++) more.Add(await sources.AddAsync(TimeSpan.FromHours(2) + TimeSpan.FromMinutes(i), TimeSpan.FromMinutes(5)));
        // Sources failing for weeks are separate problems, although they were just retried (LastFetchAt is recent), and so
        // is one whose failure start is unknown (history pruned): they keep their own incidents.
        var longFailing = await sources.AddAsync(TimeSpan.FromDays(21), TimeSpan.FromMinutes(1));
        var unknownStart = await sources.AddAsync(TimeSpan.FromHours(1), TimeSpan.FromMinutes(1), history: false);
        var r1 = await Monitor().RunAsync(CancellationToken.None);
        Assert.Empty(r1.Resolved);
        Assert.Equal(Keys(Key(a), Key(b), Key(longFailing), Key(unknownStart), HealthMonitor.ManySourcesFailingKey), await OpenKeysAsync(db));
        Assert.Equal(5, await MessagesAsync(db)); // the aggregate and the two separate problems, not one per failing source

        var (title, severity, evidence) = await QueryAggregateAsync();
        Assert.Equal("Major", severity);
        Assert.StartsWith("6 sources failing at once", title, StringComparison.Ordinal);
        Assert.DoesNotContain("Test source", title, StringComparison.Ordinal); // names stay out of incident text
        using (var doc = JsonDocument.Parse(evidence))
        {
            Assert.Equal(6, doc.RootElement.GetProperty("failingSources").GetInt32());
            var ids = doc.RootElement.GetProperty("sourceIds").EnumerateArray().Select(e => e.GetInt64()).ToHashSet();
            Assert.Equal(new[] { a, b }.Concat(more).ToHashSet(), ids);
            Assert.Equal(2, doc.RootElement.GetProperty("separateIncidents").GetInt32());
        }

        // The outage goes on and another source of the same outage fails: the same incident is refreshed, nothing is sent.
        more.Add(await sources.AddAsync(TimeSpan.FromMinutes(90), TimeSpan.FromMinutes(1)));
        _clock.Advance(TimeSpan.FromMinutes(5));
        var r2 = await Monitor().RunAsync(CancellationToken.None);
        Assert.Empty(r2.Opened);
        Assert.Empty(r2.Resolved);
        Assert.Equal(5, await MessagesAsync(db));
        Assert.StartsWith("7 sources failing at once", (await QueryAggregateAsync()).Title, StringComparison.Ordinal);

        // Fetching stops (critical disk, stopped worker) and the window passes. The aggregate is anchored to when it opened:
        // it stays, it does not resolve and fan out into one incident per source.
        _clock.Advance(TimeSpan.FromHours(31));
        var stopped = await Monitor().RunAsync(CancellationToken.None);
        Assert.Empty(stopped.Opened);
        Assert.Empty(stopped.Resolved);
        Assert.Equal(5, await MessagesAsync(db));
        Assert.Contains(HealthMonitor.ManySourcesFailingKey, await OpenKeysAsync(db));

        // A source that starts failing long after the aggregate opened is a new problem: it is reported (and notified) on
        // its own, not folded silently into the open aggregate.
        var later = await sources.AddAsync(TimeSpan.FromHours(2), TimeSpan.FromMinutes(1));
        var r3 = await Monitor().RunAsync(CancellationToken.None);
        Assert.Single(r3.Opened);
        Assert.Contains(Key(later), await OpenKeysAsync(db));
        Assert.Equal(6, await MessagesAsync(db));
        Assert.StartsWith("7 sources failing at once", (await QueryAggregateAsync()).Title, StringComparison.Ordinal);

        // The network is back: all but one of the outage's sources recover. The aggregate resolves (one message), the
        // remaining one is reported on its own, and the recovered sources' own incidents resolve.
        var stillFailing = more[0];
        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
            await c.ExecuteAsync("UPDATE Sources SET ConsecutiveFailures = 0, Status = 'Active' WHERE Id IN @ids",
                new { ids = new[] { a, b }.Concat(more).Where(id => id != stillFailing).ToArray() });
        _clock.Advance(TimeSpan.FromMinutes(5));
        var r4 = await Monitor().RunAsync(CancellationToken.None);
        Assert.Equal(3, r4.Resolved.Count); // a, b and the aggregate
        Assert.Single(r4.Opened);
        Assert.Equal(Keys(Key(longFailing), Key(unknownStart), Key(later), Key(stillFailing)), await OpenKeysAsync(db));
    }

    private async Task<(string Title, string Severity, string Evidence)> QueryAggregateAsync()
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        return await c.QuerySingleAsync<(string, string, string)>(
            "SELECT Title, Severity, Evidence FROM Incidents WHERE DedupKey = @k AND State = 'Open'", new { k = HealthMonitor.ManySourcesFailingKey });
    }
}

/// <summary>
/// Regression: the window used LastFetchAt, which every retry refreshes, so sources broken for weeks for unrelated reasons
/// (each still retried about daily) opened "N sources failing at once", and while that stayed open every later outage was
/// folded into it without a notification. Its own database (class fixture), like the test above.
/// </summary>
public sealed class LongFailingSourcesAggregationTests(MySqlFixture db) : IClassFixture<MySqlFixture>
{
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 18, 9, 0, 0, TimeSpan.Zero));

    [MySqlFact]
    public async Task Sources_failing_for_weeks_and_still_retried_do_not_open_the_aggregate_and_a_new_failure_is_notified()
    {
        var sources = new FailingSources(db.Db, _clock);
        await SourceFailureAggregationTests.SubscribeAsync(db, _clock.GetUtcNow());

        // Limit 3: four sources broken for weeks, each retried within the last day.
        var old = new List<long>();
        for (var i = 0; i < 4; i++) old.Add(await sources.AddAsync(TimeSpan.FromDays(14 + i), TimeSpan.FromHours(2 + i)));
        await SourceFailureAggregationTests.Monitor(db, _clock).RunAsync(CancellationToken.None);
        Assert.Equal(SourceFailureAggregationTests.Keys(old.Select(SourceFailureAggregationTests.Key).ToArray()),
            await SourceFailureAggregationTests.OpenKeysAsync(db));
        Assert.Equal(4, await SourceFailureAggregationTests.MessagesAsync(db));

        // Retried again a day later: still no aggregate, nothing new sent.
        _clock.Advance(TimeSpan.FromDays(1));
        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
            await c.ExecuteAsync("UPDATE Sources SET LastFetchAt = @now WHERE Id IN @old", new { now = _clock.GetUtcNow().UtcDateTime, old });
        var again = await SourceFailureAggregationTests.Monitor(db, _clock).RunAsync(CancellationToken.None);
        Assert.Empty(again.Opened);
        Assert.Empty(again.Resolved);

        // A new outage of one more source: its own incident and a notification.
        var fresh = await sources.AddAsync(TimeSpan.FromHours(3), TimeSpan.FromMinutes(5));
        var r = await SourceFailureAggregationTests.Monitor(db, _clock).RunAsync(CancellationToken.None);
        Assert.Single(r.Opened);
        Assert.Contains(SourceFailureAggregationTests.Key(fresh), await SourceFailureAggregationTests.OpenKeysAsync(db));
        Assert.DoesNotContain(HealthMonitor.ManySourcesFailingKey, await SourceFailureAggregationTests.OpenKeysAsync(db));
        Assert.Equal(5, await SourceFailureAggregationTests.MessagesAsync(db));
    }
}
