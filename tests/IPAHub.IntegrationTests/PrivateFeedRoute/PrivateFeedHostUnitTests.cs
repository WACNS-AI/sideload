using IPAHub.Application.Publication.PrivateFeed;
using IPAHub.Host.Security;
using IPAHub.Host.Shared;
using Microsoft.AspNetCore.Http;
using Serilog.Events;
using Serilog.Parsing;

namespace IPAHub.IntegrationTests.PrivateFeedRoute;

/// <summary>
/// Pure tests of the host-side pieces of the private feed (log redaction, headers by path, the failed-lookup throttle). They
/// live here rather than in IPAHub.UnitTests because that project does not reference the host; they need no database.
/// </summary>
public sealed class PrivateFeedHostUnitTests
{
    private const string Token = "ihf_0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    private static LogEvent Event(params LogEventProperty[] properties) =>
        new(DateTimeOffset.UtcNow, LogEventLevel.Information, null, new MessageTemplateParser().Parse("test"), properties);

    private static LogEventPropertyValue Enriched(LogEvent e, string name)
    {
        new PrivateFeedLogRedactor().Enrich(e, null!);
        return e.Properties[name];
    }

    private static string? Text(LogEventPropertyValue v) => (v as ScalarValue)?.Value?.ToString();

    [Fact]
    public void RequestPath_under_private_is_redacted_whatever_the_token_segment_holds()
    {
        foreach (var (path, expected) in new[]
                 {
                     ($"/private/{Token}/altstore.json", "/private/[redacted]/altstore.json"),
                     ("/private/not-a-token/esign.json", "/private/[redacted]/esign.json"),
                     ("/PRIVATE/ABC/x/y.json", "/private/[redacted]/x/y.json"),
                     ("/private/abc", "/private/[redacted]"),
                     ("/private", "/private"),
                 })
        {
            var e = Event(new LogEventProperty("RequestPath", new ScalarValue(path)), new LogEventProperty("Path", new ScalarValue(path)));
            Assert.Equal(expected, Text(Enriched(e, "RequestPath")));
            Assert.Equal(expected, Text(e.Properties["Path"]));
        }
    }

    [Fact]
    public void Other_paths_and_values_are_untouched()
    {
        var path = new ScalarValue("/custom/altstore.json");
        var other = new ScalarValue("/private/abc/feather.json");
        var number = new ScalarValue(42);
        var e = Event(new LogEventProperty("RequestPath", path), new LogEventProperty("Message", other), new LogEventProperty("Count", number),
            new LogEventProperty("Prefix", new ScalarValue("ihf_01234567")));
        new PrivateFeedLogRedactor().Enrich(e, null!);
        Assert.Same(path, e.Properties["RequestPath"]);
        // Not a path property and nothing token-shaped: left as it is.
        Assert.Same(other, e.Properties["Message"]);
        Assert.Same(number, e.Properties["Count"]);
        // A display prefix (8 hex characters) is not a token.
        Assert.Equal("ihf_01234567", Text(e.Properties["Prefix"]));
        Assert.Equal("/privateer/abc", Text(Enriched(Event(new LogEventProperty("RequestPath", new ScalarValue("/privateer/abc"))), "RequestPath")));
    }

    [Fact]
    public void A_token_inside_any_string_is_redacted()
    {
        var e = Event(
            new LogEventProperty("Message", new ScalarValue($"fetched https://hub.test/private/{Token}/altstore.json?x=1 ok")),
            new LogEventProperty("Upper", new ScalarValue(Token.ToUpperInvariant())),
            new LogEventProperty("Uri", new ScalarValue(new Uri($"https://hub.test/private/{Token}/altstore.json"))));
        new PrivateFeedLogRedactor().Enrich(e, null!);
        Assert.Equal("fetched https://hub.test/private/ihf_[redacted]/altstore.json?x=1 ok", Text(e.Properties["Message"]));
        Assert.Equal(PrivateFeedToken.Redacted, Text(e.Properties["Upper"]));
        Assert.Equal("https://hub.test/private/ihf_[redacted]/altstore.json", Text(e.Properties["Uri"]));
    }

