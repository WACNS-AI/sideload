using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using IPAHub.Application.Ports;
using IPAHub.Application.Publication.PrivateFeed;
using IPAHub.Contracts;
using IPAHub.Domain;
using IPAHub.Infrastructure.Persistence;
using IPAHub.IntegrationTests.Api;
using IPAHub.IntegrationTests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using static IPAHub.IntegrationTests.UnlistedAcceptance.Acceptance;

namespace IPAHub.IntegrationTests.UnlistedAcceptance;

/// <summary>
/// Both visibility transitions (design section 8) seen from the public side, driven the way the admin service drives them:
/// <see cref="SourceVisibilityTransitions.ApplyAsync"/> in a transaction holding the Sources row, then
/// <see cref="SourcePublicationSweep"/> after the commit. The end-to-end variants through PATCH /admin/sources/{id} are in
/// <see cref="UnlistedTransitionTests"/>; these facts hold the public half of the same promises without the admin route,
/// the feed route or the jobs the admin service queues.
/// </summary>
[Collection(PublicApiCollection.Name)]
public sealed class DirectTransitionTests(MySqlFixture db) : IClassFixture<MySqlFixture>
{
    private async Task<VisibilityTransitionResult> TransitionAsync(long sourceId, SourceVisibility from, SourceVisibility to, DateTimeOffset at)
    {
        VisibilityTransitionResult result;
        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
        await using (var tx = await c.BeginTransactionAsync())
        {
            await c.ExecuteAsync("SELECT Id FROM Sources WHERE Id = @sourceId FOR UPDATE", new { sourceId }, tx);
            result = await SourceVisibilityTransitions.ApplyAsync(c, tx, sourceId, from, to, at.UtcDateTime, CancellationToken.None);
            await tx.CommitAsync();
        }

        await SourcePublicationSweep.ApplyAsync(db.Db, sourceId, at, CancellationToken.None);
        return result;
    }

    private static async Task<HttpStatusCode> StatusAsync(HttpClient client, string url)
    {
        using var r = await client.GetAsync(url);
        return r.StatusCode;
    }

    private static async Task<List<long>> PublicSourceIdsAsync(HttpClient client)
    {
        var ids = new List<long>();
        string? cursor = null;
        do
        {
            var page = await ApiSeed.GetAsync<Page<SourceSummary>>(client,
                "/api/v1/sources?limit=100" + (cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(cursor)));
            ids.AddRange(page.Items.Select(s => s.Id));
            cursor = page.NextCursor;
        }
        while (cursor is not null);
        return ids;
    }

    private static string RepoJson(HostFactory host, string generation) =>
        File.ReadAllText(Path.Combine(host.StorageRoot, "publications", "generations", generation, "repo.json"));

    [MySqlFact]
    public async Task Listed_to_unlisted_hides_the_source_at_once_and_from_the_next_publication()
    {
        var w = await MarkerWorld.SeedAsync(db);
        using var host = new HostFactory(db);
        using var factory = Acceptance.Host(host);
        using var client = Anonymous(factory);
        using var operatorClient = As(factory, "op", "Operator");

        var before = await PublishAsync(factory);
        Assert.Equal(HttpStatusCode.OK, await StatusAsync(client, $"/api/v1/sources/{w.P2}"));
        Assert.Equal(HttpStatusCode.OK, await StatusAsync(client, $"/api/v1/apps/{w.B1AppId}"));
        Assert.Equal(HttpStatusCode.OK, await StatusAsync(client, $"/g/{before.Generation}/repo.json"));
        Assert.Contains(w.B1.Bundle, RepoJson(host, before.Generation!), StringComparison.Ordinal);

        // P2 becomes Unlisted.
        var result = await TransitionAsync(w.P2, SourceVisibility.Listed, SourceVisibility.Unlisted, DateTimeOffset.UtcNow);
        Assert.Equal(new VisibilityTransitionResult(true, 0, false), result);

        // The API hides it and the apps only it lists at once; the apps of the other public source stay.
        Assert.Equal(HttpStatusCode.NotFound, await StatusAsync(client, $"/api/v1/sources/{w.P2}"));
        Assert.Equal(HttpStatusCode.NotFound, await StatusAsync(client, $"/api/v1/apps/{w.B1AppId}"));
        Assert.Equal(HttpStatusCode.NotFound, await StatusAsync(client, $"/api/v1/apps/{w.B2AppId}"));
        Assert.DoesNotContain(w.P2, await PublicSourceIdsAsync(client));
        Assert.Equal(HttpStatusCode.OK, await StatusAsync(client, $"/api/v1/apps/{w.A1AppId}"));
        var gone = new List<(string, string)>
        {
            ("P2's name", w.P2Name), ("P2's URL", w.P2Url), ("B1's bundle id", w.B1.Bundle), ("B2's bundle id", w.B2.Bundle),
            ("B1's download URL", w.B1.DownloadUrl),
        };
        await SweepAsync(client, "/api/v1/apps?limit=100", HttpStatusCode.OK, gone);
        await SweepAsync(client, "/api/v1/sources?limit=100", HttpStatusCode.OK, gone);
        await SweepAsync(client, $"/api/v1/search?q={w.B1.Name}", HttpStatusCode.OK, gone);

        // The previous generation contains P2: refused under /g/ once replaced, and no rollback to it.
        var after = await PublishAsync(factory);
        Assert.NotEqual(before.Generation, after.Generation);
        Assert.Equal(HttpStatusCode.NotFound, await StatusAsync(client, $"/g/{before.Generation}/repo.json"));
        Assert.Equal(HttpStatusCode.OK, await StatusAsync(client, $"/g/{after.Generation}/repo.json"));
        using (var refused = await operatorClient.PostAsJsonAsync($"{AdminBase}/publications/{before.PublicationId}/rollback",
                   new { reason = "older export" }))
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);

