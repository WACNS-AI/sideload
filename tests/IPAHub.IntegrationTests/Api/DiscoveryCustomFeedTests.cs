using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using IPAHub.Application.Publication;
using IPAHub.Application.Publication.Custom;
using IPAHub.Domain;
using IPAHub.Host.Api;
using IPAHub.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using static IPAHub.IntegrationTests.Api.ApiSeed;

namespace IPAHub.IntegrationTests.Api;

/// <summary>
/// X-Entries of /custom/{installer}.json and /custom/{installer}/{filters}.json against the real host and MySQL: the
/// header is the number of app entries the output really holds (after the exporter's own rules), on GET, HEAD and 304,
/// on both routes, and it is exposed to cross-origin readers. The custom-repo limiter allows 30 requests a minute per
/// client, so each test stays well below that.
/// </summary>
[Collection(PublicApiCollection.Name)]
public sealed class DiscoveryCustomFeedTests(MySqlFixture db) : IClassFixture<MySqlFixture>
{
    private readonly ApiSeed _seed = new(db);

    private static async Task PublishAsync(HostFactory factory)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var outcome = await scope.ServiceProvider.GetRequiredService<PublicationService>().PublishAsync(CancellationToken.None, force: true);
        Assert.True(outcome.Published, outcome.Error);
    }

    private static int Entries(HttpResponseMessage response)
    {
        var value = Assert.Single(response.Headers.GetValues(CustomRepoEndpoints.EntriesHeader));
        Assert.Matches("^(0|[1-9][0-9]*)$", value); // a plain non-negative integer, whatever the server culture
        return int.Parse(value, CultureInfo.InvariantCulture);
    }

    /// <summary>Both headers are named, so a page on another origin (and this site's builder) may read them.</summary>
    private static void AssertExposed(HttpResponseMessage response)
    {
        var exposed = Assert.Single(response.Headers.GetValues("Access-Control-Expose-Headers"))
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(["X-Entries", "X-Generation"], exposed);
        Assert.Equal("*", Assert.Single(response.Headers.GetValues("Access-Control-Allow-Origin")));
        Assert.NotEmpty(Assert.Single(response.Headers.GetValues("X-Generation")));
    }

    private static async Task<JsonElement> BodyAsync(HttpResponseMessage response)
    {
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.Clone();
    }

    /// <summary>A source with three listings: two variants that share one bundle ID, and one more application.</summary>
    private async Task<(long Source, string Token)> SeedSharedBundleAsync()
    {
        var t = Token();
        var source = await _seed.SourceAsync($"Feed {t}", RightsState.Permitted);
        var shared = $"com.{t}.shared";
        var other = $"com.{t}.other";
        await _seed.ObserveAsync(source,
            Listing(shared, $"{t} Shared", versions: Version(shared, "1.0", DateTimeOffset.UtcNow.AddDays(-5))),
            Listing(shared, $"{t} Shared Plus", variantKey: "plus", versions: Version(shared, "1.1", DateTimeOffset.UtcNow.AddDays(-1), host: "plus.example.com")),
            Listing(other, $"{t} Other", AppCategory.Utilities, versions: Version(other, "3.0", DateTimeOffset.UtcNow.AddDays(-2))));
        return (source, t);
    }

    [MySqlFact]
    public async Task X_Entries_is_the_number_of_entries_in_the_feed_on_both_routes()
    {
        using var factory = new HostFactory(db);
        using var client = factory.CreateClient();

        // Nothing is claimed without a feed: validation errors, unknown installers and "no publication yet" carry no count.
        foreach (var url in new[] { "/custom/altstore.json?limit=0", "/custom/altstore-full.json", "/custom/altstore.json" })
        {
            var refused = await client.GetAsync(url);
            Assert.False(refused.IsSuccessStatusCode);
            Assert.False(refused.Headers.Contains(CustomRepoEndpoints.EntriesHeader));
        }

        var (source, t) = await SeedSharedBundleAsync();
        await PublishAsync(factory);

        // Three listings were selected; AltStore and SideStore keep one entry per bundle ID, so their feeds hold two.
        foreach (var (installer, expected) in new[] { ("altstore", 2), ("sidestore", 2), ("livecontainer", 3), ("feather", 3), ("esign", 3) })
        {
            var response = await client.GetAsync($"/custom/{installer}.json?sources={source}");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var apps = (await BodyAsync(response)).GetProperty("apps");
            Assert.Equal(expected, apps.GetArrayLength());
            Assert.Equal(apps.GetArrayLength(), Entries(response));
            AssertExposed(response);
            var bundles = apps.EnumerateArray().Select(a => a.GetProperty("bundleIdentifier").GetString()).ToList();
            Assert.Equal(expected == 2 ? 1 : 2, bundles.Count(b => b == $"com.{t}.shared"));
        }

        // Scarlet groups its entries by section: the count is the sum over its arrays.
        var scarlet = await client.GetAsync($"/custom/scarlet.json?sources={source}");
        var sections = (await BodyAsync(scarlet)).EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.Array).ToList();
        Assert.Equal(3, sections.Sum(p => p.Value.GetArrayLength()));
        Assert.Equal(3, Entries(scarlet));

        // The path route is the same output: same count, same body, same ETag.
        var byQuery = await client.GetAsync($"/custom/altstore.json?sources={source}");
        var byPath = await client.GetAsync($"/custom/altstore/limit=1000_sources={source}.json");
        Assert.Equal(HttpStatusCode.OK, byPath.StatusCode);
        Assert.Equal(2, Entries(byPath));
        AssertExposed(byPath);
        Assert.Equal(byQuery.Headers.ETag, byPath.Headers.ETag);
        Assert.Equal(await byQuery.Content.ReadAsByteArrayAsync(), await byPath.Content.ReadAsByteArrayAsync());
        var livePath = await client.GetAsync($"/custom/livecontainer/limit=1000_sources={source}.json");
        Assert.Equal(3, Entries(livePath));
        Assert.Equal(3, (await BodyAsync(livePath)).GetProperty("apps").GetArrayLength());

        // The limit applies to the listings selected, the count is what was written.
        var limited = await client.GetAsync($"/custom/livecontainer/limit=1_sources={source}.json");
        Assert.Equal(1, Entries(limited));
        Assert.Equal(1, (await BodyAsync(limited)).GetProperty("apps").GetArrayLength());

        // A source id that lists nothing gives an empty feed, and says so.
        foreach (var url in new[] { "/custom/altstore.json?sources=987654321", "/custom/altstore/limit=1000_sources=987654321.json" })
        {
            var empty = await client.GetAsync(url);
            Assert.Equal(HttpStatusCode.OK, empty.StatusCode);
            Assert.Equal(0, Entries(empty));
            Assert.Equal(0, (await BodyAsync(empty)).GetProperty("apps").GetArrayLength());
            AssertExposed(empty);
        }

        // The whole catalog, unfiltered: still the length of the array.
        var all = await client.GetAsync("/custom/altstore.json");
        Assert.Equal((await BodyAsync(all)).GetProperty("apps").GetArrayLength(), Entries(all));
        Assert.True(Entries(all) >= 2);
    }

    [MySqlFact]
    public async Task X_Entries_is_sent_with_head_and_304_and_does_not_change_the_body_or_the_etag()
    {
        using var factory = new HostFactory(db);
        using var client = factory.CreateClient();
        var (source, _) = await SeedSharedBundleAsync();
        await PublishAsync(factory);

        foreach (var (url, expected) in new[]
                 {
                     ($"/custom/altstore.json?sources={source}", 2), ($"/custom/altstore/limit=1000_sources={source}.json", 2),
                     ($"/custom/livecontainer.json?sources={source}", 3), ($"/custom/livecontainer/limit=1000_sources={source}.json", 3),
                 })
        {
            var get = await client.GetAsync(url);
            Assert.Equal(HttpStatusCode.OK, get.StatusCode);
            var body = await get.Content.ReadAsByteArrayAsync();
            Assert.Equal(expected, Entries(get));
            var etag = get.Headers.ETag;
            Assert.NotNull(etag);

            // HEAD: the same headers, no body.
            var head = await client.SendAsync(new HttpRequestMessage(HttpMethod.Head, url));
            Assert.Equal(HttpStatusCode.OK, head.StatusCode);
            Assert.Equal(expected, Entries(head));
            AssertExposed(head);
            Assert.Equal(etag, head.Headers.ETag);
            Assert.Equal(body.Length, head.Content.Headers.ContentLength);
            Assert.Empty(await head.Content.ReadAsByteArrayAsync());

            // 304 to GET and to HEAD: the count is still there, so a cached feed can be described without a download.
            foreach (var method in new[] { HttpMethod.Get, HttpMethod.Head })
            {
                using var conditional = new HttpRequestMessage(method, url);
                conditional.Headers.IfNoneMatch.Add(etag!);
                var notModified = await client.SendAsync(conditional);
                Assert.Equal(HttpStatusCode.NotModified, notModified.StatusCode);
                Assert.Equal(expected, Entries(notModified));
                AssertExposed(notModified);
                Assert.Equal(etag, notModified.Headers.ETag);
                Assert.Empty(await notModified.Content.ReadAsByteArrayAsync());
            }

            // The ETag is still derived from generation, canonical query and content only, and the body is what it hashes:
            // the count is a header and changes neither.
            var parsed = url.Contains('?')
                ? CustomRepoQueryParser.Parse(Installer(url), QueryHelpers.ParseQuery(url[(url.IndexOf('?') + 1)..]))
                : CustomRepoQueryParser.ParsePath(Installer(url), url[(url.LastIndexOf('/') + 1)..^".json".Length]);
            Assert.True(parsed.IsValid);
            var generation = Assert.Single(get.Headers.GetValues("X-Generation"));
            var contentHash = Convert.ToHexStringLower(SHA256.HashData(body));
            var tag = SHA256.HashData(Encoding.UTF8.GetBytes(generation + "\n" + parsed.Query!.CacheKey + "\n" + contentHash));
            Assert.Equal(new EntityTagHeaderValue("\"" + Convert.ToHexStringLower(tag)[..32] + "\""), etag);
            Assert.Equal("application/json", get.Content.Headers.ContentType?.MediaType);
            Assert.Equal(TimeSpan.FromSeconds(300), get.Headers.CacheControl?.MaxAge);
            Assert.Equal($"<https://hub.test/custom/{Installer(url)}/limit=1000_sources={source}.json>; rel=\"canonical\"",
                Assert.Single(get.Headers.GetValues("Link")));
        }
    }

    private static string Installer(string url) => url.Split('/')[2].Split('.', '?')[0];
}
