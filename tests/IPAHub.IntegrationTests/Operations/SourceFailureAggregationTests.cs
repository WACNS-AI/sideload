using System.Text.Json;
using Dapper;
using IPAHub.Domain;
using IPAHub.Infrastructure.Operations;
using IPAHub.IntegrationTests.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace IPAHub.IntegrationTests.Operations;

/// <summary>
/// Regression: one incident and one notification per failing source, so a shared outage (DNS, egress) sent one message per
/// source and channel when it began and again when it ended. Health is evaluated over the whole database, so this class
/// has its own (class fixture) and one test.
/// </summary>
public sealed class SourceFailureAggregationTests(MySqlFixture db) : IClassFixture<MySqlFixture>
{
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 18, 9, 0, 0, TimeSpan.Zero));

    private HealthMonitor Monitor() => new(db.Db, new FakeDisk(40), new IncidentStore(db.Db, NullLogger<IncidentStore>.Instance),
        new FakeEnvironment("Testing"), Options.Create(new HealthOptions { OpenAfterEvaluations = 1, ResolveAfterEvaluations = 1 }), _clock,
        NullLogger<HealthMonitor>.Instance, Options.Create(new SourceFailureAggregationOptions { MaxSeparateIncidents = 3, WindowHours = 30 }));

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

    private async Task<long> FailingAsync(TimeSpan lastFetchAgo)
    {
        var now = _clock.GetUtcNow();
        var id = await OpsTestData.SourceAsync(db.Db, now, status: SourceStatus.Offline, failures: 7);
        await Exec("UPDATE Sources SET LastFetchAt = @at WHERE Id = @id", new { id, at = (now - lastFetchAgo).UtcDateTime });
        return id;
    }

    private async Task<string[]> OpenKeysAsync()
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        return (await c.QueryAsync<string>("SELECT DedupKey FROM Incidents WHERE Kind = 'source_failing' AND State = 'Open' ORDER BY DedupKey"))
            .ToArray();
    }

    private static string Key(long id) => $"source_failing:{id}";

    [MySqlFact]
    public async Task Many_sources_failing_at_once_become_one_incident_and_fan_out_is_bounded()
    {
        await Exec("""
            INSERT INTO NotificationChannels (Kind, Name, SecretRef, Target, IsEnabled, CreatedAt) VALUES ('Telegram', 'ops', 'Notifications:Telegram:Ops', '-1', 1, @now);
            INSERT INTO Subscriptions (ChannelId, EventType, FilterJson, IsEnabled, CreatedAt) VALUES (LAST_INSERT_ID(), '*', NULL, 1, @now)
            """, new { now = _clock.GetUtcNow().UtcDateTime });
        async Task<int> Messages() => await Scalar<int>("SELECT COUNT(*) FROM NotificationOutbox WHERE DedupKey LIKE 'incident:%'");

        // Up to the limit: one incident per source, as before.
        var a = await FailingAsync(TimeSpan.FromHours(1));
        var b = await FailingAsync(TimeSpan.FromHours(2));
        await Monitor().RunAsync(CancellationToken.None);
        Assert.Equal(new[] { Key(a), Key(b) }.Order(StringComparer.Ordinal), await OpenKeysAsync());
        Assert.Equal(2, await Messages());

        // The network breaks: four more sources fail (6 > 3 within the window). One aggregate incident opens; the sources
        // already reported keep their incidents (no premature "resolved"); the new ones get none of their own.
        var more = new List<long>();
        for (var i = 0; i < 4; i++) more.Add(await FailingAsync(TimeSpan.FromMinutes(10 + i)));
        // A source failing for days and not fetched in the window is a separate problem: it keeps its own incident.
        var stale = await FailingAsync(TimeSpan.FromHours(50));
        var r1 = await Monitor().RunAsync(CancellationToken.None);
        Assert.Empty(r1.Resolved);
        Assert.Equal(new[] { Key(a), Key(b), Key(stale), HealthMonitor.ManySourcesFailingKey }.Order(StringComparer.Ordinal), await OpenKeysAsync());
        Assert.Equal(4, await Messages()); // the aggregate and the stale source, not one per failing source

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

        // The outage goes on and more sources fail: the same incident is refreshed, nothing new is sent.
        more.Add(await FailingAsync(TimeSpan.FromMinutes(5)));
        _clock.Advance(TimeSpan.FromMinutes(5));
        var r2 = await Monitor().RunAsync(CancellationToken.None);
        Assert.Empty(r2.Opened);
        Assert.Empty(r2.Resolved);
        Assert.Equal(4, await Messages());
        // Once open, every failing source without its own incident is counted (the stale one has its own).
        Assert.StartsWith("8 sources failing at once", (await QueryAggregateAsync()).Title, StringComparison.Ordinal);

        // Fetching stops (critical disk, stopped worker): LastFetchAt freezes and the window passes. The aggregate stays;
        // it does not resolve and fan out into one incident per source.
        _clock.Advance(TimeSpan.FromHours(31));
        var stopped = await Monitor().RunAsync(CancellationToken.None);
        Assert.Empty(stopped.Opened);
        Assert.Empty(stopped.Resolved);
        Assert.Equal(4, await Messages());
        Assert.Contains(HealthMonitor.ManySourcesFailingKey, await OpenKeysAsync());

        // The network is back: all but one recover. The aggregate resolves (one message), the remaining one is reported on
        // its own, and the recovered sources' own incidents resolve.
        var stillFailing = more[0];
        await Exec("UPDATE Sources SET ConsecutiveFailures = 0, Status = 'Active' WHERE Id IN @ids",
            new { ids = new[] { a, b }.Concat(more).Where(id => id != stillFailing).ToArray() });
        _clock.Advance(TimeSpan.FromMinutes(5));
        var r3 = await Monitor().RunAsync(CancellationToken.None);
        Assert.Equal(3, r3.Resolved.Count); // a, b and the aggregate
        Assert.Single(r3.Opened);
        Assert.Equal(new[] { Key(stale), Key(stillFailing) }.Order(StringComparer.Ordinal), await OpenKeysAsync());
    }

    private async Task<(string Title, string Severity, string Evidence)> QueryAggregateAsync()
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        return await c.QuerySingleAsync<(string, string, string)>(
            "SELECT Title, Severity, Evidence FROM Incidents WHERE DedupKey = @k AND State = 'Open'", new { k = HealthMonitor.ManySourcesFailingKey });
    }
}