        // The new files and the custom feeds no longer carry it.
        var files = FilesUnder(Path.Combine(host.StorageRoot, "publications", "generations", after.Generation!)).ToList();
        Assert.Contains(files, f => f.Path == "repo.json");
        Assert.Contains(w.A1.Bundle, RepoJson(host, after.Generation!), StringComparison.Ordinal);
        foreach (var (path, text) in files) AssertNoLeak($"file {after.Generation}/{path}", text, gone);
        foreach (var chunk in InstallerKeys.All.Chunk(4))
        {
            // The custom-repo budget is 30 requests a minute per host: a fresh host per chunk.
            using var feeds = Acceptance.Host(host);
            using var feedClient = Anonymous(feeds);
            foreach (var installer in chunk)
            {
                await SweepAsync(feedClient, $"/custom/{installer}.json", HttpStatusCode.OK, gone);
                var bySource = await SweepAsync(feedClient, $"/custom/{installer}.json?sources={w.P2}", HttpStatusCode.OK, gone);
                Assert.Empty(FeedEntries(installer, JsonDocument.Parse(bySource).RootElement));
            }
        }
    }

    [MySqlFact]
    public async Task Unlisted_to_listed_clears_the_token_and_publishes_only_after_a_new_observation()
    {
        var w = await MarkerWorld.SeedAsync(db);
        using var host = new HostFactory(db);
        using var factory = Acceptance.Host(host);
        using var client = Anonymous(factory);
        var token = PrivateFeedToken.Generate();
        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
        {
            await using (var tx = await c.BeginTransactionAsync())
            {
                await SourceRepository.SetFeedTokenAsync(c, tx, w.U, token.Hash, token.Prefix, DateTime.UtcNow, CancellationToken.None);
                await tx.CommitAsync();
            }

            // As after a real fetch: the fingerprint the transition must delete so the next fetch re-applies the document.
            await c.ExecuteAsync("""
                INSERT INTO SourceParseState (SourceId, ParseFingerprint, AdapterVersion, UpdatedAt)
                VALUES (@U, REPEAT('a', 64), 'altstore/1', UTC_TIMESTAMP(6))
                """, new { w.U });
        }

        var tokens = factory.Services.GetRequiredService<ISourceFeedTokenStore>();
        Assert.Equal(w.U, (await tokens.FindByFeedTokenHashAsync(token.Hash, CancellationToken.None))?.Id);

        var transition = DateTimeOffset.UtcNow;
        var result = await TransitionAsync(w.U, SourceVisibility.Unlisted, SourceVisibility.Listed, transition);
        Assert.True(result.Changed);
        Assert.True(result.TokenCleared, "The transition to Listed did not clear the token.");
        Assert.True(result.ListingsHeld > 0, "The transition to Listed held none of the source's listings.");

        // The token is gone (no lookup finds it; the record shows none) and the parse fingerprint with it.
        Assert.Null(await tokens.FindByFeedTokenHashAsync(token.Hash, CancellationToken.None));
        var record = await new SourceRepository(db.Db).GetAsync(w.U, CancellationToken.None);
        Assert.Equal((SourceVisibility.Listed, (string?)null, (DateTimeOffset?)null), (record!.Visibility, record.FeedTokenPrefix, record.FeedTokenCreatedAt));
        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
        {
            Assert.Equal(0, await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM SourceParseState WHERE SourceId = @U", new { w.U }));
            Assert.Equal(0, await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM SourceListingMetadata WHERE SourceId = @U", new { w.U }));
        }

        // Until the forced refresh applies, U's listings are not public: not in the API, not in a publication.
        Assert.Equal(HttpStatusCode.NotFound, await StatusAsync(client, $"/api/v1/apps/{w.OnlyUAppId}"));
        Assert.Empty((await ApiSeed.GetAsync<Page<AppSummary>>(client, $"/api/v1/search?q={w.Marker}")).Items);
        var shared1 = await ApiSeed.GetAsync<AppDetail>(client, $"/api/v1/apps/{w.Shared1AppId}");
        Assert.Equal(w.PubShared1.Name, shared1.Name);
        var shared1Sources = await ApiSeed.GetAsync<List<AppSourceDto>>(client, $"/api/v1/apps/{w.Shared1AppId}/sources");
        Assert.Equal([w.P1], shared1Sources.Select(s => s.SourceId));
        var held = await PublishAsync(factory);
        var uStatements = new List<(string, string)>
        {
            ("ONLY-U's bundle id", w.OnlyU.Bundle), ("ONLY-U's download URL", w.OnlyU.DownloadUrl),
            ("U's SHARED-1 download URL", w.Shared1.DownloadUrl), ("U's SHARED-2 download URL", w.Shared2.DownloadUrl),
            ("U's description", w.OnlyU.Description!), ("U's changelog", w.Shared1.Changelog!),
        };
        foreach (var (path, text) in FilesUnder(Path.Combine(host.StorageRoot, "publications", "generations", held.Generation!)))
            AssertNoLeak($"file {held.Generation}/{path} (before the new observation)", text, uStatements);

        // The refresh (as ingestion applies it): ONLY-U is adopted under U's name, first seen after the transition.
        await w.ObserveUAgainAsync(db, DateTimeOffset.UtcNow);
        var only = await ApiSeed.GetAsync<AppDetail>(client, $"/api/v1/apps/{w.OnlyUAppId}");
        Assert.Equal(w.OnlyU.Name, only.Name);
        Assert.Equal(w.OnlyU.Developer, only.Developer);
        Assert.True(only.CreatedAt >= transition, $"ONLY-U was created at {only.CreatedAt:O}, before the transition at {transition:O}");
        var version = Assert.Single((await ApiSeed.GetAsync<Page<VersionDto>>(client, $"/api/v1/apps/{w.OnlyUAppId}/versions")).Items);
        Assert.True(version.FirstSeenAt >= transition, $"ONLY-U's version first seen at {version.FirstSeenAt:O}, before the transition at {transition:O}");
        Assert.Equal(w.OnlyU.Released, version.ReleaseDate);
        Assert.Equal(w.OnlyU.Changelog, version.Changelog);
        Assert.Equal(HttpStatusCode.OK, await StatusAsync(client, $"/api/v1/sources/{w.U}"));
        Assert.Contains(w.U, await PublicSourceIdsAsync(client));
        var shared1After = await ApiSeed.GetAsync<List<AppSourceDto>>(client, $"/api/v1/apps/{w.Shared1AppId}/sources");
        Assert.Equal(new[] { w.P1, w.U }.Order(), shared1After.Select(s => s.SourceId).Order());
        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
        {
            Assert.Equal(0, await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM SourceListingMetadata WHERE SourceId = @U", new { w.U }));
            Assert.Equal(0, await c.ExecuteScalarAsync<int>("SELECT UnlistedOnly FROM Applications WHERE Id = @id", new { id = w.OnlyUAppId }));
        }

        // The next publication carries U's listings.
        var published = await PublishAsync(factory);
        var repo = RepoJson(host, published.Generation!);
        Assert.Contains(w.OnlyU.Bundle, repo, StringComparison.Ordinal);
        Assert.Contains(w.OnlyU.DownloadUrl, repo, StringComparison.Ordinal);
    }
}
