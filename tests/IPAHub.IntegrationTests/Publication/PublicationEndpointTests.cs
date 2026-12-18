using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Dapper;
using IPAHub.Application.Ports;
using IPAHub.Host.Publication;
using IPAHub.Infrastructure.Storage;
using IPAHub.IntegrationTests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace IPAHub.IntegrationTests.Publication;

/// <summary>
/// Static publication files against the real host and MySQL: content-based ETags that survive a new generation, and
/// /g/{generation}/ serving only the current and just-replaced generations, never one built before a takedown.
/// Generation names are unique per test because the class shares one database.
/// </summary>
public sealed class PublicationEndpointTests(MySqlFixture db) : IClassFixture<MySqlFixture>
{
    private static string NewGeneration(string label) => $"{label}-{Guid.NewGuid():N}";

    /// <summary>Seals and activates a generation and records its publication row, as PublicationService does.</summary>
    private async Task PublishAsync(IPublicationStore store, string generation, DateTimeOffset createdAt, params (string Path, string Body)[] files)
    {
        var shas = new List<(string Path, string Sha)>();
        using (var staging = store.Begin(generation))
        {
            foreach (var (path, body) in files)
                shas.Add((path, staging.WriteFile(path, s => s.Write(Encoding.UTF8.GetBytes(body))).Sha256));
            var list = string.Join(',', shas.Select(f => $$"""{"path":"{{f.Path}}","sha256":"{{f.Sha}}"}"""));
            staging.WriteFile("manifest.json", s => s.Write(Encoding.UTF8.GetBytes($$"""{"generation":"{{generation}}","files":[{{list}}]}""")));
            staging.Seal();
        }

        store.Activate(generation);
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        await c.ExecuteAsync("INSERT INTO Publications (CatalogRevision, State, Generation, CreatedAt) VALUES (1, 'Current', @generation, @createdAt)",
            new { generation, createdAt = createdAt.UtcDateTime });
    }

