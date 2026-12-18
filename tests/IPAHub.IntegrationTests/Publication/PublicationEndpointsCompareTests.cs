using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using IPAHub.Application.Ports;
using IPAHub.Application.Publication;
using IPAHub.Domain;
using IPAHub.Host.Publication;
using IPAHub.IntegrationTests.Admin;
using IPAHub.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace IPAHub.IntegrationTests.Publication;

/// <summary>
/// GET /api/v1/admin/publications/compare against the real host and MySQL: per-file size, SHA-256 and entry-count
/// differences read from the two generations' manifests, admin.read only, and the 400/404/409 outcomes.
/// Generation names are unique per test because the class shares one database.
/// </summary>
public sealed class PublicationEndpointsCompareTests(MySqlFixture db) : IClassFixture<MySqlFixture>
{
    private const string Compare = PublicationCompareEndpoints.Route;

    private static string Sha(char c) => new(c, 64);

    private static string Manifest(string generation, int listings, params (string Path, long Size, string Sha, int Entries)[] files)
    {
        var list = string.Join(',', files.Select(f =>
            $$"""{"path":"{{f.Path}}","format":"altstore","filter":"all","size":{{f.Size}},"sha256":"{{f.Sha}}","entries":{{f.Entries}}}"""));
        return $$"""{"generation":"{{generation}}","catalogRevision":1,"manifestHash":"{{Sha('e')}}","listings":{{listings}},"files":[{{list}}]}""";
    }

    /// <summary>Seals a generation holding only <paramref name="manifest"/> and records its publication row; returns the id.</summary>
    private async Task<long> PublicationAsync(IPublicationStore store, string generation, string? manifest, string state = "Superseded")
    {
        if (manifest is not null)
            using (var staging = store.Begin(generation))
            {
                staging.WriteFile("manifest.json", s => s.Write(Encoding.UTF8.GetBytes(manifest)));
                staging.Seal();
            }

        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        return await c.ExecuteScalarAsync<long>("""
            INSERT INTO Publications (CatalogRevision, State, Generation, CreatedAt) VALUES (7, @state, @generation, UTC_TIMESTAMP(6));
            SELECT LAST_INSERT_ID();
            """, new { state, generation });
    }