    [Fact]
    public void Nested_sequences_structures_and_dictionaries_are_redacted()
    {
        var privatePath = $"/private/{Token}/sidestore.json";
        var e = Event(
            new LogEventProperty("Scope", new SequenceValue([new ScalarValue("plain"), new ScalarValue($"RequestPath:{privatePath}")])),
            new LogEventProperty("Request", new StructureValue(
            [
                new LogEventProperty("Method", new ScalarValue("GET")),
                new LogEventProperty("Path", new ScalarValue("/private/whatever/sidestore.json")),
                new LogEventProperty("Inner", new StructureValue([new LogEventProperty("RequestPath", new ScalarValue(privatePath))], "Inner")),
            ], "Req")),
            new LogEventProperty("Headers", new DictionaryValue(
            [
                new(new ScalarValue("Path"), new ScalarValue("/private/whatever/ksign.json")),
                new(new ScalarValue("Referer"), new ScalarValue("https://hub.test" + privatePath)),
                new(new ScalarValue(Token), new ScalarValue("as a key")),
            ])));
        new PrivateFeedLogRedactor().Enrich(e, null!);

        var scope = (SequenceValue)e.Properties["Scope"];
        Assert.Equal("plain", Text(scope.Elements[0]));
        Assert.Equal("RequestPath:/private/ihf_[redacted]/sidestore.json", Text(scope.Elements[1]));

        var request = (StructureValue)e.Properties["Request"];
        Assert.Equal("Req", request.TypeTag);
        Assert.Equal("GET", Text(request.Properties[0].Value));
        Assert.Equal("/private/[redacted]/sidestore.json", Text(request.Properties[1].Value));
        var inner = (StructureValue)request.Properties[2].Value;
        Assert.Equal("/private/[redacted]/sidestore.json", Text(inner.Properties[0].Value));

        var headers = (DictionaryValue)e.Properties["Headers"];
        Assert.Equal("/private/[redacted]/ksign.json", Text(headers.Elements[new ScalarValue("Path")]));
        Assert.Equal("https://hub.test/private/ihf_[redacted]/sidestore.json", Text(headers.Elements[new ScalarValue("Referer")]));
        Assert.True(headers.Elements.ContainsKey(new ScalarValue(PrivateFeedToken.Redacted)));
        Assert.DoesNotContain(headers.Elements.Keys, k => Equals(k.Value, Token));
    }

    [Fact]
    public void Security_headers_for_private_paths()
    {
        foreach (var path in new[] { "/private", "/private/x", $"/private/{Token}/altstore.json", "/PRIVATE/abc/esign.json" })
        {
            var ctx = new DefaultHttpContext();
            ctx.Request.Path = path;
            ctx.Response.Headers.CacheControl = "public, max-age=300";
            ctx.Response.Headers.ETag = "\"abc\"";
            ctx.Response.Headers.LastModified = "Sun, 20 Dec 2026 00:00:00 GMT";
            ctx.Response.Headers.AccessControlAllowOrigin = "*";
            ctx.Response.Headers["Link"] = "<https://hub.test/x>; rel=\"canonical\"";
            ctx.Response.Headers["X-Generation"] = "g1";
            ctx.Response.Headers["X-Entries"] = "3";
            SecurityHeaders.Apply(ctx);
            var h = ctx.Response.Headers;
            Assert.Equal("private, no-store", h.CacheControl.ToString());
            Assert.Equal("noindex, nofollow", h["X-Robots-Tag"].ToString());
            Assert.Equal("no-referrer", h["Referrer-Policy"].ToString());
            Assert.Equal(SecurityHeaders.ContentSecurityPolicy, h.ContentSecurityPolicy.ToString());
            Assert.Equal("nosniff", h.XContentTypeOptions.ToString());
            foreach (var forbidden in new[] { "ETag", "Last-Modified", "Access-Control-Allow-Origin", "Link", "X-Generation", "X-Entries" })
                Assert.False(h.ContainsKey(forbidden), path + " keeps " + forbidden);
        }
    }

