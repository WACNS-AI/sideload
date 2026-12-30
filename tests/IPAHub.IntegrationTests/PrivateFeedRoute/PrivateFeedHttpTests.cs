using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using IPAHub.Application.Publication.PrivateFeed;
using IPAHub.Contracts;
using IPAHub.Domain;
using IPAHub.Host.Shared;
using IPAHub.IntegrationTests.Api;
using IPAHub.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Serilog.Core;
using Serilog.Events;
using Serilog.Formatting.Compact;

namespace IPAHub.IntegrationTests.PrivateFeedRoute;

/// <summary>The secret route over HTTP: answers, the uniform 404, headers on every status, rate limits and the logs.</summary>
[Collection(PublicApiCollection.Name)]
public sealed class PrivateFeedHttpTests(MySqlFixture db) : IClassFixture<MySqlFixture>
{
    private const string NotFoundBody = """{"type":"about:blank","title":"Not found","status":404}""";
    private const string TooManyBody = """{"type":"about:blank","title":"Too many requests","status":429}""";

    private static readonly string[] Forbidden =
        ["Access-Control-Allow-Origin", "Link", "ETag", "Last-Modified", "X-Generation", "X-Entries"];

    private static readonly DateTimeOffset Released = new(2026, 3, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>Receives every log event of the host after the logger pipeline (redaction included).</summary>
    private sealed class CapturingSink : ILogEventSink
    {
        public ConcurrentQueue<LogEvent> Events { get; } = new();

        public void Emit(LogEvent logEvent) => Events.Enqueue(logEvent);

        public IReadOnlyList<string> Rendered()
        {
            var formatter = new CompactJsonFormatter();
            return Events.Select(e =>
            {
                using var w = new StringWriter();
                formatter.Format(e, w);
                return w.ToString();
            }).ToList();
        }
    }

    private sealed class ThrowingReader : IPrivateFeedReader
    {
        public Task<PrivateFeedCatalog?> LoadAsync(long sourceId, DateTimeOffset now, CancellationToken ct) =>
            throw new InvalidOperationException("The private reader failed on purpose.");
    }

    /// <summary>A token store that holds every lookup until <see cref="Release"/>; counts the lookups that reached it.</summary>
    private sealed class GatedTokenStore : IPAHub.Application.Ports.ISourceFeedTokenStore
    {
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _arrived;

        public int Arrived => Volatile.Read(ref _arrived);

        public void Release() => _gate.TrySetResult();

        public async Task<IPAHub.Application.Ports.SourceRecord?> FindByFeedTokenHashAsync(string tokenHash, CancellationToken ct)
        {
            Interlocked.Increment(ref _arrived);
            await _gate.Task.WaitAsync(ct);
            return null;
        }
    }

    /// <summary>A host with generous budgets unless a test sets them (all requests of TestServer share one network).</summary>
    private static WebApplicationFactory<Program> Host(HostFactory factory, int perMinute = 100_000, int failures = 100_000,
        Action<IServiceCollection>? services = null) =>
        factory.WithWebHostBuilder(b =>
        {
            b.UseSetting(PrivateFeedRateLimiting.PerMinuteKey, perMinute.ToString(System.Globalization.CultureInfo.InvariantCulture));
            b.UseSetting(PrivateFeedRateLimiting.FailuresPerWindowKey, failures.ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (services is not null) b.ConfigureTestServices(services);
        });

    /// <summary>An approved unlisted source with one stated listing and a token.</summary>
    private async Task<(long Id, string Token, string Marker)> UnlistedWithTokenAsync(PrivateFeedSeed seed)
    {
        var m = PrivateFeedSeed.Marker();
        var id = await seed.SourceAsync("Unlisted " + m, SourceVisibility.Unlisted);
        var bundle = $"com.{m}.app";
        await seed.ObserveAsync(id, PrivateFeedSeed.Listing(bundle, "Private App " + m, "priv",
            PrivateFeedSeed.Version(bundle, "1.0", "priv", Released, "16.0", 4242, new string('c', 64), "notes " + m)));
        return (id, await seed.SetTokenAsync(id), m);
    }

    private static void AssertPrivateHeaders(HttpResponseMessage r, string what)
    {
        Assert.Equal("private, no-store", Header(r, "Cache-Control"));
        Assert.Equal("noindex, nofollow", Header(r, "X-Robots-Tag"));
        Assert.Equal("no-referrer", Header(r, "Referrer-Policy"));
        foreach (var name in Forbidden) Assert.True(Header(r, name) is null, $"{what}: {name} = {Header(r, name)}");
        Assert.DoesNotContain("public", Header(r, "Cache-Control") ?? "", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The header as sent (not as HttpClient re-renders it after parsing).</summary>
    private static string? Header(HttpResponseMessage r, string name) =>
        r.Headers.NonValidated.TryGetValues(name, out var v) ? string.Join(", ", v)
        : r.Content.Headers.NonValidated.TryGetValues(name, out var c) ? string.Join(", ", c) : null;

    /// <summary>Every header and its value, Date and the correlation id left out.</summary>
    private static string HeaderSet(HttpResponseMessage r) => string.Join("\n",
        r.Headers.Concat(r.Content.Headers)
            .Where(h => !h.Key.Equals("Date", StringComparison.OrdinalIgnoreCase) && !h.Key.Equals("X-Correlation-Id", StringComparison.OrdinalIgnoreCase))
            .Select(h => h.Key.ToLowerInvariant() + ": " + string.Join(", ", h.Value))
            .Order(StringComparer.Ordinal));

    private static Task<HttpResponseMessage> Send(HttpClient client, HttpMethod method, string url) => client.SendAsync(new HttpRequestMessage(method, url));

    [MySqlFact]
    public async Task Every_installer_answers_with_the_sources_own_listings_and_HEAD_matches()
    {
        var seed = new PrivateFeedSeed(db);
        var (id, token, m) = await UnlistedWithTokenAsync(seed);
        using var factory = new HostFactory(db);
        using var host = Host(factory);
        using var client = host.CreateClient();

        foreach (var installer in InstallerKeys.All)
        {
            var path = PrivateFeedRoutes.Path(token, installer);
            using var get = await client.GetAsync(path);
            var body = await get.Content.ReadAsByteArrayAsync();
            Assert.True(get.StatusCode == HttpStatusCode.OK, $"{installer}: {(int)get.StatusCode} {Encoding.UTF8.GetString(body)}");
            Assert.Equal("application/json; charset=utf-8", Header(get, "Content-Type"));
            Assert.Equal(body.Length.ToString(System.Globalization.CultureInfo.InvariantCulture), Header(get, "Content-Length"));
            AssertPrivateHeaders(get, installer);

            var text = Encoding.UTF8.GetString(body);
            Assert.Contains("Private App " + m, text, StringComparison.Ordinal);
            Assert.DoesNotContain("/repo.", text, StringComparison.Ordinal);
            Assert.DoesNotContain("/custom/", text, StringComparison.Ordinal);
            using (var doc = JsonDocument.Parse(body))
            {
                if (doc.RootElement.TryGetProperty("sourceURL", out var sourceUrl))
                    Assert.Equal("https://hub.test" + path, sourceUrl.GetString());
                if (doc.RootElement.TryGetProperty("identifier", out var identifier))
                    Assert.Equal($"com.wacns.sideload.private.{id}.{installer}", identifier.GetString());
                if (doc.RootElement.TryGetProperty("name", out var name)) Assert.Equal("Unlisted " + m, name.GetString());
            }

            using var head = await Send(client, HttpMethod.Head, path);
            Assert.Equal(HttpStatusCode.OK, head.StatusCode);
            Assert.Empty(await head.Content.ReadAsByteArrayAsync());
            Assert.Equal(HeaderSet(get), HeaderSet(head));

            // A query string changes nothing; the token is matched in any letter case.
            using var withQuery = await client.GetAsync(path + "?sources=1&categories=games&token=x");
            Assert.Equal(body, await withQuery.Content.ReadAsByteArrayAsync());
            using var upper = await client.GetAsync(PrivateFeedRoutes.Path(token.ToUpperInvariant(), installer));
            Assert.Equal(body, await upper.Content.ReadAsByteArrayAsync());
        }

        // POST is not a method of the route: 405, still with the private headers.
        using var post = await client.PostAsync(PrivateFeedRoutes.Path(token, InstallerKeys.AltStore), new StringContent("{}"));
        Assert.Equal(HttpStatusCode.MethodNotAllowed, post.StatusCode);
        AssertPrivateHeaders(post, "POST");

        // A path under /private the route does not match: a 404 that is not the site's HTML page, with the private headers.
        foreach (var path in new[] { "/private", "/private/x", $"/private/{token}/a/b.json", $"/private/{token}/altstore.txt" })
        {
            using var r = await client.GetAsync(path);
            Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);
            Assert.DoesNotContain("text/html", Header(r, "Content-Type") ?? "", StringComparison.OrdinalIgnoreCase);
            AssertPrivateHeaders(r, path);
        }
    }

    [MySqlFact]
    public async Task Every_refusal_is_the_same_404()
    {
        var seed = new PrivateFeedSeed(db);

        var cleared = await UnlistedWithTokenAsync(seed);
        await seed.ClearTokenAsync(cleared.Id);
        var replaced = await UnlistedWithTokenAsync(seed);
        var replacement = await seed.SetTokenAsync(replaced.Id);
        var madeListed = await UnlistedWithTokenAsync(seed);
        await seed.SetVisibilityAsync(madeListed.Id, SourceVisibility.Unlisted, SourceVisibility.Listed);
        var listedWithHash = await UnlistedWithTokenAsync(seed);
        // A Listed source whose row still carries a hash (only possible by hand): still refused.
        await seed.ExecAsync("UPDATE Sources SET Visibility = 'Listed' WHERE Id = @id", new { id = listedWithHash.Id });
        var rights = await UnlistedWithTokenAsync(seed);
        await seed.ExecAsync("UPDATE Sources SET RightsState = 'Unknown' WHERE Id = @id", new { id = rights.Id });
        var quarantined = await UnlistedWithTokenAsync(seed);
        await seed.ExecAsync("UPDATE Sources SET TrustState = 'Quarantined' WHERE Id = @id", new { id = quarantined.Id });
        var pending = await UnlistedWithTokenAsync(seed);
        await seed.ExecAsync("UPDATE Sources SET Status = 'PendingApproval' WHERE Id = @id", new { id = pending.Id });
        var good = await UnlistedWithTokenAsync(seed);

        var paths = new Dictionary<string, string>
        {
            ["malformed"] = "/private/abc/altstore.json",
            ["malformed hex"] = PrivateFeedRoutes.Path("ihf_" + new string('g', 64), InstallerKeys.AltStore),
            ["too long"] = PrivateFeedRoutes.Path(good.Token + "0", InstallerKeys.AltStore),
            ["unknown"] = PrivateFeedRoutes.Path(PrivateFeedToken.Generate().Token, InstallerKeys.AltStore),
            ["cleared"] = PrivateFeedRoutes.Path(cleared.Token, InstallerKeys.AltStore),
            ["replaced"] = PrivateFeedRoutes.Path(replaced.Token, InstallerKeys.AltStore),
            ["made listed"] = PrivateFeedRoutes.Path(madeListed.Token, InstallerKeys.AltStore),
            ["listed with hash"] = PrivateFeedRoutes.Path(listedWithHash.Token, InstallerKeys.AltStore),
            ["rights"] = PrivateFeedRoutes.Path(rights.Token, InstallerKeys.AltStore),
            ["quarantined"] = PrivateFeedRoutes.Path(quarantined.Token, InstallerKeys.AltStore),
            ["pending"] = PrivateFeedRoutes.Path(pending.Token, InstallerKeys.AltStore),
            ["unknown installer"] = PrivateFeedRoutes.Path(good.Token, "nope"),
            ["static edition name"] = PrivateFeedRoutes.Path(good.Token, "altstore-full"),
        };

        using var factory = new HostFactory(db);
        using var host = Host(factory);
        using var client = host.CreateClient();

        string? headers = null;
        foreach (var (what, path) in paths)
        {
            using var r = await client.GetAsync(path);
            Assert.True(r.StatusCode == HttpStatusCode.NotFound, $"{what}: {(int)r.StatusCode}");
            Assert.Equal(NotFoundBody, await r.Content.ReadAsStringAsync());
            Assert.Equal("application/problem+json", Header(r, "Content-Type"));
            AssertPrivateHeaders(r, what);
            headers ??= HeaderSet(r);
            Assert.Equal(headers, HeaderSet(r));

            using var head = await Send(client, HttpMethod.Head, path);
            Assert.Equal(HttpStatusCode.NotFound, head.StatusCode);
            Assert.Empty(await head.Content.ReadAsByteArrayAsync());
            Assert.Equal(headers, HeaderSet(head));
        }

        // The replacement and the good token still work.
        using (var ok = await client.GetAsync(PrivateFeedRoutes.Path(replacement, InstallerKeys.AltStore))) Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        using (var ok = await client.GetAsync(PrivateFeedRoutes.Path(good.Token, InstallerKeys.AltStore))) Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
    }

    [MySqlFact]
    public async Task Changes_take_effect_on_the_very_next_request()
    {
        var seed = new PrivateFeedSeed(db);
        var (id, token, m) = await UnlistedWithTokenAsync(seed);
        using var factory = new HostFactory(db);
        using var host = Host(factory);
        using var client = host.CreateClient();

        async Task<(HttpStatusCode Status, int Apps)> Fetch(string t)
        {
            using var r = await client.GetAsync(PrivateFeedRoutes.Path(t, InstallerKeys.AltStore));
            if (r.StatusCode != HttpStatusCode.OK) return (r.StatusCode, -1);
            using var doc = JsonDocument.Parse(await r.Content.ReadAsByteArrayAsync());
            return (r.StatusCode, doc.RootElement.GetProperty("apps").GetArrayLength());
        }

        Assert.Equal((HttpStatusCode.OK, 1), await Fetch(token));

        // A new observation shows at once (nothing is cached).
        var second = $"com.{m}.second";
        await seed.ObserveAsync(id,
            PrivateFeedSeed.Listing($"com.{m}.app", "Private App " + m, "priv", PrivateFeedSeed.Version($"com.{m}.app", "1.0", "priv", Released)),
            PrivateFeedSeed.Listing(second, "Second " + m, "priv", PrivateFeedSeed.Version(second, "1.0", "priv", Released)));
        Assert.Equal((HttpStatusCode.OK, 2), await Fetch(token));

        // Revoked: dead at once. A new token works at once; replacing it kills the one before.
        await seed.ClearTokenAsync(id);
        Assert.Equal(HttpStatusCode.NotFound, (await Fetch(token)).Status);
        var t2 = await seed.SetTokenAsync(id);
        Assert.Equal(HttpStatusCode.OK, (await Fetch(t2)).Status);
        var t3 = await seed.SetTokenAsync(id);
        Assert.Equal(HttpStatusCode.NotFound, (await Fetch(t2)).Status);
        Assert.Equal(HttpStatusCode.OK, (await Fetch(t3)).Status);

        // A rights change, and back.
        await seed.ExecAsync("UPDATE Sources SET RightsState = 'Revoked' WHERE Id = @id", new { id });
        Assert.Equal(HttpStatusCode.NotFound, (await Fetch(t3)).Status);
        await seed.ExecAsync("UPDATE Sources SET RightsState = 'Permitted' WHERE Id = @id", new { id });
        Assert.Equal((HttpStatusCode.OK, 2), await Fetch(t3));

        // A takedown of one listing.
        await seed.ExecAsync("""
            UPDATE VersionSources vs JOIN Versions ver ON ver.Id = vs.VersionId JOIN Variants v ON v.Id = ver.VariantId
            JOIN Applications a ON a.Id = v.ApplicationId SET vs.Eligibility = 'TakenDown'
            WHERE vs.SourceId = @id AND a.CanonicalBundleId = @second
            """, new { id, second });
        Assert.Equal((HttpStatusCode.OK, 1), await Fetch(t3));

        // Offline past its freshness window: an empty feed, not a refused one.
        await seed.ExecAsync("UPDATE Sources SET Status = 'Offline', LastSuccessAt = @at WHERE Id = @id", new { id, at = DateTime.UtcNow.AddDays(-90) });
        Assert.Equal((HttpStatusCode.OK, 0), await Fetch(t3));
        await seed.ExecAsync("UPDATE Sources SET Status = 'Active', LastSuccessAt = @at WHERE Id = @id", new { id, at = DateTime.UtcNow });
        Assert.Equal((HttpStatusCode.OK, 1), await Fetch(t3));

        // Made Listed: the feed is gone (and the token cleared with it).
        var transition = await seed.SetVisibilityAsync(id, SourceVisibility.Unlisted, SourceVisibility.Listed);
        Assert.True(transition.Changed);
        Assert.Equal(HttpStatusCode.NotFound, (await Fetch(t3)).Status);
    }

    [MySqlFact]
    public async Task Used_up_failed_lookups_answer_429_even_for_a_valid_token()
    {
        var seed = new PrivateFeedSeed(db);
        var (_, token, _) = await UnlistedWithTokenAsync(seed);
        using var factory = new HostFactory(db);
        using var host = Host(factory, failures: 3);
        using var client = host.CreateClient();

        var valid = PrivateFeedRoutes.Path(token, InstallerKeys.SideStore);
        using (var ok = await client.GetAsync(valid)) Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        for (var i = 0; i < 3; i++)
        {
            using var r = await client.GetAsync(PrivateFeedRoutes.Path(PrivateFeedToken.Generate().Token, InstallerKeys.SideStore));
            Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);
        }

        foreach (var path in new[] { valid, "/private/abc/sidestore.json", PrivateFeedRoutes.Path(PrivateFeedToken.Generate().Token, "nope") })
        {
            using var r = await client.GetAsync(path);
            Assert.Equal(HttpStatusCode.TooManyRequests, r.StatusCode);
            Assert.Equal(TooManyBody, await r.Content.ReadAsStringAsync());
            Assert.Equal("application/problem+json", Header(r, "Content-Type"));
            Assert.True(int.TryParse(Header(r, "Retry-After"), out var seconds) && seconds is > 0 and <= 600, Header(r, "Retry-After"));
            AssertPrivateHeaders(r, "429 " + path);

            using var head = await Send(client, HttpMethod.Head, path);
            Assert.Equal(HttpStatusCode.TooManyRequests, head.StatusCode);
            Assert.Empty(await head.Content.ReadAsByteArrayAsync());
        }
    }

    [MySqlFact]
    public async Task Concurrent_wrong_tokens_never_get_more_lookups_than_the_failed_lookup_budget()
    {
        const int budget = 3;
        const int requests = 10;
        var store = new GatedTokenStore();
        using var factory = new HostFactory(db);
        using var host = Host(factory, failures: budget, services: s => s.AddSingleton<IPAHub.Application.Ports.ISourceFeedTokenStore>(store));
        using var client = host.CreateClient();

        // Every request is in flight at once: the lookups that reach the store wait there until all others have answered.
        var completed = 0;
        var sends = Enumerable.Range(0, requests).Select(async _ =>
        {
            var r = await client.GetAsync(PrivateFeedRoutes.Path(PrivateFeedToken.Generate().Token, InstallerKeys.AltStore));
            Interlocked.Increment(ref completed);
            return r;
        }).ToArray();
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (store.Arrived + Volatile.Read(ref completed) < requests && DateTime.UtcNow < deadline) await Task.Delay(20);
        Assert.True(store.Arrived <= budget, $"{store.Arrived} lookups reached the store with a budget of {budget}");
        store.Release();

        var responses = await Task.WhenAll(sends);
        try
        {
            Assert.Equal(store.Arrived, responses.Count(r => r.StatusCode == HttpStatusCode.NotFound));
            Assert.Equal(requests - store.Arrived, responses.Count(r => r.StatusCode == HttpStatusCode.TooManyRequests));
            Assert.All(responses.Where(r => r.StatusCode == HttpStatusCode.TooManyRequests),
                r => Assert.True(int.TryParse(Header(r, "Retry-After"), out var seconds) && seconds > 0));

            // The budget is used up now: refused before any lookup.
            using var after = await client.GetAsync(PrivateFeedRoutes.Path(PrivateFeedToken.Generate().Token, InstallerKeys.AltStore));
            Assert.Equal(HttpStatusCode.TooManyRequests, after.StatusCode);
            Assert.Equal(budget, store.Arrived);
        }
        finally
        {
            foreach (var r in responses) r.Dispose();
        }
    }

    [MySqlFact]
    public async Task The_request_budget_answers_429()
    {
        var seed = new PrivateFeedSeed(db);
        var (_, token, _) = await UnlistedWithTokenAsync(seed);
        using var factory = new HostFactory(db);
        using var host = Host(factory, perMinute: 3);
        using var client = host.CreateClient();

        var path = PrivateFeedRoutes.Path(token, InstallerKeys.ESign);
        for (var i = 0; i < 3; i++)
        {
            using var ok = await client.GetAsync(path);
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        }

        using var r = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.TooManyRequests, r.StatusCode);
        Assert.Equal(TooManyBody, await r.Content.ReadAsStringAsync());
        Assert.NotNull(Header(r, "Retry-After"));
        AssertPrivateHeaders(r, "request budget");

        // Other routes keep their own budgets.
        using var other = await client.GetAsync("/health/live");
        Assert.Equal(HttpStatusCode.OK, other.StatusCode);
    }

    [MySqlFact]
    public async Task Logs_carry_neither_the_token_nor_its_hash()
    {
        var seed = new PrivateFeedSeed(db);
        var (_, token, _) = await UnlistedWithTokenAsync(seed);
        var hash = PrivateFeedToken.Hash(token);
        var unknown = PrivateFeedToken.Generate().Token;

        var sink = new CapturingSink();
        using (var factory = new HostFactory(db))
        using (var host = Host(factory, services: s => s.AddSingleton<ILogEventSink>(sink)))
        using (var client = host.CreateClient())
        {
            using (var ok = await client.GetAsync(PrivateFeedRoutes.Path(token, InstallerKeys.AltStore))) Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
            using (var nf = await client.GetAsync(PrivateFeedRoutes.Path(unknown, InstallerKeys.AltStore))) Assert.Equal(HttpStatusCode.NotFound, nf.StatusCode);
        }

        var failing = new CapturingSink();
        using (var factory = new HostFactory(db))
        using (var host = Host(factory, services: s =>
               {
                   s.AddSingleton<ILogEventSink>(failing);
                   s.AddSingleton<IPrivateFeedReader, ThrowingReader>();
               }))
        using (var client = host.CreateClient())
        {
            using var error = await client.GetAsync(PrivateFeedRoutes.Path(token, InstallerKeys.Feather));
            Assert.Equal(HttpStatusCode.InternalServerError, error.StatusCode);
            AssertPrivateHeaders(error, "500");
            var body = await error.Content.ReadAsStringAsync();
            Assert.DoesNotContain(token, body, StringComparison.OrdinalIgnoreCase);
        }

        Assert.Contains(failing.Events, e => e.Level == LogEventLevel.Error && e.Exception is InvalidOperationException);
        var rendered = sink.Rendered().Concat(failing.Rendered()).ToList();
        Assert.NotEmpty(rendered);
        foreach (var line in rendered)
        {
            foreach (var secret in new[] { token, unknown, hash, token[PrivateFeedToken.Marker.Length..], unknown[PrivateFeedToken.Marker.Length..] })
                Assert.DoesNotContain(secret, line, StringComparison.OrdinalIgnoreCase);
        }

        // The request log line and the request scope of other events name the redacted path.
        var paths = sink.Events.Concat(failing.Events)
            .Where(e => e.Properties.ContainsKey("RequestPath"))
            .Select(e => (e.Properties["RequestPath"] as ScalarValue)?.Value as string)
            .ToList();
        Assert.Contains("/private/[redacted]/altstore.json", paths);
        Assert.Contains("/private/[redacted]/feather.json", paths);
        Assert.All(paths.Where(p => p?.StartsWith("/private", StringComparison.OrdinalIgnoreCase) == true),
            p => Assert.StartsWith("/private/[redacted]/", p!, StringComparison.Ordinal));
        // The 500's exception event carries the scope of its request.
        Assert.Contains(failing.Events, e => e.Level == LogEventLevel.Error
            && e.Properties.TryGetValue("RequestPath", out var p) && (p as ScalarValue)?.Value as string == "/private/[redacted]/feather.json");
    }

    [MySqlFact]
    public async Task The_route_is_not_in_the_OpenAPI_document_and_public_routes_are_unchanged()
    {
        var seed = new PrivateFeedSeed(db);
        var (_, token, m) = await UnlistedWithTokenAsync(seed);
        using var factory = new HostFactory(db);
        using var host = Host(factory);
        using var client = host.CreateClient();

        using var openApi = await client.GetAsync("/api/openapi/v1.json");
        Assert.Equal(HttpStatusCode.OK, openApi.StatusCode);
        var doc = await openApi.Content.ReadAsStringAsync();
        // The route, not the names of the admin schemas ("#/components/schemas/PrivateFeedInfoDto").
        Assert.DoesNotContain("/private/", doc, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("/custom/{installer}.json", doc, StringComparison.Ordinal);

        foreach (var url in new[] { "/api/v1/apps", "/api/v1/sources", "/custom/altstore.json", "/status.json", "/privateer" })
        {
            using var r = await client.GetAsync(url);
            var body = await r.Content.ReadAsStringAsync();
            Assert.DoesNotContain(m, body, StringComparison.Ordinal);
            Assert.DoesNotContain(token, body, StringComparison.Ordinal);
            Assert.Equal("strict-origin-when-cross-origin", Header(r, "Referrer-Policy"));
            Assert.Null(Header(r, "X-Robots-Tag"));
            Assert.NotEqual("private, no-store", Header(r, "Cache-Control"));
        }

        // The custom repository keeps its own headers (it is answered 503 before the first publication, CORS included).
        using var custom = await client.GetAsync("/custom/altstore.json");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, custom.StatusCode);
    }
}
