using System.Net;
using System.Text.Json;
using Dapper;
using IPAHub.Application.Publication;
using IPAHub.Contracts.Admin;
using IPAHub.Domain;
using IPAHub.Host.Workers;
using IPAHub.Infrastructure.Admin;
using IPAHub.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using static IPAHub.IntegrationTests.Admin.AdminTestData;

namespace IPAHub.IntegrationTests.Admin;

/// <summary>Publications and rollback, jobs, settings, incidents, overview and read-only lists.</summary>
public sealed class AdminOperationsApiTests(MySqlFixture db) : IClassFixture<MySqlFixture>
{
    /// <summary>Only the exporters the foundation registers, so publishing does not depend on other modules.</summary>
    private sealed class TestEditions : IEditionCatalog
    {
        public IReadOnlyList<EditionDefinition> Editions { get; } =
        [
            new("repo.json", "altstore", new ExportFilter { Key = "all" }),
            new("repo.full.json", "altstore-full", new ExportFilter { Key = "all" }),
        ];
    }

    private static async Task<PublicationOutcome> PublishAsync(Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> factory, bool force = false)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<PublicationService>().PublishAsync(CancellationToken.None, force);
    }

    private static async Task<List<string>> PublishedBundlesAsync(HttpClient client)
    {
        using var repo = JsonDocument.Parse(await client.GetStringAsync("/repo.json"));
        return repo.RootElement.GetProperty("apps").EnumerateArray().Select(a => a.GetProperty("bundleIdentifier").GetString()!).ToList();
    }

    private async Task<string?> PinValueAsync() =>
        await ScalarAsync<string?>(db.Db, "SELECT Value FROM SystemSettings WHERE `Key` = @key", new { key = MySqlPublicationControl.PinKey });

    private static string Id(long? id) => id!.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Marks the publish job finished so a test can tell whether something queued a new one.</summary>
    private async Task FinishPublishJobAsync()
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        await c.ExecuteAsync("UPDATE ScheduledJobs SET State = 'Succeeded' WHERE IdempotencyKey = 'publish'");
    }

    /// <summary>Removes a pin a test left behind, so later tests of the class database are not held by it.</summary>
    private async Task ClearPinAsync()
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        await c.ExecuteAsync("DELETE FROM SystemSettings WHERE `Key` = @key", new { key = MySqlPublicationControl.PinKey });
    }

    [MySqlFact]
    public async Task Rollback_past_a_takedown_is_refused_and_an_eligible_rollback_pins_without_republishing()
    {
        using var host = new HostFactory(db);
        using var factory = host.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton<IEditionCatalog>(new TestEditions())));
        using var op = Client(factory, "op", "Operator");
        using var mod = Client(factory, "mo", "Moderator");
        var bundle = Unique("com.rollback.");
        var later = Unique("com.rollback.later.");
        var (_, appId, _, _, _) = await ListingAsync(db.Db, bundle);
        try
        {
            var first = await PublishAsync(factory, force: true);
            Assert.True(first.Published, first.Error);
            Assert.Contains(bundle, await PublishedBundlesAsync(op));

            await (await mod.PostJson("/catalog/moderate", new { targetType = "application", targetId = appId, action = "takedown", reason = "rights holder request" }))
                .JsonAsync(HttpStatusCode.OK);
            var second = await PublishAsync(factory); // what the queued Publish job runs
            Assert.True(second.Published, second.Error);
            Assert.DoesNotContain(bundle, await PublishedBundlesAsync(op));

            await ListingAsync(db.Db, later);
            var third = await PublishAsync(factory, force: true);
            Assert.True(third.Published, third.Error);
            Assert.Contains(later, await PublishedBundlesAsync(op));

            // The first generation predates the takedown: an emergency takedown overrides rollback eligibility.
            var refused = await op.PostJson($"/publications/{first.PublicationId}/rollback", new { reason = "second export looked broken" });
            await refused.AssertProblemAsync(HttpStatusCode.Conflict);
            Assert.Contains("takedown", await refused.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            Assert.Null(await PinValueAsync());
            Assert.DoesNotContain(bundle, await PublishedBundlesAsync(op));
            Assert.Contains(later, await PublishedBundlesAsync(op));

            // The second generation was built after the takedown: it is restored and pinned, and nothing is republished.
            await ClearDirtyAsync(db.Db);
            await FinishPublishJobAsync();
            var dirtyBefore = await DirtySinceAsync(db.Db);
            var rolled = await (await op.PostJson($"/publications/{second.PublicationId}/rollback", new { reason = "third export looked broken" }))
                .JsonAsync(HttpStatusCode.OK);
            Assert.Equal(second.PublicationId, rolled.GetProperty("publication").GetProperty("id").GetInt64());
            Assert.Equal("Current", rolled.GetProperty("publication").GetProperty("state").GetString());
            Assert.False(rolled.GetProperty("republishQueued").GetBoolean());
            Assert.True(rolled.GetProperty("pin").GetProperty("pinned").GetBoolean());
            Assert.Equal(second.PublicationId, rolled.GetProperty("pin").GetProperty("publicationId").GetInt64());
            Assert.Equal(second.Generation, rolled.GetProperty("pin").GetProperty("generation").GetString());
            Assert.Equal(Id(second.PublicationId), await PinValueAsync());
            Assert.Equal(dirtyBefore, await DirtySinceAsync(db.Db));
            Assert.NotEqual("Pending", (await JobByKeyAsync(db.Db, "publish"))?.State);
            Assert.DoesNotContain(bundle, await PublishedBundlesAsync(op));
            Assert.DoesNotContain(later, await PublishedBundlesAsync(op));
            Assert.Equal(1, await AuditCountAsync(db.Db, "publication.rollback", Id(second.PublicationId)));
            Assert.Equal(0, await AuditCountAsync(db.Db, "publication.rollback", Id(first.PublicationId)));

            // The pin is visible to every admin reader.
            using var auditor = Client(factory, "au", "Auditor");
            var pin = await (await auditor.Get("/publications/pin")).JsonAsync(HttpStatusCode.OK);
            Assert.True(pin.GetProperty("pinned").GetBoolean());
            Assert.Equal(second.PublicationId, pin.GetProperty("publicationId").GetInt64());
            Assert.Equal(second.Generation, pin.GetProperty("generation").GetString());
            Assert.Equal("op", pin.GetProperty("pinnedBy").GetString());

            var list = await (await op.Get("/publications")).JsonAsync(HttpStatusCode.OK);
            Assert.True(list.GetArrayLength() >= 3);
            var files = await (await op.Get($"/publications/{third.PublicationId}/files")).JsonAsync(HttpStatusCode.OK);
            Assert.Contains(files.EnumerateArray(), f => f.GetProperty("path").GetString() == "repo.json");
            await (await op.Get("/publications/999999999/files")).AssertProblemAsync(HttpStatusCode.NotFound);
            await (await op.PostJson("/publications/999999999/rollback", new { reason = "missing" })).AssertProblemAsync(HttpStatusCode.NotFound);

            // Ending the rollback re-publishes the live catalog and leaves the class database unpinned.
            var unpinned = await (await op.PostJson("/publications/unpin", new { reason = "exporter fixed" })).JsonAsync(HttpStatusCode.Accepted);
            Assert.Equal("Publish", unpinned.GetProperty("job").GetString());
            Assert.True(unpinned.GetProperty("created").GetBoolean());
            Assert.Null(await PinValueAsync());
            Assert.NotNull(await DirtySinceAsync(db.Db));
            Assert.Equal("Pending", (await JobByKeyAsync(db.Db, "publish"))?.State);
            Assert.Equal(1, await AuditCountAsync(db.Db, "publication.unpin", Id(second.PublicationId)));
            Assert.False((await (await auditor.Get("/publications/pin")).JsonAsync(HttpStatusCode.OK)).GetProperty("pinned").GetBoolean());
        }
        finally
        {
            await ClearPinAsync();
        }
    }

    [MySqlFact]
    public async Task A_takedown_while_pinned_releases_the_pin_at_the_next_scheduler_tick()
    {
        using var host = new HostFactory(db);
        using var factory = host.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton<IEditionCatalog>(new TestEditions())));
        using var op = Client(factory, "op", "Operator");
        using var mod = Client(factory, "mo", "Moderator");
        var a = Unique("com.pinned.a.");
        var b = Unique("com.pinned.b.");
        var (_, appA, _, _, _) = await ListingAsync(db.Db, a);
        try
        {
            var first = await PublishAsync(factory, force: true);
            Assert.True(first.Published, first.Error);
            await ListingAsync(db.Db, b);
            var second = await PublishAsync(factory, force: true);
            Assert.True(second.Published, second.Error);

            await (await op.PostJson($"/publications/{first.PublicationId}/rollback", new { reason = "second export is broken" })).JsonAsync(HttpStatusCode.OK);
            Assert.Equal(Id(first.PublicationId), await PinValueAsync());
            Assert.Contains(a, await PublishedBundlesAsync(op));

            // A takedown of a listing the pinned generation serves: the pin must not keep serving it.
            await (await mod.PostJson("/catalog/moderate", new { targetType = "application", targetId = appA, action = "takedown", reason = "rights holder request" }))
                .JsonAsync(HttpStatusCode.OK);
            await ClearDirtyAsync(db.Db);
            await FinishPublishJobAsync();
            Assert.Equal(Id(first.PublicationId), await PinValueAsync());

            var scheduler = factory.Services.GetServices<IHostedService>().OfType<SchedulerService>().Single();
            await scheduler.TickAsync(CancellationToken.None);
            Assert.Null(await PinValueAsync());
            Assert.NotNull(await DirtySinceAsync(db.Db));
            Assert.Equal("Pending", (await JobByKeyAsync(db.Db, "publish"))?.State);
            Assert.False((await (await op.Get("/publications/pin")).JsonAsync(HttpStatusCode.OK)).GetProperty("pinned").GetBoolean());

            var next = await PublishAsync(factory); // what the queued job runs
            Assert.True(next.Published, next.Error);
            var bundles = await PublishedBundlesAsync(op);
            Assert.DoesNotContain(a, bundles);
            Assert.Contains(b, bundles);
        }
        finally
        {
            await ClearPinAsync();
        }
    }

    [MySqlFact]
    public async Task Generate_marks_dirty_and_queues_a_publish_job()
    {
        using var factory = new HostFactory(db);
        using var op = factory.ClientAs("op", "Operator");
        await ClearDirtyAsync(db.Db);
        var body = await (await op.PostJson("/publications/generate", new { reason = "after config change" })).JsonAsync(HttpStatusCode.Accepted);
        Assert.Equal("Publish", body.GetProperty("job").GetString());
        Assert.NotNull(await DirtySinceAsync(db.Db));
        var job = await JobByKeyAsync(db.Db, "publish");
        Assert.Equal("Pending", job!.Value.State);
        Assert.Equal(0, job.Value.Priority);
        Assert.Equal(1, await ScalarAsync<int>(db.Db, "SELECT COUNT(*) FROM AuditLogs WHERE Action = 'publication.generate' AND Reason = 'after config change'"));
    }

    [MySqlFact]
    public async Task Settings_use_optimistic_concurrency()
    {
        using var factory = new HostFactory(db);
        using var owner = factory.ClientAs("olivia", "Owner");
        var key = Unique("test.setting.");
        var created = await (await owner.PatchJson("/settings", new { key, value = "30", expectedVersion = 0, reason = "initial value" })).JsonAsync(HttpStatusCode.OK);
        Assert.Equal(1, created.GetProperty("version").GetInt32());
        Assert.Equal("olivia", created.GetProperty("updatedBy").GetString());

        var updated = await (await owner.PatchJson("/settings", new { key, value = "60", expectedVersion = 1, reason = "slower" })).JsonAsync(HttpStatusCode.OK);
        Assert.Equal(2, updated.GetProperty("version").GetInt32());
        Assert.Equal("60", updated.GetProperty("value").GetString());

        await (await owner.PatchJson("/settings", new { key, value = "90", expectedVersion = 1, reason = "stale write" })).AssertProblemAsync(HttpStatusCode.Conflict);
        await (await owner.PatchJson("/settings", new { key, value = "90", expectedVersion = 0, reason = "re-create" })).AssertProblemAsync(HttpStatusCode.Conflict);
        await (await owner.PatchJson("/settings", new { key = "bad key!", value = "1", expectedVersion = 0, reason = "bad key" }))
            .AssertProblemAsync(HttpStatusCode.BadRequest);
        Assert.Equal("60", await ScalarAsync<string>(db.Db, "SELECT Value FROM SystemSettings WHERE `Key` = @key", new { key }));

        // Secret-looking keys are never shown or audited in clear text.
        var secretKey = Unique("notify.token.");
        var secret = await (await owner.PatchJson("/settings", new { key = secretKey, value = "s3cr3t-value", expectedVersion = 0, reason = "store ref" }))
            .JsonAsync(HttpStatusCode.OK);
        Assert.Equal("(hidden)", secret.GetProperty("value").GetString());
        var all = await (await owner.Get("/settings")).JsonAsync(HttpStatusCode.OK);
        Assert.Contains(all.EnumerateArray(), s => s.GetProperty("key").GetString() == key && s.GetProperty("value").GetString() == "60");
        Assert.DoesNotContain("s3cr3t-value", all.GetRawText(), StringComparison.Ordinal);
        Assert.Equal(0, await ScalarAsync<int>(db.Db, "SELECT COUNT(*) FROM AuditLogs WHERE AfterJson LIKE '%s3cr3t%'"));
        Assert.Equal(2, await AuditCountAsync(db.Db, "settings.update", key));
    }

    [MySqlFact]
    public async Task Jobs_cancel_and_retry_respect_leases()
    {
        using var factory = new HostFactory(db);
        using var op = factory.ClientAs("op", "Operator");
        var leased = await JobAsync(db.Db, JobState.Leased, Unique("leased:"), attempts: 1);
        var pending = await JobAsync(db.Db, JobState.Pending, Unique("pending:"));
        var dead = await JobAsync(db.Db, JobState.Dead, Unique("dead:"), attempts: 5);

        await (await op.PostJson($"/jobs/{leased}/cancel", new { reason = "stop it" })).AssertProblemAsync(HttpStatusCode.Conflict);
        await (await op.PostJson($"/jobs/{leased}/retry", new { reason = "again" })).AssertProblemAsync(HttpStatusCode.Conflict);
        Assert.Equal("Leased", await ScalarAsync<string>(db.Db, "SELECT State FROM ScheduledJobs WHERE Id = @leased", new { leased }));

        var cancelled = await (await op.PostJson($"/jobs/{pending}/cancel", new { reason = "not needed" })).JsonAsync(HttpStatusCode.OK);
        Assert.Equal("Cancelled", cancelled.GetProperty("state").GetString());
        await (await op.PostJson($"/jobs/{pending}/cancel", new { reason = "twice" })).AssertProblemAsync(HttpStatusCode.Conflict);

        var retried = await (await op.PostJson($"/jobs/{dead}/retry", new { reason = "upstream fixed" })).JsonAsync(HttpStatusCode.OK);
        Assert.Equal("Pending", retried.GetProperty("state").GetString());
        Assert.Equal(0, retried.GetProperty("attempts").GetInt32());
        Assert.True(retried.GetProperty("dueAt").GetDateTimeOffset() <= DateTimeOffset.UtcNow.AddSeconds(5));
        await (await op.PostJson("/jobs/999999999/retry", new { reason = "missing" })).AssertProblemAsync(HttpStatusCode.NotFound);

        var list = await (await op.Get("/jobs?state=Leased&type=FetchSource&limit=200")).JsonAsync(HttpStatusCode.OK);
        Assert.Contains(list.GetProperty("items").EnumerateArray(), j => j.GetProperty("id").GetInt64() == leased);
        Assert.All(list.GetProperty("items").EnumerateArray(), j => Assert.Equal("Leased", j.GetProperty("state").GetString()));
        await (await op.Get("/jobs?state=Sleeping")).AssertProblemAsync(HttpStatusCode.BadRequest);
        Assert.Equal(1, await AuditCountAsync(db.Db, "job.cancel", pending.ToString(System.Globalization.CultureInfo.InvariantCulture)));
    }

    [MySqlFact]
    public async Task Overview_incidents_and_read_only_lists()
    {
        using var factory = new HostFactory(db);
        using var auditor = factory.ClientAs("audrey", "Auditor");
        using var op = factory.ClientAs("op", "Operator");
        long incident;
        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
        {
            incident = await c.ExecuteScalarAsync<long>("""
                INSERT INTO Incidents (Kind, DedupKey, Severity, State, Title, OpenedAt, LastSeenAt)
                VALUES ('source_failure', @key, 'warning', 'Open', 'Source keeps failing', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
                SELECT LAST_INSERT_ID();
                """, new { key = Unique("inc:") });
            await c.ExecuteAsync("""
                INSERT INTO NotificationChannels (Kind, Name, SecretRef, Target, IsEnabled, CreatedAt)
                VALUES ('telegram', 'Ops chat', 'TELEGRAM_BOT_TOKEN', '-100123', 1, UTC_TIMESTAMP(6))
                """);
            await c.ExecuteAsync("""
                INSERT INTO BackupHistory (StartedAt, FinishedAt, State, SizeBytes, Sha256) VALUES (UTC_TIMESTAMP(6), UTC_TIMESTAMP(6), 'Succeeded', 1234, NULL)
                """);
        }

        await SourceAsync(db.Db, SourceStatus.Active);
        var overview = await (await auditor.Get("/overview")).JsonAsync(HttpStatusCode.OK);
        Assert.True(overview.GetProperty("sourcesTotal").GetInt32() >= 1);
        Assert.True(overview.GetProperty("sourcesByStatus").GetProperty("Active").GetInt32() >= 1);
        Assert.True(overview.GetProperty("incidentsOpen").GetInt32() >= 1);
        // Measured where possible, null otherwise: memory and disk are always measurable on the test host.
        Assert.True(overview.GetProperty("memoryUsedBytes").GetInt64() > 0);
        Assert.True(overview.GetProperty("diskTotalBytes").GetInt64() > 0);

        var incidents = await (await auditor.Get("/incidents")).JsonAsync(HttpStatusCode.OK);
        Assert.Contains(incidents.EnumerateArray(), i => i.GetProperty("id").GetInt64() == incident);
        Assert.Equal(HttpStatusCode.Forbidden, (await auditor.PostJson($"/incidents/{incident}/resolve", new { reason = "fixed" })).StatusCode);
        var resolved = await (await op.PostJson($"/incidents/{incident}/resolve", new { reason = "host is back" })).JsonAsync(HttpStatusCode.OK);
        Assert.Equal("Resolved", resolved.GetProperty("state").GetString());
        await (await op.PostJson($"/incidents/{incident}/resolve", new { reason = "twice" })).AssertProblemAsync(HttpStatusCode.Conflict);

        var channels = await (await auditor.Get("/notifications")).JsonAsync(HttpStatusCode.OK);
        Assert.Contains(channels.EnumerateArray(), ch => ch.GetProperty("secretRef").GetString() == "TELEGRAM_BOT_TOKEN");
        var backups = await (await auditor.Get("/backups")).JsonAsync(HttpStatusCode.OK);
        Assert.True(backups.GetArrayLength() >= 1);

        var audit = await (await auditor.Get("/audit?action=incident.&actor=op")).JsonAsync(HttpStatusCode.OK);
        Assert.Contains(audit.GetProperty("items").EnumerateArray(), a => a.GetProperty("action").GetString() == "incident.resolve");
        await (await auditor.Get("/audit?from=2026-12-02T00:00:00Z&to=2026-12-01T00:00:00Z")).AssertProblemAsync(HttpStatusCode.BadRequest);
    }

    [MySqlFact]
    public async Task Incident_state_filter_and_canonical_value_spellings()
    {
        using var factory = new HostFactory(db);
        using var auditor = factory.ClientAs("audrey", "Auditor");
        long open, resolved;
        var channel = Unique("chan-");
        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
        {
            open = await c.ExecuteScalarAsync<long>("""
                INSERT INTO Incidents (Kind, DedupKey, Severity, State, Title, OpenedAt, LastSeenAt)
                VALUES ('disk_usage', @key, 'critical', 'Open', 'Disk nearly full', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
                SELECT LAST_INSERT_ID();
                """, new { key = Unique("inc:") });
            resolved = await c.ExecuteScalarAsync<long>("""
                INSERT INTO Incidents (Kind, DedupKey, Severity, State, Title, OpenedAt, LastSeenAt, ResolvedAt)
                VALUES ('dead_jobs', @key, 'Major', 'Resolved', 'Dead jobs', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
                SELECT LAST_INSERT_ID();
                """, new { key = Unique("inc:") });
            await c.ExecuteAsync("""
                INSERT INTO NotificationChannels (Kind, Name, SecretRef, Target, IsEnabled, CreatedAt)
                VALUES ('discord', @channel, 'DISCORD_WEBHOOK', NULL, 0, UTC_TIMESTAMP(6))
                """, new { channel });
            await c.ExecuteAsync("""
                INSERT INTO BackupHistory (StartedAt, FinishedAt, State, SizeBytes, Sha256, RestoreTestedAt, RestoreStatus, Note)
                VALUES (UTC_TIMESTAMP(6), UTC_TIMESTAMP(6), 'Failed', NULL, NULL, UTC_TIMESTAMP(6), 'Passed', @channel)
                """, new { channel });
        }

        var onlyOpen = await (await auditor.Get("/incidents?state=open")).JsonAsync(HttpStatusCode.OK);
        Assert.Contains(onlyOpen.EnumerateArray(), i => i.GetProperty("id").GetInt64() == open);
        Assert.DoesNotContain(onlyOpen.EnumerateArray(), i => i.GetProperty("id").GetInt64() == resolved);
        Assert.All(onlyOpen.EnumerateArray(), i => Assert.Equal(IncidentStates.Open, i.GetProperty("state").GetString()));
        var critical = onlyOpen.EnumerateArray().Single(i => i.GetProperty("id").GetInt64() == open);
        Assert.Equal(IncidentSeverities.Critical, critical.GetProperty("severity").GetString());

        var onlyResolved = await (await auditor.Get("/incidents?state=Resolved")).JsonAsync(HttpStatusCode.OK);
        Assert.Contains(onlyResolved.EnumerateArray(), i => i.GetProperty("id").GetInt64() == resolved);
        Assert.All(onlyResolved.EnumerateArray(), i => Assert.Equal(IncidentStates.Resolved, i.GetProperty("state").GetString()));
        await (await auditor.Get("/incidents?state=Acknowledged")).AssertProblemAsync(HttpStatusCode.BadRequest);

        var channels = await (await auditor.Get("/notifications")).JsonAsync(HttpStatusCode.OK);
        Assert.Equal(NotificationChannelKinds.Discord,
            channels.EnumerateArray().Single(ch => ch.GetProperty("name").GetString() == channel).GetProperty("kind").GetString());
        var backup = (await (await auditor.Get("/backups")).JsonAsync(HttpStatusCode.OK)).EnumerateArray()
            .Single(b => b.GetProperty("note").GetString() == channel);
        Assert.Contains(backup.GetProperty("state").GetString(), BackupStates.All);
        Assert.Equal(RestoreStatuses.Passed, backup.GetProperty("restoreStatus").GetString());
    }

    [MySqlFact]
    public async Task Audit_filters_run_on_the_server()
    {
        using var factory = new HostFactory(db);
        using var owner = factory.ClientAs(Unique("own"), "Owner");
        var key = Unique("audit.filter.");
        await (await owner.PatchJson("/settings", new { key, value = "1", expectedVersion = 0, reason = "first" })).JsonAsync(HttpStatusCode.OK);
        await (await owner.PatchJson("/settings", new { key, value = "2", expectedVersion = 1, reason = "second" })).JsonAsync(HttpStatusCode.OK);
        var actor = owner.DefaultRequestHeaders.GetValues("X-Test-User").Single();

        var byTarget = await (await owner.Get($"/audit?targetType=Setting&targetId={key}")).JsonAsync(HttpStatusCode.OK);
        Assert.Equal(2, byTarget.GetProperty("items").GetArrayLength());
        var byActorAndPrefix = await (await owner.Get($"/audit?actor={actor}&action=settings.")).JsonAsync(HttpStatusCode.OK);
        Assert.Equal(2, byActorAndPrefix.GetProperty("items").GetArrayLength());
        Assert.All(byActorAndPrefix.GetProperty("items").EnumerateArray(), a => Assert.Equal("settings.update", a.GetProperty("action").GetString()));
        var none = await (await owner.Get($"/audit?actor={actor}&action=source.")).JsonAsync(HttpStatusCode.OK);
        Assert.Equal(0, none.GetProperty("items").GetArrayLength());
    }
}
