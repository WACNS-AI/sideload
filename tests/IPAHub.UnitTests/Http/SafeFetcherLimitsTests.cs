using System.IO.Compression;
using System.Security.Cryptography;
using IPAHub.Application.Ingestion;
using IPAHub.Application.Ports;
using IPAHub.Infrastructure.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace IPAHub.UnitTests.Http;

/// <summary>SafeFetcher limits from the spec §14 security audit: redirects to non-public addresses, the redirect cap,
/// decompression bombs, and the memory one fetch holds (one copy of the document, not a growing buffer plus a copy).</summary>
public class SafeFetcherLimitsTests
{
    private const int Mib = 1024 * 1024;

    private static SafeFetcher Fetcher(int maxRedirects = 5) =>
        new(Options.Create(new FetcherOptions
        {
            AllowHttp = true,
            AllowPrivateHosts = ["127.0.0.1"],
            MaxRedirects = maxRedirects,
        }), NullLogger<SafeFetcher>.Instance);

    private static FetchRequest Request(string url, long maxBytes = Mib, long maxDecompressed = 4 * Mib) =>
        new(url, null, null, maxBytes, maxDecompressed, TimeSpan.FromSeconds(30));

    private static byte[] Compress(byte[] data, string encoding)
    {
        using var output = new MemoryStream();
        using (Stream encoder = encoding switch
        {
            "br" => new BrotliStream(output, CompressionLevel.Optimal, leaveOpen: true),
            "deflate" => new ZLibStream(output, CompressionLevel.Optimal, leaveOpen: true),
            _ => new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true),
        })
        {
            encoder.Write(data);
        }

