using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using IPAHub.Application.Publication;
using IPAHub.Application.Publication.PrivateFeed;
using IPAHub.Contracts;
using IPAHub.Contracts.Admin;
using IPAHub.Infrastructure.Persistence;
using IPAHub.Infrastructure.ReadModels;
using IPAHub.IntegrationTests.Api;
using IPAHub.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using static IPAHub.IntegrationTests.UnlistedAcceptance.Acceptance;

namespace IPAHub.IntegrationTests.UnlistedAcceptance;

/// <summary>
/// One database holding exactly the acceptance world (<see cref="MarkerWorld"/>), seeded, given a private feed token and
/// published once. The facts of <see cref="MarkerSweepTests"/> only read it, so they hold in any order. The token is
/// issued before the publication, so the files are built while a token exists. When the token cannot be issued
/// (the feed-token endpoint is missing) the error is kept and the token facts fail with it; the marker facts still run,
/// with a token stored for U directly through the foundation (<see cref="SourceRepository.SetFeedTokenAsync"/>), so the
/// public surfaces are still swept for a token and its hash that exist in the database.
/// </summary>
public sealed class MarkerSweepFixture : IAsyncLifetime
{
    public MySqlFixture Db { get; } = new();
    internal LogCapture Logs { get; } = new();
    internal MarkerWorld World { get; private set; } = null!;
    public HostFactory Host { get; private set; } = null!;
    public WebApplicationFactory<Program> Factory { get; private set; } = null!;
    internal IssuedToken? Token { get; private set; }
    public string? TokenError { get; private set; }

    /// <summary>The token U holds while the facts run: the issued one, or the one stored directly when none could be issued.</summary>
    public string HeldToken { get; private set; } = "";
    public string Generation { get; private set; } = "";

    public async Task InitializeAsync()
    {
        if (!MySqlFixture.Available) return;
        await Db.InitializeAsync();
        World = await MarkerWorld.SeedAsync(Db);
        Host = new HostFactory(Db);
        Factory = Acceptance.Host(Host, Logs);
        using (var owner = As(Factory, "owner", "Owner"))
        {
            try
            {
                Token = await IssueTokenAsync(owner, World.U, expectRotated: false);
            }
            catch (Exception e) when (e is Xunit.Sdk.XunitException or JsonException or KeyNotFoundException or InvalidOperationException)
            {
                TokenError = e.Message;
            }
        }

        if (Token is not null)
        {
            HeldToken = Token.Token;
        }
        else
        {
            var stored = PrivateFeedToken.Generate();
            await using var c = await Db.Db.OpenAsync(CancellationToken.None);
            await using var tx = await c.BeginTransactionAsync();
            await SourceRepository.SetFeedTokenAsync(c, tx, World.U, stored.Hash, stored.Prefix, DateTime.UtcNow, CancellationToken.None);
            await tx.CommitAsync();
            HeldToken = stored.Token;
        }

        var outcome = await PublishAsync(Factory);
        Generation = outcome.Generation!;
    }

    public async Task DisposeAsync()
    {
        if (!MySqlFixture.Available) return;
        Factory?.Dispose();
        Host?.Dispose();
        await Db.DisposeAsync();
    }

    /// <summary>The forbidden strings: marker, U's name and URL, and (once issued) the token and its hash.</summary>
    internal IReadOnlyList<(string Label, string Value)> Forbidden => World.Forbidden(
        ("the feed token", HeldToken),
        ("the feed token's hash", PrivateFeedToken.Hash(HeldToken)),
        ("the feed token's prefix", PrivateFeedToken.PrefixOf(HeldToken)));

    internal IssuedToken RequireToken()
    {
        Assert.True(Token is not null, "No private feed token could be issued for U: " + TokenError);
        return Token!;
    }
}

/// <summary>
/// The marker sweep (design section 12, D11): the marker of the approved Unlisted source U, its name and URL, its feed token
/// and the token's hash appear on no public surface, while every private feed carries U's own statements.
/// </summary>
[Collection(PublicApiCollection.Name)]
public sealed class MarkerSweepTests(MarkerSweepFixture fx) : IClassFixture<MarkerSweepFixture>
{
    private MarkerWorld W => fx.World;

