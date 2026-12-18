using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using IPAHub.Application.Ports;
using IPAHub.Domain;
using IPAHub.Infrastructure.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace IPAHub.UnitTests.Http;

/// <summary>SafeFetcher against a loopback server sending raw responses (review findings: mid-body failures, corrupt
/// Brotli, rate-limited 403, queueing vs deadline, BOM).</summary>
public class SafeFetcherTests
{
    private static SafeFetcher Fetcher(int global = 4, int perHost = 2, int queueTimeoutSeconds = 120) =>
        new(Options.Create(new FetcherOptions
        {
            AllowHttp = true,
            AllowPrivateHosts = ["127.0.0.1"],
            GlobalConcurrency = global,
            PerHostConcurrency = perHost,
            QueueTimeoutSeconds = queueTimeoutSeconds,
        }), NullLogger<SafeFetcher>.Instance);

    private static FetchRequest Request(string url, TimeSpan? deadline = null) =>
        new(url, null, null, 1024 * 1024, 4 * 1024 * 1024, deadline ?? TimeSpan.FromSeconds(30));

    [Fact]
    public async Task Body_that_breaks_off_mid_stream_is_a_transient_failure_not_an_exception()
    {
        await using var server = new LoopbackHttpServer(async (_, _, s) =>
        {
            await s.WriteAsync(LoopbackHttpServer.Head(200, "OK", "Content-Type: application/json", "Content-Length: 1000"));
            await s.WriteAsync("{\"apps\":["u8.ToArray());
        });
        using var fetcher = Fetcher();

        var r = await fetcher.GetAsync(Request(server.Url("/repo.json")), CancellationToken.None);

        Assert.Equal(FetchStatus.Failed, r.Status);
        Assert.Equal(FetchErrorCodes.BodyRead, r.ErrorCode);
        Assert.False(r.Permanent);
    }

    [Fact]
    public async Task Corrupt_brotli_body_is_bad_encoding_not_an_exception()
    {
        var garbage = Enumerable.Repeat((byte)0xFF, 64).ToArray();
        await using var server = new LoopbackHttpServer((_, _, s) =>
            LoopbackHttpServer.WriteAsync(s, 200, "OK", garbage, "Content-Type: application/json", "Content-Encoding: br"));
        using var fetcher = Fetcher();

        var r = await fetcher.GetAsync(Request(server.Url("/repo.json")), CancellationToken.None);

        Assert.Equal(FetchStatus.Failed, r.Status);
        Assert.Equal("bad_encoding", r.ErrorCode);
        Assert.False(r.Permanent);
    }

    [Fact]
    public async Task Github_style_rate_limited_403_is_transient_and_uses_the_reset_time()
    {
        var reset = DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeSeconds();
        await using var server = new LoopbackHttpServer((_, _, s) =>
            LoopbackHttpServer.WriteAsync(s, 403, "Forbidden", "{\"message\":\"API rate limit exceeded\"}"u8.ToArray(),
                "x-ratelimit-limit: 60", "x-ratelimit-remaining: 0", $"x-ratelimit-reset: {reset}"));
        using var fetcher = Fetcher();

        var r = await fetcher.GetAsync(Request(server.Url("/repos/o/r/releases")), CancellationToken.None);

        Assert.Equal(FetchErrorCodes.RateLimited, r.ErrorCode);
        Assert.False(r.Permanent);
        Assert.Equal(403, r.HttpStatus);
        Assert.NotNull(r.RetryAfter);
        Assert.InRange(r.RetryAfter!.Value, TimeSpan.FromMinutes(8), TimeSpan.FromMinutes(11));
    }

    [Fact]
    public async Task Secondary_rate_limit_403_with_retry_after_is_transient()
    {
        await using var server = new LoopbackHttpServer((_, _, s) =>
            LoopbackHttpServer.WriteAsync(s, 403, "Forbidden", "{}"u8.ToArray(), "Retry-After: 120"));
        using var fetcher = Fetcher();

        var r = await fetcher.GetAsync(Request(server.Url("/x")), CancellationToken.None);

        Assert.Equal(FetchErrorCodes.RateLimited, r.ErrorCode);
        Assert.False(r.Permanent);
        Assert.Equal(TimeSpan.FromSeconds(120), r.RetryAfter);
    }

    [Fact]
    public async Task Plain_403_stays_permanent()
    {
        await using var server = new LoopbackHttpServer((_, _, s) =>
            LoopbackHttpServer.WriteAsync(s, 403, "Forbidden", "{}"u8.ToArray(), "x-ratelimit-remaining: 42"));
        using var fetcher = Fetcher();

        var r = await fetcher.GetAsync(Request(server.Url("/x")), CancellationToken.None);

        Assert.Equal("http_403", r.ErrorCode);
        Assert.True(r.Permanent);
        Assert.Null(r.RetryAfter);
    }

