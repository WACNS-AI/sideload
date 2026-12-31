using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using IPAHub.Application.Ingestion;
using IPAHub.Application.Ports;
using IPAHub.Domain;
using IPAHub.Infrastructure.Http.Proxies;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace IPAHub.Infrastructure.Http;

public sealed class FetcherOptions
{
    public const string Section = "Fetcher";
    public string UserAgent { get; set; } = "Sideload/1.0 (+https://sideload.wacns.com; metadata aggregator)";
    public int MaxRedirects { get; set; } = 5;
    /// <summary>Allow plain http upstreams. Off by default (spec §14: HTTPS by default).</summary>
    public bool AllowHttp { get; set; }
    /// <summary>Concurrent requests overall (spec §3: 4 fetches globally).</summary>
    public int GlobalConcurrency { get; set; } = 4;
    /// <summary>Concurrent requests per host (spec §3: 1–2 per host).</summary>
    public int PerHostConcurrency { get; set; } = 2;
    /// <summary>Test-only escape hatch: hosts that may resolve to non-public addresses (e.g. a local mock server).
    /// Never set in production.</summary>
    public string[] AllowPrivateHosts { get; set; } = [];
    /// <summary>How long a request may wait for a free slot (global and per host) before it gives up with
    /// <see cref="FetchErrorCodes.LocalQueueTimeout"/>. Queueing is local, so it never counts against the request's own
    /// deadline or against the upstream's health.</summary>
    public int QueueTimeoutSeconds { get; set; } = 120;
}

/// <summary>
/// Outbound HTTP for upstream metadata (spec §6, §14):
/// - DNS is resolved by us and every address checked with <see cref="NetworkGuard"/>; the socket connects to the
///   checked address, so DNS rebinding between check and connect is impossible.
/// - Redirects are followed manually (max 5) and each hop is re-validated (scheme, userinfo, address).
/// - Compressed bytes and decompressed bytes are both capped; reading stops at the cap. A compressed body is decoded
///   twice: once to measure it (no allocation, so a decompression bomb costs nothing but CPU) and once into an array of
///   exactly that size, so a fetch holds the compressed bytes plus one copy of the document, never a growing buffer
///   plus its copy. A leading UTF-8 BOM is dropped while reading (uncompressed) or decoding (compressed), never by
///   copying the document.
/// - No cookies and no credentials are ever sent, except a stored GitHub token to GitHub's API itself: it belongs to the
///   one request (<see cref="OutboundExit.Token"/>), so a redirect to another host never carries it.
/// - Fetches of the hosts listed in <see cref="ProxyOptions.Hosts"/> may go through the owner's proxies
///   (<see cref="IOutboundExits"/>); the same checks, caps and redirect rules apply. Link probes are always direct.
/// - Query strings are redacted from logs.
/// </summary>
public sealed class SafeFetcher : ISafeFetcher, IRedirectReportingFetcher, IDisposable
{
    private const int ScratchSize = 81920;

    private readonly HttpClient _client;
    private readonly FetcherOptions _o;
    private readonly ILogger<SafeFetcher> _log;
    private readonly SemaphoreSlim _global;
    private readonly Dictionary<string, SemaphoreSlim> _perHost = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _hostLock = new();
    private readonly IOutboundExits? _exits;
    private readonly IOptionsMonitor<ProxyOptions>? _proxyOptions;