    [MySqlFact]
    public async Task The_public_api_shows_nothing_of_the_unlisted_source()
    {
        using var client = Anonymous(fx.Factory);
        var bad = fx.Forbidden;
        var marker = W.Marker;
        var missing = W.U + 100_000;

        // Application lists, with and without everything that could select U.
        await SweepAsync(client, "/api/v1/apps", HttpStatusCode.OK, bad);
        var byMarker = await SweepAsync(client, $"/api/v1/apps?q={marker}", HttpStatusCode.OK, bad);
        Assert.Empty(JsonSerializer.Deserialize<Page<AppSummary>>(byMarker, ApiSeed.Json)!.Items);
        foreach (var sort in AppListQuery.SortNames)
            foreach (var order in AppListQuery.OrderNames)
                await SweepAsync(client, $"/api/v1/apps?sort={sort}&order={order}&limit=100", HttpStatusCode.OK, bad);
        using (var missingSource = await client.GetAsync($"/api/v1/apps?source={missing}"))
        {
            var bySource = await SweepAsync(client, $"/api/v1/apps?source={W.U}", missingSource.StatusCode, bad);
            if (missingSource.StatusCode == HttpStatusCode.OK)
                Assert.Empty(JsonSerializer.Deserialize<Page<AppSummary>>(bySource, ApiSeed.Json)!.Items);
        }

        // The public apps: all five, never U's ONLY-U.
        var all = JsonSerializer.Deserialize<Page<AppSummary>>(await SweepAsync(client, "/api/v1/apps?limit=100", HttpStatusCode.OK, bad), ApiSeed.Json)!;
        Assert.Equal(new[] { W.A1AppId, W.B1AppId, W.B2AppId, W.Shared1AppId, W.Shared2AppId }.Order(), all.Items.Select(a => a.Id).Order());

        // SHARED-1 (U first) and SHARED-2 (P1 first): the public source's own values only.
        foreach (var (appId, pub, isUFirst) in new[] { (W.Shared1AppId, W.PubShared1, true), (W.Shared2AppId, W.PubShared2, false) })
        {
            var detail = JsonSerializer.Deserialize<AppDetail>(await SweepAsync(client, $"/api/v1/apps/{appId}", HttpStatusCode.OK, bad), ApiSeed.Json)!;
            Assert.Equal(pub.Name, detail.Name);
            Assert.Equal(pub.Developer, detail.Developer);
            Assert.Null(detail.Subtitle); // P1 states none; U's subtitle must not fill it
            Assert.Equal(pub.Description, detail.Description);
            Assert.Equal(pub.IconUrl, detail.IconUrl);
            Assert.Equal(pub.Category == IPAHub.Domain.AppCategory.Games ? "games" : "utilities", detail.Category);
            Assert.Empty(detail.Screenshots);
            Assert.Equal(pub.Tags, detail.Tags);
            Assert.Equal(pub.Name, Assert.Single(detail.Variants).Label);
            if (isUFirst)
                Assert.True(detail.CreatedAt >= W.T1.AddSeconds(-1),
                    $"SHARED-1 was created at {detail.CreatedAt:O}, before P1 first observed it at {W.T1:O}: U's earlier time leaked");

            await SweepAsync(client, $"/api/v1/apps/{appId}/variants", HttpStatusCode.OK, bad);
            var versions = JsonSerializer.Deserialize<Page<VersionDto>>(
                await SweepAsync(client, $"/api/v1/apps/{appId}/versions", HttpStatusCode.OK, bad), ApiSeed.Json)!;
            var v = Assert.Single(versions.Items);
            Assert.Equal(pub.Version, v.Version);
            Assert.Equal(pub.Released, v.ReleaseDate);
            Assert.Null(v.MinOS);
            Assert.Null(v.Changelog);
            if (isUFirst)
                Assert.True(v.FirstSeenAt >= W.T1.AddSeconds(-1), $"SHARED-1 version first seen at {v.FirstSeenAt:O}: U's earlier time leaked");
            var link = Assert.Single(v.Downloads);
            Assert.Equal(W.P1, link.SourceId);
            Assert.Equal(pub.DownloadUrl, link.Url);
            Assert.Equal(pub.Size, link.SizeBytes);
            var provenance = JsonSerializer.Deserialize<List<AppSourceDto>>(
                await SweepAsync(client, $"/api/v1/apps/{appId}/sources", HttpStatusCode.OK, bad), ApiSeed.Json)!;
            Assert.Equal([W.P1], provenance.Select(p => p.SourceId));
        }

        // ONLY-U does not exist publicly.
        foreach (var path in new[] { "", "/variants", "/versions", "/sources" })
            await SweepAsync(client, $"/api/v1/apps/{W.OnlyUAppId}{path}", HttpStatusCode.NotFound, bad);

        // Search, by marker and by U's own app name.
        Assert.Empty(JsonSerializer.Deserialize<Page<AppSummary>>(
            await SweepAsync(client, $"/api/v1/search?q={marker}", HttpStatusCode.OK, bad), ApiSeed.Json)!.Items);
        Assert.Empty(JsonSerializer.Deserialize<Page<AppSummary>>(
            await SweepAsync(client, $"/api/v1/search?q={Uri.EscapeDataString(W.OnlyU.Name)}", HttpStatusCode.OK, bad), ApiSeed.Json)!.Items);

        // Facets and feeds.
        var categories = JsonSerializer.Deserialize<List<CategoryDto>>(await SweepAsync(client, "/api/v1/categories", HttpStatusCode.OK, bad), ApiSeed.Json)!;
        Assert.Equal(0, categories.FirstOrDefault(c => c.Slug == "emulators")?.AppCount ?? 0); // U states Emulators for all three
        await SweepAsync(client, "/api/v1/tags", HttpStatusCode.OK, bad);
        await SweepAsync(client, "/api/v1/updates?limit=200", HttpStatusCode.OK, bad);

        // Sources: every page, the text filter, the summary.
        var ids = new List<long>();
        string? cursor = null;
        do
        {
            var page = JsonSerializer.Deserialize<Page<SourceSummary>>(await SweepAsync(client,
                "/api/v1/sources?limit=1" + (cursor is null ? "" : "&cursor=" + Uri.EscapeDataString(cursor)), HttpStatusCode.OK, bad), ApiSeed.Json)!;
            ids.AddRange(page.Items.Select(s => s.Id));
            cursor = page.NextCursor;
        }
        while (cursor is not null);
        Assert.Equal(new[] { W.P1, W.P2 }.Order(), ids.Order());
        Assert.Empty(JsonSerializer.Deserialize<Page<SourceSummary>>(
            await SweepAsync(client, $"/api/v1/sources?q={marker}", HttpStatusCode.OK, bad), ApiSeed.Json)!.Items);
        var summary = JsonSerializer.Deserialize<SourcesSummaryDto>(await SweepAsync(client, "/api/v1/sources/summary", HttpStatusCode.OK, bad), ApiSeed.Json)!;
        Assert.Equal(MarkerWorld.PublicSources, summary.Total);
        Assert.Equal(MarkerWorld.PublicSources, summary.Matching);
        await SweepAsync(client, $"/api/v1/sources/summary?q={marker}", HttpStatusCode.OK, bad);

        // U's own source routes: the answer a nonexistent id gets.
        foreach (var path in new[] { "", "/health", "/apps" })
        {
            var hidden = await SweepAsync(client, $"/api/v1/sources/{W.U}{path}", HttpStatusCode.NotFound, bad);
            var none = await SweepAsync(client, $"/api/v1/sources/{missing}{path}", HttpStatusCode.NotFound, bad);
            AssertSameProblem($"/api/v1/sources/{{U}}{path}", none, hidden);
        }

        // Statistics and status: the numbers of the public seed alone.
        var stats = JsonSerializer.Deserialize<StatisticsDto>(await SweepAsync(client, "/api/v1/statistics", HttpStatusCode.OK, bad), ApiSeed.Json)!;
        Assert.Equal(MarkerWorld.PublicApps, stats.Applications);
        Assert.Equal(MarkerWorld.PublicApps, stats.Variants);
        Assert.Equal(MarkerWorld.PublicApps, stats.Versions);
        Assert.Equal(MarkerWorld.PublicApps, stats.DownloadLinks);
        Assert.Equal(MarkerWorld.PublicSources, stats.ActiveSources);
        Assert.Equal(MarkerWorld.PublicSources, stats.TotalSources);
        Assert.Equal(0, stats.Categories.FirstOrDefault(c => c.Slug == "emulators")?.AppCount ?? 0);
        foreach (var url in new[] { "/api/v1/status", "/status.json" })
        {
            var status = JsonSerializer.Deserialize<StatusDto>(await SweepAsync(client, url, HttpStatusCode.OK, bad), ApiSeed.Json)!;
            Assert.Equal(MarkerWorld.PublicSources, status.SourcesActive);
            Assert.Equal(0, status.SourcesDegraded);
            Assert.Equal(0, status.SourcesOffline);
        }

        await SweepAsync(client, "/api/v1/publications", HttpStatusCode.OK, bad);
        var repositories = JsonSerializer.Deserialize<List<RepositoryLinkDto>>(
            await SweepAsync(client, "/api/v1/repositories", HttpStatusCode.OK, bad), ApiSeed.Json)!;
        Assert.Equal(MarkerWorld.PublicApps, repositories.Single(r => r.Url.EndsWith("/repo.json", StringComparison.Ordinal)).Entries);
    }