        return output.ToArray();
    }

    // ------------------------------------------------------------------ redirects

    [Theory]
    [InlineData("http://169.254.169.254/latest/meta-data/")] // cloud metadata
    [InlineData("http://10.0.0.5/repo.json")] // private range
    [InlineData("http://[::1]/repo.json")] // IPv6 loopback
    [InlineData("http://localhost/repo.json")] // a name that resolves to loopback
    public async Task Redirect_to_a_non_public_address_is_refused(string target)
    {
        await using var server = new LoopbackHttpServer((_, _, s) =>
            LoopbackHttpServer.WriteAsync(s, 302, "Found", [], $"Location: {target}"));
        using var fetcher = Fetcher();

        var r = await fetcher.GetAsync(Request(server.Url("/repo.json")), CancellationToken.None);

        Assert.Equal(FetchStatus.Failed, r.Status);
        Assert.Equal("blocked_destination", r.ErrorCode);
        Assert.True(r.Permanent);
        Assert.Null(r.Body);
        Assert.Single(server.Requests);
    }

    [Fact]
    public async Task Relative_redirect_back_to_an_allowed_host_is_followed()
    {
        await using var server = new LoopbackHttpServer((_, path, s) => path == "/old.json"
            ? LoopbackHttpServer.WriteAsync(s, 301, "Moved Permanently", [], "Location: /new.json")
            : LoopbackHttpServer.WriteAsync(s, 200, "OK", "{}"u8.ToArray()));
        using var fetcher = Fetcher();
        var redirects = new List<FetchRedirect>();

        var r = await fetcher.GetAsync(Request(server.Url("/old.json")), redirects, CancellationToken.None);

        Assert.Equal(FetchStatus.Ok, r.Status);
        var hop = Assert.Single(redirects);
        Assert.Equal(server.Url("/old.json"), hop.FromUrl);
        Assert.Equal(server.Url("/new.json"), hop.ToUrl);
        Assert.Equal(301, hop.HttpStatus);
        Assert.True(hop.IsPermanent);
    }

    [Fact]
    public async Task Redirect_chain_reports_every_hop_with_its_status_in_order()
    {
        await using var server = new LoopbackHttpServer((_, path, s) => path switch
        {
            "/a" => LoopbackHttpServer.WriteAsync(s, 308, "Permanent Redirect", [], "Location: /b"),
            "/b" => LoopbackHttpServer.WriteAsync(s, 307, "Temporary Redirect", [], "Location: /c?sig=1"),
            _ => LoopbackHttpServer.WriteAsync(s, 200, "OK", "{}"u8.ToArray()),
        });
        using var fetcher = Fetcher();
        var redirects = new List<FetchRedirect>();

        var r = await fetcher.GetAsync(Request(server.Url("/a")), redirects, CancellationToken.None);

        Assert.Equal(FetchStatus.Ok, r.Status);
        Assert.Equal([new FetchRedirect(server.Url("/a"), server.Url("/b"), 308), new FetchRedirect(server.Url("/b"), server.Url("/c?sig=1"), 307)],
            redirects);
        Assert.Equal([server.Url("/b")], SourceAliasRules.AliasesFor(new SourceRecord { Name = "a", CanonicalUrl = server.Url("/a") }, redirects));
    }

    [Theory]
    [InlineData(5)]
    [InlineData(2)]
    public async Task Redirect_cap_stops_an_endless_chain(int maxRedirects)
    {
        var next = 0;
        await using var server = new LoopbackHttpServer((_, _, s) =>
            LoopbackHttpServer.WriteAsync(s, 302, "Found", [], $"Location: /hop{Interlocked.Increment(ref next)}"));
        using var fetcher = Fetcher(maxRedirects);

        var r = await fetcher.GetAsync(Request(server.Url("/start")), CancellationToken.None);

        Assert.Equal(FetchStatus.Failed, r.Status);
        Assert.Equal("too_many_redirects", r.ErrorCode);
        // The first request plus one per allowed redirect, and not one more.
        Assert.Equal(maxRedirects + 1, server.Requests.Count);
    }

    [Fact]
    public async Task Chain_exactly_at_the_cap_succeeds()
    {
        await using var server = new LoopbackHttpServer((_, path, s) =>
        {
            var n = int.Parse(path.AsSpan(2), provider: System.Globalization.CultureInfo.InvariantCulture);
            return n < 3
                ? LoopbackHttpServer.WriteAsync(s, 302, "Found", [], $"Location: /h{n + 1}")
                : LoopbackHttpServer.WriteAsync(s, 200, "OK", "{}"u8.ToArray());
        });
        using var fetcher = Fetcher(maxRedirects: 3);

        var r = await fetcher.GetAsync(Request(server.Url("/h0")), CancellationToken.None);

        Assert.Equal(FetchStatus.Ok, r.Status);
        Assert.Equal(4, server.Requests.Count);
    }

    // ------------------------------------------------------------------ decompression bombs

    [Theory]
    [InlineData("gzip")]
    [InlineData("br")]
    [InlineData("deflate")]
    public async Task Decompression_bomb_is_refused(string encoding)
    {
        var bomb = Compress(new byte[16 * Mib], encoding); // a few KiB on the wire
        Assert.True(bomb.Length < 64 * 1024);
        await using var server = new LoopbackHttpServer((_, _, s) =>
            LoopbackHttpServer.WriteAsync(s, 200, "OK", bomb, "Content-Type: application/json", $"Content-Encoding: {encoding}"));
        using var fetcher = Fetcher();

        var r = await fetcher.GetAsync(Request(server.Url("/repo.json"), maxDecompressed: 4 * Mib), CancellationToken.None);

        Assert.Equal(FetchStatus.Failed, r.Status);
        Assert.Equal("too_large_decompressed", r.ErrorCode);
        Assert.Null(r.Body);
    }

    [Fact]
    public async Task Headerless_gzip_bomb_is_sniffed_and_refused()
    {
        var bomb = Compress(new byte[16 * Mib], "gzip");
        await using var server = new LoopbackHttpServer((_, _, s) => LoopbackHttpServer.WriteAsync(s, 200, "OK", bomb));
        using var fetcher = Fetcher();

        var r = await fetcher.GetAsync(Request(server.Url("/repo.json"), maxDecompressed: 4 * Mib), CancellationToken.None);

        Assert.Equal("too_large_decompressed", r.ErrorCode);
    }

    [Fact]
    public async Task Bomb_is_refused_before_anything_large_is_allocated()
    {
        var bomb = Compress(new byte[64 * Mib], "gzip");

        var before = GC.GetAllocatedBytesForCurrentThread();
        var task = SafeFetcher.DecompressAsync(bomb, ["gzip"], 4 * Mib, CancellationToken.None);
        Assert.True(task.IsCompleted, "decoding an in-memory body is expected to complete synchronously");
        await Assert.ThrowsAsync<DecompressionLimitException>(() => task);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.True(allocated < Mib, $"allocated {allocated} bytes while refusing a bomb");
    }

    [Fact]
    public async Task Body_exactly_at_the_decompressed_cap_is_accepted()
    {
        var doc = new byte[2 * Mib];
        Array.Fill(doc, (byte)' ');
        doc[0] = (byte)'{';
        doc[^1] = (byte)'}';

        var body = await SafeFetcher.DecompressAsync(Compress(doc, "gzip"), ["gzip"], doc.Length, CancellationToken.None);

        Assert.Equal(doc, body);
        await Assert.ThrowsAsync<DecompressionLimitException>(() =>
            SafeFetcher.DecompressAsync(Compress(doc, "gzip"), ["gzip"], doc.Length - 1, CancellationToken.None));
    }

    [Fact]
    public async Task Identity_body_over_the_decompressed_cap_is_refused()
    {
        await Assert.ThrowsAsync<DecompressionLimitException>(() =>
            SafeFetcher.DecompressAsync(new byte[1025], [], 1024, CancellationToken.None));
    }

    // ------------------------------------------------------------------ memory per fetch

    [Theory]
    [InlineData("gzip")]
    [InlineData("br")]
    [InlineData("deflate")]
    public async Task Decompressed_document_is_allocated_once_at_its_exact_size(string encoding)
    {
        var doc = new byte[8 * Mib];
        new Random(42).NextBytes(doc.AsSpan(0, 64 * 1024)); // not only zeros
        var compressed = Compress(doc, encoding);

        var before = GC.GetAllocatedBytesForCurrentThread();
        var task = SafeFetcher.DecompressAsync(compressed, [encoding], 16 * Mib, CancellationToken.None);
        Assert.True(task.IsCompleted, "decoding an in-memory body is expected to complete synchronously");
        var body = await task;
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(doc.Length, body.Length);
        Assert.True(body.AsSpan().SequenceEqual(doc));
        // One exact-size copy plus decoder state. A doubling MemoryStream plus ToArray would be about 3x.
        Assert.True(allocated < doc.Length + 2 * Mib, $"allocated {allocated} bytes for a {doc.Length}-byte document");
    }

    [Fact]
    public async Task Compressed_bom_is_dropped_while_decoding_without_another_copy()
    {
        byte[] json = [0xEF, 0xBB, 0xBF, .. "{\"name\":\"x\"}"u8];

        var body = await SafeFetcher.DecompressAsync(Compress(json, "gzip"), ["gzip"], Mib, CancellationToken.None);

        Assert.Equal("{\"name\":\"x\"}"u8.ToArray(), body);
    }

    [Fact]
    public async Task Body_with_a_declared_length_is_read_into_one_exact_array()
    {
        var data = new byte[4 * Mib];
        await using var stream = new MemoryStream(data);

        var before = GC.GetAllocatedBytesForCurrentThread();
        var task = SafeFetcher.ReadCappedAsync(stream, data.Length, 8 * Mib, dropUtf8Bom: true, CancellationToken.None);
        Assert.True(task.IsCompleted);
        var read = await task;
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(data.Length, read!.Value.Bytes.Length);
        Assert.True(allocated < data.Length + 64 * 1024, $"allocated {allocated} bytes for a {data.Length}-byte body");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Uncompressed_bom_is_dropped_while_reading_without_another_copy(bool declared)
    {
        var data = new byte[4 * Mib];
        Array.Fill(data, (byte)' ');
        data[0] = 0xEF;
        data[1] = 0xBB;
        data[2] = 0xBF;
        data[3] = (byte)'{';
        data[^1] = (byte)'}';
        // Warm up: the undeclared path reads through pooled chunks, which the pool allocates only on first use.
        await using (var warmUp = new MemoryStream(data))
            await SafeFetcher.ReadCappedAsync(warmUp, declared ? data.Length : null, 8 * Mib, dropUtf8Bom: true, CancellationToken.None);
        await using var stream = new MemoryStream(data);

        var before = GC.GetAllocatedBytesForCurrentThread();
        var task = SafeFetcher.ReadCappedAsync(stream, declared ? data.Length : null, 8 * Mib, dropUtf8Bom: true, CancellationToken.None);
        Assert.True(task.IsCompleted);
        var read = (await task)!.Value;
        var body = await SafeFetcher.DecompressAsync(read.Bytes, [], 8 * Mib, CancellationToken.None);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Same(read.Bytes, body); // the identity "decode" is the array as read, not a copy without the BOM
        Assert.Equal(data.Length - 3, body.Length);
        Assert.True(body.AsSpan().SequenceEqual(data.AsSpan(3)));
        Assert.Equal(data.Length, read.WireLength);
        // One exact-size copy. Stripping the BOM by copying would be about 2x. The undeclared path also rents pooled
        // chunks, which the shared pool may have to allocate again if another test took them, so it gets more headroom.
        var bound = declared ? data.Length + 64 * 1024 : data.Length * 3 / 2;
        Assert.True(allocated < bound, $"allocated {allocated} bytes for a {data.Length}-byte body");
    }

    [Fact]
    public async Task Undeclared_uncompressed_body_with_a_bom_is_read_end_to_end()
    {
        var json = "{\"name\":\"x\",\"apps\":[]}"u8.ToArray();
        await using var server = new LoopbackHttpServer(async (_, _, s) =>
        {
            await s.WriteAsync(LoopbackHttpServer.Head(200, "OK", "Content-Type: application/json"));
            await s.WriteAsync(new byte[] { 0xEF, 0xBB, 0xBF });
            await s.WriteAsync(json);
        });
        using var fetcher = Fetcher();

        var r = await fetcher.GetAsync(Request(server.Url("/repo.json")), CancellationToken.None);

        Assert.Equal(FetchStatus.Ok, r.Status);
        Assert.Equal(json, r.Body);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(json)), r.ContentHash);
        Assert.Equal(json.Length + 3, r.BytesRead);
    }

    [Fact]
    public async Task Body_without_a_length_is_capped_and_exact()
    {
        var data = RandomNumberGenerator.GetBytes(3 * Mib + 17);

        await using (var stream = new MemoryStream(data))
            Assert.Equal(data, (await SafeFetcher.ReadCappedAsync(stream, null, 4 * Mib, false, CancellationToken.None))!.Value.Bytes);
        await using (var stream = new MemoryStream(data))
            Assert.Null(await SafeFetcher.ReadCappedAsync(stream, null, 3 * Mib, false, CancellationToken.None));
        await using (var empty = new MemoryStream())
            Assert.Empty((await SafeFetcher.ReadCappedAsync(empty, null, 3 * Mib, false, CancellationToken.None))!.Value.Bytes);
    }

    [Fact]
    public async Task Body_shorter_or_longer_than_declared_is_a_read_error()
    {
        foreach (var dropBom in new[] { false, true })
        {
            await using (var shorter = new MemoryStream(new byte[10]))
                await Assert.ThrowsAsync<IOException>(() => SafeFetcher.ReadCappedAsync(shorter, 20, 100, dropBom, CancellationToken.None));
            await using (var longer = new MemoryStream(new byte[30]))
                await Assert.ThrowsAsync<IOException>(() => SafeFetcher.ReadCappedAsync(longer, 20, 100, dropBom, CancellationToken.None));
            await using (var tiny = new MemoryStream(new byte[3]))
                await Assert.ThrowsAsync<IOException>(() => SafeFetcher.ReadCappedAsync(tiny, 1, 100, dropBom, CancellationToken.None));
        }
    }

    [Fact]
    public async Task Undeclared_body_over_the_compressed_cap_is_too_large_end_to_end()
    {
        var big = new byte[Mib + 1];
        await using var server = new LoopbackHttpServer(async (_, _, s) =>
        {
            // No Content-Length: the body runs until the connection closes.
            await s.WriteAsync(LoopbackHttpServer.Head(200, "OK", "Content-Type: application/json"));
            await s.WriteAsync(big);
        });
        using var fetcher = Fetcher();

        var r = await fetcher.GetAsync(Request(server.Url("/repo.json"), maxBytes: Mib), CancellationToken.None);

        Assert.Equal("too_large", r.ErrorCode);
    }

    [Fact]
    public async Task Undeclared_gzip_body_with_a_bom_is_decoded_end_to_end()
    {
        var json = "{\"name\":\"x\",\"apps\":[]}"u8.ToArray();
        var gz = Compress([0xEF, 0xBB, 0xBF, .. json], "gzip");
        await using var server = new LoopbackHttpServer(async (_, _, s) =>
        {
            await s.WriteAsync(LoopbackHttpServer.Head(200, "OK", "Content-Type: application/json", "Content-Encoding: gzip"));
            await s.WriteAsync(gz);
        });
        using var fetcher = Fetcher();

        var r = await fetcher.GetAsync(Request(server.Url("/repo.json")), CancellationToken.None);

        Assert.Equal(FetchStatus.Ok, r.Status);
        Assert.Equal(json, r.Body);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(json)), r.ContentHash);
        Assert.Equal(gz.Length, r.BytesRead);
    }
}
