using System.Net;
using IPAHub.Contracts.Admin;
using IPAHub.Domain;
using IPAHub.Infrastructure.Admin;
using IPAHub.IntegrationTests.Api;
using IPAHub.IntegrationTests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static IPAHub.IntegrationTests.Admin.AdminTestData;

namespace IPAHub.IntegrationTests.AdminUnlisted;

/// <summary>The follow-ups of a visibility change at their edges: a source that is not polled gets no fetch, a failed
/// publication sweep leaves the committed change in place with a warning, and a restore never publishes a listing that
/// still waits for the observation that adopts its placeholders. Own class (own database): one test renames a table.</summary>
[Collection(PublicApiCollection.Name)]
public sealed class AdminUnlistedFollowUpTests(MySqlFixture db) : IClassFixture<MySqlFixture>
{
    private readonly AdminUnlistedSeed _seed = new(db);

    [MySqlFact]
    public async Task A_visibility_change_of_a_source_that_is_not_polled_publishes_but_queues_no_fetch()
    {
        using var factory = new HostFactory(db);
        using var op = factory.ClientAs("op", "Operator");
        var id = await _seed.SourceAsync(SourceVisibility.Listed, status: SourceStatus.Disabled);
        Assert.False(SourceLifecycle.IsPolled(SourceStatus.Disabled));
        await _seed.AddParseStateAsync(id);
        await _seed.DeleteJobAsync(AdminCatalogService.PublishKey);
        await _seed.DeleteJobAsync(AdminSourceService.FetchKey(id));

        await (await op.PatchJson($"/sources/{id}", new { visibility = "Unlisted", reason = "unlist a disabled source" })).JsonAsync(HttpStatusCode.OK);

        Assert.Equal("Unlisted", await _seed.ScalarAsync<string>("SELECT Visibility FROM Sources WHERE Id = @id", new { id }));
        Assert.Equal("Pending", await _seed.JobStateAsync(AdminCatalogService.PublishKey));
        Assert.Null(await _seed.JobStateAsync(AdminSourceService.FetchKey(id)));
        Assert.Equal(0, await _seed.ParseStateCountAsync(id));

        // And back: still no fetch for a source that is not polled.
        await (await op.PatchJson($"/sources/{id}", new { visibility = "Listed", reason = "list it again" })).JsonAsync(HttpStatusCode.OK);
        Assert.Equal("Listed", await _seed.ScalarAsync<string>("SELECT Visibility FROM Sources WHERE Id = @id", new { id }));
        Assert.Null(await _seed.JobStateAsync(AdminSourceService.FetchKey(id)));
    }

    [MySqlFact]
    public async Task A_failed_sweep_after_a_visibility_change_keeps_the_change_and_logs_a_warning()
    {
        using var factory = new HostFactory(db);
        var id = await _seed.SourceAsync(SourceVisibility.Listed);
        var logger = new CapturingLogger();
        using var scope = factory.Services.CreateScope();
        var svc = ActivatorUtilities.CreateInstance<AdminSourceService>(scope.ServiceProvider, (ILogger<AdminSourceService>)logger);

        // The sweep reads ApplicationTagSources first; without it the sweep fails after the change is committed.
        await _seed.ExecuteAsync("RENAME TABLE ApplicationTagSources TO ApplicationTagSources_away");
        AdminResult<AdminSourceDto> result;
        try
        {
            result = await svc.UpdateAsync(id,
                new UpdateSourceRequest(null, null, null, null, null, null, null, null, "unlist it", Visibility: "Unlisted"),
                new AdminActor("op", null, null), CancellationToken.None);
        }
        finally
        {
            await _seed.ExecuteAsync("RENAME TABLE ApplicationTagSources_away TO ApplicationTagSources");
        }

        Assert.True(result.IsOk, result.Error);
        Assert.Equal("Unlisted", result.Value!.Visibility);
        Assert.Equal("Unlisted", await _seed.ScalarAsync<string>("SELECT Visibility FROM Sources WHERE Id = @id", new { id }));
        var warning = Assert.Single(logger.Entries, e => e.Level == LogLevel.Warning);
        Assert.NotNull(warning.Exception);
        Assert.Contains(id.ToString(System.Globalization.CultureInfo.InvariantCulture), warning.Message, StringComparison.Ordinal);
    }

    [MySqlFact]
    public async Task A_restore_after_listing_an_unlisted_source_waits_for_its_observation()
    {
        using var factory = new HostFactory(db);
        using var op = factory.ClientAs("op", "Operator");
        using var mod = factory.ClientAs("mo", "Moderator");
        var listedLater = await _seed.SourceAsync(SourceVisibility.Unlisted);
        var staysUnlisted = await _seed.SourceAsync(SourceVisibility.Unlisted);
        var bundle1 = AdminUnlistedSeed.Bundle("restore");
        var bundle2 = AdminUnlistedSeed.Bundle("restore");
        var listing1 = AdminUnlistedSeed.Listing(bundle1, "a.example.com");
        await _seed.ObserveAsync(listedLater, listing1);
        await _seed.ObserveAsync(staysUnlisted, AdminUnlistedSeed.Listing(bundle2, "b.example.com"));
        Assert.Equal(1, await _seed.ScalarAsync<int>("SELECT UnlistedOnly FROM Applications WHERE CanonicalBundleId = @bundle1", new { bundle1 }));

        foreach (var source in new[] { listedLater, staysUnlisted })
            await (await mod.PostJson("/catalog/moderate", new { targetType = "source", targetId = source, action = "takedown", reason = "complaint" }))
                .JsonAsync(HttpStatusCode.OK);
        Assert.Equal(["TakenDown"], await _seed.EligibilityAsync(listedLater, bundle1));

        // Listed while taken down: the row stays TakenDown and still points at placeholders.
        await (await op.PatchJson($"/sources/{listedLater}", new { visibility = "Listed", reason = "publisher agreed" })).JsonAsync(HttpStatusCode.OK);
        Assert.Equal(["TakenDown"], await _seed.EligibilityAsync(listedLater, bundle1));

        foreach (var source in new[] { listedLater, staysUnlisted })
            await (await mod.PostJson("/catalog/moderate", new { targetType = "source", targetId = source, action = "restore", reason = "counter notice" }))
                .JsonAsync(HttpStatusCode.OK);

        // The listed source's row waits for the observation; the unlisted one's follows the normal rules (never public).
        Assert.Equal(["PendingReview"], await _seed.EligibilityAsync(listedLater, bundle1));
        Assert.Equal(["Eligible"], await _seed.EligibilityAsync(staysUnlisted, bundle2));

        await _seed.ObserveAsync(listedLater, listing1);
        Assert.Equal(["Eligible"], await _seed.EligibilityAsync(listedLater, bundle1));
        Assert.Equal(0, await _seed.ScalarAsync<int>("SELECT UnlistedOnly FROM Applications WHERE CanonicalBundleId = @bundle1", new { bundle1 }));
    }

    private sealed class CapturingLogger : ILogger<AdminSourceService>
    {
        public List<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (Entries) Entries.Add((logLevel, formatter(state, exception), exception));
        }
    }
}
