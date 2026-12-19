using System.Net;
using System.Text;
using System.Text.Json;
using Dapper;
using IPAHub.Contracts;
using IPAHub.Domain;
using IPAHub.IntegrationTests.Infrastructure;
using static IPAHub.IntegrationTests.Api.ApiSeed;

namespace IPAHub.IntegrationTests.Api;

/// <summary>The public catalog API against real MySQL through the real host. Tests share one database, so each uses
/// unique tokens and filters by its own sources.</summary>
[Collection(PublicApiCollection.Name)]
public sealed class PublicCatalogApiTests(MySqlFixture db) : IClassFixture<MySqlFixture>
{
    private readonly ApiSeed _seed = new(db);

    [MySqlFact]
    public async Task A_merge_target_answers_on_every_app_endpoint()
    {
        using var factory = new HostFactory(db);
        using var client = factory.CreateClient();
        var t = Token();
        var good = await _seed.SourceAsync($"Merge good {t}", RightsState.Permitted);
        var bad = await _seed.SourceAsync($"Merge bad {t}", RightsState.Unknown);
        var target = $"com.{t}.target";
        var merged = $"com.{t}.merged";
        // The target's own listing is unpublished: it is public only through the application merged into it.
        await _seed.ObserveAsync(bad, Listing(target, $"{t} Target", versions: Version(target, "1.0", host: "bad.example.com")));
        await _seed.ObserveAsync(good, Listing(merged, $"{t} Merged", versions: Version(merged, "4.2", DateTimeOffset.UtcNow.AddDays(-1))));
        var targetId = await _seed.AppIdAsync(target);
        var mergedId = await _seed.AppIdAsync(merged);
        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
        {
            await c.ExecuteAsync("UPDATE Applications SET MergedIntoId = @targetId WHERE Id = @mergedId", new { targetId, mergedId });
            await c.ExecuteAsync("UPDATE CatalogState SET Revision = Revision + 1 WHERE Id = 1");
        }

        var detail = await GetAsync<AppDetail>(client, $"/api/v1/apps/{targetId}");
        Assert.Equal("4.2", Assert.Single(detail.Variants).LatestVersion);
        Assert.Equal("4.2", Assert.Single(await GetAsync<List<VariantDto>>(client, $"/api/v1/apps/{targetId}/variants")).LatestVersion);
        var versions = await GetAsync<Page<VersionDto>>(client, $"/api/v1/apps/{targetId}/versions");
        Assert.Equal(good, Assert.Single(Assert.Single(versions.Items).Downloads).SourceId);
        Assert.Equal([good], (await GetAsync<List<AppSourceDto>>(client, $"/api/v1/apps/{targetId}/sources")).Select(p => p.SourceId));
        Assert.Equal([targetId], (await GetAsync<Page<AppSummary>>(client, $"/api/v1/search?q={t}")).Items.Select(a => a.Id));
        Assert.Equal([targetId], (await GetAsync<Page<AppSummary>>(client, $"/api/v1/sources/{good}/apps")).Items.Select(a => a.Id));
        // The merged application's own id is not an application of its own: its details redirect to the target (the
        // client follows the 307), and its sub-resources do not exist.
        Assert.Equal(targetId, (await GetAsync<AppDetail>(client, $"/api/v1/apps/{mergedId}")).Id);
        foreach (var path in new[] { "/variants", "/versions", "/sources" })
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/v1/apps/{mergedId}{path}")).StatusCode);
    }