    private static string Gen(string label) => $"{label}-{Guid.NewGuid():N}";

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage resp, HttpStatusCode expected)
    {
        var text = await resp.Content.ReadAsStringAsync();
        Assert.True(resp.StatusCode == expected, $"{(int)resp.StatusCode}: {text}");
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private static JsonElement File(JsonElement files, string path) =>
        files.EnumerateArray().Single(f => f.GetProperty("path").GetString() == path);

    [MySqlFact]
    public async Task Compares_two_generations_file_by_file()
    {
        using var factory = new HostFactory(db);
        var store = factory.Services.GetRequiredService<IPublicationStore>();
        var g1 = Gen("c1");
        var g2 = Gen("c2");
        var from = await PublicationAsync(store, g1, Manifest(g1, 10,
            ("repo.json", 1000, Sha('a'), 10), ("repo.games.json", 400, Sha('b'), 4), ("sources.json", 50, Sha('c'), 2)));
        var to = await PublicationAsync(store, g2, Manifest(g2, 12,
            ("repo.json", 1200, Sha('d'), 12), ("sources.json", 50, Sha('c'), 2), ("repo.esign.json", 900, Sha('f'), 12)), "Current");

        using var client = factory.ClientAs("auditor", "Auditor");
        using var resp = await client.GetAsync($"{Compare}?from={from}&to={to}");
        var body = await JsonAsync(resp, HttpStatusCode.OK);

        Assert.Equal(from, body.GetProperty("from").GetProperty("id").GetInt64());
        Assert.Equal(g1, body.GetProperty("from").GetProperty("generation").GetString());
        Assert.Equal("Superseded", body.GetProperty("from").GetProperty("state").GetString());
        Assert.Equal("Current", body.GetProperty("to").GetProperty("state").GetString());
        Assert.Equal(1450, body.GetProperty("from").GetProperty("totalBytes").GetInt64());
        Assert.Equal(2150, body.GetProperty("to").GetProperty("totalBytes").GetInt64());
        Assert.Equal(12, body.GetProperty("to").GetProperty("listings").GetInt32());
        Assert.Equal(3, body.GetProperty("to").GetProperty("fileCount").GetInt32());

        var summary = body.GetProperty("summary");
        Assert.Equal(1, summary.GetProperty("added").GetInt32());
        Assert.Equal(1, summary.GetProperty("removed").GetInt32());
        Assert.Equal(1, summary.GetProperty("changed").GetInt32());
        Assert.Equal(1, summary.GetProperty("unchanged").GetInt32());
        Assert.Equal(0, summary.GetProperty("unknown").GetInt32());
        Assert.Equal(700, summary.GetProperty("sizeDelta").GetInt64());
        Assert.False(summary.GetProperty("identical").GetBoolean());

        var files = body.GetProperty("files");
        Assert.Equal(["repo.esign.json", "repo.games.json", "repo.json", "sources.json"],
            files.EnumerateArray().Select(f => f.GetProperty("path").GetString()!).ToArray());

        var changed = File(files, "repo.json");
        Assert.Equal("Changed", changed.GetProperty("change").GetString());
        Assert.Equal(1000, changed.GetProperty("fromSize").GetInt64());
        Assert.Equal(1200, changed.GetProperty("toSize").GetInt64());
        Assert.Equal(200, changed.GetProperty("sizeDelta").GetInt64());
        Assert.Equal(Sha('a'), changed.GetProperty("fromSha256").GetString());
        Assert.Equal(Sha('d'), changed.GetProperty("toSha256").GetString());
        Assert.True(changed.GetProperty("shaChanged").GetBoolean());
        Assert.Equal(2, changed.GetProperty("entriesDelta").GetInt32());

        var added = File(files, "repo.esign.json");
        Assert.Equal("Added", added.GetProperty("change").GetString());
        Assert.Equal(JsonValueKind.Null, added.GetProperty("fromSize").ValueKind);
        Assert.Equal(JsonValueKind.Null, added.GetProperty("sizeDelta").ValueKind);
        Assert.Equal(JsonValueKind.Null, added.GetProperty("shaChanged").ValueKind);
        Assert.Equal(12, added.GetProperty("toEntries").GetInt32());

        var removed = File(files, "repo.games.json");
        Assert.Equal("Removed", removed.GetProperty("change").GetString());
        Assert.Equal(4, removed.GetProperty("fromEntries").GetInt32());
        Assert.Equal(JsonValueKind.Null, removed.GetProperty("toEntries").ValueKind);

        var same = File(files, "sources.json");
        Assert.Equal("Unchanged", same.GetProperty("change").GetString());
        Assert.False(same.GetProperty("shaChanged").GetBoolean());
        Assert.Equal(0, same.GetProperty("sizeDelta").GetInt64());

        // A publication compared with itself is identical.
        using var self = await client.GetAsync($"{Compare}?from={to}&to={to}");
        var selfBody = await JsonAsync(self, HttpStatusCode.OK);
        Assert.True(selfBody.GetProperty("summary").GetProperty("identical").GetBoolean());
        Assert.Equal(3, selfBody.GetProperty("summary").GetProperty("unchanged").GetInt32());
    }

    private sealed class TwoEditions(long firstSource) : IEditionCatalog
    {
        public IReadOnlyList<EditionDefinition> Editions { get; } =
        [
            new("repo.json", "altstore", new ExportFilter { Key = "all" }),
            new("repo.first.json", "altstore", new ExportFilter { Key = "first", SourceIds = new HashSet<long> { firstSource } }),
        ];
    }

    private static async Task<PublicationOutcome> PublishChangeAsync(WebApplicationFactory<Program> factory)
    {
        await factory.Services.GetRequiredService<ICatalogState>().MarkDirtyAsync(DateTimeOffset.UtcNow, CancellationToken.None);
        await using var scope = factory.Services.CreateAsyncScope();
        var outcome = await scope.ServiceProvider.GetRequiredService<PublicationService>().PublishAsync(CancellationToken.None, force: true);
        Assert.True(outcome.Published, outcome.Error);
        return outcome;
    }

    /// <summary>The manifests PublicationService really writes, not hand-written ones: if the writer's field names or
    /// hash format drifted from what the compare reads, sizes, hashes and entry counts would come back null (unknown).</summary>
    [MySqlFact]
    public async Task Compares_the_manifests_publication_service_writes()
    {
        using var host = new HostFactory(db);
        var first = AdminTestData.Unique("com.compare.first.");
        var second = AdminTestData.Unique("com.compare.second.");
        var (firstSource, _, _, _, _) = await AdminTestData.ListingAsync(db.Db, first);
        using var factory = host.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton<IEditionCatalog>(new TwoEditions(firstSource))));
        var store = factory.Services.GetRequiredService<IPublicationStore>();

        var before = await PublishChangeAsync(factory);
        await AdminTestData.ListingAsync(db.Db, second);
        var after = await PublishChangeAsync(factory);

        using var client = AdminTestData.Client(factory, "auditor", "Auditor");
        using var resp = await client.GetAsync($"{Compare}?from={before.PublicationId}&to={after.PublicationId}");
        var body = await JsonAsync(resp, HttpStatusCode.OK);

        Assert.Equal(before.Generation, body.GetProperty("from").GetProperty("generation").GetString());
        Assert.Equal(after.Generation, body.GetProperty("to").GetProperty("generation").GetString());
        foreach (var side in new[] { "from", "to" })
        {
            var s = body.GetProperty(side);
            Assert.Matches("^[0-9a-f]{64}$", s.GetProperty("manifestHash").GetString());
            Assert.Equal(JsonValueKind.Number, s.GetProperty("listings").ValueKind);
            Assert.Equal(JsonValueKind.Number, s.GetProperty("totalBytes").ValueKind);
        }

        Assert.Equal(1, body.GetProperty("to").GetProperty("listings").GetInt32() - body.GetProperty("from").GetProperty("listings").GetInt32());

        // Every value the compare reports is the real file's: size and SHA-256 of the bytes on disk.
        var files = body.GetProperty("files");
        Assert.Equal(["repo.first.json", "repo.json", PublicationService.SourcesFile],
            files.EnumerateArray().Select(f => f.GetProperty("path").GetString()!).ToArray());
        foreach (var f in files.EnumerateArray())
        {
            var path = f.GetProperty("path").GetString()!;
            foreach (var (side, generation) in new[] { ("from", before.Generation!), ("to", after.Generation!) })
            {
                var bytes = await System.IO.File.ReadAllBytesAsync(store.Resolve(generation, path)!);
                Assert.Equal(bytes.LongLength, f.GetProperty(side + "Size").GetInt64());
                Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(bytes)), f.GetProperty(side + "Sha256").GetString());
                Assert.Equal(JsonValueKind.Number, f.GetProperty(side + "Entries").ValueKind);
            }

            Assert.Contains(f.GetProperty("shaChanged").ValueKind, new[] { JsonValueKind.True, JsonValueKind.False });
            Assert.NotEqual("Unknown", f.GetProperty("change").GetString());
        }

        // The listing of the first source alone is byte-identical; the full repository and the source list gained one entry.
        var unchanged = File(files, "repo.first.json");
        Assert.Equal("Unchanged", unchanged.GetProperty("change").GetString());
        Assert.False(unchanged.GetProperty("shaChanged").GetBoolean());
        Assert.Equal(1, unchanged.GetProperty("toEntries").GetInt32());
        Assert.Equal(0, unchanged.GetProperty("entriesDelta").GetInt32());

        foreach (var path in new[] { "repo.json", PublicationService.SourcesFile })
        {
            var changed = File(files, path);
            Assert.Equal("Changed", changed.GetProperty("change").GetString());
            Assert.True(changed.GetProperty("shaChanged").GetBoolean());
            Assert.Equal(1, changed.GetProperty("entriesDelta").GetInt32());
            Assert.True(changed.GetProperty("sizeDelta").GetInt64() > 0);
        }

        var summary = body.GetProperty("summary");
        Assert.Equal(2, summary.GetProperty("changed").GetInt32());
        Assert.Equal(1, summary.GetProperty("unchanged").GetInt32());
        Assert.Equal(0, summary.GetProperty("unknown").GetInt32());
        Assert.Equal(0, summary.GetProperty("added").GetInt32() + summary.GetProperty("removed").GetInt32());
        Assert.Equal(body.GetProperty("to").GetProperty("totalBytes").GetInt64() - body.GetProperty("from").GetProperty("totalBytes").GetInt64(),
            summary.GetProperty("sizeDelta").GetInt64());
    }

    [MySqlFact]
    public async Task Requires_an_admin_role()
    {
        using var factory = new HostFactory(db);
        var store = factory.Services.GetRequiredService<IPublicationStore>();
        var g = Gen("a1");
        var id = await PublicationAsync(store, g, Manifest(g, 1, ("repo.json", 10, Sha('a'), 1)));
        var url = $"{Compare}?from={id}&to={id}";

        using var anonymous = factory.CreateClient();
        using (var resp = await anonymous.GetAsync(url)) Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);

        using var noRole = factory.ClientAs("visitor");
        using (var resp = await noRole.GetAsync(url)) Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);

        foreach (var role in new[] { "Auditor", "Moderator", "Operator", "Owner" })
        {
            using var c = factory.ClientAs("admin-" + role, role);
            using var resp = await c.GetAsync(url);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        }
    }

    [MySqlFact]
    public async Task Refuses_bad_ids_unknown_publications_and_missing_generations()
    {
        using var factory = new HostFactory(db);
        var store = factory.Services.GetRequiredService<IPublicationStore>();
        var g = Gen("b1");
        var ok = await PublicationAsync(store, g, Manifest(g, 1, ("repo.json", 10, Sha('a'), 1)));
        var pruned = await PublicationAsync(store, Gen("b2"), manifest: null, state: "Failed");
        var broken = Gen("b3");
        var notJson = await PublicationAsync(store, broken, "{ not json");
        using var client = factory.ClientAs("op", "Operator");

        foreach (var query in new[] { "", $"?from={ok}", $"?to={ok}", $"?from=abc&to={ok}", $"?from=0&to={ok}", $"?from=-1&to={ok}", $"?from={ok}&to=1.5" })
        {
            using var resp = await client.GetAsync(Compare + query);
            var problem = await JsonAsync(resp, HttpStatusCode.BadRequest);
            Assert.Contains("positive integers", problem.GetProperty("detail").GetString(), StringComparison.Ordinal);
        }

        using (var resp = await client.GetAsync($"{Compare}?from={ok}&to=999999999"))
            Assert.Contains("999999999 not found", (await JsonAsync(resp, HttpStatusCode.NotFound)).GetProperty("detail").GetString(), StringComparison.Ordinal);

        using (var resp = await client.GetAsync($"{Compare}?from={pruned}&to={ok}"))
            Assert.Contains("not on disk", (await JsonAsync(resp, HttpStatusCode.Conflict)).GetProperty("detail").GetString(), StringComparison.Ordinal);

        using (var resp = await client.GetAsync($"{Compare}?from={ok}&to={notJson}"))
            Assert.Contains("not valid JSON", (await JsonAsync(resp, HttpStatusCode.Conflict)).GetProperty("detail").GetString(), StringComparison.Ordinal);
    }

    [MySqlFact]
    public async Task The_host_maps_the_compare_route_exactly_once_and_describes_it()
    {
        using var factory = new HostFactory(db);
        using var client = factory.CreateClient();
        using var openApi = await client.GetAsync("/api/openapi/v1.json");
        Assert.Equal(HttpStatusCode.OK, openApi.StatusCode);
        var paths = JsonDocument.Parse(await openApi.Content.ReadAsStringAsync()).RootElement.GetProperty("paths");
        Assert.True(paths.TryGetProperty(Compare, out var compare));
        var get = compare.GetProperty("get");
        Assert.Equal("ComparePublications", get.GetProperty("operationId").GetString());

        // The ids bind as strings (for the endpoint's own 400) but are described as the contract requires them.
        var parameters = get.GetProperty("parameters").EnumerateArray().ToList();
        Assert.Equal(["from", "to"], parameters.Select(p => p.GetProperty("name").GetString()!).Order(StringComparer.Ordinal).ToArray());
        foreach (var p in parameters)
        {
            Assert.Equal("query", p.GetProperty("in").GetString());
            Assert.True(p.GetProperty("required").GetBoolean());
            var schema = p.GetProperty("schema");
            Assert.Equal("integer", schema.GetProperty("type").GetString());
            Assert.Equal("int64", schema.GetProperty("format").GetString());
            Assert.Equal(1, schema.GetProperty("minimum").GetInt32());
        }

        var responses = get.GetProperty("responses");
        foreach (var status in new[] { "200", "400", "401", "403", "404", "409" })
            Assert.True(responses.TryGetProperty(status, out _), status);

        var endpoints = factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(e => e.RoutePattern.RawText?.TrimEnd('/') == Compare)
            .ToList();
        var endpoint = Assert.Single(endpoints);
        Assert.Contains(HttpMethods.Get, endpoint.Metadata.GetRequiredMetadata<IHttpMethodMetadata>().HttpMethods);
    }
}