    private async Task RecordModerationAsync(string action, DateTimeOffset at, DateTimeOffset? reversedAt = null)
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        await c.ExecuteAsync("""
            INSERT INTO ModerationActions (At, Action, TargetType, TargetId, Reason, ReversedAt)
            VALUES (@at, @action, 'variant', 1, 'test', @reversedAt)
            """, new { at = at.UtcDateTime, action, reversedAt = reversedAt?.UtcDateTime });
    }

    private static string Sha(string body) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(body)));

    [MySqlFact]
    public async Task Etag_is_the_content_hash_so_unchanged_files_revalidate_across_generations()
    {
        using var factory = new HostFactory(db);
        using var client = factory.CreateClient();
        var store = factory.Services.GetRequiredService<IPublicationStore>();
        var now = DateTimeOffset.UtcNow;
        await PublishAsync(store, NewGeneration("e1"), now, ("repo.json", "{\"apps\":[1]}"), ("repo.games.json", "{\"apps\":[2]}"));

        using var first = await client.GetAsync("/repo.json");
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal("\"" + Sha("{\"apps\":[1]}") + "\"", first.Headers.ETag?.Tag);
        using var games = await client.GetAsync("/repo.games.json");
        var gamesTag = games.Headers.ETag!;

        // A new publication: repo.json is byte-identical, repo.games.json changed.
        await PublishAsync(store, NewGeneration("e2"), now.AddSeconds(1), ("repo.json", "{\"apps\":[1]}"), ("repo.games.json", "{\"apps\":[3]}"));

        using var revalidate = new HttpRequestMessage(HttpMethod.Get, "/repo.json");
        revalidate.Headers.IfNoneMatch.Add(first.Headers.ETag!);
        using var notModified = await client.SendAsync(revalidate);
        Assert.Equal(HttpStatusCode.NotModified, notModified.StatusCode);

        using var changedReq = new HttpRequestMessage(HttpMethod.Get, "/repo.games.json");
        changedReq.Headers.IfNoneMatch.Add(gamesTag);
        using var changed = await client.SendAsync(changedReq);
        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        Assert.Equal("{\"apps\":[3]}", await changed.Content.ReadAsStringAsync());

        // Each content coding is its own representation with its own tag.
        using var brReq = new HttpRequestMessage(HttpMethod.Get, "/repo.json");
        brReq.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("br"));
        brReq.Headers.IfNoneMatch.Add(first.Headers.ETag!);
        using var br = await client.SendAsync(brReq);
        Assert.Equal(HttpStatusCode.OK, br.StatusCode);
        Assert.Equal("br", Assert.Single(br.Content.Headers.ContentEncoding));
        Assert.Equal("\"" + Sha("{\"apps\":[1]}") + "-br\"", br.Headers.ETag?.Tag);

        using var brAgain = new HttpRequestMessage(HttpMethod.Get, "/repo.json");
        brAgain.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("br"));
        brAgain.Headers.IfNoneMatch.Add(br.Headers.ETag!);
        using var brNotModified = await client.SendAsync(brAgain);
        Assert.Equal(HttpStatusCode.NotModified, brNotModified.StatusCode);
    }

    [MySqlFact]
    public async Task Versioned_urls_serve_the_current_and_just_replaced_generations_only_with_a_short_max_age()
    {
        using var factory = new HostFactory(db);
        using var client = factory.CreateClient();
        var store = factory.Services.GetRequiredService<IPublicationStore>();
        var now = DateTimeOffset.UtcNow;
        var g0 = NewGeneration("v0");
        var g1 = NewGeneration("v1");
        var g2 = NewGeneration("v2");
        await PublishAsync(store, g0, now, ("repo.json", "{\"g\":0}"));
        await PublishAsync(store, g1, now.AddSeconds(1), ("repo.json", "{\"g\":1}"));
        await PublishAsync(store, g2, now.AddSeconds(2), ("repo.json", "{\"g\":2}"));

        using var current = await client.GetAsync($"/g/{g2}/repo.json");
        Assert.Equal(HttpStatusCode.OK, current.StatusCode);
        Assert.Equal("{\"g\":2}", await current.Content.ReadAsStringAsync());
        Assert.True(current.Headers.CacheControl!.MaxAge <= TimeSpan.FromSeconds(VersionedGenerationPolicy.DefaultGraceSeconds));
        Assert.Contains("immutable", current.Headers.CacheControl.ToString(), StringComparison.Ordinal);

        using var previous = await client.GetAsync($"/g/{g1}/repo.json");
        Assert.Equal(HttpStatusCode.OK, previous.StatusCode);
        Assert.Equal("{\"g\":1}", await previous.Content.ReadAsStringAsync());
        Assert.True(previous.Headers.CacheControl!.MaxAge <= TimeSpan.FromSeconds(VersionedGenerationPolicy.DefaultGraceSeconds));

        using var older = await client.GetAsync($"/g/{g0}/repo.json");
        Assert.Equal(HttpStatusCode.NotFound, older.StatusCode);
        Assert.True(store.Exists(g0)); // kept for rollback, just not served
    }

    [MySqlFact]
    public async Task A_generation_built_before_a_takedown_is_not_served_once_the_takedown_is_published()
    {
        using var factory = new HostFactory(db);
        using var client = factory.CreateClient();
        var store = factory.Services.GetRequiredService<IPublicationStore>();
        var now = DateTimeOffset.UtcNow;
        var before = NewGeneration("t1");
        var after = NewGeneration("t2");
        await PublishAsync(store, before, now.AddMinutes(-10), ("repo.json", "{\"taken\":\"down\"}"));
        await RecordModerationAsync("takedown", now.AddMinutes(-5));
        await RecordModerationAsync("takedown", now.AddMinutes(-1), reversedAt: now); // reversed: does not count
        await PublishAsync(store, after, now.AddMinutes(-4), ("repo.json", "{}"));

        using var refused = await client.GetAsync($"/g/{before}/repo.json");
        Assert.Equal(HttpStatusCode.NotFound, refused.StatusCode);
        using var head = await client.SendAsync(new HttpRequestMessage(HttpMethod.Head, $"/g/{before}/manifest.json"));
        Assert.Equal(HttpStatusCode.NotFound, head.StatusCode);
        using var served = await client.GetAsync($"/g/{after}/repo.json");
        Assert.Equal(HttpStatusCode.OK, served.StatusCode);
    }

    private static HttpRequestMessage Conditional(HttpMethod method, string url, DateTimeOffset? ifModifiedSince = null,
        EntityTagHeaderValue? ifNoneMatch = null, string? acceptEncoding = null)
    {
        var req = new HttpRequestMessage(method, url);
        if (ifModifiedSince is { } ims) req.Headers.IfModifiedSince = ims;
        if (ifNoneMatch is not null) req.Headers.IfNoneMatch.Add(ifNoneMatch);
        if (acceptEncoding is not null) req.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue(acceptEncoding));
        return req;
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpRequestMessage req)
    {
        using (req) return await client.SendAsync(req);
    }

    [MySqlFact]
    public async Task If_modified_since_answers_304_until_a_newer_generation_goes_live()
    {
        using var factory = new HostFactory(db);
        using var client = factory.CreateClient();
        var store = factory.Services.GetRequiredService<IPublicationStore>();
        var g1 = NewGeneration("m1");
        await PublishAsync(store, g1, DateTimeOffset.UtcNow, ("repo.json", "{\"m\":1}"));

        using var first = await client.GetAsync("/repo.json");
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var lastModified = first.Content.Headers.LastModified!.Value;

        using (var notModified = await SendAsync(client, Conditional(HttpMethod.Get, "/repo.json", lastModified)))
        {
            Assert.Equal(HttpStatusCode.NotModified, notModified.StatusCode);
            Assert.Empty(await notModified.Content.ReadAsByteArrayAsync());
            Assert.Equal(first.Headers.ETag, notModified.Headers.ETag);
            Assert.Equal(g1, Assert.Single(notModified.Headers.GetValues("X-Generation")));
        }

        // A date after Last-Modified (but not in the future) is also "not modified".
        using (var later = await SendAsync(client, Conditional(HttpMethod.Get, "/repo.json", DateTimeOffset.UtcNow)))
            Assert.Equal(HttpStatusCode.NotModified, later.StatusCode);

        // Older than the file: modified. In the future or unparsable: ignored (RFC 9110 §13.1.3).
        using (var older = await SendAsync(client, Conditional(HttpMethod.Get, "/repo.json", lastModified.AddSeconds(-1))))
        {
            Assert.Equal(HttpStatusCode.OK, older.StatusCode);
            Assert.Equal("{\"m\":1}", await older.Content.ReadAsStringAsync());
        }

        using (var future = await SendAsync(client, Conditional(HttpMethod.Get, "/repo.json", DateTimeOffset.UtcNow.AddDays(1))))
            Assert.Equal(HttpStatusCode.OK, future.StatusCode);
        using (var garbage = new HttpRequestMessage(HttpMethod.Get, "/repo.json"))
        {
            garbage.Headers.TryAddWithoutValidation("If-Modified-Since", "not a date");
            using var resp = await client.SendAsync(garbage);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        }

        // If-None-Match decides when present: a non-matching tag means 200 even with a satisfied If-Modified-Since.
        using (var tagWins = await SendAsync(client, Conditional(HttpMethod.Get, "/repo.json", lastModified, new EntityTagHeaderValue("\"other\""))))
            Assert.Equal(HttpStatusCode.OK, tagWins.StatusCode);

        // A new generation goes live (byte-identical content): the date says modified, the content tag still matches.
        await Task.Delay(TimeSpan.FromMilliseconds(1100));
        var g2 = NewGeneration("m2");
        await PublishAsync(store, g2, DateTimeOffset.UtcNow, ("repo.json", "{\"m\":1}"));
        using (var modified = await SendAsync(client, Conditional(HttpMethod.Get, "/repo.json", lastModified)))
        {
            Assert.Equal(HttpStatusCode.OK, modified.StatusCode);
            Assert.True(modified.Content.Headers.LastModified > lastModified);
        }

        using (var sameContent = await SendAsync(client, Conditional(HttpMethod.Get, "/repo.json", ifNoneMatch: first.Headers.ETag)))
            Assert.Equal(HttpStatusCode.NotModified, sameContent.StatusCode);

        // Versioned URLs honour the date too.
        using var versioned = await client.GetAsync($"/g/{g2}/repo.json");
        Assert.Equal(HttpStatusCode.OK, versioned.StatusCode);
        using (var versionedNotModified = await SendAsync(client,
                   Conditional(HttpMethod.Get, $"/g/{g2}/repo.json", versioned.Content.Headers.LastModified)))
            Assert.Equal(HttpStatusCode.NotModified, versionedNotModified.StatusCode);
    }

    [MySqlFact]
    public async Task A_rollback_to_an_older_generation_is_a_modification_for_if_modified_since()
    {
        using var factory = new HostFactory(db);
        using var client = factory.CreateClient();
        var store = factory.Services.GetRequiredService<IPublicationStore>();
        var older = NewGeneration("r1");
        var newer = NewGeneration("r2");
        await PublishAsync(store, older, DateTimeOffset.UtcNow, ("repo.json", "{\"r\":1}"));
        await Task.Delay(TimeSpan.FromMilliseconds(1100));
        await PublishAsync(store, newer, DateTimeOffset.UtcNow, ("repo.json", "{\"r\":2}"));

        using var current = await client.GetAsync("/repo.json");
        Assert.Equal("{\"r\":2}", await current.Content.ReadAsStringAsync());
        var cachedDate = current.Content.Headers.LastModified!.Value;

        // Roll back: the older generation's files were written before the client's date, but it went live after it.
        await Task.Delay(TimeSpan.FromMilliseconds(1100));
        store.Activate(older);
        using var afterRollback = await SendAsync(client, Conditional(HttpMethod.Get, "/repo.json", cachedDate));
        Assert.Equal(HttpStatusCode.OK, afterRollback.StatusCode);
        Assert.Equal("{\"r\":1}", await afterRollback.Content.ReadAsStringAsync());
        Assert.True(afterRollback.Content.Headers.LastModified > cachedDate);
    }

    [MySqlFact]
    public async Task Head_sends_the_same_headers_as_get_without_a_body()
    {
        using var factory = new HostFactory(db);
        using var client = factory.CreateClient();
        var store = factory.Services.GetRequiredService<IPublicationStore>();
        var gen = NewGeneration("h1");
        var body = "{\"apps\":[\"" + new string('x', 300) + "\"]}";
        await PublishAsync(store, gen, DateTimeOffset.UtcNow, ("repo.json", body));

        foreach (var url in new[] { "/repo.json", $"/g/{gen}/repo.json", "/manifest.json" })
        foreach (var coding in new string?[] { null, "br", "gzip" })
        {
            using var get = await SendAsync(client, Conditional(HttpMethod.Get, url, acceptEncoding: coding));
            using var head = await SendAsync(client, Conditional(HttpMethod.Head, url, acceptEncoding: coding));
            Assert.Equal(HttpStatusCode.OK, get.StatusCode);
            Assert.Equal(HttpStatusCode.OK, head.StatusCode);
            var getBytes = await get.Content.ReadAsByteArrayAsync();
            Assert.Empty(await head.Content.ReadAsByteArrayAsync());

            Assert.Equal(getBytes.LongLength, get.Content.Headers.ContentLength);
            Assert.Equal(get.Content.Headers.ContentLength, head.Content.Headers.ContentLength);
            Assert.Equal(get.Content.Headers.ContentType?.ToString(), head.Content.Headers.ContentType?.ToString());
            Assert.Equal(get.Content.Headers.ContentEncoding, head.Content.Headers.ContentEncoding);
            Assert.Equal(get.Content.Headers.LastModified, head.Content.Headers.LastModified);
            Assert.NotNull(head.Content.Headers.LastModified);
            Assert.Equal(get.Headers.ETag, head.Headers.ETag);
            Assert.NotNull(head.Headers.ETag);
            Assert.Equal(get.Headers.CacheControl, head.Headers.CacheControl);
            Assert.Equal(get.Headers.Vary, head.Headers.Vary);
            Assert.Equal(get.Headers.GetValues("X-Generation"), head.Headers.GetValues("X-Generation"));
            Assert.Equal(get.Headers.GetValues("Access-Control-Allow-Origin"), head.Headers.GetValues("Access-Control-Allow-Origin"));
            if (coding is not null) Assert.Equal(coding, Assert.Single(head.Content.Headers.ContentEncoding));

            // Conditional HEAD: 304 by tag and by date, no body.
            using var byTag = await SendAsync(client, Conditional(HttpMethod.Head, url, ifNoneMatch: get.Headers.ETag, acceptEncoding: coding));
            Assert.Equal(HttpStatusCode.NotModified, byTag.StatusCode);
            using var byDate = await SendAsync(client, Conditional(HttpMethod.Head, url, get.Content.Headers.LastModified, acceptEncoding: coding));
            Assert.Equal(HttpStatusCode.NotModified, byDate.StatusCode);
            Assert.Empty(await byDate.Content.ReadAsByteArrayAsync());
        }
    }

    /// <summary>Sends <paramref name="method"/> with raw conditional headers (sent as written, even when malformed).</summary>
    private static HttpRequestMessage Raw(HttpMethod method, string url, string? acceptEncoding, params (string Name, string Value)[] headers)
    {
        var req = new HttpRequestMessage(method, url);
        if (acceptEncoding is not null) req.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue(acceptEncoding));
        foreach (var (name, value) in headers) Assert.True(req.Headers.TryAddWithoutValidation(name, value), name);
        return req;
    }

    [MySqlFact]
    public async Task Get_and_head_answer_every_precondition_with_the_same_status()
    {
        using var factory = new HostFactory(db);
        using var client = factory.CreateClient();
        var store = factory.Services.GetRequiredService<IPublicationStore>();
        var gen = NewGeneration("p1");
        const string body = "{\"apps\":[\"precondition\"]}";
        await PublishAsync(store, gen, DateTimeOffset.UtcNow, ("repo.json", body));

        foreach (var url in new[] { "/repo.json", $"/g/{gen}/repo.json" })
        foreach (var coding in new string?[] { null, "br" })
        {
            using var plain = await SendAsync(client, Raw(HttpMethod.Get, url, coding));
            Assert.Equal(HttpStatusCode.OK, plain.StatusCode);
            var tag = plain.Headers.ETag!.Tag;
            var lastModified = plain.Content.Headers.LastModified!.Value;
            string Date(DateTimeOffset d) => d.ToString("R", System.Globalization.CultureInfo.InvariantCulture);

            (string Case, HttpStatusCode Expected, (string, string)[] Headers)[] cases =
            [
                ("If-Match matches", HttpStatusCode.OK, [("If-Match", tag)]),
                ("If-Match *", HttpStatusCode.OK, [("If-Match", "*")]),
                ("If-Match other", HttpStatusCode.PreconditionFailed, [("If-Match", "\"nomatch\"")]),
                ("If-Match weak (strong comparison)", HttpStatusCode.PreconditionFailed, [("If-Match", "W/" + tag)]),
                ("If-Match one of several", HttpStatusCode.OK, [("If-Match", "\"nomatch\", " + tag)]),
                ("If-Unmodified-Since older", HttpStatusCode.PreconditionFailed, [("If-Unmodified-Since", Date(lastModified.AddSeconds(-1)))]),
                ("If-Unmodified-Since equal", HttpStatusCode.OK, [("If-Unmodified-Since", Date(lastModified))]),
                ("If-Unmodified-Since unparsable", HttpStatusCode.OK, [("If-Unmodified-Since", "not a date")]),
                // RFC 9110 §13.2.2: a passing If-Match makes If-Unmodified-Since irrelevant.
                ("If-Match passes, If-Unmodified-Since ignored", HttpStatusCode.OK,
                    [("If-Match", tag), ("If-Unmodified-Since", Date(lastModified.AddSeconds(-1)))]),
                // If-Match is evaluated before If-None-Match.
                ("If-Match fails before If-None-Match", HttpStatusCode.PreconditionFailed, [("If-Match", "\"nomatch\""), ("If-None-Match", tag)]),
                ("If-None-Match decides over an older date", HttpStatusCode.NotModified,
                    [("If-None-Match", tag), ("If-Modified-Since", Date(lastModified.AddSeconds(-1)))]),
                ("If-None-Match other with a satisfied date", HttpStatusCode.OK, [("If-None-Match", "\"other\""), ("If-Modified-Since", Date(lastModified))]),
                // An If-None-Match that does not parse is absent: the date decides, for both methods.
                ("If-None-Match unparsable, satisfied date", HttpStatusCode.NotModified, [("If-None-Match", "foo"), ("If-Modified-Since", Date(lastModified))]),
                ("If-None-Match unparsable, older date", HttpStatusCode.OK,
                    [("If-None-Match", "foo"), ("If-Modified-Since", Date(lastModified.AddSeconds(-1)))]),
                ("If-Match unparsable", HttpStatusCode.OK, [("If-Match", "foo")]),
            ];

            foreach (var (name, expected, headers) in cases)
            {
                using var get = await SendAsync(client, Raw(HttpMethod.Get, url, coding, headers));
                using var head = await SendAsync(client, Raw(HttpMethod.Head, url, coding, headers));
                var label = $"{name} ({url}, {coding ?? "identity"})";
                Assert.True(expected == get.StatusCode, $"GET {label}: {(int)get.StatusCode}");
                Assert.True(expected == head.StatusCode, $"HEAD {label}: {(int)head.StatusCode}");
                Assert.Equal(plain.Headers.ETag, get.Headers.ETag);
                Assert.Equal(get.Headers.ETag, head.Headers.ETag);
                Assert.Equal(get.Headers.GetValues("X-Generation"), head.Headers.GetValues("X-Generation"));
                if (expected == HttpStatusCode.OK)
                {
                    Assert.Equal(await plain.Content.ReadAsByteArrayAsync(), await get.Content.ReadAsByteArrayAsync());
                    Assert.Empty(await head.Content.ReadAsByteArrayAsync());
                    Assert.Equal(get.Content.Headers.ContentLength, head.Content.Headers.ContentLength);
                    Assert.Equal(lastModified, get.Content.Headers.LastModified);
                    Assert.Equal(lastModified, head.Content.Headers.LastModified);
                }
            }
        }
    }
}

