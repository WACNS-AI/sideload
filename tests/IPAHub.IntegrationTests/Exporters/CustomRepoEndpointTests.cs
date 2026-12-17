using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using IPAHub.Application.Ingestion;
using IPAHub.Application.Ports;
using IPAHub.Application.Publication;
using IPAHub.Domain;
using IPAHub.Host.Api;
using IPAHub.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace IPAHub.IntegrationTests.Exporters;

/// <summary>
/// /custom/{installer}.json against the real host and MySQL: validation 400s, 404 for unknown installers, 503 before
/// the first publication, the limit cap, ETag/304 and HEAD. The custom-repo limiter allows 30 requests a minute per
/// client, so each factory stays well below that.
/// </summary>
public sealed class CustomRepoEndpointTests(MySqlFixture db) : IClassFixture<MySqlFixture>
{
    /// <summary>
    /// The public API module will call AddCustomRepos/MapCustomRepos; until it is wired this test registers the
    /// services and maps the endpoint in its own router in front of the host pipeline (rate limiter included). That
    /// router answers /custom/* first and is excluded from the OpenAPI description; the endpoint has no name, so a
    /// second mapping by the module adds no duplicate name.
    /// </summary>
    private sealed class MapCustomReposFirst : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.UseRouting();
            app.UseRateLimiter();
            app.UseEndpoints(e =>
            {
                // Kept out of the OpenAPI description so it never duplicates the module's own mapping there.
                var group = e.MapGroup("");
                group.ExcludeFromDescription();
                group.MapCustomRepos();
            });
            next(app);
        };
    }

    private sealed class FakeFetcher : ISafeFetcher
    {
        public string Body { get; set; } = "{}";

        public Task<FetchResponse> GetAsync(FetchRequest request, CancellationToken ct)
        {
            var bytes = Encoding.UTF8.GetBytes(Body);
            return Task.FromResult(new FetchResponse
            {
                Status = FetchStatus.Ok,
                HttpStatus = 200,
                Body = bytes,
                ContentHash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)),
            });
        }

        public Task<LinkProbeResult> ProbeAsync(string url, TimeSpan deadline, CancellationToken ct) => throw new NotSupportedException();
    }

    private WebApplicationFactory<Program> Factory(HostFactory host, FakeFetcher fetcher) =>
        host.WithWebHostBuilder(b => b.ConfigureTestServices(services =>
        {
            services.AddCustomRepos();
            services.AddCustomRepos(); // idempotent, as the module will call it too
            services.AddTransient<IStartupFilter, MapCustomReposFirst>();
            services.RemoveAll<ISafeFetcher>();
            services.AddSingleton<ISafeFetcher>(fetcher);
        }));

    private static string Doc(string prefix, int count) => JsonSerializer.Serialize(new
    {
        name = "Fixture",
        identifier = "com.fixture." + prefix,
        apps = Enumerable.Range(1, count).Select(i => new
        {
            name = $"App {prefix} {i}",
            bundleIdentifier = $"com.{prefix}.app{i}",
            developerName = "Dev",
            iconURL = $"https://cdn.example.com/{prefix}/{i}.png",
            category = i == 1 ? "games" : "utilities",
            versions = new[] { new { version = "1." + i, date = $"2026-11-{10 + i:00}", downloadURL = $"https://dl.example.com/{prefix}/{i}.ipa", size = 1000 + i } },
        }),
    });

    private static async Task SeedAndPublishAsync(IServiceProvider services, FakeFetcher fetcher, string prefix)
    {
        await using var scope = services.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var id = await sp.GetRequiredService<ISourceRepository>().InsertAsync(new SourceRecord
        {
            Name = "Fixture " + prefix,
            CanonicalUrl = $"https://src.example.com/{prefix}.json",
            Status = SourceStatus.Active,
            TrustState = TrustState.Unreviewed,
            RightsState = RightsState.Permitted,
            ActivityTier = ActivityTier.Normal,
            CreatedAt = DateTimeOffset.UtcNow,
        }, CancellationToken.None);
        fetcher.Body = Doc(prefix, 3);
        var run = await sp.GetRequiredService<IngestionService>().RunAsync(id, "test", CancellationToken.None);
        Assert.Equal(FetchOutcome.Changed, run.Outcome);
        var pub = await sp.GetRequiredService<PublicationService>().PublishAsync(CancellationToken.None, force: true);
        Assert.True(pub.Published, pub.Error);
    }

    private static async Task<JsonElement> ProblemAsync(HttpResponseMessage r)
    {
        Assert.Equal("application/problem+json", r.Content.Headers.ContentType?.MediaType);
        using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync());
        return doc.RootElement.Clone();
    }

    [MySqlFact]
    public async Task Validates_filters_and_serves_cacheable_output()
    {
        var prefix = "cr" + Guid.NewGuid().ToString("N")[..8];
        var fetcher = new FakeFetcher();
        using var host = new HostFactory(db);
        using var factory = Factory(host, fetcher);
        using var client = factory.CreateClient();

        // Validation happens before anything else, even before the first publication.
        var tooMany = await client.GetAsync("/custom/feather.json?limit=1001");
        Assert.Equal(HttpStatusCode.BadRequest, tooMany.StatusCode);
        Assert.True((await ProblemAsync(tooMany)).GetProperty("errors").TryGetProperty("limit", out _));

        var unknownParam = await client.GetAsync("/custom/feather.json?limit=5&format=xml&updatedWithin=0");
        Assert.Equal(HttpStatusCode.BadRequest, unknownParam.StatusCode);
        var errors = (await ProblemAsync(unknownParam)).GetProperty("errors");
        Assert.True(errors.TryGetProperty("format", out _));
        Assert.True(errors.TryGetProperty("updatedWithin", out _));

        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/custom/feather.json?limit=1&limit=2")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/custom/altstore-full.json")).StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("/custom/feather.json")).StatusCode);

        await SeedAndPublishAsync(factory.Services, fetcher, prefix);

        // The limit caps the listings.
        var one = await client.GetAsync("/custom/livecontainer.json?limit=1");
        Assert.Equal(HttpStatusCode.OK, one.StatusCode);
        Assert.Equal("application/json", one.Content.Headers.ContentType?.MediaType);
        Assert.Equal(1, JsonDocument.Parse(await one.Content.ReadAsStringAsync()).RootElement.GetProperty("apps").GetArrayLength());
        var etag = one.Headers.ETag;
        Assert.NotNull(etag);
        Assert.False(etag!.IsWeak);
        Assert.True(one.Headers.CacheControl!.Public);
        Assert.Equal(TimeSpan.FromSeconds(300), one.Headers.CacheControl.MaxAge);

        // Conditional GET, also with an equivalent spelling of the same query.
        foreach (var url in new[] { "/custom/livecontainer.json?limit=1", "/custom/LiveContainer.json?LIMIT=1&verified=false" })
        {
            using var conditional = new HttpRequestMessage(HttpMethod.Get, url);
            conditional.Headers.IfNoneMatch.Add(etag);
            var notModified = await client.SendAsync(conditional);
            Assert.Equal(HttpStatusCode.NotModified, notModified.StatusCode);
            Assert.Equal(etag, notModified.Headers.ETag);
        }

        // A stale ETag gets the full body; an invalid query is still a 400, never a 304.
        using (var stale = new HttpRequestMessage(HttpMethod.Get, "/custom/livecontainer.json?limit=1"))
        {
            stale.Headers.IfNoneMatch.Add(new EntityTagHeaderValue("\"0000\""));
            Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(stale)).StatusCode);
        }

        using (var invalid = new HttpRequestMessage(HttpMethod.Get, "/custom/livecontainer.json?limit=0"))
        {
            invalid.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Any);
            Assert.Equal(HttpStatusCode.BadRequest, (await client.SendAsync(invalid)).StatusCode);
        }

        // Filters reach the catalog: our three apps, one of them a game.
        var all = JsonDocument.Parse(await client.GetStringAsync("/custom/esign.json?limit=1000")).RootElement;
        var ours = all.GetProperty("apps").EnumerateArray().Where(a => a.GetProperty("bundleIdentifier").GetString()!.StartsWith($"com.{prefix}.", StringComparison.Ordinal)).ToList();
        Assert.Equal(3, ours.Count);
        Assert.Equal("https://hub.test/custom/esign.json?limit=1000", all.GetProperty("sourceURL").GetString());

        var games = JsonDocument.Parse(await client.GetStringAsync("/custom/scarlet.json?categories=games")).RootElement;
        Assert.Contains(games.GetProperty("Games").EnumerateArray(), a => a.GetProperty("bundleID").GetString() == $"com.{prefix}.app1");
        Assert.False(games.TryGetProperty("Other", out _));

        // The host's OpenAPI document still builds with the extra router in place.
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/openapi/v1.json")).StatusCode);

        // HEAD answers headers only.
        var head = await client.SendAsync(new HttpRequestMessage(HttpMethod.Head, "/custom/livecontainer.json?limit=1"));
        Assert.Equal(HttpStatusCode.OK, head.StatusCode);
        Assert.Equal(etag, head.Headers.ETag);
        Assert.Empty(await head.Content.ReadAsByteArrayAsync());
    }
}