    private static void AssertSameProblem(string surface, string expected, string actual)
    {
        var e = JsonDocument.Parse(expected).RootElement;
        var a = JsonDocument.Parse(actual).RootElement;
        var ignored = new HashSet<string>(StringComparer.Ordinal) { "traceId", "instance", "correlationId" };
        var eProps = e.EnumerateObject().Where(p => !ignored.Contains(p.Name)).ToDictionary(p => p.Name, p => p.Value.ToString());
        var aProps = a.EnumerateObject().Where(p => !ignored.Contains(p.Name)).ToDictionary(p => p.Name, p => p.Value.ToString());
        Assert.True(eProps.OrderBy(p => p.Key).SequenceEqual(aProps.OrderBy(p => p.Key)),
            $"{surface}: the unlisted source's 404 differs from a nonexistent id's: {actual} vs {expected}");
    }

    [MySqlFact]
    public async Task The_openapi_document_does_not_describe_the_private_route_or_leak()
    {
        using var client = Anonymous(fx.Factory);
        var doc = await SweepAsync(client, "/api/openapi/v1.json", HttpStatusCode.OK, fx.Forbidden);
        var paths = JsonDocument.Parse(doc).RootElement.GetProperty("paths").EnumerateObject().Select(p => p.Name).ToList();
        Assert.DoesNotContain(paths, p => p.StartsWith(PrivateFeedRoutes.Prefix, StringComparison.OrdinalIgnoreCase));
    }

