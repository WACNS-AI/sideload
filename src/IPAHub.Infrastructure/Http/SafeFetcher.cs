using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using IPAHub.Application.Ports;
using IPAHub.Domain;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace IPAHub.Infrastructure.Http;

public sealed class FetcherOptions
{
    public const string Section = "Fetcher";
    public string UserAgent { get; set; } = "IPAHub/1.0 (+metadata aggregator; respects robots and Retry-After)";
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
}

/// <summary>
/// Outbound HTTP for upstream metadata (spec §6, §14):
/// - DNS is resolved by us and every address checked with <see cref="NetworkGuard"/>; the socket connects to the
///   checked address, so DNS rebinding between check and connect is impossible.
/// - Redirects are followed manually (max 5) and each hop is re-validated (scheme, userinfo, address).
/// - Compressed bytes and decompressed bytes are both capped; reading stops at the cap.
/// - No cookies, no credentials, no Authorization headers are ever sent.
/// - Query strings are redacted from logs.
/// </summary>
public sealed class SafeFetcher : ISafeFetcher, IDisposable
{
    private readonly HttpClient _client;
    private readonly FetcherOptions _o;
    private readonly ILogger<SafeFetcher> _log;
    private readonly SemaphoreSlim _global;
    private readonly Dictionary<string, SemaphoreSlim> _perHost = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _hostLock = new();