    public SafeFetcher(IOptions<FetcherOptions> options, ILogger<SafeFetcher> log, IOutboundExits? exits = null,
        IOptionsMonitor<ProxyOptions>? proxyOptions = null)
    {
        _exits = exits;
        _proxyOptions = proxyOptions;
        _o = options.Value;
        _log = log;
        _global = new SemaphoreSlim(Math.Max(1, _o.GlobalConcurrency));
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            UseCookies = false,
            UseProxy = false,
            Credentials = null,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectTimeout = TimeSpan.FromSeconds(15),
            MaxResponseHeadersLength = 64,
            ConnectCallback = (ctx, ct) => ProxyConnections.ConnectAsync(ctx.DnsEndPoint, _o.AllowPrivateHosts, ct),
        };
        _client = new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
        _client.DefaultRequestHeaders.UserAgent.ParseAdd(_o.UserAgent);
    }

    /// <summary>Connects to the first reachable address. A socket that does not become the returned stream is always
    /// disposed, including when the connect is cancelled or fails with an unexpected exception.</summary>
    internal static async ValueTask<Stream> ConnectFirstAsync(IReadOnlyList<IPAddress> addresses, int port, Func<IPAddress, Socket> createSocket,
        CancellationToken ct)
    {
        Exception? last = null;
        foreach (var address in addresses)
        {
            var socket = createSocket(address);
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, port), ct);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (Exception ex)
            {
                socket.Dispose();
                if (ex is not (SocketException or IOException)) throw;
                last = ex;
            }
        }

        throw last ?? new HttpRequestException("Connect failed.");
    }

    public Task<FetchResponse> GetAsync(FetchRequest request, CancellationToken ct) => GetAsync(request, null, ct);

    /// <summary>The fetch; every redirect followed is added to <paramref name="redirects"/> (when given) once its target
    /// passed the URL checks, in canonical form.</summary>
    public async Task<FetchResponse> GetAsync(FetchRequest request, ICollection<FetchRedirect>? redirects, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        // The request deadline covers only the time spent talking to upstreams (while a slot is held), never the local
        // wait for a slot: a busy fetcher must not be recorded as an upstream timeout.
        var active = new Stopwatch();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var url = request.Url;
        (string From, int Status)? pendingRedirect = null;
        try
        {
            for (var hop = 0; hop <= _o.MaxRedirects; hop++)
            {
                if (!UrlCanonicalizer.TryCanonicalize(url, out var canonical, _o.AllowHttp))
                    return Fail(sw, "bad_url", "URL is not an allowed https URL.", permanent: true);
                var uri = new Uri(canonical);
                if (pendingRedirect is { } followed)
                {
                    redirects?.Add(new FetchRedirect(followed.From, canonical, followed.Status));
                    pendingRedirect = null;
                }

                using var gate = await AcquireAsync(uri.Host, ct);
                if (gate is null)
                    return Fail(sw, FetchErrorCodes.LocalQueueTimeout, $"No free fetch slot within {_o.QueueTimeoutSeconds} s; the upstream was not contacted.");
                var remaining = request.Deadline - active.Elapsed;
                if (remaining <= TimeSpan.Zero) return Fail(sw, "timeout", $"No complete response within {request.Deadline.TotalSeconds:0} s.");
                deadline.CancelAfter(remaining);
                active.Start();
                try
                {
                    var hopResult = UsesExits(uri) && await _exits!.AppliesToAsync(uri.Host, deadline.Token)
                        ? await ProxiedHopAsync(uri, request, hop == 0, sw, deadline.Token, ct)
                        : await HopAsync(_client, uri, request, hop == 0, sw, deadline.Token);
                    if (hopResult.Response is { } response) return response;
                    pendingRedirect = (canonical, hopResult.RedirectStatus);
                    url = hopResult.Location!;
                }
                finally
                {
                    active.Stop();
                    deadline.CancelAfter(Timeout.InfiniteTimeSpan);
                }
            }

            return Fail(sw, "too_many_redirects", $"More than {_o.MaxRedirects} redirects.");
        }
        catch (BlockedDestinationException ex)
        {
            _log.LogWarning("Blocked fetch to non-public destination {Host}", ex.Host);
            return Fail(sw, "blocked_destination", "Destination resolves to a non-public address.", permanent: true);
        }
        catch (HttpRequestException ex) when (ex.InnerException is BlockedDestinationException b)
        {
            _log.LogWarning("Blocked fetch to non-public destination {Host}", b.Host);
            return Fail(sw, "blocked_destination", "Destination resolves to a non-public address.", permanent: true);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Fail(sw, "timeout", $"No complete response within {request.Deadline.TotalSeconds:0} s.");
        }
        catch (DecompressionLimitException ex)
        {
            return Fail(sw, "too_large_decompressed", ex.Message);
        }
        catch (HttpRequestException ex)
        {
            var code = ex.HttpRequestError switch
            {
                HttpRequestError.NameResolutionError => "dns",
                HttpRequestError.SecureConnectionError => "tls",
                HttpRequestError.ConnectionError => "connect",
                _ => "http_error",
            };
            _log.LogInformation("Fetch failed for {Url}: {Code} {Message}", UrlCanonicalizer.Redact(url), code, ex.Message);
            return Fail(sw, code, ex.Message);
        }
        catch (SocketException ex)
        {
            return Fail(sw, ex.SocketErrorCode == SocketError.HostNotFound ? "dns" : "connect", ex.Message);
        }
        // The body broke off mid-stream: a Content-Length mismatch, a truncated chunked body or a reset connection
        // (HttpIOException derives from IOException). Transient; a caller cancellation stays a cancellation.
        catch (IOException ex) when (!ct.IsCancellationRequested)
        {
            if (deadline.IsCancellationRequested)
                return Fail(sw, "timeout", $"No complete response within {request.Deadline.TotalSeconds:0} s.");
            _log.LogInformation("Fetch body read failed for {Url}: {Message}", UrlCanonicalizer.Redact(url), ex.Message);
            return Fail(sw, FetchErrorCodes.BodyRead, ex.Message);
        }
        catch (IOException) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
    }

    /// <summary>One request: a final answer, or the redirect target to follow.</summary>
    private readonly record struct Hop(FetchResponse? Response, string? Location, int RedirectStatus)
    {
        public static implicit operator Hop(FetchResponse response) => new(response, null, 0);
    }

    /// <summary>Only TLS destinations use a proxy or token: plain http would let others read or change what is sent
    /// (test hosts in <see cref="FetcherOptions.AllowPrivateHosts"/> aside).</summary>
    private bool UsesExits(Uri uri) =>
        _exits is not null && (uri.Scheme == Uri.UriSchemeHttps || _o.AllowPrivateHosts.Contains(uri.Host, StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// The hop over the exits (<see cref="IOutboundExits"/>): an exit that is rate limited or fails rests, and the next
    /// one is tried, up to <see cref="ProxyOptions.MaxAttempts"/>. A failing proxy says nothing about the upstream, so
    /// when no try reached it the result is one of <see cref="FetchErrorCodes.IsLocal"/>. A 403, 429 or 451 through a
    /// proxy may be about the proxy's address, so it is never a permanent failure of the source. <paramref name="ct"/> is
    /// the fetch deadline; when it ends during or after a failing proxy, the proxy is to blame, not the source. Only
    /// <paramref name="caller"/> stops the fetch itself.
    /// </summary>
    private async Task<Hop> ProxiedHopAsync(Uri uri, FetchRequest request, bool conditional, Stopwatch sw, CancellationToken ct,
        CancellationToken caller)
    {
        // The proxy resolves the name itself; check it here too, so a source cannot name an internal destination.
        await ProxyConnections.PublicAddressesAsync(uri.Host, _o.AllowPrivateHosts, ct);
        var o = _proxyOptions?.CurrentValue ?? new ProxyOptions();
        var tried = new HashSet<string>(StringComparer.Ordinal);
        FetchResponse? refused = null;
        string? exitError = null;
        while (!ct.IsCancellationRequested && tried.Count < Math.Max(1, o.MaxAttempts) && _exits!.Next(uri.Host, tried) is { } exit)
        {
            tried.Add(exit.Key);
            if (exit.Token is not null)
            {
                var hop = await HopAsync(_client, uri, request, conditional, sw, ct, exit.Token);
                if (hop.Response is not { HttpStatus: 401 or 403 or 429 or 451 } r)
                {
                    _exits.Succeeded(exit, uri.Host);
                    return hop;
                }

                if (r.HttpStatus == 401) _exits.Failed(exit, exitError = "GitHub refused the token (HTTP 401)");
                else if (!r.Permanent) _exits.Refused(exit, uri.Host, Describe(r), r.RetryAfter);
                // Not a limit: this document is refused to this token (an organization's rule); it may be open without it.
                else _exits.Succeeded(exit, uri.Host);
                if (r.HttpStatus != 401) refused = r with { Permanent = false };
                continue;
            }

            if (!exit.IsProxy)
            {
                // Errors of the direct connection are about the upstream: they are reported like any other fetch.
                Hop direct;
                try
                {
                    direct = await HopAsync(_client, uri, request, conditional, sw, ct);
                }
                catch (OperationCanceledException) when (!caller.IsCancellationRequested && exitError is not null)
                {
                    break; // a failing proxy used up the time
                }

                if (direct.Response is not { } r || !IsRefusal(r) || r.Permanent)
                {
                    _exits.Succeeded(exit, uri.Host);
                    return direct;
                }

                _exits.Refused(exit, uri.Host, Describe(r), r.RetryAfter);
                refused = r;
                continue;
            }

            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
            attempt.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, o.AttemptSeconds)));
            try
            {
                var hop = await HopAsync(exit.Client!, uri, request, conditional, sw, attempt.Token);
                if (hop.Response is not { } r || !IsRefusal(r))
                {
                    _exits.Succeeded(exit, uri.Host);
                    return hop;
                }

                _exits.Refused(exit, uri.Host, Describe(r), r.RetryAfter);
                refused = r with { Permanent = false };
            }
            catch (OperationCanceledException) when (!caller.IsCancellationRequested)
            {
                exitError = "No complete answer in time";
                _exits.Failed(exit, exitError);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or SocketException or BlockedDestinationException && !caller.IsCancellationRequested)
            {
                exitError = ProxyChecker.Describe(ex);
                _exits.Failed(exit, exitError);
            }
        }

        var readyIn = _exits!.ReadyIn(uri.Host);
        // Another exit may be ready long before the refused one: come back for that one.
        if (refused is not null) return refused with { RetryAfter = readyIn };
        return exitError is not null
            ? Fail(sw, FetchErrorCodes.ProxyError, $"No connection worked ({tried.Count} tried): {exitError}.", retryAfter: readyIn)
            : Fail(sw, FetchErrorCodes.ExitsResting, "Every connection for this host is resting after a rate limit or an error; the upstream was not contacted.",
                retryAfter: readyIn);
    }

    private static bool IsRefusal(FetchResponse r) => r.Status == FetchStatus.Failed && r.HttpStatus is 403 or 429 or 451;

    private static string Describe(FetchResponse r) => r.ErrorCode == FetchErrorCodes.RateLimited ? "Rate limited (HTTP 403)" : $"HTTP {r.HttpStatus}";

    private async Task<Hop> HopAsync(HttpClient client, Uri uri, FetchRequest request, bool conditional, Stopwatch sw, CancellationToken ct,
        string? token = null)
    {
        using var msg = new HttpRequestMessage(HttpMethod.Get, uri);
        if (token is not null) msg.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        msg.Headers.Accept.ParseAdd("application/json, text/plain;q=0.8, */*;q=0.5");
        if (request.Range is { } range)
        {
            // A range counts the bytes of the file itself, so no content coding is accepted.
            msg.Headers.Range = new RangeHeaderValue(range.From, range.From + range.Length - 1);
        }
        else
        {
            msg.Headers.AcceptEncoding.ParseAdd("gzip");
            msg.Headers.AcceptEncoding.ParseAdd("br");
            msg.Headers.AcceptEncoding.ParseAdd("deflate");
        }

        if (conditional && request.ETag is not null) msg.Headers.TryAddWithoutValidation("If-None-Match", request.ETag);
        if (conditional && request.LastModified is not null) msg.Headers.TryAddWithoutValidation("If-Modified-Since", request.LastModified);

        using var resp = await client.SendAsync(msg, HttpCompletionOption.ResponseHeadersRead, ct);
        var status = (int)resp.StatusCode;

        if (status is >= 300 and < 400 && status != 304)
        {
            var loc = resp.Headers.Location;
            if (loc is null) return Fail(sw, "redirect_without_location", null, status: status);
            return new Hop(null, (loc.IsAbsoluteUri ? loc : new Uri(uri, loc)).ToString(), status);
        }

        var rateLimited = IsRateLimited(resp);
        var retryAfter = RetryAfter(resp, DateTimeOffset.UtcNow);
        if (status == 304)
            return new FetchResponse { Status = FetchStatus.NotModified, HttpStatus = 304, Duration = sw.Elapsed, RetryAfter = retryAfter };
        if (status is 429 or 503)
            return Fail(sw, $"http_{status}", resp.ReasonPhrase, status: status, retryAfter: retryAfter);
        // GitHub (and others) answer rate limits with 403 plus Retry-After or x-ratelimit-remaining: 0. That is
        // a "come back later", not a permanent refusal.
        if (status == 403 && rateLimited)
            return Fail(sw, FetchErrorCodes.RateLimited, $"403 {resp.ReasonPhrase} (rate limited)", status: status, retryAfter: retryAfter);
        if (status is 401 or 403 or 404 or 410 or 451)
            return Fail(sw, $"http_{status}", resp.ReasonPhrase, permanent: true, status: status, retryAfter: retryAfter);
        if (status >= 400)
            return Fail(sw, status >= 500 ? "http_5xx" : "http_4xx", $"{status} {resp.ReasonPhrase}", status: status, retryAfter: retryAfter);

        long? totalLength = null;
        if (request.Range is { } asked)
        {
            totalLength = resp.Content.Headers.ContentRange?.Length;
            if (status != 206 || totalLength is null || resp.Content.Headers.ContentRange?.From != asked.From)
                return Fail(sw, "range_unsupported", "The server does not send parts of the file.", permanent: true, status: status);
        }

        if (resp.Content.Headers.ContentLength is { } len && len > request.MaxBytes)
            return Fail(sw, "too_large", $"Declared {len} bytes, limit {request.MaxBytes}.", status: status);

        await using var raw = await resp.Content.ReadAsStreamAsync(ct);
        // A leading UTF-8 byte-order mark is not part of a JSON document (RFC 8259 §8.1) and JsonDocument.Parse
        // over bytes rejects it. An uncompressed body drops it while being read (never a gzip body: the gzip
        // magic is not a BOM); a compressed one while being decoded. The hash then describes the document.
        var read = await ReadCappedAsync(raw, resp.Content.Headers.ContentLength, request.MaxBytes,
            dropUtf8Bom: request.Range is null && IsIdentity(resp.Content.Headers.ContentEncoding), ct);
        if (read is not { } wire) return Fail(sw, "too_large", $"Body exceeds {request.MaxBytes} bytes.", status: status);
        var compressed = wire.Bytes;

        byte[] body;
        try
        {
            body = await DecompressAsync(compressed, resp.Content.Headers.ContentEncoding, request.MaxDecompressedBytes, ct);
        }
        // Corrupt input: GZip/ZLib report InvalidDataException, Brotli reports InvalidOperationException.
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException && ex is not ObjectDisposedException)
        {
            return Fail(sw, "bad_encoding", ex.Message, status: status);
        }

        return new FetchResponse
        {
            Status = FetchStatus.Ok,
            HttpStatus = status,
            Body = body,
            ContentHash = Convert.ToHexStringLower(SHA256.HashData(body)),
            TotalLength = totalLength,
            ETag = resp.Headers.ETag?.ToString(),
            LastModified = resp.Content.Headers.LastModified?.ToString("R"),
            BytesRead = wire.WireLength,
            Duration = sw.Elapsed,
        };
    }

    public async Task<LinkProbeResult> ProbeAsync(string url, TimeSpan deadline, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var active = new Stopwatch();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            var current = url;
            for (var hop = 0; hop <= _o.MaxRedirects; hop++)
            {
                if (!UrlCanonicalizer.TryCanonicalize(current, out var canonical, _o.AllowHttp))
                    return new LinkProbeResult(LinkState.Unavailable, null, "none", null, sw.Elapsed, "bad_url");
                var uri = new Uri(canonical);
                using var gate = await AcquireAsync(uri.Host, ct);
                if (gate is null) return new LinkProbeResult(LinkState.Unknown, null, "none", null, sw.Elapsed, FetchErrorCodes.LocalQueueTimeout);
                var remaining = deadline - active.Elapsed;
                if (remaining <= TimeSpan.Zero) return new LinkProbeResult(LinkState.Unknown, null, "none", null, sw.Elapsed, "timeout");
                cts.CancelAfter(remaining);
                active.Start();
                try
                {
                    // HEAD first; servers that refuse HEAD get a 1-byte Range GET, and we stop reading after the headers.
                    foreach (var method in new[] { HttpMethod.Head, HttpMethod.Get })
                    {
                        using var msg = new HttpRequestMessage(method, uri);
                        if (method == HttpMethod.Get) msg.Headers.Range = new RangeHeaderValue(0, 0);
                        using var resp = await _client.SendAsync(msg, HttpCompletionOption.ResponseHeadersRead, cts.Token);
                        var status = (int)resp.StatusCode;
                        if (method == HttpMethod.Head && status is 405 or 501 or 403) continue;
                        if (status is >= 300 and < 400 && resp.Headers.Location is { } loc)
                        {
                            current = (loc.IsAbsoluteUri ? loc : new Uri(uri, loc)).ToString();
                            goto nextHop;
                        }

                        if (status == 403 && IsRateLimited(resp))
                            return new LinkProbeResult(LinkState.Unknown, status, method.Method, null, sw.Elapsed, FetchErrorCodes.RateLimited);
                        var state = status switch
                        {
                            >= 200 and < 300 => LinkState.Available,
                            404 or 410 => LinkState.Unavailable,
                            401 or 403 => LinkState.Expired, // typically an expired signed URL
                            429 or >= 500 => LinkState.Unknown,
                            _ => LinkState.Unknown,
                        };
                        long? length = resp.Content.Headers.ContentRange?.Length ?? resp.Content.Headers.ContentLength;
                        return new LinkProbeResult(state, status, method.Method, length, sw.Elapsed, null);
                    }

                    return new LinkProbeResult(LinkState.Unknown, null, "GET", null, sw.Elapsed, "no_method");
                }
                finally
                {
                    active.Stop();
                    cts.CancelAfter(Timeout.InfiniteTimeSpan);
                }
            nextHop:;
            }

            return new LinkProbeResult(LinkState.Unknown, null, "GET", null, sw.Elapsed, "too_many_redirects");
        }
        catch (Exception ex) when (ex is BlockedDestinationException || ex.InnerException is BlockedDestinationException)
        {
            return new LinkProbeResult(LinkState.Blocked, null, "none", null, sw.Elapsed, "blocked_destination");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new LinkProbeResult(LinkState.Unknown, null, "none", null, sw.Elapsed, "timeout");
        }
        catch (HttpRequestException ex)
        {
            var state = ex.HttpRequestError == HttpRequestError.NameResolutionError ? LinkState.Unavailable : LinkState.Unknown;
            return new LinkProbeResult(state, null, "none", null, sw.Elapsed, ex.HttpRequestError.ToString());
        }
        catch (IOException) when (!ct.IsCancellationRequested)
        {
            return new LinkProbeResult(LinkState.Unknown, null, "none", null, sw.Elapsed, FetchErrorCodes.BodyRead);
        }
    }

    /// <summary>Takes a global and a per-host slot, waiting at most <see cref="FetcherOptions.QueueTimeoutSeconds"/>.
    /// Returns null when the wait timed out; throws only when <paramref name="ct"/> is cancelled.</summary>
    private async Task<IDisposable?> AcquireAsync(string host, CancellationToken ct)
    {
        SemaphoreSlim perHost;
        lock (_hostLock)
        {
            if (!_perHost.TryGetValue(host, out perHost!))
            {
                if (_perHost.Count > 10_000) _perHost.Clear();
                perHost = _perHost[host] = new SemaphoreSlim(Math.Max(1, _o.PerHostConcurrency));
            }
        }

        using var queue = CancellationTokenSource.CreateLinkedTokenSource(ct);
        queue.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, _o.QueueTimeoutSeconds)));
        try
        {
            await _global.WaitAsync(queue.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }

        try
        {
            await perHost.WaitAsync(queue.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _global.Release();
            return null;
        }
        catch
        {
            _global.Release();
            throw;
        }

        return new Releaser(_global, perHost);
    }

    private sealed class Releaser(SemaphoreSlim a, SemaphoreSlim b) : IDisposable
    {
        private int _done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 1) return;
            b.Release();
            a.Release();
        }
    }

    /// <summary>A body as read off the wire: <see cref="Bytes"/> (without a leading UTF-8 BOM when the read was asked to
    /// drop it) and <see cref="WireLength"/>, the number of bytes actually received.</summary>
    internal readonly record struct CappedBody(byte[] Bytes, long WireLength);

    private static ReadOnlySpan<byte> Utf8Bom => [0xEF, 0xBB, 0xBF];

    /// <summary>
    /// Reads the (possibly compressed) body, at most <paramref name="max"/> bytes; null when it is longer. With a declared
    /// length (already checked against the cap) the bytes go straight into an array of that size. Without one they are
    /// collected in pooled chunks and copied once into an exact-size array, so no doubling buffer and no second full copy
    /// is ever alive. With <paramref name="dropUtf8Bom"/> (an uncompressed body) a leading UTF-8 byte-order mark is read
    /// but not stored, so dropping it costs no second copy of the document. A body shorter than its declared length is an
    /// <see cref="IOException"/> (transient, like any body that breaks off).
    /// </summary>
    internal static async Task<CappedBody?> ReadCappedAsync(Stream s, long? declaredLength, long max, bool dropUtf8Bom, CancellationToken ct)
    {
        // The first up-to-3 bytes, read separately only when a BOM may have to be dropped.
        var head = new byte[Utf8Bom.Length];
        var headLength = 0;
        if (dropUtf8Bom)
        {
            while (headLength < head.Length)
            {
                var n = await s.ReadAsync(head.AsMemory(headLength), ct);
                if (n == 0) break;
                headLength += n;
            }
        }

        var skip = headLength == Utf8Bom.Length && head.AsSpan().SequenceEqual(Utf8Bom) ? Utf8Bom.Length : 0;
        var keptLength = headLength - skip;

        if (declaredLength is { } declared && declared <= max && declared <= Array.MaxLength)
        {
            if (headLength > declared) throw new IOException($"The body is longer than its declared {declared} bytes.");
            var exact = new byte[declared - skip];
            head.AsSpan(skip, keptLength).CopyTo(exact);
            var filled = keptLength;
            while (filled < exact.Length)
            {
                var read = await s.ReadAsync(exact.AsMemory(filled), ct);
                if (read == 0) throw new IOException($"The body ended after {filled + skip} of {declared} declared bytes.");
                filled += read;
            }

            var probe = new byte[1];
            if (await s.ReadAsync(probe, ct) > 0) throw new IOException($"The body is longer than its declared {declared} bytes.");
            return new CappedBody(exact, declared);
        }

        if (headLength > max) return null;
        using var chunks = new ChunkBuffer();
        if (keptLength > 0)
        {
            head.AsSpan(skip, keptLength).CopyTo(chunks.WritableMemory().Span);
            chunks.Advance(keptLength);
        }

        while (true)
        {
            var target = chunks.WritableMemory();
            var n = await s.ReadAsync(target, ct);
            if (n == 0) break;
            if (skip + chunks.Length + n > max) return null;
            chunks.Advance(n);
        }

        return new CappedBody(chunks.ToArray(), skip + chunks.Length);
    }

    /// <summary>
    /// Decodes <paramref name="data"/> per its Content-Encoding (or the gzip magic), refusing more than
    /// <paramref name="max"/> decoded bytes with <see cref="DecompressionLimitException"/>. An uncompressed body is
    /// returned as it is (its BOM is dropped while reading it); a decoded one never starts with a UTF-8 byte-order mark.
    /// A compressed body is decoded twice: the first pass only counts (and reads the first bytes
    /// for the BOM) through a small pooled buffer, so an oversized body is refused before anything large is allocated;
    /// the second pass decodes into an array of exactly the counted size.
    /// </summary>
    internal static async Task<byte[]> DecompressAsync(byte[] data, ICollection<string> encodings, long max, CancellationToken ct)
    {
        var encoding = ContentEncoding(encodings);
        // Some servers send gzip bytes without the header; sniff the gzip magic too.
        if (encoding is null && data.Length > 2 && data[0] == 0x1F && data[1] == 0x8B) encoding = "gzip";
        if (encoding is null or "identity")
        {
            // An uncompressed body's BOM was already dropped while reading it (ReadCappedAsync): no copy here.
            if (data.Length > max) throw new DecompressionLimitException(max);
            return data;
        }

        if (encoding is not ("gzip" or "x-gzip" or "br" or "deflate"))
            throw new InvalidDataException($"Unsupported content encoding '{encoding}'.");

        var scratch = ArrayPool<byte>.Shared.Rent(ScratchSize);
        try
        {
            // Pass 1: measure.
            long total = 0;
            var head = new byte[3];
            var headLength = 0;
            await using (var decoder = Decoder(data, encoding))
            {
                int n;
                while ((n = await decoder.ReadAsync(scratch.AsMemory(0, ScratchSize), ct)) > 0)
                {
                    if (total + n > max) throw new DecompressionLimitException(max);
                    for (var i = 0; headLength < head.Length && i < n; i++) head[headLength++] = scratch[i];
                    total += n;
                }
            }

            var skip = headLength == 3 && head[0] == 0xEF && head[1] == 0xBB && head[2] == 0xBF ? 3 : 0;
            var body = new byte[total - skip];

            // Pass 2: decode into the exact-size array, dropping a leading BOM.
            await using (var decoder = Decoder(data, encoding))
            {
                if (skip > 0) await ReadFullyAsync(decoder, scratch.AsMemory(0, skip), ct);
                await ReadFullyAsync(decoder, body, ct);
                if (await decoder.ReadAsync(scratch.AsMemory(0, 1), ct) > 0)
                    throw new InvalidDataException("The body decoded differently on the second pass.");
            }

            return body;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(scratch);
        }
    }

    private static string? ContentEncoding(ICollection<string> encodings) => encodings.LastOrDefault()?.Trim().ToLowerInvariant();

    /// <summary>True when the body is not content-encoded (no Content-Encoding, or identity). A headerless gzip body
    /// counts as identity here; that is harmless, since it never starts with a BOM.</summary>
    internal static bool IsIdentity(ICollection<string> encodings) => ContentEncoding(encodings) is null or "identity";

    private static Stream Decoder(byte[] data, string encoding)
    {
        var input = new MemoryStream(data, writable: false);
        return encoding switch
        {
            "br" => new BrotliStream(input, CompressionMode.Decompress),
            "deflate" => new ZLibStream(input, CompressionMode.Decompress),
            _ => new GZipStream(input, CompressionMode.Decompress),
        };
    }

    private static async Task ReadFullyAsync(Stream s, Memory<byte> target, CancellationToken ct)
    {
        var filled = 0;
        while (filled < target.Length)
        {
            var n = await s.ReadAsync(target[filled..], ct);
            if (n == 0) throw new InvalidDataException("The body decoded differently on the second pass.");
            filled += n;
        }
    }

    /// <summary>Bytes of unknown total length in pooled chunks (64 KiB growing to 1 MiB), copied once into an
    /// exact-size array at the end.</summary>
    private sealed class ChunkBuffer : IDisposable
    {
        private const int FirstChunk = 64 * 1024;
        private const int LargestChunk = 1024 * 1024;
        private readonly List<(byte[] Array, int Used)> _chunks = [];

        public long Length { get; private set; }

        public Memory<byte> WritableMemory()
        {
            if (_chunks.Count == 0 || _chunks[^1].Used == _chunks[^1].Array.Length)
            {
                var size = _chunks.Count == 0 ? FirstChunk : Math.Min(LargestChunk, _chunks[^1].Array.Length * 2);
                _chunks.Add((ArrayPool<byte>.Shared.Rent(size), 0));
            }

            var (array, used) = _chunks[^1];
            return array.AsMemory(used);
        }

        public void Advance(int count)
        {
            var (array, used) = _chunks[^1];
            _chunks[^1] = (array, used + count);
            Length += count;
        }

        public byte[] ToArray()
        {
            var result = new byte[Length];
            var offset = 0;
            foreach (var (array, used) in _chunks)
            {
                array.AsSpan(0, used).CopyTo(result.AsSpan(offset));
                offset += used;
            }

            return result;
        }

        public void Dispose()
        {
            foreach (var (array, _) in _chunks) ArrayPool<byte>.Shared.Return(array);
            _chunks.Clear();
        }
    }

    /// <summary>True when the response says the client is being rate limited: a Retry-After header, or
    /// <c>x-ratelimit-remaining: 0</c> (GitHub's primary limit).</summary>
    internal static bool IsRateLimited(HttpResponseMessage resp) =>
        resp.Headers.RetryAfter is not null || RateLimitRemaining(resp) == 0;

    /// <summary>When to come back: Retry-After (seconds or date), else, when the quota is exhausted, the
    /// <c>x-ratelimit-reset</c> epoch time. Null when absent or already in the past.</summary>
    internal static TimeSpan? RetryAfter(HttpResponseMessage resp, DateTimeOffset now)
    {
        var ra = resp.Headers.RetryAfter;
        if (ra?.Delta is { } d) return d > TimeSpan.Zero ? d : null;
        if (ra?.Date is { } date) return date - now is var diff && diff > TimeSpan.Zero ? diff : null;
        if (RateLimitRemaining(resp) == 0 && Header(resp, "x-ratelimit-reset") is { } reset &&
            long.TryParse(reset, NumberStyles.None, CultureInfo.InvariantCulture, out var epoch) && epoch < 253_402_300_800L)
        {
            var wait = DateTimeOffset.FromUnixTimeSeconds(epoch) - now;
            return wait > TimeSpan.Zero ? wait : null;
        }

        return null;
    }

    private static long? RateLimitRemaining(HttpResponseMessage resp) =>
        Header(resp, "x-ratelimit-remaining") is { } v && long.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null;

    private static string? Header(HttpResponseMessage resp, string name) =>
        resp.Headers.TryGetValues(name, out var values) ? values.FirstOrDefault()?.Trim() : null;

    private static FetchResponse Fail(Stopwatch sw, string code, string? message, bool permanent = false, int? status = null, TimeSpan? retryAfter = null) =>
        new()
        {
            Status = FetchStatus.Failed,
            ErrorCode = code,
            ErrorMessage = message,
            Permanent = permanent,
            HttpStatus = status,
            RetryAfter = retryAfter,
            Duration = sw.Elapsed,
        };

    public void Dispose()
    {
        _client.Dispose();
        _global.Dispose();
    }
}

public sealed class BlockedDestinationException(string host) : Exception($"Blocked non-public destination: {host}")
{
    public string Host { get; } = host;
}

public sealed class DecompressionLimitException(long max) : Exception($"Decompressed body exceeds {max} bytes.");