    [MySqlFact]
    public async Task The_openapi_document_describes_the_feed_token_admin_route_like_the_other_admin_routes()
    {
        using var client = Anonymous(fx.Factory);
        var doc = await SweepAsync(client, "/api/openapi/v1.json", HttpStatusCode.OK, fx.Forbidden);
        var paths = JsonDocument.Parse(doc).RootElement.GetProperty("paths").EnumerateObject().Select(p => p.Name).ToList();
        // The new admin routes appear like the existing admin routes do.
        if (paths.Contains("/api/v1/admin/sources/{id}"))
        {
            Assert.Contains("/api/v1/admin/sources/{id}/feed-token", paths);
            Assert.Contains("/api/v1/admin/sources/{id}/feed-token/revoke", paths);
        }
    }

    [MySqlFact]
    public async Task No_published_file_on_disk_or_served_contains_the_unlisted_source()
    {
        var bad = fx.Forbidden;
        // Every file of every generation (and the pointers), decompressing the .gz and .br siblings.
        var publications = Path.Combine(fx.Host.StorageRoot, "publications");
        var files = FilesUnder(publications).ToList();
        Assert.Contains(files, f => f.Path.Replace('\\', '/') == $"generations/{fx.Generation}/repo.json");
        Assert.Contains(files, f => f.Path.Replace('\\', '/') == $"generations/{fx.Generation}/sources.json");
        Assert.Contains(files, f => f.Path.Replace('\\', '/') == $"generations/{fx.Generation}/{IPAHub.Application.Publication.Custom.PublishedCatalogSnapshot.RelativePath}");
        Assert.Contains(files, f => f.Path.EndsWith(".br", StringComparison.Ordinal));
        foreach (var (path, text) in files) AssertNoLeak($"file publications/{path}", text, bad);

        // The public sources are in the files (the sweep is not vacuous).
        var repo = files.Single(f => f.Path.Replace('\\', '/') == $"generations/{fx.Generation}/repo.json").Text;
        Assert.Contains(W.A1.Bundle, repo, StringComparison.Ordinal);
        Assert.Contains(W.PubShared1.DownloadUrl, repo, StringComparison.Ordinal);

        // Served: every file /api/v1/repositories names, sources.json and manifest.json, live and under /g/{generation}/.
        using var client = Anonymous(fx.Factory);
        var repositories = JsonSerializer.Deserialize<List<RepositoryLinkDto>>(await client.GetStringAsync("/api/v1/repositories"), ApiSeed.Json)!;
        var names = repositories.Select(r => new Uri(r.Url).AbsolutePath.TrimStart('/')).ToHashSet(StringComparer.Ordinal);
        var manifest = JsonDocument.Parse(await SweepAsync(client, "/manifest.json", HttpStatusCode.OK, bad)).RootElement;
        foreach (var f in manifest.GetProperty("files").EnumerateArray())
        {
            var path = f.GetProperty("path").GetString()!;
            if (!path.Contains('/', StringComparison.Ordinal)) names.Add(path);
        }

        names.Add("sources.json");
        names.Add("manifest.json");
        Assert.Contains("repo.json", names);
        foreach (var name in names.Order(StringComparer.Ordinal))
        {
            await SweepAsync(client, "/" + name, HttpStatusCode.OK, bad);
            await SweepAsync(client, $"/g/{fx.Generation}/{name}", HttpStatusCode.OK, bad);
        }
    }

