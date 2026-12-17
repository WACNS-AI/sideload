using Dapper;
using IPAHub.Application.Ports;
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

public sealed class DownloadCheckTests(MySqlFixture db) : IClassFixture<MySqlFixture>, IDisposable
{
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 12, 10, 0, 0, TimeSpan.Zero));
    private readonly FakeFetcher _fetcher = new();
    private readonly ServiceProvider _metricsServices = new ServiceCollection().AddMetrics().BuildServiceProvider();

    public void Dispose() => _metricsServices.Dispose();

    private DownloadCheckService Service() => new(db.Db, _fetcher, new CatalogReader(db.Db, Options.Create(new CatalogOptions())),
        new OperationsMetrics(_metricsServices.GetRequiredService<System.Diagnostics.Metrics.IMeterFactory>()),
        Options.Create(new DownloadCheckOptions()), _clock, NullLogger<DownloadCheckService>.Instance);

    private sealed class LinkRow
    {
        public string State { get; set; } = "";
        public int ConsecutiveFailures { get; set; }
        public DateTime? LastCheckedAt { get; set; }
        public DateTime? NextCheckAt { get; set; }
    }

    private async Task<LinkRow> LinkAsync(long id)
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        return await c.QuerySingleAsync<LinkRow>("SELECT State, ConsecutiveFailures, LastCheckedAt, NextCheckAt FROM DownloadLinks WHERE Id = @id", new { id });
    }

    private static LinkProbeResult Probe(LinkState s, int? status, string? error = null) =>
        new(s, status, "HEAD", null, TimeSpan.FromMilliseconds(40), error);

    [MySqlFact]
    public async Task Checks_update_states_record_history_and_mark_dirty_when_publishability_changes()
    {
        var now = _clock.GetUtcNow();
        var src = await OpsTestData.SourceAsync(db.Db, now);
        var ver = await OpsTestData.ListingAsync(db.Db, src, now);
        var ok = await OpsTestData.LinkAsync(db.Db, ver, src, now, LinkState.Unknown, url: "https://dl.example.com/ok-" + Guid.NewGuid().ToString("N") + ".ipa");
        var expired = await OpsTestData.LinkAsync(db.Db, ver, src, now, LinkState.Available, url: "https://dl.example.com/exp-" + Guid.NewGuid().ToString("N") + ".ipa?sig=x");
        var unknown = await OpsTestData.LinkAsync(db.Db, ver, src, now, LinkState.Available, url: "https://dl.example.com/slow-" + Guid.NewGuid().ToString("N") + ".ipa");
        var gone = await OpsTestData.LinkAsync(db.Db, ver, src, now, LinkState.Available, url: "https://dl.example.com/gone-" + Guid.NewGuid().ToString("N") + ".ipa");
        _fetcher.Probe = url => url switch
        {
            _ when url.Contains("/ok-", StringComparison.Ordinal) => Probe(LinkState.Available, 200),
            _ when url.Contains("/exp-", StringComparison.Ordinal) => Probe(LinkState.Expired, 403),
            _ when url.Contains("/slow-", StringComparison.Ordinal) => Probe(LinkState.Unknown, null, "timeout"),
            _ => Probe(LinkState.Unavailable, 404),
        };

        var revision = await OpsTestData.RevisionAsync(db.Db);
        var result = await Service().RunBatchAsync([ok, expired, unknown, gone], 600, CancellationToken.None);
        Assert.Equal(4, result.Checked);
        Assert.True(result.CatalogMarkedDirty); // Available → Expired leaves exports
        Assert.True(await OpsTestData.RevisionAsync(db.Db) > revision);

        var okRow = await LinkAsync(ok);
        Assert.Equal("Available", okRow.State);
        Assert.Equal(0, okRow.ConsecutiveFailures);
        Assert.Equal(now.UtcDateTime, okRow.LastCheckedAt);
        Assert.InRange(okRow.NextCheckAt!.Value - now.UtcDateTime, TimeSpan.FromHours(23), TimeSpan.FromHours(25));

        var expRow = await LinkAsync(expired);
        Assert.Equal("Expired", expRow.State);
        Assert.Equal(1, expRow.ConsecutiveFailures);
        Assert.InRange(expRow.NextCheckAt!.Value - now.UtcDateTime, TimeSpan.FromHours(5.3), TimeSpan.FromHours(6.7));

        // Could not tell: recorded as an Unknown check retried within about an hour; neutral, so neither "dead", nor a
        // failure, nor a change of the known state.
        var unknownRow = await LinkAsync(unknown);
        Assert.Equal("Available", unknownRow.State);
        Assert.Equal(0, unknownRow.ConsecutiveFailures);
        Assert.InRange(unknownRow.NextCheckAt!.Value - now.UtcDateTime, TimeSpan.FromMinutes(54), TimeSpan.FromMinutes(66));
        Assert.Equal("Unavailable", (await LinkAsync(gone)).State);

        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
        {
            var checks = (await c.QueryAsync<(long DownloadId, string Result, int? HttpStatus, string Method)>(
                "SELECT DownloadId, Result, HttpStatus, Method FROM DownloadChecks WHERE DownloadId IN @ids", new { ids = new[] { ok, expired, unknown, gone } }))
                .ToDictionary(r => r.DownloadId);
            Assert.Equal(4, checks.Count);
            Assert.Equal(("Expired", 403), (checks[expired].Result, checks[expired].HttpStatus));
            Assert.Equal("HEAD", checks[ok].Method);
            Assert.Equal("Unknown", checks[unknown].Result);
        }

        // Re-running the same job (at-least-once) does not probe again: nothing is due.
        _fetcher.Probed.Clear();
        var again = await Service().RunBatchAsync([ok, expired, unknown, gone], 600, CancellationToken.None);
        Assert.Equal(0, again.Checked);
        Assert.Equal(4, again.SkippedNotDue);
        Assert.Empty(_fetcher.Probed);
    }

    [MySqlFact]
    public async Task Moves_within_the_publishable_set_do_not_mark_dirty_and_failures_back_off()
    {
        _clock.Advance(TimeSpan.FromDays(1));
        var now = _clock.GetUtcNow();
        var src = await OpsTestData.SourceAsync(db.Db, now);
        var ver = await OpsTestData.ListingAsync(db.Db, src, now);
        var link = await OpsTestData.LinkAsync(db.Db, ver, src, now, LinkState.Available);
        _fetcher.Probe = _ => Probe(LinkState.Unavailable, 404);

        var r1 = await Service().RunBatchAsync([link], 600, CancellationToken.None);
        Assert.False(r1.CatalogMarkedDirty);
        var first = (await LinkAsync(link)).NextCheckAt!.Value - now.UtcDateTime;

        _clock.Advance(first);
        await Service().RunBatchAsync([link], 600, CancellationToken.None);
        var row = await LinkAsync(link);
        Assert.Equal(2, row.ConsecutiveFailures);
        Assert.True(row.NextCheckAt!.Value - _clock.GetUtcNow().UtcDateTime > first); // backed off
    }

    /// <summary>Regression: Unknown probes (429, 5xx, timeouts, no free local fetch slot) counted as failures, pushing
    /// a link that is merely behind a busy host into the multi-day failure backoff.</summary>
    [MySqlFact]
    public async Task Unknown_probes_are_neutral_and_retried_soon_with_a_bounded_backoff()
    {
        _clock.Advance(TimeSpan.FromDays(5));
        var now = _clock.GetUtcNow();
        var src = await OpsTestData.SourceAsync(db.Db, now);
        var ver = await OpsTestData.ListingAsync(db.Db, src, now);
        var link = await OpsTestData.LinkAsync(db.Db, ver, src, now, LinkState.Unavailable);
        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
            await c.ExecuteAsync("UPDATE DownloadLinks SET ConsecutiveFailures = 2 WHERE Id = @link", new { link });

        var expected = new[] { 1.0, 2.0, 4.0 };
        foreach (var (hours, status) in expected.Zip(new int?[] { 503, 429, null }))
        {
            _fetcher.Probe = _ => Probe(LinkState.Unknown, status, status is null ? "timeout" : "http_" + status);
            var start = _clock.GetUtcNow();
            Assert.Equal(1, (await Service().RunBatchAsync([link], 600, CancellationToken.None)).Checked);
            var row = await LinkAsync(link);
            Assert.Equal("Unavailable", row.State);
            Assert.Equal(2, row.ConsecutiveFailures); // untouched
            var delay = row.NextCheckAt!.Value - start.UtcDateTime;
            Assert.InRange(delay.TotalHours, hours * 0.9 - 0.001, hours * 1.1 + 0.001);
            _clock.Advance(delay);
        }

        // A conclusive result ends the inconclusive run and counts normally again.
        _fetcher.Probe = _ => Probe(LinkState.Unavailable, 404);
        await Service().RunBatchAsync([link], 600, CancellationToken.None);
        Assert.Equal(3, (await LinkAsync(link)).ConsecutiveFailures);
    }

    [MySqlFact]
    public async Task Local_queue_timeout_is_not_a_check_and_retries_within_minutes()
    {
        _clock.Advance(TimeSpan.FromDays(6));
        var now = _clock.GetUtcNow();
        var src = await OpsTestData.SourceAsync(db.Db, now);
        var ver = await OpsTestData.ListingAsync(db.Db, src, now);
        var link = await OpsTestData.LinkAsync(db.Db, ver, src, now, LinkState.Available, lastCheckedAt: now.AddDays(-1));
        _fetcher.Probe = _ => new LinkProbeResult(LinkState.Unknown, null, "none", null, TimeSpan.Zero, FetchErrorCodes.LocalQueueTimeout);

        var used = await Service().ChecksInLastHourAsync(now, CancellationToken.None);
        var r = await Service().RunBatchAsync([link], 600, CancellationToken.None);
        Assert.Equal(0, r.StateChanges);
        var row = await LinkAsync(link);
        Assert.Equal("Available", row.State);
        Assert.Equal(0, row.ConsecutiveFailures);
        Assert.Equal(now.AddDays(-1).UtcDateTime, row.LastCheckedAt); // not a check
        Assert.InRange(row.NextCheckAt!.Value - now.UtcDateTime, TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(15));
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        Assert.Equal(0, await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM DownloadChecks WHERE DownloadId = @link", new { link }));
        Assert.Equal(used, await Service().ChecksInLastHourAsync(now, CancellationToken.None)); // no budget used
    }

    [MySqlFact]
    public async Task Hourly_budget_limits_probes()
    {
        _clock.Advance(TimeSpan.FromDays(3));
        var now = _clock.GetUtcNow();
        var src = await OpsTestData.SourceAsync(db.Db, now);
        var ver = await OpsTestData.ListingAsync(db.Db, src, now);
        var ids = new List<long>();
        for (var i = 0; i < 3; i++) ids.Add(await OpsTestData.LinkAsync(db.Db, ver, src, now));
        _fetcher.Probe = _ => Probe(LinkState.Available, 200);

        var used = await Service().ChecksInLastHourAsync(now, CancellationToken.None);
        var r = await Service().RunBatchAsync(ids, used + 2, CancellationToken.None);
        Assert.Equal(2, r.Checked);
        Assert.Equal(1, r.SkippedBudget);
    }

    [MySqlFact]
    public async Task Retired_links_are_neither_listed_as_due_nor_probed()
    {
        _clock.Advance(TimeSpan.FromDays(4));
        var now = _clock.GetUtcNow();
        var src = await OpsTestData.SourceAsync(db.Db, now);
        var ver = await OpsTestData.ListingAsync(db.Db, src, now);
        var live = await OpsTestData.LinkAsync(db.Db, ver, src, now, nextCheckAt: now.AddMinutes(-5), url: "https://dl.example.com/live-" + Guid.NewGuid().ToString("N") + ".ipa");
        var retired = await OpsTestData.LinkAsync(db.Db, ver, src, now, nextCheckAt: now.AddMinutes(-10), url: "https://dl.example.com/retired-" + Guid.NewGuid().ToString("N") + ".ipa");
        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
            await c.ExecuteAsync("UPDATE DownloadLinks SET RetiredAt = @now WHERE Id = @retired", new { now = now.UtcDateTime, retired });

        var due = await Service().ListDueAsync(now, 100_000, CancellationToken.None);
        Assert.Contains(live, due);
        Assert.DoesNotContain(retired, due);

        // Named in a batch anyway (retired after the batch was listed): skipped, not probed, nothing recorded.
        _fetcher.Probed.Clear();
        _fetcher.Probe = _ => Probe(LinkState.Available, 200);
        var r = await Service().RunBatchAsync([live, retired], 600, CancellationToken.None);
        Assert.Equal(1, r.Checked);
        Assert.Equal(0, r.SkippedNotDue);
        Assert.DoesNotContain(_fetcher.Probed, u => u.Contains("/retired-", StringComparison.Ordinal));
        var stale = await LinkAsync(retired);
        Assert.Null(stale.LastCheckedAt);
        Assert.Equal("Unknown", stale.State);

        // Listed again by its source (RetiredAt cleared): checked again.
        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
            await c.ExecuteAsync("UPDATE DownloadLinks SET RetiredAt = NULL WHERE Id = @retired", new { retired });
        Assert.Contains(retired, await Service().ListDueAsync(now, 100_000, CancellationToken.None));
    }

    [MySqlFact]
    public async Task Schedule_enqueues_one_batch_of_due_links_at_a_time()
    {
        _clock.Advance(TimeSpan.FromDays(5));
        var now = _clock.GetUtcNow();
        var src = await OpsTestData.SourceAsync(db.Db, now);
        var pending = await OpsTestData.SourceAsync(db.Db, now, status: SourceStatus.PendingApproval);
        var ver = await OpsTestData.ListingAsync(db.Db, src, now);
        var due = await OpsTestData.LinkAsync(db.Db, ver, src, now, nextCheckAt: now.AddMinutes(-5));
        var notDue = await OpsTestData.LinkAsync(db.Db, ver, src, now, nextCheckAt: now.AddHours(5));
        var unapproved = await OpsTestData.LinkAsync(db.Db, await OpsTestData.ListingAsync(db.Db, pending, now), pending, now);

        var store = new OperationsStore(db.Db, new ConfigurationBuilder().Build());
        var queue = new JobQueue(db.Db);
        var task = new DownloadCheckScheduleTask(queue, store, Service(), new FakeDisk(30), Options.Create(new DownloadCheckOptions()));
        await task.TickAsync(now, CancellationToken.None);

        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        var jobs = (await c.QueryAsync<(string Key, string? Payload)>(
            "SELECT IdempotencyKey, PayloadJson FROM ScheduledJobs WHERE JobType = 'DownloadCheck' AND State = 'Pending'")).ToList();
        var (key, payload) = Assert.Single(jobs);
        var ids = DownloadCheckPayload.Parse(payload)!.LinkIds;
        Assert.Contains(due, ids);
        Assert.DoesNotContain(notDue, ids);
        Assert.DoesNotContain(unapproved, ids);
        Assert.Equal(OperationsKeys.DownloadCheck(ids[0]), key);

        // A batch is outstanding: the next tick adds nothing.
        await new DownloadCheckScheduleTask(queue, store, Service(), new FakeDisk(30), Options.Create(new DownloadCheckOptions()))
            .TickAsync(now.AddMinutes(2), CancellationToken.None);
        Assert.Equal(1, await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM ScheduledJobs WHERE JobType = 'DownloadCheck' AND State IN ('Pending','Leased')"));

        // Disabled by the runtime setting: the handler does nothing and succeeds.
        await c.ExecuteAsync("""
            INSERT INTO SystemSettings (`Key`, Value, UpdatedAt) VALUES ('DownloadChecks:Enabled', 'false', @now)
            ON DUPLICATE KEY UPDATE Value = 'false'
            """, new { now = now.UtcDateTime });
        _fetcher.Probed.Clear();
        _fetcher.Probe = _ => Probe(LinkState.Available, 200);
        var handler = new DownloadCheckJobHandler(Service(), store, new FakeDisk(30), Options.Create(new DownloadCheckOptions()),
            NullLogger<DownloadCheckJobHandler>.Instance);
        var job = new JobRecord(1, JobType.DownloadCheck, null, key, 1, 3, payload, null, now);
        Assert.True((await handler.HandleAsync(job, CancellationToken.None)).Success);
        Assert.Empty(_fetcher.Probed);

        // Enabled again but disk at 90 %: paused, still a successful no-op.
        await c.ExecuteAsync("UPDATE SystemSettings SET Value = 'true' WHERE `Key` = 'DownloadChecks:Enabled'");
        var paused = new DownloadCheckJobHandler(Service(), store, new FakeDisk(90), Options.Create(new DownloadCheckOptions()),
            NullLogger<DownloadCheckJobHandler>.Instance);
        Assert.True((await paused.HandleAsync(job, CancellationToken.None)).Success);
        Assert.Empty(_fetcher.Probed);

        var running = new DownloadCheckJobHandler(Service(), store, new FakeDisk(30), Options.Create(new DownloadCheckOptions()),
            NullLogger<DownloadCheckJobHandler>.Instance);
        Assert.True((await running.HandleAsync(job, CancellationToken.None)).Success);
        Assert.Contains(_fetcher.Probed, u => u.Contains("dl.example.com", StringComparison.Ordinal));
        Assert.Equal("Available", (await LinkAsync(due)).State);
    }
}