    [Fact]
    public void Security_headers_for_other_paths_are_unchanged()
    {
        foreach (var path in new[] { "/", "/custom/altstore.json", "/api/v1/apps", "/privateer", "/x/private/y" })
        {
            var ctx = new DefaultHttpContext();
            ctx.Request.Path = path;
            ctx.Response.Headers.CacheControl = "public, max-age=300";
            ctx.Response.Headers.ETag = "\"abc\"";
            SecurityHeaders.Apply(ctx);
            var h = ctx.Response.Headers;
            Assert.Equal("public, max-age=300", h.CacheControl.ToString());
            Assert.Equal("\"abc\"", h.ETag.ToString());
            Assert.Equal("strict-origin-when-cross-origin", h["Referrer-Policy"].ToString());
            Assert.False(h.ContainsKey("X-Robots-Tag"));
            Assert.Equal(SecurityHeaders.ContentSecurityPolicy, h.ContentSecurityPolicy.ToString());
            Assert.Equal("DENY", h.XFrameOptions.ToString());
        }
    }

    [Fact]
    public void The_failed_lookup_throttle_counts_per_network_and_peeking_costs_nothing()
    {
        using var throttle = new PrivateFeedFailureThrottle(3, TimeSpan.FromMinutes(10));
        for (var i = 0; i < 10; i++) Assert.False(throttle.IsExhausted("net-a", out _));
        throttle.RecordFailure("net-a");
        throttle.RecordFailure("net-a");
        Assert.False(throttle.IsExhausted("net-a", out _));
        throttle.RecordFailure("net-a");
        Assert.True(throttle.IsExhausted("net-a", out var retryAfter));
        Assert.True(retryAfter > TimeSpan.Zero && retryAfter <= TimeSpan.FromMinutes(10));
        throttle.RecordFailure("net-a");
        Assert.True(throttle.IsExhausted("net-a", out _));
        Assert.False(throttle.IsExhausted("net-b", out _));
        Assert.Equal("600", PrivateFeedRateLimiting.RetryAfterSeconds(TimeSpan.FromMinutes(10)));
        Assert.Equal("1", PrivateFeedRateLimiting.RetryAfterSeconds(TimeSpan.FromMilliseconds(10)));
    }

    [Fact]
    public void Lookups_in_progress_hold_the_budget_so_concurrent_guesses_cannot_pass_it()
    {
        using var throttle = new PrivateFeedFailureThrottle(3, TimeSpan.FromMinutes(10));
        var running = new List<PrivateFeedFailureThrottle.Lookup>();
        for (var i = 0; i < 3; i++)
        {
            Assert.True(throttle.TryBeginLookup("net-a", out var lookup, out _));
            running.Add(lookup);
        }

        // Nothing failed yet, but three lookups may still fail: a fourth is refused, briefly.
        Assert.False(throttle.IsExhausted("net-a", out _));
        Assert.False(throttle.TryBeginLookup("net-a", out var refused, out var busy));
        Assert.Null(refused);
        Assert.Equal(PrivateFeedFailureThrottle.BusyRetryAfter, busy);
        Assert.True(throttle.TryBeginLookup("net-b", out var other, out _));
        other.Dispose();

        // A lookup that succeeds gives its slot back without using the budget; ending it twice changes nothing.
        running[0].Dispose();
        running[0].Dispose();
        running[0].Fail();
        Assert.True(throttle.TryBeginLookup("net-a", out var again, out _));
        running[0] = again;

        // Three failures use the budget up: refused for the rest of the window, whatever ends later.
        foreach (var l in running) l.Fail();
        Assert.True(throttle.IsExhausted("net-a", out _));
        Assert.False(throttle.TryBeginLookup("net-a", out _, out var retryAfter));
        Assert.True(retryAfter > TimeSpan.FromSeconds(1) && retryAfter <= TimeSpan.FromMinutes(10), retryAfter.ToString());
        Assert.Equal(0, throttle.NetworksInFlight);
    }

    [Fact]
    public async Task Parallel_lookups_never_fail_more_often_than_the_budget()
    {
        using var throttle = new PrivateFeedFailureThrottle(20, TimeSpan.FromMinutes(10));
        using var start = new ManualResetEventSlim();
        var failed = 0;
        var tasks = Enumerable.Range(0, 200).Select(i => Task.Run(async () =>
        {
            start.Wait();
            if (!throttle.TryBeginLookup("net", out var lookup, out _)) return;
            using (lookup)
            {
                await Task.Yield();
                Interlocked.Increment(ref failed);
                lookup.Fail();
            }
        })).ToArray();
        start.Set();
        await Task.WhenAll(tasks);
        Assert.Equal(20, failed);
        Assert.Equal(0, throttle.NetworksInFlight);
    }
}
