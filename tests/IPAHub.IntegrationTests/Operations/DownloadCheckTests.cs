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

        // The scan parked it out of the due range (about a week), so later scans no longer walk past it.
        Assert.InRange((await LinkAsync(retired)).NextCheckAt!.Value - now.UtcDateTime, TimeSpan.FromDays(6.3), TimeSpan.FromDays(7.7));

        // Listed again by its source (RetiredAt cleared): checked again once its parked time comes.
        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
            await c.ExecuteAsync("UPDATE DownloadLinks SET RetiredAt = NULL WHERE Id = @retired", new { retired });
        Assert.DoesNotContain(retired, await Service().ListDueAsync(now.AddDays(1), 100_000, CancellationToken.None));
        Assert.Contains(retired, await Service().ListDueAsync(now.AddDays(8), 100_000, CancellationToken.None));
    }

    /// <summary>Regression: links that are never checked (retired, source not polled, quarantined or blocked, listing
    /// absent) kept a past NextCheckAt for ever, so every scan (each minute) walked past all of them before reaching a due
    /// link. The scan now parks them out of the due range, re-testing the condition in the same statement.</summary>
    [MySqlFact]
    public async Task Scan_parks_links_that_cannot_be_checked_and_returns_the_due_ones()
    {
        _clock.Advance(TimeSpan.FromDays(20));
        var now = _clock.GetUtcNow();
        var src = await OpsTestData.SourceAsync(db.Db, now);
        var disabled = await OpsTestData.SourceAsync(db.Db, now, status: SourceStatus.Disabled);
        var quarantined = await OpsTestData.SourceAsync(db.Db, now);
        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
            await c.ExecuteAsync("UPDATE Sources SET TrustState = 'Quarantined' WHERE Id = @quarantined", new { quarantined });

        var ver = await OpsTestData.ListingAsync(db.Db, src, now);
        var absentVer = await OpsTestData.ListingAsync(db.Db, src, now, absentSince: now.AddDays(-30), eligibility: Eligibility.Absent);
        var pendingVer = await OpsTestData.ListingAsync(db.Db, src, now, eligibility: Eligibility.PendingReview);
        var old = now.AddYears(-1); // ahead of every other link of this database in the due order

        var retired = new List<long>();
        for (var i = 0; i < 5; i++) retired.Add(await OpsTestData.LinkAsync(db.Db, ver, src, now, nextCheckAt: old.AddMinutes(i)));
        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
            await c.ExecuteAsync("UPDATE DownloadLinks SET RetiredAt = @now WHERE Id IN @retired", new { now = now.UtcDateTime, retired });
        var ofDisabled = await OpsTestData.LinkAsync(db.Db, await OpsTestData.ListingAsync(db.Db, disabled, now), disabled, now, nextCheckAt: old.AddMinutes(10));
        var ofQuarantined = await OpsTestData.LinkAsync(db.Db, await OpsTestData.ListingAsync(db.Db, quarantined, now), quarantined, now,
            nextCheckAt: old.AddMinutes(11));
        var ofAbsent = await OpsTestData.LinkAsync(db.Db, absentVer, src, now, nextCheckAt: old.AddMinutes(12));
        var ofPending = await OpsTestData.LinkAsync(db.Db, pendingVer, src, now, nextCheckAt: old.AddMinutes(13));
        var due = await OpsTestData.LinkAsync(db.Db, ver, src, now, nextCheckAt: old.AddMinutes(14));
        var neverChecked = await OpsTestData.LinkAsync(db.Db, ver, src, now);

        var first = await Service().ListDueAsync(now, 100_000, CancellationToken.None);
        Assert.Contains(neverChecked, first);
        Assert.Contains(ofPending, first);    // awaiting review: checked, so its state is known once approved
        Assert.Contains(due, first);
        Assert.DoesNotContain(first, id => retired.Contains(id) || id == ofDisabled || id == ofQuarantined || id == ofAbsent);

        foreach (var id in retired)
            Assert.InRange((await LinkAsync(id)).NextCheckAt!.Value - now.UtcDateTime, TimeSpan.FromDays(6.3), TimeSpan.FromDays(7.7));
        foreach (var id in new[] { ofDisabled, ofQuarantined, ofAbsent })
            Assert.InRange((await LinkAsync(id)).NextCheckAt!.Value - now.UtcDateTime, TimeSpan.FromHours(21.6), TimeSpan.FromHours(26.4));
        // Due links are not touched by the scan.
        Assert.Equal(old.AddMinutes(14).UtcDateTime, (await LinkAsync(due)).NextCheckAt);
        Assert.Null((await LinkAsync(neverChecked)).NextCheckAt);

        // The source is enabled again: its link is checked when its parked time comes (within about a day).
        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
            await c.ExecuteAsync("UPDATE Sources SET Status = 'Active' WHERE Id = @disabled", new { disabled });
        Assert.DoesNotContain(ofDisabled, await Service().ListDueAsync(now.AddHours(1), 100_000, CancellationToken.None));
        Assert.Contains(ofDisabled, await Service().ListDueAsync(now.AddHours(27), 100_000, CancellationToken.None));
        // Still quarantined then: parked again from that time.
        Assert.True((await LinkAsync(ofQuarantined)).NextCheckAt!.Value > now.AddHours(27).UtcDateTime);
    }

    /// <summary>Regression: Available → Unavailable stays publishable, so the catalog was not marked dirty and repo.json
    /// kept the dead URL although the version had a working link from another source (exports prefer Available links).</summary>
    [MySqlFact]
    public async Task Leaving_available_marks_dirty_when_the_version_has_another_link()
    {
        _clock.Advance(TimeSpan.FromDays(25));
        var now = _clock.GetUtcNow();
        var src1 = await OpsTestData.SourceAsync(db.Db, now);
        var src2 = await OpsTestData.SourceAsync(db.Db, now);
        var ver = await OpsTestData.ListingAsync(db.Db, src1, now);
        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
            await c.ExecuteAsync("""
                INSERT INTO VersionSources (VersionId, SourceId, ExternalEntryId, FirstSeenAt, LastSeenAt, Eligibility)
                VALUES (@ver, @src2, '', @now, @now, 'Eligible')
                """, new { ver, src2, now = now.UtcDateTime });
        var exported = await OpsTestData.LinkAsync(db.Db, ver, src1, now, LinkState.Available);
        await OpsTestData.LinkAsync(db.Db, ver, src2, now, LinkState.Available, nextCheckAt: now.AddHours(12));
        _fetcher.Probe = _ => Probe(LinkState.Unavailable, 404);

        var revision = await OpsTestData.RevisionAsync(db.Db);
        var r = await Service().RunBatchAsync([exported], 600, CancellationToken.None);
        Assert.Equal(1, r.StateChanges);
        Assert.True(r.CatalogMarkedDirty);
        Assert.True(await OpsTestData.RevisionAsync(db.Db) > revision);

        // Back to Available: the export may switch back to it, so dirty again.
        _clock.Advance((await LinkAsync(exported)).NextCheckAt!.Value - now.UtcDateTime);
        _fetcher.Probe = _ => Probe(LinkState.Available, 200);
        Assert.True((await Service().RunBatchAsync([exported], 600, CancellationToken.None)).CatalogMarkedDirty);

        // A retired sibling does not count: it is never exported.
        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
            await c.ExecuteAsync("UPDATE DownloadLinks SET RetiredAt = @now WHERE VersionId = @ver AND Id <> @exported",
                new { now = _clock.GetUtcNow().UtcDateTime, ver, exported });
        _clock.Advance((await LinkAsync(exported)).NextCheckAt!.Value - _clock.GetUtcNow().UtcDateTime);
        _fetcher.Probe = _ => Probe(LinkState.Unavailable, 404);
        var alone = await Service().RunBatchAsync([exported], 600, CancellationToken.None);
        Assert.Equal(1, alone.StateChanges);
        Assert.False(alone.CatalogMarkedDirty);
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