    [MySqlFact]
    public async Task Custom_feeds_never_contain_the_unlisted_source_even_when_asked_for_it()
    {
        var bad = fx.Forbidden;
        var missing = W.U + 100_000;
        var pair = string.Join(',', new[] { W.U, W.P1 }.Order().Select(x => x.ToString(CultureInfo.InvariantCulture)));
        // The custom-repo budget is 30 requests a minute per host and not configurable: six requests per installer, so
        // the seven installers are split over two fresh hosts (each with its own limiter).
        foreach (var chunk in InstallerKeys.All.Chunk(4))
        {
            using var factory = Acceptance.Host(fx.Host);
            using var client = Anonymous(factory);
            foreach (var installer in chunk)
            {
                var unfiltered = await SweepAsync(client, $"/custom/{installer}.json", HttpStatusCode.OK, bad);
                Assert.Contains(W.A1.Bundle, unfiltered, StringComparison.Ordinal);

                var byQuery = await SweepAsync(client, $"/custom/{installer}.json?sources={W.U}", HttpStatusCode.OK, bad);
                var byPath = await SweepAsync(client, $"/custom/{installer}/sources={W.U}.json", HttpStatusCode.OK, bad);
                var none = await SweepAsync(client, $"/custom/{installer}.json?sources={missing}", HttpStatusCode.OK, bad);
                foreach (var (form, body) in new[] { ("query", byQuery), ("path", byPath) })
                {
                    Assert.True(FeedEntries(installer, JsonDocument.Parse(body).RootElement).Count == 0,
                        $"/custom/{installer} sources=U ({form} form) lists entries: {Clip(body)}");
                    Assert.True(WithoutIdentity(body) == WithoutIdentity(none),
                        $"/custom/{installer} sources=U ({form} form) differs from a nonexistent id: {Clip(body)} vs {Clip(none)}");
                }

                foreach (var url in new[] { $"/custom/{installer}.json?sources={pair}", $"/custom/{installer}/sources={pair}.json" })
                {
                    var mixed = await SweepAsync(client, url, HttpStatusCode.OK, bad);
                    Assert.Contains(W.A1.Bundle, mixed, StringComparison.Ordinal);
                }
            }
        }
    }

    /// <summary>A feed body without the members that name the query (identifier, sourceURL), for comparing two filters.</summary>
    private static string WithoutIdentity(string body)
    {
        var root = JsonDocument.Parse(body).RootElement;
        return JsonSerializer.Serialize(root.EnumerateObject()
            .Where(p => p.Name is not ("identifier" or "sourceURL"))
            .ToDictionary(p => p.Name, p => p.Value));
    }