/// <summary>The precondition evaluation on its own: RFC 9110 §13.2.2 order, against the given clock.</summary>
public sealed class PublicationPreconditionTests
{
    private static readonly Microsoft.Net.Http.Headers.EntityTagHeaderValue Tag = new("\"abc\"");
    private static readonly DateTimeOffset Modified = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    private static PublicationEndpoints.Precondition Evaluate(DateTimeOffset now, params (string Name, string Value)[] headers)
    {
        var ctx = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        ctx.Request.Method = "GET";
        foreach (var (name, value) in headers) ctx.Request.Headers[name] = value;
        return PublicationEndpoints.EvaluatePreconditions(ctx.Request, Tag, Modified, now);
    }

    private static string Date(DateTimeOffset d) => d.ToString("R", System.Globalization.CultureInfo.InvariantCulture);

    [Fact]
    public void Follows_the_rfc_order_and_treats_unparsable_headers_as_absent()
    {
        var now = Modified.AddDays(1);
        Assert.Equal(PublicationEndpoints.Precondition.Proceed, Evaluate(now));
        Assert.Equal(PublicationEndpoints.Precondition.Failed, Evaluate(now, ("If-Match", "\"x\"")));
        Assert.Equal(PublicationEndpoints.Precondition.Failed, Evaluate(now, ("If-Match", "W/\"abc\"")));
        Assert.Equal(PublicationEndpoints.Precondition.Proceed, Evaluate(now, ("If-Match", "\"abc\""), ("If-Unmodified-Since", Date(Modified.AddHours(-1)))));
        Assert.Equal(PublicationEndpoints.Precondition.Failed, Evaluate(now, ("If-Unmodified-Since", Date(Modified.AddHours(-1)))));
        Assert.Equal(PublicationEndpoints.Precondition.Proceed, Evaluate(now, ("If-Unmodified-Since", Date(Modified))));
        Assert.Equal(PublicationEndpoints.Precondition.NotModified, Evaluate(now, ("If-None-Match", "W/\"abc\"")));
        Assert.Equal(PublicationEndpoints.Precondition.NotModified, Evaluate(now, ("If-None-Match", "*")));
        Assert.Equal(PublicationEndpoints.Precondition.Proceed, Evaluate(now, ("If-None-Match", "\"x\""), ("If-Modified-Since", Date(Modified))));
        Assert.Equal(PublicationEndpoints.Precondition.NotModified, Evaluate(now, ("If-None-Match", "foo"), ("If-Modified-Since", Date(Modified))));
        Assert.Equal(PublicationEndpoints.Precondition.Proceed, Evaluate(now, ("If-Match", "foo")));
        Assert.Equal(PublicationEndpoints.Precondition.Proceed, Evaluate(now, ("If-Modified-Since", Date(Modified.AddSeconds(-1)))));
    }