    [Fact]
    public async Task Retry_after_is_passed_on_every_failure_status()
    {
        await using var server = new LoopbackHttpServer((_, _, s) =>
            LoopbackHttpServer.WriteAsync(s, 500, "Internal Server Error", "{}"u8.ToArray(), "Retry-After: 300"));
        using var fetcher = Fetcher();

        var r = await fetcher.GetAsync(Request(server.Url("/x")), CancellationToken.None);

        Assert.Equal("http_5xx", r.ErrorCode);
        Assert.Equal(TimeSpan.FromSeconds(300), r.RetryAfter);
    }

    [Fact]
    public async Task Utf8_bom_is_removed_and_the_hash_covers_the_document()
    {
        var json = "{\"name\":\"x\",\"apps\":[]}"u8.ToArray();
        await using var server = new LoopbackHttpServer((_, _, s) =>
            LoopbackHttpServer.WriteAsync(s, 200, "OK", [0xEF, 0xBB, 0xBF, .. json], "Content-Type: application/json"));
        using var fetcher = Fetcher();

        var r = await fetcher.GetAsync(Request(server.Url("/repo.json")), CancellationToken.None);

        Assert.Equal(FetchStatus.Ok, r.Status);
        Assert.Equal(json, r.Body);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(json)), r.ContentHash);
        Assert.Equal(json.Length + 3, r.BytesRead); // the BOM was received, just not kept
        using var doc = System.Text.Json.JsonDocument.Parse(r.Body);
        Assert.Equal("x", doc.RootElement.GetProperty("name").GetString());
    }

    [Fact]
    public async Task Waiting_for_a_local_slot_does_not_count_against_the_request_deadline()
    {
        var slowStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new LoopbackHttpServer(async (_, path, s) =>
        {
            if (path == "/slow")
            {
                slowStarted.TrySetResult();
                await Task.Delay(TimeSpan.FromSeconds(5));
            }

            await LoopbackHttpServer.WriteAsync(s, 200, "OK", "{}"u8.ToArray());
        });
        using var fetcher = Fetcher(global: 1, perHost: 1);

        var slow = fetcher.GetAsync(Request(server.Url("/slow"), TimeSpan.FromSeconds(30)), CancellationToken.None);
        await slowStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        // Queued behind /slow for ~5 s, then answered at once: its own 3 s deadline must not have been spent queueing.
        var fast = await fetcher.GetAsync(Request(server.Url("/fast"), TimeSpan.FromSeconds(3)), CancellationToken.None);

        Assert.Equal(FetchStatus.Ok, fast.Status);
        Assert.Equal(FetchStatus.Ok, (await slow).Status);
    }

    [Fact]
    public async Task Queue_timeout_is_reported_as_local_and_never_contacts_the_upstream()
    {
        var slowStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new LoopbackHttpServer(async (_, path, s) =>
        {
            if (path == "/slow")
            {
                slowStarted.TrySetResult();
                await Task.Delay(TimeSpan.FromSeconds(4));
            }

            await LoopbackHttpServer.WriteAsync(s, 200, "OK", "{}"u8.ToArray());
        });
        using var fetcher = Fetcher(global: 1, perHost: 1, queueTimeoutSeconds: 1);

        var slow = fetcher.GetAsync(Request(server.Url("/slow")), CancellationToken.None);
        await slowStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var queued = await fetcher.GetAsync(Request(server.Url("/queued")), CancellationToken.None);

        Assert.Equal(FetchStatus.Failed, queued.Status);
        Assert.Equal(FetchErrorCodes.LocalQueueTimeout, queued.ErrorCode);
        Assert.False(queued.Permanent);
        Assert.DoesNotContain(server.Requests, r => r.EndsWith("/queued", StringComparison.Ordinal));
        Assert.Equal(FetchStatus.Ok, (await slow).Status);
    }

    [Fact]
    public async Task Probe_of_a_rate_limited_link_is_unknown_not_expired()
    {
        await using var server = new LoopbackHttpServer((_, _, s) =>
            LoopbackHttpServer.WriteAsync(s, 403, "Forbidden", [], "x-ratelimit-remaining: 0"));
        using var fetcher = Fetcher();

        var r = await fetcher.ProbeAsync(server.Url("/app.ipa"), TimeSpan.FromSeconds(10), CancellationToken.None);

        Assert.Equal(LinkState.Unknown, r.State);
        Assert.Equal(FetchErrorCodes.RateLimited, r.ErrorCode);
    }

    [Fact]
    public async Task Probe_queue_timeout_is_unknown_and_local()
    {
        var slowStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new LoopbackHttpServer(async (_, path, s) =>
        {
            if (path == "/slow")
            {
                slowStarted.TrySetResult();
                await Task.Delay(TimeSpan.FromSeconds(4));
            }

            await LoopbackHttpServer.WriteAsync(s, 200, "OK", "{}"u8.ToArray());
        });
        using var fetcher = Fetcher(global: 1, perHost: 1, queueTimeoutSeconds: 1);

        var slow = fetcher.GetAsync(Request(server.Url("/slow")), CancellationToken.None);
        await slowStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var probe = await fetcher.ProbeAsync(server.Url("/app.ipa"), TimeSpan.FromSeconds(20), CancellationToken.None);

        Assert.Equal(LinkState.Unknown, probe.State);
        Assert.Equal(FetchErrorCodes.LocalQueueTimeout, probe.ErrorCode);
        await slow;
    }

    [Fact]
    public async Task Cancelled_connect_disposes_the_socket()
    {
        SafeSocketHandle? handle = null;
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await SafeFetcher.ConnectFirstAsync([IPAddress.Loopback], 9, a =>
            {
                var socket = new Socket(a.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                handle = socket.SafeHandle;
                return socket;
            }, cts.Token));

        Assert.NotNull(handle);
        Assert.True(handle!.IsClosed);
    }

    [Fact]
    public async Task Unexpected_connect_exception_disposes_the_socket_and_propagates()
    {
        SafeSocketHandle? handle = null;
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
            await SafeFetcher.ConnectFirstAsync([IPAddress.Loopback], -1, a =>
            {
                var socket = new Socket(a.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
                handle = socket.SafeHandle;
                return socket;
            }, CancellationToken.None));

        Assert.True(handle!.IsClosed);
    }

    [Fact]
    public void Reset_time_in_the_past_or_with_quota_left_gives_no_retry_after()
    {
        var now = DateTimeOffset.UtcNow;
        using var past = new HttpResponseMessage(HttpStatusCode.Forbidden);
        past.Headers.TryAddWithoutValidation("x-ratelimit-remaining", "0");
        past.Headers.TryAddWithoutValidation("x-ratelimit-reset", now.AddMinutes(-1).ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.Null(SafeFetcher.RetryAfter(past, now));
        Assert.True(SafeFetcher.IsRateLimited(past));

        using var quotaLeft = new HttpResponseMessage(HttpStatusCode.NotFound);
        quotaLeft.Headers.TryAddWithoutValidation("x-ratelimit-remaining", "59");
        quotaLeft.Headers.TryAddWithoutValidation("x-ratelimit-reset", now.AddMinutes(30).ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.Null(SafeFetcher.RetryAfter(quotaLeft, now));
        Assert.False(SafeFetcher.IsRateLimited(quotaLeft));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Bom_is_dropped_only_when_asked_and_only_a_whole_leading_one(bool declared)
    {
        async Task<SafeFetcher.CappedBody> Read(byte[] data, bool drop)
        {
            await using var stream = new MemoryStream(data);
            return (await SafeFetcher.ReadCappedAsync(stream, declared ? data.Length : null, 100, drop, CancellationToken.None))!.Value;
        }

        byte[] plain = [(byte)'{', (byte)'}'];
        Assert.Equal(plain, (await Read(plain, true)).Bytes);
        Assert.Equal(plain, (await Read([0xEF, 0xBB, 0xBF, (byte)'{', (byte)'}'], true)).Bytes);
        Assert.Equal(5, (await Read([0xEF, 0xBB, 0xBF, (byte)'{', (byte)'}'], true)).WireLength);
        Assert.Empty((await Read([0xEF, 0xBB, 0xBF], true)).Bytes);
        Assert.Empty((await Read([], true)).Bytes);
        Assert.Equal(new byte[] { (byte)'{' }, (await Read([(byte)'{'], true)).Bytes);
        Assert.Equal(new byte[] { 0xEF, 0xBB }, (await Read([0xEF, 0xBB], true)).Bytes); // a partial BOM is data
        Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBE, 0x20 }, (await Read([0xEF, 0xBB, 0xBE, 0x20], true)).Bytes);
        // Only one BOM is dropped, and none when not asked (a compressed body is decoded, not read as text).
        Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF, (byte)'{' }, (await Read([0xEF, 0xBB, 0xBF, 0xEF, 0xBB, 0xBF, (byte)'{'], true)).Bytes);
        Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF, (byte)'{' }, (await Read([0xEF, 0xBB, 0xBF, (byte)'{'], false)).Bytes);
    }

    [Fact]
    public void Only_an_unencoded_body_is_read_as_identity()
    {
        Assert.True(SafeFetcher.IsIdentity([]));
        Assert.True(SafeFetcher.IsIdentity(["identity"]));
        Assert.True(SafeFetcher.IsIdentity([" Identity "]));
        Assert.False(SafeFetcher.IsIdentity(["gzip"]));
        Assert.False(SafeFetcher.IsIdentity(["br"]));
        Assert.False(SafeFetcher.IsIdentity(["identity", "gzip"]));
    }
}
