using System.Globalization;
using System.Net;
using System.Text.Json;
using Dapper;
using IPAHub.Application.Ports;
using IPAHub.Application.Publication;
using IPAHub.Host.Workers;
using IPAHub.Infrastructure.Admin;
using IPAHub.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using static IPAHub.IntegrationTests.Admin.AdminTestData;

namespace IPAHub.IntegrationTests.Publication;

/// <summary>
/// Rollback against the real host and MySQL (spec §11, §15 "bad export"): a rollback pins the restored generation in
/// SystemSettings so the scheduler does not republish the catalog a minute later; an operator unpins (or generates); a takedown,
/// exclusion or source revocation recorded after a generation was built refuses rollback to it and releases a pin on it;
/// rollback and publication share a GET_LOCK. Bundle ids are unique per test because the class shares one database.
/// </summary>
public sealed class PublicationRollbackTests(MySqlFixture db) : IClassFixture<MySqlFixture>
{
    private sealed class TestEditions : IEditionCatalog
    {
        public IReadOnlyList<EditionDefinition> Editions { get; } =
        [
            new("repo.json", "altstore", new ExportFilter { Key = "all" }),
            new("repo.full.json", "altstore-full", new ExportFilter { Key = "all" }),
        ];
    }

    private WebApplicationFactory<Program> Host(HostFactory host) =>
        host.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
        {
            s.AddSingleton<IEditionCatalog>(new TestEditions());
            s.AddSingleton<IPublicationControl, MySqlPublicationControl>();
        }));

    private static async Task<PublicationOutcome> PublishAsync(WebApplicationFactory<Program> factory, bool force = false)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<PublicationService>().PublishAsync(CancellationToken.None, force);
    }

    /// <summary>A catalog change that publishes (what CatalogWriter and the Publish job do).</summary>
    private static async Task<PublicationOutcome> PublishChangeAsync(WebApplicationFactory<Program> factory)
    {
        await factory.Services.GetRequiredService<ICatalogState>().MarkDirtyAsync(DateTimeOffset.UtcNow, CancellationToken.None);
        var outcome = await PublishAsync(factory);
        Assert.True(outcome.Published, outcome.Error);
        return outcome;
    }

    private static async Task<List<string>> BundlesAsync(HttpClient client)
    {
        using var repo = JsonDocument.Parse(await client.GetStringAsync("/repo.json"));
        return repo.RootElement.GetProperty("apps").EnumerateArray().Select(a => a.GetProperty("bundleIdentifier").GetString()!).ToList();
    }

    private async Task<string?> PinValueAsync() =>
        await ScalarAsync<string?>(db.Db, "SELECT Value FROM SystemSettings WHERE `Key` = @key", new { key = MySqlPublicationControl.PinKey });

    private static string Id(long? id) => id!.Value.ToString(CultureInfo.InvariantCulture);

    [MySqlFact]
    public async Task A_rollback_holds_against_the_scheduler_until_an_operator_unpins()
    {
        using var host = new HostFactory(db);
        using var factory = Host(host);
        using var op = Client(factory, "op", "Operator");
        var a = Unique("com.pin.a.");
        var b = Unique("com.pin.b.");
        await ListingAsync(db.Db, a);
        var first = await PublishChangeAsync(factory);
        await ListingAsync(db.Db, b);
        await PublishChangeAsync(factory);
        Assert.Contains(b, await BundlesAsync(op));
        await ClearDirtyAsync(db.Db);

        var rolled = await (await op.PostJson($"/publications/{first.PublicationId}/rollback", new { reason = "second export is broken" }))
            .JsonAsync(HttpStatusCode.OK);
        Assert.Equal(first.PublicationId, rolled.GetProperty("publication").GetProperty("id").GetInt64());
        Assert.False(rolled.GetProperty("republishQueued").GetBoolean());
        Assert.DoesNotContain(b, await BundlesAsync(op));
        Assert.Equal(Id(first.PublicationId), await PinValueAsync());
        Assert.Null(await DirtySinceAsync(db.Db)); // a rollback no longer marks the catalog dirty

        // The catalog has been dirty for an hour (an ingest, an edit): the scheduler does not queue a publication…
        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
        {
            await c.ExecuteAsync("UPDATE ScheduledJobs SET State = 'Succeeded' WHERE IdempotencyKey = 'publish'");
            await c.ExecuteAsync("UPDATE CatalogState SET Revision = Revision + 1, DirtySince = UTC_TIMESTAMP(6) - INTERVAL 1 HOUR WHERE Id = 1");
        }

        var scheduler = factory.Services.GetServices<IHostedService>().OfType<SchedulerService>().Single();
        await scheduler.TickAsync(CancellationToken.None);
        Assert.NotEqual("Pending", (await JobByKeyAsync(db.Db, "publish"))?.State);
        // …and a publication that runs anyway keeps the pinned generation.
        Assert.False((await PublishAsync(factory, force: true)).Published);
        Assert.DoesNotContain(b, await BundlesAsync(op));

        var unpinned = await (await op.PostJson("/publications/unpin", new { reason = "exporter fixed" })).JsonAsync(HttpStatusCode.Accepted);
        Assert.Equal("Publish", unpinned.GetProperty("job").GetString());
        Assert.Null(await PinValueAsync());
        Assert.Equal("Pending", (await JobByKeyAsync(db.Db, "publish"))?.State);
        Assert.Equal(1, await AuditCountAsync(db.Db, "publication.unpin", Id(first.PublicationId)));
        var next = await PublishAsync(factory); // what the queued job runs
        Assert.True(next.Published, next.Error);
        Assert.Contains(b, await BundlesAsync(op));
        await (await op.PostJson("/publications/unpin", new { reason = "again" })).AssertProblemAsync(HttpStatusCode.Conflict);
    }

    [MySqlFact]
    public async Task A_rollback_past_a_takedown_or_a_source_revocation_is_refused()
    {
        using var host = new HostFactory(db);
        using var factory = Host(host);
        using var op = Client(factory, "op", "Operator");
        using var mod = Client(factory, "mo", "Moderator");
        var a = Unique("com.refuse.a.");
        var b = Unique("com.refuse.b.");
        var (_, appA, _, _, _) = await ListingAsync(db.Db, a);
        var (sourceB, _, _, _, _) = await ListingAsync(db.Db, b);
        var beforeTakedown = await PublishChangeAsync(factory);

        await (await mod.PostJson("/catalog/moderate", new { targetType = "application", targetId = appA, action = "takedown", reason = "rights holder request" }))
            .JsonAsync(HttpStatusCode.OK);
        var afterTakedown = await PublishAsync(factory);
        Assert.True(afterTakedown.Published, afterTakedown.Error);

        var refused = await op.PostJson($"/publications/{beforeTakedown.PublicationId}/rollback", new { reason = "older export" });
        await refused.AssertProblemAsync(HttpStatusCode.Conflict);
        Assert.Contains("takedown", await refused.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.DoesNotContain(a, await BundlesAsync(op));
        Assert.Null(await PinValueAsync());

        // A source the generation was built with is quarantined afterwards: that generation cannot be restored either.
        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
            await c.ExecuteAsync("UPDATE Sources SET Status = 'Quarantined', UpdatedAt = UTC_TIMESTAMP(6) WHERE Id = @sourceB", new { sourceB });
        var afterQuarantine = await PublishChangeAsync(factory);
        Assert.DoesNotContain(b, await BundlesAsync(op));
        var refusedSource = await op.PostJson($"/publications/{afterTakedown.PublicationId}/rollback", new { reason = "older export" });
        await refusedSource.AssertProblemAsync(HttpStatusCode.Conflict);
        Assert.Contains($"source {sourceB}", await refusedSource.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        // The newest generation is eligible.
        await (await op.PostJson($"/publications/{afterQuarantine.PublicationId}/rollback", new { reason = "pin the current export" }))
            .JsonAsync(HttpStatusCode.OK);
        Assert.Equal(Id(afterQuarantine.PublicationId), await PinValueAsync());

        // "Fix forward, then generate" (runbook): generate ends the rollback and queues the publication.
        await (await op.PostJson("/publications/generate", new { reason = "fixed forward" })).JsonAsync(HttpStatusCode.Accepted);
        Assert.Null(await PinValueAsync());
        Assert.Equal("Pending", (await JobByKeyAsync(db.Db, "publish"))?.State);
        Assert.Equal(1, await ScalarAsync<int>(db.Db,
            "SELECT COUNT(*) FROM AuditLogs WHERE Action = 'publication.generate' AND Reason = 'fixed forward' AND JSON_EXTRACT(AfterJson, '$.unpinned') = TRUE"));
        Assert.True((await PublishAsync(factory)).Published);
    }

    [MySqlFact]
    public async Task A_takedown_while_pinned_releases_the_pin_and_is_published()
    {
        using var host = new HostFactory(db);
        using var factory = Host(host);
        using var op = Client(factory, "op", "Operator");
        using var mod = Client(factory, "mo", "Moderator");
        var a = Unique("com.release.a.");
        var (_, appA, _, _, _) = await ListingAsync(db.Db, a);
        var first = await PublishChangeAsync(factory);
        await ListingAsync(db.Db, Unique("com.release.b."));
        await PublishChangeAsync(factory);
        await (await op.PostJson($"/publications/{first.PublicationId}/rollback", new { reason = "bad export" })).JsonAsync(HttpStatusCode.OK);
        Assert.Contains(a, await BundlesAsync(op));

        await (await mod.PostJson("/catalog/moderate", new { targetType = "application", targetId = appA, action = "takedown", reason = "emergency" }))
            .JsonAsync(HttpStatusCode.OK);
        var after = await PublishAsync(factory); // the Publish job the takedown queued

        Assert.True(after.Published, after.Error);
        Assert.Null(await PinValueAsync());
        Assert.DoesNotContain(a, await BundlesAsync(op));
    }

    [MySqlFact]
    public async Task Rollback_waits_for_the_publication_lock_and_gives_up_while_it_is_held()
    {
        using var host = new HostFactory(db);
        using var factory = Host(host);
        using var op = Client(factory, "op", "Operator");
        await ListingAsync(db.Db, Unique("com.lock."));
        var first = await PublishChangeAsync(factory);
        var control = factory.Services.GetRequiredService<IPublicationControl>();

        await using (var held = await control.TryLockAsync(TimeSpan.Zero, CancellationToken.None))
        {
            Assert.NotNull(held);
            Assert.Null(await control.TryLockAsync(TimeSpan.Zero, CancellationToken.None)); // another session
            var busy = await op.PostJson($"/publications/{first.PublicationId}/rollback", new { reason = "during a publication" });
            await busy.AssertProblemAsync(HttpStatusCode.Conflict);
            Assert.Contains("being generated", await busy.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            var publish = await PublishAsync(factory, force: true);
            Assert.False(publish.Published);
            Assert.NotNull(publish.Error);
        }

        await using (var again = await control.TryLockAsync(TimeSpan.Zero, CancellationToken.None))
            Assert.NotNull(again);
        Assert.NotEqual(MySqlPublicationControl.LockName("ipahub_a"), MySqlPublicationControl.LockName("ipahub_b"));
        Assert.True(MySqlPublicationControl.LockName(new string('x', 200)).Length <= 64);
    }
}