    [MySqlFact]
    public async Task Submitting_the_unlisted_url_is_answered_like_a_new_url()
    {
        using var client = Anonymous(fx.Factory);
        var bad = fx.Forbidden;
        using var fresh = await client.PostAsJsonAsync("/api/v1/sources/submit",
            new { url = $"https://{W.Run}.never-seen.example.com/feed.json", rightsConfirmed = true }, ApiSeed.Json);
        using var hidden = await client.PostAsJsonAsync("/api/v1/sources/submit", new { url = W.UUrl, rightsConfirmed = true }, ApiSeed.Json);
        var freshBody = await fresh.Content.ReadAsStringAsync();
        var hiddenBody = await hidden.Content.ReadAsStringAsync();
        Assert.True(fresh.StatusCode == HttpStatusCode.Accepted, $"A never-seen URL: {(int)fresh.StatusCode} {freshBody}");
        Assert.True(hidden.StatusCode == fresh.StatusCode, $"U's URL got {(int)hidden.StatusCode} ({hiddenBody}), a new URL {(int)fresh.StatusCode}");
        AssertNoLeak("POST /api/v1/sources/submit with U's URL", hiddenBody, bad);
        var f = JsonDocument.Parse(freshBody).RootElement;
        var h = JsonDocument.Parse(hiddenBody).RootElement;
        Assert.Equal(f.EnumerateObject().Select(p => p.Name).Order(), h.EnumerateObject().Select(p => p.Name).Order());
        Assert.Equal(f.GetProperty("state").GetString(), h.GetProperty("state").GetString());
        Assert.Equal(f.GetProperty("message").GetString(), h.GetProperty("message").GetString());
    }

    [MySqlFact]
    public async Task Admin_lists_and_audit_rows_never_carry_the_token_or_its_hash()
    {
        var token = fx.RequireToken();
        var secrets = new List<(string, string)> { ("the feed token", token.Token), ("the feed token's hash", PrivateFeedToken.Hash(token.Token)) };
        using var owner = As(fx.Factory, "owner", "Owner");
        var urls = new List<string>
        {
            $"{AdminBase}/sources?limit=100",
            $"{AdminBase}/sources?visibility=Unlisted",
            $"{AdminBase}/sources/{W.U}",
            $"{AdminBase}/sources/{W.U}/history",
            $"{AdminBase}/audit?limit=200",
            $"{AdminBase}/audit?targetType=Source&targetId={W.U}",
            $"{AdminBase}/overview",
        };
        foreach (var url in urls) await SweepAsync(owner, url, HttpStatusCode.OK, secrets);

        // The prefix is shown, the source is Unlisted.
        var dto = JsonDocument.Parse(await owner.GetStringAsync($"{AdminBase}/sources/{W.U}")).RootElement;
        Assert.Equal(SourceVisibilities.Unlisted, dto.GetProperty("visibility").GetString());
        Assert.Equal(token.Prefix, dto.GetProperty("privateFeed").GetProperty("prefix").GetString());
        var unlisted = JsonDocument.Parse(await owner.GetStringAsync($"{AdminBase}/sources?visibility=Unlisted")).RootElement;
        Assert.Equal([W.U], unlisted.GetProperty("items").EnumerateArray().Select(s => s.GetProperty("id").GetInt64()));
        var audit = JsonDocument.Parse(await owner.GetStringAsync($"{AdminBase}/audit?targetType=Source&targetId={W.U}")).RootElement;
        Assert.Contains(audit.GetProperty("items").EnumerateArray(), a => a.GetProperty("action").GetString() == "source.feed_token.create");
    }