/// <summary>The pure manifest comparison: unknown values stay null and a missing hash never reads as "unchanged".</summary>
public sealed class PublicationManifestComparerTests
{
    private static PublicationRecord Record(long id, string generation) =>
        new(id, 3, PublicationState.Current, generation, null, null, 0, 0, new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero), null, null);

    private static PublicationManifest Parse(string json) => PublicationManifest.Parse(new MemoryStream(Encoding.UTF8.GetBytes(json)))!;

    [Fact]
    public async Task Mapping_the_compare_route_twice_adds_it_once()
    {
        await using var app = WebApplication.CreateSlimBuilder().Build();
        IEndpointRouteBuilder routes = app;
        app.MapPublicationCompare();
        Assert.Single(routes.DataSources);
        app.MapPublicationCompare();
        Assert.Single(routes.DataSources);
    }

    [Fact]
    public void Parse_keeps_unknown_values_null_and_skips_entries_without_a_path()
    {
        var m = Parse("""
            {"manifestHash":"NOT-A-HASH","files":[
              {"path":"repo.json","sha256":"ABCDEFABCDEFABCDEFABCDEFABCDEFABCDEFABCDEFABCDEFABCDEFABCDEFABCD"},
              {"path":"repo.json","size":5},
              {"size":3},
              {"path":"x.json","size":-1,"entries":"7","sha256":"short"}
            ]}
            """);
        Assert.Null(m.ManifestHash);
        Assert.Null(m.Listings);
        Assert.Equal(2, m.Files.Count);
        var repo = m.Files[0];
        Assert.Equal("abcdefabcdefabcdefabcdefabcdefabcdefabcdefabcdefabcdefabcdefabcd", repo.Sha256);
        Assert.Null(repo.Size); // the repeated path's size is not merged in
        var x = m.Files[1];
        Assert.Null(x.Size);
        Assert.Null(x.Entries);
        Assert.Null(x.Sha256);
    }

    [Fact]
    public void Parse_returns_null_for_a_document_that_is_not_a_manifest()
    {
        Assert.Null(PublicationManifest.Parse(new MemoryStream("[]"u8.ToArray())));
        Assert.Null(PublicationManifest.Parse(new MemoryStream("""{"files":{}}"""u8.ToArray())));
        Assert.ThrowsAny<JsonException>(() => PublicationManifest.Parse(new MemoryStream("{"u8.ToArray())));
    }

    [Fact]
    public void Missing_hashes_compare_by_size_and_entries_or_stay_unknown()
    {
        var from = Parse("""{"files":[{"path":"a.json","size":10,"entries":1},{"path":"b.json","size":10},{"path":"c.json"}]}""");
        var to = Parse("""{"files":[{"path":"a.json","size":12,"entries":1},{"path":"b.json","size":10},{"path":"c.json","size":4}]}""");
        var result = PublicationManifestComparer.Compare(Record(1, "g1"), from, Record(2, "g2"), to);

        Assert.Equal(["Changed", "Unknown", "Unknown"], result.Files.Select(f => f.Change).ToArray());
        Assert.All(result.Files, f => Assert.Null(f.ShaChanged));
        Assert.Equal(2, result.Files[0].SizeDelta);
        Assert.Null(result.Files[2].SizeDelta);
        Assert.Null(result.From.TotalBytes); // c.json's size is unknown on the "from" side
        Assert.Equal(26, result.To.TotalBytes);
        Assert.Null(result.Summary.SizeDelta);
        Assert.Equal(2, result.Summary.Unknown);
        Assert.False(result.Summary.Identical);
    }
}