    [MySqlFact]
    public async Task Unpermitted_source_is_hidden_everywhere()
    {
        using var factory = new HostFactory(db);
        using var client = factory.CreateClient();
        var t = Token();
        var statsBefore = await GetAsync<StatisticsDto>(client, "/api/v1/statistics");

        var good = await _seed.SourceAsync($"Good {t}", RightsState.Permitted);
        var bad = await _seed.SourceAsync($"Bad {t}", RightsState.Unknown);
        var shared = $"com.{t}.shared";
        var hidden = $"com.{t}.hidden";
        await _seed.ObserveAsync(good, Listing(shared, $"{t} Shared", versions: Version(shared, "1.0", DateTimeOffset.UtcNow.AddDays(-2))));
        await _seed.ObserveAsync(bad,
            Listing(shared, $"{t} Shared", versions: Version(shared, "2.0", DateTimeOffset.UtcNow.AddDays(-1), host: "bad.example.com")),
            Listing(hidden, $"{t} Hidden", versions: Version(hidden, "9.0", DateTimeOffset.UtcNow)));
        var sharedId = await _seed.AppIdAsync(shared);
        var hiddenId = await _seed.AppIdAsync(hidden);

        // The mixed app shows only the permitted source's version, links and provenance.
        var detail = await GetAsync<AppDetail>(client, $"/api/v1/apps/{sharedId}");
        var variant = Assert.Single(detail.Variants);
        Assert.Equal("1.0", variant.LatestVersion);
        Assert.Equal(1, variant.VersionCount);
        var versions = await GetAsync<Page<VersionDto>>(client, $"/api/v1/apps/{sharedId}/versions");
        var v = Assert.Single(versions.Items);
        Assert.Equal("1.0", v.Version);
        var link = Assert.Single(v.Downloads);
        Assert.Equal(good, link.SourceId);
        Assert.DoesNotContain("bad.example.com", link.Url, StringComparison.Ordinal);
        var provenance = await GetAsync<List<AppSourceDto>>(client, $"/api/v1/apps/{sharedId}/sources");
        Assert.Equal([good], provenance.Select(p => p.SourceId));

        // The app only the unpermitted source lists does not exist publicly.
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/v1/apps/{hiddenId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/v1/apps/{hiddenId}/variants")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/v1/apps/{hiddenId}/versions")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/v1/apps/{hiddenId}/sources")).StatusCode);

        var search = await GetAsync<Page<AppSummary>>(client, $"/api/v1/search?q={t}");
        Assert.Equal([sharedId], search.Items.Select(a => a.Id));
        var summary = search.Items[0];
        Assert.Equal("1.0", summary.LatestVersion);
        Assert.Equal(1, summary.SourceCount);
        Assert.Equal("games", summary.Category);
        Assert.Empty((await GetAsync<Page<AppSummary>>(client, $"/api/v1/search?q={hidden}")).Items);
        Assert.Equal([sharedId], (await GetAsync<Page<AppSummary>>(client, $"/api/v1/apps?q={t}")).Items.Select(a => a.Id));
        // Freshness filters look at published versions only: the unpermitted 2.0 (1 day old) does not count.
        Assert.Empty((await GetAsync<Page<AppSummary>>(client, $"/api/v1/apps?q={t}&updatedWithin=1")).Items);
        Assert.Equal([sharedId], (await GetAsync<Page<AppSummary>>(client, $"/api/v1/apps?q={t}&updatedWithin=3")).Items.Select(a => a.Id));

        // The unpermitted source itself is invisible.
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/v1/sources/{bad}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/v1/sources/{bad}/health")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/v1/sources/{bad}/apps")).StatusCode);
        var sources = await GetAsync<Page<SourceSummary>>(client, $"/api/v1/sources?q={t}");
        Assert.Equal([good], sources.Items.Select(s => s.Id));
        Assert.Equal([sharedId], (await GetAsync<Page<AppSummary>>(client, $"/api/v1/sources/{good}/apps")).Items.Select(a => a.Id));

        // Updates feed: only the permitted 1.0.
        var updates = await GetAsync<Page<UpdateDto>>(client, "/api/v1/updates?limit=200");
        Assert.Contains(updates.Items, u => u.AppId == sharedId && u.Version == "1.0");
        Assert.DoesNotContain(updates.Items, u => u.AppId == hiddenId || u.Version == "2.0" && u.AppId == sharedId);

        // Statistics: exactly one app, variant, version, link and source more.
        var stats = await GetAsync<StatisticsDto>(client, "/api/v1/statistics");
        Assert.Equal(statsBefore.Applications + 1, stats.Applications);
        Assert.Equal(statsBefore.Variants + 1, stats.Variants);
        Assert.Equal(statsBefore.Versions + 1, stats.Versions);
        Assert.Equal(statsBefore.DownloadLinks + 1, stats.DownloadLinks);
        Assert.Equal(statsBefore.TotalSources + 1, stats.TotalSources);
        Assert.Equal(statsBefore.ActiveSources + 1, stats.ActiveSources);
        Assert.Equal(statsBefore.Categories.Single(c => c.Slug == "games").AppCount + 1, stats.Categories.Single(c => c.Slug == "games").AppCount);
    }

    [MySqlFact]
    public async Task Sources_filter_by_trust_and_page_by_entry_count()
    {
        using var factory = new HostFactory(db);
        using var client = factory.CreateClient();
        var t = Token();
        var low = await _seed.SourceAsync($"Alpha {t}", RightsState.Permitted, trust: TrustState.PublisherVerified);
        var high = await _seed.SourceAsync($"Beta {t}", RightsState.Permitted, trust: TrustState.PublisherVerified);
        var tied = await _seed.SourceAsync($"Gamma {t}", RightsState.Permitted, trust: TrustState.PublisherVerified);
        await _seed.SourceAsync($"Community {t}", RightsState.Permitted, trust: TrustState.CommunityReviewed);
        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
            await c.ExecuteAsync("UPDATE Sources SET EntryCount = 5 WHERE Id IN @ids", new { ids = new[] { high, tied } });

        var filter = $"/api/v1/sources?q={t}&trust=PublisherVerified";
        var first = await GetAsync<Page<SourceSummary>>(client, filter + "&sort=EntriesDesc&limit=1");
        Assert.Equal(high, Assert.Single(first.Items).Id);
        Assert.NotNull(first.NextCursor);
        var second = await GetAsync<Page<SourceSummary>>(client, filter + "&sort=EntriesDesc&cursor=" + first.NextCursor);
        Assert.Equal([tied, low], second.Items.Select(s => s.Id));
        var ascending = await GetAsync<Page<SourceSummary>>(client, filter + "&sort=EntriesAsc");
        Assert.Equal([low, high, tied], ascending.Items.Select(s => s.Id));
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync(filter + "&sort=EntriesAsc&cursor=" + first.NextCursor)).StatusCode);
    }

    [MySqlFact]
    public async Task Unapproved_quarantined_and_absent_listings_are_hidden()
    {
        using var factory = new HostFactory(db);
        using var client = factory.CreateClient();
        var t = Token();
        var pending = await _seed.SourceAsync($"Pending {t}", RightsState.Permitted, SourceStatus.PendingApproval);
        var quarantined = await _seed.SourceAsync($"Quarantined {t}", RightsState.Permitted, trust: TrustState.Quarantined);
        var offline = await _seed.SourceAsync($"Offline {t}", RightsState.Permitted, SourceStatus.Offline);
        await _seed.ObserveAsync(pending, Listing($"com.{t}.pending", $"{t} Pending"));
        await _seed.ObserveAsync(quarantined, Listing($"com.{t}.quarantined", $"{t} Quarantined"));
        await _seed.ObserveAsync(offline, Listing($"com.{t}.offline", $"{t} Offline"));

        var found = await GetAsync<Page<AppSummary>>(client, $"/api/v1/search?q={t}");
        Assert.Equal([$"com.{t}.offline"], found.Items.Select(a => a.BundleId));
        var sources = await GetAsync<Page<SourceSummary>>(client, $"/api/v1/sources?q={t}");
        Assert.Equal([offline], sources.Items.Select(s => s.Id));
        Assert.Equal("Offline", sources.Items[0].Status);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/v1/sources/{pending}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/v1/sources/{quarantined}")).StatusCode);

        // Absent beyond the grace period: hidden. Within it: still published.
        var appId = await _seed.AppIdAsync($"com.{t}.offline");
        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
            await c.ExecuteAsync("UPDATE VersionSources SET AbsentSince = @at WHERE SourceId = @offline", new { at = DateTime.UtcNow.AddDays(-1), offline });
        var withinGrace = await GetAsync<List<AppSourceDto>>(client, $"/api/v1/apps/{appId}/sources");
        Assert.True(Assert.Single(withinGrace).Absent);
        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
            await c.ExecuteAsync("UPDATE VersionSources SET AbsentSince = @at WHERE SourceId = @offline", new { at = DateTime.UtcNow.AddDays(-30), offline });
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/v1/apps/{appId}")).StatusCode);

        // A blocked link hides the listing too.
        var active = await _seed.SourceAsync($"Active {t}", RightsState.Permitted);
        await _seed.ObserveAsync(active, Listing($"com.{t}.blocked", $"{t} Blocked"));
        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
            await c.ExecuteAsync("UPDATE DownloadLinks SET State = 'Blocked' WHERE SourceId = @active", new { active });
        Assert.Empty((await GetAsync<Page<AppSummary>>(client, $"/api/v1/search?q={t}")).Items);
    }

    [MySqlFact]
    public async Task Pagination_is_stable_and_complete_for_every_sort()
    {
        using var factory = new HostFactory(db);
        using var client = factory.CreateClient();
        var t = Token();
        var src = await _seed.SourceAsync($"Paging {t}", RightsState.Permitted, score: 75.5m);
        // One observation: every app gets the same UpdatedAt/CreatedAt, so the id tie-break decides the order.
        await _seed.ObserveAsync(src, Enumerable.Range(0, 7).Select(i => Listing($"com.{t}.app{i}", i % 2 == 0 ? $"Same {t}" : $"App{i} {t}")).ToArray());

        foreach (var sort in new[] { "updated", "name", "score", "created" })
        foreach (var order in new[] { "asc", "desc" })
        {
            var seen = new List<long>();
            string? cursor = null;
            var pages = 0;
            do
            {
                var url = $"/api/v1/sources/{src}/apps?limit=3&sort={sort}&order={order}" + (cursor is null ? "" : "&cursor=" + cursor);
                var page = await GetAsync<Page<AppSummary>>(client, url);
                Assert.True(page.Items.Count <= 3);
                seen.AddRange(page.Items.Select(a => a.Id));
                cursor = page.NextCursor;
                pages++;
            } while (cursor is not null && pages < 10);

            Assert.Equal(3, pages);
            Assert.Equal(7, seen.Count);
            Assert.Equal(7, seen.Distinct().Count());
            // Same request again gives the same order.
            var all = await GetAsync<Page<AppSummary>>(client, $"/api/v1/sources/{src}/apps?limit=200&sort={sort}&order={order}");
            Assert.Equal(seen, all.Items.Select(a => a.Id));
            Assert.Null(all.NextCursor);
        }

        var byName = await GetAsync<Page<AppSummary>>(client, $"/api/v1/sources/{src}/apps?sort=name");
        Assert.Equal(byName.Items.Select(a => a.Name).Order(StringComparer.OrdinalIgnoreCase), byName.Items.Select(a => a.Name));
        Assert.All(byName.Items, a => Assert.Equal(75.5, a.QualityScore));
    }

    [MySqlFact]
    public async Task Versions_and_updates_paginate_newest_first()
    {
        using var factory = new HostFactory(db);
        using var client = factory.CreateClient();
        var t = Token();
        var src = await _seed.SourceAsync($"Versions {t}", RightsState.Permitted);
        var bundle = $"com.{t}.multi";
        var now = DateTimeOffset.UtcNow;
        await _seed.ObserveAsync(src, Listing(bundle, $"{t} Multi",
            versions: Enumerable.Range(1, 5).Select(i => Version(bundle, $"1.{i}", now.AddDays(-10 + i))).ToArray()));
        var appId = await _seed.AppIdAsync(bundle);

        var first = await GetAsync<Page<VersionDto>>(client, $"/api/v1/apps/{appId}/versions?limit=2");
        Assert.Equal(["1.5", "1.4"], first.Items.Select(v => v.Version));
        var second = await GetAsync<Page<VersionDto>>(client, $"/api/v1/apps/{appId}/versions?limit=2&cursor={first.NextCursor}");
        Assert.Equal(["1.3", "1.2"], second.Items.Select(v => v.Version));
        var third = await GetAsync<Page<VersionDto>>(client, $"/api/v1/apps/{appId}/versions?limit=2&cursor={second.NextCursor}");
        Assert.Equal(["1.1"], third.Items.Select(v => v.Version));
        Assert.Null(third.NextCursor);
        var dl = Assert.Single(third.Items[0].Downloads);
        Assert.Equal(1000, dl.SizeBytes);
        Assert.Equal("Unknown", dl.State);
        Assert.False(dl.Sha256Observed);

        var variant = Assert.Single(await GetAsync<List<VariantDto>>(client, $"/api/v1/apps/{appId}/variants"));
        Assert.Equal(5, variant.VersionCount);
        Assert.Equal("1.5", variant.LatestVersion);
        Assert.Equal(5, (await GetAsync<Page<VersionDto>>(client, $"/api/v1/apps/{appId}/versions?variant={variant.Id}")).Items.Count);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync($"/api/v1/apps/{appId}/versions?variant=999999999")).StatusCode);

        // Updates: a cursor walk returns this app's versions in release order without repeats.
        var mine = new List<string>();
        string? cursor = null;
        for (var i = 0; i < 50; i++)
        {
            var page = await GetAsync<Page<UpdateDto>>(client, "/api/v1/updates?days=30&limit=2" + (cursor is null ? "" : "&cursor=" + cursor));
            mine.AddRange(page.Items.Where(u => u.AppId == appId).Select(u => u.Version));
            cursor = page.NextCursor;
            if (cursor is null) break;
        }

        Assert.Equal(["1.5", "1.4", "1.3", "1.2", "1.1"], mine);
    }

    [MySqlFact]
    public async Task Filters_select_the_right_apps()
    {
        using var factory = new HostFactory(db);
        using var client = factory.CreateClient();
        var t = Token();
        var src = await _seed.SourceAsync($"Filters {t}", RightsState.Permitted);
        var verifiedSrc = await _seed.SourceAsync($"Verified {t}", RightsState.Permitted, trust: TrustState.PublisherVerified, score: 92m);
        await _seed.ObserveAsync(src,
            Listing($"com.{t}.game", $"{t} Game", AppCategory.Games, tags: ["Arcade"], versions: Version($"com.{t}.game", "1.0", null, "14.0")),
            Listing($"com.{t}.tool", $"{t} Tool", AppCategory.DeveloperTools, modification: ModificationType.Modified,
                versions: Version($"com.{t}.tool", "1.0", null, "16.2")),
            Listing($"com.{t}.nomin", $"{t} NoMin", AppCategory.Apps),
            Listing($"com.{t}.oddmin", $"{t} OddMin", AppCategory.Apps, versions: Version($"com.{t}.oddmin", "1.0", null, "iOS 14")));
        await _seed.ObserveAsync(verifiedSrc, Listing($"com.{t}.pub", $"{t} Pub", AppCategory.Apps));
        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
            await c.ExecuteAsync("UPDATE Variants v JOIN Applications a ON a.Id = v.ApplicationId SET v.ProvenanceState = 'Verified' WHERE a.CanonicalBundleId = @b",
                new { b = $"com.{t}.pub" });

        async Task<string[]> Bundles(string query) =>
            (await GetAsync<Page<AppSummary>>(client, $"/api/v1/apps?q={t}&limit=200&{query}")).Items.Select(a => a.BundleId).Order().ToArray();

        Assert.Equal([$"com.{t}.game"], await Bundles("category=games"));
        Assert.Equal([$"com.{t}.tool"], await Bundles("category=developer-tools"));
        Assert.Equal([$"com.{t}.game"], await Bundles("tag=arcade"));
        Assert.Equal([$"com.{t}.tool"], await Bundles("modification=modified"));
        Assert.Equal([$"com.{t}.game"], await Bundles("minOS=15"));
        Assert.Equal([$"com.{t}.game", $"com.{t}.tool"], await Bundles("minOS=17.0.1"));
        Assert.Equal([$"com.{t}.pub"], await Bundles("verified=true"));
        Assert.Equal([$"com.{t}.pub"], await Bundles("minScore=90"));
        Assert.Equal([$"com.{t}.pub"], await Bundles($"source={verifiedSrc}"));
        Assert.Equal(5, (await Bundles("updatedWithin=1")).Length);
        var pub = (await GetAsync<Page<AppSummary>>(client, $"/api/v1/apps?q={t}&verified=true")).Items.Single();
        Assert.True(pub.Verified);
        Assert.Equal(92, pub.QualityScore);
        Assert.Equal("developer-tools", (await GetAsync<Page<AppSummary>>(client, $"/api/v1/apps?q={t}&category=developer-tools")).Items.Single().Category);

        var categories = await GetAsync<List<CategoryDto>>(client, "/api/v1/categories");
        Assert.Contains(categories, c => c.Slug == "developer-tools" && c.AppCount >= 1);
        var tags = await GetAsync<List<TagDto>>(client, "/api/v1/tags");
        Assert.Contains(tags, x => x.Slug == "arcade" && x.Name == "Arcade" && x.AppCount >= 1);
    }

    [MySqlTheory]
    [InlineData("/api/v1/apps?category=nonsense")]
    [InlineData("/api/v1/apps?limit=0")]
    [InlineData("/api/v1/apps?limit=201")]
    [InlineData("/api/v1/apps?limit=abc")]
    [InlineData("/api/v1/apps?minScore=high")]
    [InlineData("/api/v1/apps?minScore=101")]
    [InlineData("/api/v1/apps?updatedWithin=-1")]
    [InlineData("/api/v1/apps?source=x1")]
    [InlineData("/api/v1/apps?sort=popularity")]
    [InlineData("/api/v1/apps?order=sideways")]
    [InlineData("/api/v1/apps?modification=hacked")]
    [InlineData("/api/v1/apps?minOS=fifteen")]
    [InlineData("/api/v1/apps?verified=maybe")]
    [InlineData("/api/v1/apps?q=a")]
    [InlineData("/api/v1/search")]
    [InlineData("/api/v1/search?q=a")]
    [InlineData("/api/v1/search?q=%20%20")]
    [InlineData("/api/v1/search?q=the%20of")]
    [InlineData("/api/v1/updates?days=0")]
    [InlineData("/api/v1/updates?category=nope")]
    [InlineData("/api/v1/sources?status=PendingApproval")]
    [InlineData("/api/v1/sources?status=Quarantined")]
    [InlineData("/api/v1/sources?limit=500")]
    [InlineData("/api/v1/apps?cursor=not-a-cursor")]
    [InlineData("/api/v1/apps?cursor=eyJzIjoiYXBwczp1cGRhdGVkOmRlc2MiLCJrIjoieCIsImkiOjF9")] // valid JSON, key not a timestamp
    [InlineData("/api/v1/sources?cursor=%21%21%21")]
    [InlineData("/api/v1/updates?cursor=AAAA")]
    public async Task Invalid_input_is_a_400_problem(string url)
    {
        using var factory = new HostFactory(db);
        using var client = factory.CreateClient();
        var resp = await client.GetAsync(url);
        var body = await resp.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        Assert.Equal("application/problem+json", resp.Content.Headers.ContentType?.MediaType);
        Assert.DoesNotContain("   at ", body, StringComparison.Ordinal); // no stack trace
        Assert.Equal(400, JsonDocument.Parse(body).RootElement.GetProperty("status").GetInt32());
    }

    [MySqlFact]
    public async Task Cursors_cannot_be_reused_across_sorts_or_apps()
    {
        using var factory = new HostFactory(db);
        using var client = factory.CreateClient();
        var t = Token();
        var src = await _seed.SourceAsync($"Cursor {t}", RightsState.Permitted);
        await _seed.ObserveAsync(src, Listing($"com.{t}.a", $"{t} A", versions: [Version($"com.{t}.a", "1"), Version($"com.{t}.a", "2")]),
            Listing($"com.{t}.b", $"{t} B", versions: [Version($"com.{t}.b", "1"), Version($"com.{t}.b", "2")]));
        var nameCursor = (await GetAsync<Page<AppSummary>>(client, $"/api/v1/sources/{src}/apps?sort=name&limit=1")).NextCursor;
        Assert.NotNull(nameCursor);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync($"/api/v1/sources/{src}/apps?sort=updated&limit=1&cursor={nameCursor}")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync($"/api/v1/sources/{src}/apps?sort=name&order=desc&cursor={nameCursor}")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync($"/api/v1/updates?cursor={nameCursor}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"/api/v1/sources/{src}/apps?sort=name&limit=1&cursor={nameCursor}")).StatusCode);

        var a = await _seed.AppIdAsync($"com.{t}.a");
        var b = await _seed.AppIdAsync($"com.{t}.b");
        var vCursor = (await GetAsync<Page<VersionDto>>(client, $"/api/v1/apps/{a}/versions?limit=1")).NextCursor;
        Assert.NotNull(vCursor);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync($"/api/v1/apps/{b}/versions?limit=1&cursor={vCursor}")).StatusCode);

        // A flipped character in the middle of the cursor is rejected or harmlessly decodes; it never 500s.
        var chars = nameCursor!.ToCharArray();
        chars[chars.Length / 2] = chars[chars.Length / 2] == 'A' ? 'B' : 'A';
        var tampered = await client.GetAsync($"/api/v1/sources/{src}/apps?sort=name&limit=1&cursor={new string(chars)}");
        Assert.True(tampered.StatusCode is HttpStatusCode.OK or HttpStatusCode.BadRequest, tampered.StatusCode.ToString());
        var forged = Convert.ToBase64String(Encoding.UTF8.GetBytes("{\"s\":\"apps:name:asc\",\"k\":\"x\",\"i\":-5}")).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync($"/api/v1/sources/{src}/apps?sort=name&cursor={forged}")).StatusCode);
    }

    [MySqlFact]
    public async Task Search_ranks_exact_bundle_first_and_survives_operators()
    {
        using var factory = new HostFactory(db);
        using var client = factory.CreateClient();
        var t = Token();
        var src = await _seed.SourceAsync($"Search {t}", RightsState.Permitted);
        await _seed.ObserveAsync(src,
            Listing($"com.{t}.other", $"{t} Exact Exact Helper", description: $"{t} exact exact exact"),
            Listing($"com.{t}.exact", $"Plain {t}"));

        var hits = await GetAsync<Page<AppSummary>>(client, $"/api/v1/search?q=com.{t}.exact");
        Assert.Equal($"com.{t}.exact", hits.Items[0].BundleId);
        Assert.Equal(2, hits.Items.Count);

        // Boolean-mode operators in user text are neutralised, never a 500.
        foreach (var q in new[] { $"+{t} -\"(x)\" ~y* @3 <z>", $"{t}\" OR 1=1 --", $"'{t}'; DROP TABLE Applications;", $"({t}" })
        {
            var resp = await client.GetAsync("/api/v1/search?q=" + Uri.EscapeDataString(q));
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        }

        Assert.Equal(2, (await GetAsync<Page<AppSummary>>(client, "/api/v1/search?q=" + Uri.EscapeDataString($"+{t} -\"(x)\""))).Items.Count);
        // Prefix match on a partial word.
        Assert.Equal(2, (await GetAsync<Page<AppSummary>>(client, $"/api/v1/search?q={t[..8]}")).Items.Count(a => a.BundleId.Contains(t, StringComparison.Ordinal)));
        // Search pagination.
        var p1 = await GetAsync<Page<AppSummary>>(client, $"/api/v1/search?q={t}&limit=1");
        var p2 = await GetAsync<Page<AppSummary>>(client, $"/api/v1/search?q={t}&limit=1&cursor={p1.NextCursor}");
        Assert.NotEqual(p1.Items[0].Id, p2.Items[0].Id);
        Assert.Null(p2.NextCursor);
    }

    [MySqlFact]
    public async Task Not_found_and_headers()
    {
        using var factory = new HostFactory(db);
        using var client = factory.CreateClient();
        foreach (var url in new[] { "/api/v1/apps/999999999", "/api/v1/apps/999999999/versions", "/api/v1/sources/999999999", "/api/v1/sources/999999999/apps" })
        {
            var resp = await client.GetAsync(url);
            Assert.Equal(HttpStatusCode.NotFound, resp.StatusCode);
            Assert.Equal("application/problem+json", resp.Content.Headers.ContentType?.MediaType);
            Assert.Contains("no-store", resp.Headers.CacheControl?.ToString() ?? "", StringComparison.Ordinal);
        }

        var ok = await client.GetAsync("/api/v1/categories");
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Equal("public, max-age=60", ok.Headers.CacheControl?.ToString());
        Assert.True(ok.Headers.Contains("X-Correlation-Id"));
        var cats = JsonSerializer.Deserialize<List<CategoryDto>>(await ok.Content.ReadAsStringAsync(), Json)!;
        Assert.Equal(["games", "apps", "emulators", "utilities", "developer-tools", "unknown"], cats.Select(c => c.Slug));

        var openApi = await client.GetStringAsync("/api/openapi/v1.json");
        Assert.Contains("/api/v1/apps", openApi, StringComparison.Ordinal);
        Assert.Contains("PublicListApps", openApi, StringComparison.Ordinal);
        Assert.Contains("/api/v1/sources/submit", openApi, StringComparison.Ordinal);
    }
}