    [MySqlFact]
    public async Task Shared_rows_hold_the_marker_only_in_the_placeholder_bundle_id_and_name()
    {
        var marker = W.Marker;
        foreach (var table in new[] { "Applications", "Variants", "Versions", "Developers", "Tags", "Screenshots", "ApplicationTags", "ApplicationTagSources" })
        {
            foreach (var row in await RowsAsync(fx.Db, table))
            {
                var isPlaceholder = table == "Applications" && row["CanonicalBundleId"] == W.OnlyU.Bundle;
                foreach (var (column, value) in row)
                {
                    if (value is null || !value.Contains(marker, StringComparison.OrdinalIgnoreCase)) continue;
                    if (isPlaceholder && column is "CanonicalBundleId" or "Name" && value == W.OnlyU.Bundle) continue;
                    Assert.Fail($"{table}.{column} holds the marker: '{value}' (row {string.Join(", ", row.Select(kv => kv.Key + "=" + kv.Value))})");
                }
            }
        }

        // The placeholder: named by its bundle id, nothing U stated, flagged.
        var only = (await RowsAsync(fx.Db, "Applications")).Single(r => r["CanonicalBundleId"] == W.OnlyU.Bundle);
        Assert.Equal(W.OnlyU.Bundle, only["Name"]);
        Assert.Null(only["DeveloperId"]);
        Assert.Null(only["Subtitle"]);
        Assert.Null(only["Description"]);
        Assert.Null(only["IconUrl"]);
        Assert.Null(only["DisplaySourceId"]);
        Assert.True(only["UnlistedOnly"] is "1" or "True", $"ONLY-U is not flagged as a placeholder: UnlistedOnly = {only["UnlistedOnly"]}");
        // U holds no tag attributions and no screenshots.
        Assert.DoesNotContain(await RowsAsync(fx.Db, "ApplicationTagSources"), r => r["SourceId"] == W.U.ToString(CultureInfo.InvariantCulture));
        Assert.DoesNotContain(await RowsAsync(fx.Db, "Screenshots"), r => r["SourceId"] == W.U.ToString(CultureInfo.InvariantCulture));
    }

    [MySqlFact]
    public async Task Every_private_feed_carries_the_unlisted_sources_own_statements()
    {
        var token = fx.RequireToken();
        using var client = Anonymous(fx.Factory);
        var identifierBase = fx.Factory.Services.GetRequiredService<IOptions<PublicationOptions>>().Value.RepositoryIdentifier;
        var publicUrls = W.P1Apps.Concat(W.P2Apps).Select(a => a.DownloadUrl).ToList();
        foreach (var feed in token.Feeds)
        {
            var installer = feed.Installer;
            var path = new Uri(feed.Url).AbsolutePath;
            var surface = $"private feed {installer}";
            using var get = await client.GetAsync(path);
            var bytes = await get.Content.ReadAsByteArrayAsync();
            var body = System.Text.Encoding.UTF8.GetString(bytes);
            Assert.True(get.StatusCode == HttpStatusCode.OK, $"{surface}: {(int)get.StatusCode} {Clip(body)}");
            Assert.Equal("application/json", get.Content.Headers.ContentType?.MediaType);
            Assert.Equal("utf-8", get.Content.Headers.ContentType?.CharSet);
            AssertPrivateHeaders(surface, get);

            var root = JsonDocument.Parse(body).RootElement;
            var entries = FeedEntries(installer, root);
            Assert.Equal(new[] { W.OnlyU.Bundle, W.Shared1.Bundle, W.Shared2.Bundle }.Order(StringComparer.Ordinal), entries.Keys.Order(StringComparer.Ordinal));
            foreach (var app in W.UApps) AssertStated(surface, installer, entries[app.Bundle], app);
            foreach (var url in publicUrls) Assert.DoesNotContain(url, body, StringComparison.Ordinal);

            // Identity: the source's own name, a per-source identifier, the secret URL as sourceURL and nowhere else.
            if (installer == InstallerKeys.Scarlet)
            {
                Assert.Equal(W.UName, root.GetProperty("META").GetProperty("repoName").GetString());
                Assert.DoesNotContain(token.Token, body, StringComparison.OrdinalIgnoreCase);
            }
            else
            {
                Assert.Equal(W.UName, root.GetProperty("name").GetString());
                Assert.Equal($"{identifierBase}.private.{W.U}.{installer}", root.GetProperty("identifier").GetString());
                Assert.Equal(feed.Url, root.GetProperty("sourceURL").GetString());
                var occurrences = (body.Length - body.Replace(token.Token, "", StringComparison.OrdinalIgnoreCase).Length) / token.Token.Length;
                Assert.True(occurrences == 1, $"{surface}: the token appears {occurrences} times; only sourceURL may carry it");
                if (root.TryGetProperty("website", out var website))
                    Assert.DoesNotContain("/private", website.GetString(), StringComparison.OrdinalIgnoreCase);
            }

            Assert.DoesNotContain(PrivateFeedToken.Hash(token.Token), body, StringComparison.OrdinalIgnoreCase);

            // HEAD: the same answer without a body.
            using var head = await client.SendAsync(new HttpRequestMessage(HttpMethod.Head, path));
            Assert.Equal(HttpStatusCode.OK, head.StatusCode);
            AssertPrivateHeaders(surface + " (HEAD)", head);
            Assert.Equal(get.Content.Headers.ContentType?.ToString(), head.Content.Headers.ContentType?.ToString());
            Assert.Equal(bytes.Length, head.Content.Headers.ContentLength);
            Assert.Empty(await head.Content.ReadAsByteArrayAsync());

            // A query string is ignored.
            using var withQuery = await client.GetAsync(path + "?sources=1&limit=1");
            Assert.Equal(HttpStatusCode.OK, withQuery.StatusCode);
            Assert.Equal(bytes, await withQuery.Content.ReadAsByteArrayAsync());
        }

        Assert.Equal(InstallerKeys.All.Count, token.Feeds.Count);
    }