    [Fact]
    public void A_date_in_the_future_of_the_given_clock_is_ignored()
    {
        // The injected clock decides what "the future" is, not the machine's clock.
        var since = Modified.AddHours(1);
        Assert.Equal(PublicationEndpoints.Precondition.NotModified, Evaluate(since, ("If-Modified-Since", Date(since))));
        Assert.Equal(PublicationEndpoints.Precondition.Proceed, Evaluate(since.AddSeconds(-1), ("If-Modified-Since", Date(since))));
    }
}

/// <summary>The revocation query on its own database (the maxima over ModerationActions and Sources are global).</summary>
public sealed class GenerationRevocationLookupTests(MySqlFixture db) : IClassFixture<MySqlFixture>
{
    [MySqlFact]
    public async Task Reads_the_publication_time_and_the_latest_unreversed_takedown_or_exclusion()
    {
        var lookup = new MySqlGenerationRevocationLookup(db.Db);
        var t = new DateTime(2026, 12, 10, 8, 0, 0, DateTimeKind.Utc);
        Assert.Equal(new GenerationRevocationInfo(null, null), await lookup.GetAsync("missing", CancellationToken.None));

        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
        {
            await c.ExecuteAsync("INSERT INTO Publications (CatalogRevision, State, Generation, CreatedAt) VALUES (1, 'Superseded', 'gen-a', @t)", new { t });
            await c.ExecuteAsync("""
                INSERT INTO ModerationActions (At, Action, TargetType, TargetId, Reason, ReversedAt) VALUES
                  (@a, 'takedown', 'variant', 1, 'r', NULL),
                  (@b, 'exclude', 'variant', 2, 'r', NULL),
                  (@c, 'takedown', 'variant', 3, 'r', @c),
                  (@c, 'include', 'variant', 2, 'r', NULL)
                """, new { a = t.AddHours(1), b = t.AddHours(2), c = t.AddHours(3) });
        }

        var info = await lookup.GetAsync("gen-a", CancellationToken.None);
        Assert.Equal(new DateTimeOffset(t), info.CreatedAt);
        Assert.Equal(new DateTimeOffset(t.AddHours(2)), info.LatestRevocationAt); // the reversed takedown and the include do not count

        // Source-level revocation records no moderation row: the revoked source's last change counts.
        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
        {
            await c.ExecuteAsync("""
                INSERT INTO Sources (Name, CanonicalUrl, UrlHash, Status, TrustState, RightsState, CreatedAt, UpdatedAt) VALUES
                  ('ok', 'https://a.example.com/ok.json', REPEAT('a', 64), 'Active', 'Unreviewed', 'Permitted', @t, @late),
                  ('revoked', 'https://a.example.com/rv.json', REPEAT('b', 64), 'Active', 'Unreviewed', 'Revoked', @t, @mid)
                """, new { t, mid = t.AddHours(4), late = t.AddHours(9) });
        }

        Assert.Equal(new DateTimeOffset(t.AddHours(4)), (await lookup.GetAsync("gen-a", CancellationToken.None)).LatestRevocationAt);

        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
            await c.ExecuteAsync("UPDATE Sources SET TrustState = 'Quarantined', UpdatedAt = @at WHERE Name = 'ok'", new { at = t.AddHours(5) });
        Assert.Equal(new DateTimeOffset(t.AddHours(5)), (await lookup.GetAsync("gen-a", CancellationToken.None)).LatestRevocationAt);
    }
}