    public SafeFetcher(IOptions<FetcherOptions> options, ILogger<SafeFetcher> log)
    {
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
            ConnectCallback = ConnectAsync,
        };
        _client = new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
        _client.DefaultRequestHeaders.UserAgent.ParseAdd(_o.UserAgent);
    }

    private async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext ctx, CancellationToken ct)
    {
        var host = ctx.DnsEndPoint.Host;
        IPAddress[] addresses = IPAddress.TryParse(host, out var literal) ? [literal] : await Dns.GetHostAddressesAsync(host, ct);
        var allowPrivate = _o.AllowPrivateHosts.Contains(host, StringComparer.OrdinalIgnoreCase);
        var permitted = addresses.Where(a => allowPrivate || NetworkGuard.IsPublic(a)).ToArray();
        if (permitted.Length == 0) throw new BlockedDestinationException(host);

        Exception? last = null;
        foreach (var address in permitted)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, ctx.DnsEndPoint.Port), ct);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (Exception ex) when (ex is SocketException or IOException)
            {
                socket.Dispose();
                last = ex;
            }
        }

        throw last ?? new HttpRequestException("Connect failed.");
    }

    public async Task<FetchResponse> GetAsync(FetchRequest request, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(request.Deadline);
        var url = request.Url;
        try
        {
            for (var hop = 0; hop <= _o.MaxRedirects; hop++)
            {
                if (!UrlCanonicalizer.TryCanonicalize(url, out var canonical, _o.AllowHttp))
                    return Fail(sw, "bad_url", "URL is not an allowed https URL.", permanent: true);
                var uri = new Uri(canonical);

                using var gate = await AcquireAsync(uri.Host, deadline.Token);
                using var msg = new HttpRequestMessage(HttpMethod.Get, uri);
                msg.Headers.Accept.ParseAdd("application/json, text/plain;q=0.8, */*;q=0.5");
                msg.Headers.AcceptEncoding.ParseAdd("gzip");
                msg.Headers.AcceptEncoding.ParseAdd("br");
                msg.Headers.AcceptEncoding.ParseAdd("deflate");
                if (hop == 0 && request.ETag is not null) msg.Headers.TryAddWithoutValidation("If-None-Match", request.ETag);
                if (hop == 0 && request.LastModified is not null) msg.Headers.TryAddWithoutValidation("If-Modified-Since", request.LastModified);

                using var resp = await _client.SendAsync(msg, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
                var status = (int)resp.StatusCode;

                if (status is >= 300 and < 400 && status != 304)
                {
                    var loc = resp.Headers.Location;
                    if (loc is null) return Fail(sw, "redirect_without_location", null, status: status);
                    url = (loc.IsAbsoluteUri ? loc : new Uri(uri, loc)).ToString();
                    continue;
                }

                var retryAfter = RetryAfter(resp);
                if (status == 304)
                    return new FetchResponse { Status = FetchStatus.NotModified, HttpStatus = 304, Duration = sw.Elapsed, RetryAfter = retryAfter };
                if (status is 429 or 503)
                    return Fail(sw, $"http_{status}", resp.ReasonPhrase, status: status, retryAfter: retryAfter);
                if (status is 401 or 403 or 404 or 410 or 451)
                    return Fail(sw, $"http_{status}", resp.ReasonPhrase, permanent: true, status: status);
                if (status >= 400)
                    return Fail(sw, status >= 500 ? "http_5xx" : "http_4xx", $"{status} {resp.ReasonPhrase}", status: status);

                if (resp.Content.Headers.ContentLength is { } len && len > request.MaxBytes)
                    return Fail(sw, "too_large", $"Declared {len} bytes, limit {request.MaxBytes}.", status: status);

                await using var raw = await resp.Content.ReadAsStreamAsync(deadline.Token);
                var (compressed, overflow) = await ReadCappedAsync(raw, request.MaxBytes, deadline.Token);
                if (overflow) return Fail(sw, "too_large", $"Body exceeds {request.MaxBytes} bytes.", status: status);

                byte[] body;
                try
                {
                    body = await DecompressAsync(compressed, resp.Content.Headers.ContentEncoding, request.MaxDecompressedBytes, deadline.Token);
                }
                catch (InvalidDataException ex)
                {
                    return Fail(sw, "bad_encoding", ex.Message, status: status);
                }

                return new FetchResponse
                {
                    Status = FetchStatus.Ok,
                    HttpStatus = status,
                    Body = body,
                    ContentHash = Convert.ToHexStringLower(SHA256.HashData(body)),
                    ETag = resp.Headers.ETag?.ToString(),
                    LastModified = resp.Content.Headers.LastModified?.ToString("R"),
                    BytesRead = compressed.Length,
                    Duration = sw.Elapsed,
                };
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
    }

    public async Task<LinkProbeResult> ProbeAsync(string url, TimeSpan deadline, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(deadline);
        try
        {
            var current = url;
            for (var hop = 0; hop <= _o.MaxRedirects; hop++)
            {
                if (!UrlCanonicalizer.TryCanonicalize(current, out var canonical, _o.AllowHttp))
                    return new LinkProbeResult(LinkState.Unavailable, null, "none", null, sw.Elapsed, "bad_url");
                var uri = new Uri(canonical);
                using var gate = await AcquireAsync(uri.Host, cts.Token);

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
    }

    private async Task<IDisposable> AcquireAsync(string host, CancellationToken ct)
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

        await _global.WaitAsync(ct);
        try
        {
            await perHost.WaitAsync(ct);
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

    private static async Task<(byte[] Bytes, bool Overflow)> ReadCappedAsync(Stream s, long max, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        var buffer = new byte[81920];
        int n;
        while ((n = await s.ReadAsync(buffer, ct)) > 0)
        {
            if (ms.Length + n > max) return ([], true);
            ms.Write(buffer, 0, n);
        }

        return (ms.ToArray(), false);
    }

    internal static async Task<byte[]> DecompressAsync(byte[] data, ICollection<string> encodings, long max, CancellationToken ct)
    {
        var encoding = encodings.LastOrDefault()?.Trim().ToLowerInvariant();
        // Some servers send gzip bytes without the header; sniff the gzip magic too.
        if (encoding is null && data.Length > 2 && data[0] == 0x1F && data[1] == 0x8B) encoding = "gzip";
        if (encoding is null or "identity")
        {
            if (data.Length > max) throw new DecompressionLimitException(max);
            return data;
        }

        await using var input = new MemoryStream(data);
        await using Stream decoder = encoding switch
        {
            "gzip" or "x-gzip" => new GZipStream(input, CompressionMode.Decompress),
            "br" => new BrotliStream(input, CompressionMode.Decompress),
            "deflate" => new ZLibStream(input, CompressionMode.Decompress),
            _ => throw new InvalidDataException($"Unsupported content encoding '{encoding}'."),
        };
        using var output = new MemoryStream();
        var buffer = new byte[81920];
        int n;
        while ((n = await decoder.ReadAsync(buffer, ct)) > 0)
        {
            if (output.Length + n > max) throw new DecompressionLimitException(max);
            output.Write(buffer, 0, n);
        }

        return output.ToArray();
    }

    private static TimeSpan? RetryAfter(HttpResponseMessage resp)
    {
        var ra = resp.Headers.RetryAfter;
        if (ra is null) return null;
        if (ra.Delta is { } d) return d < TimeSpan.Zero ? null : d;
        if (ra.Date is { } date) return date - DateTimeOffset.UtcNow is { } diff && diff > TimeSpan.Zero ? diff : null;
        return null;
    }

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