    [MySqlFact]
    public async Task Wrong_tokens_and_installers_get_one_constant_404()
    {
        var token = fx.RequireToken();
        using var client = Anonymous(fx.Factory);
        var baseline = await NotFoundAsync(client, FeedPath(RandomToken(), InstallerKeys.AltStore), "a well-formed random token");
        var cases = new[]
        {
            (FeedPath(RandomToken(), InstallerKeys.Scarlet), "another random token, other installer"),
            ("/private/ihf_xyz/altstore.json", "a malformed token"),
            ("/private/not-a-token/feather.json", "a token without the marker"),
            (FeedPath(token.Token, "altstore-full"), "the right token with an unknown installer"),
            (FeedPath(token.Token, "nonexistent"), "the right token with a nonexistent installer"),
            (FeedPath(token.Token[..^1] + (token.Token[^1] == '0' ? '1' : '0'), InstallerKeys.AltStore), "the right token with one character changed"),
        };
        foreach (var (path, what) in cases)
        {
            var (body, headers) = await NotFoundAsync(client, path, what);
            Assert.True(body.SequenceEqual(baseline.Body), $"{what}: body differs from a random token's");
            Assert.True(headers.SequenceEqual(baseline.Headers),
                $"{what}: headers differ: {string.Join("; ", headers)} vs {string.Join("; ", baseline.Headers)}");
        }

        // The right token in upper case is the same token.
        using var upper = await client.GetAsync(FeedPath(token.Token.ToUpperInvariant(), InstallerKeys.AltStore));
        Assert.Equal(HttpStatusCode.OK, upper.StatusCode);
    }

    internal static async Task<(byte[] Body, SortedDictionary<string, string> Headers)> NotFoundAsync(HttpClient client, string path, string what)
    {
        using var r = await client.GetAsync(path);
        var body = await r.Content.ReadAsByteArrayAsync();
        Assert.True(r.StatusCode == HttpStatusCode.NotFound, $"{what}: expected 404, got {(int)r.StatusCode}");
        Assert.Equal(NotFoundBody, System.Text.Encoding.UTF8.GetString(body));
        Assert.Equal("application/problem+json", r.Content.Headers.ContentType?.MediaType);
        AssertPrivateHeaders(what, r);
        return (body, ComparableHeaders(r));
    }

    [MySqlFact]
    public async Task Captured_logs_never_contain_a_token_or_its_hash()
    {
        var token = fx.RequireToken();
        using var client = Anonymous(fx.Factory);
        var random = RandomToken();
        // Requests of this fact (the other facts' requests are captured too, whatever order they ran in).
        (await client.GetAsync(FeedPath(token.Token, InstallerKeys.AltStore))).Dispose();
        (await client.SendAsync(new HttpRequestMessage(HttpMethod.Head, FeedPath(token.Token, InstallerKeys.KSign)))).Dispose();
        (await client.GetAsync(FeedPath(random, InstallerKeys.Feather))).Dispose();
        (await client.GetAsync(FeedPath(token.Token, "nonexistent") + "?x=" + token.Token)).Dispose();
        (await client.PostAsync(FeedPath(token.Token, InstallerKeys.AltStore), null)).Dispose(); // 405

        AssertLogsClean("the marker sweep", fx.Logs, [token.Token, random]);
    }
}
