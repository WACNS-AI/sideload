using System.Net;
using System.Security.Cryptography;
using System.Text;
using IPAHub.Application.Ports;
using IPAHub.Infrastructure.Telegram;

namespace IPAHub.UnitTests.Telegram;

/// <summary>The storage client against a small S3 server in the test, or the one named by IPAHUB_TEST_S3 (with a bucket "bucket").</summary>
public sealed class R2FileStorageTests : IDisposable
{
    private static readonly FileStorageSettings Settings = new(new string('a', 32), "bucket", new string('k', 32), new string('s', 64), "https://files.example.com");
    private readonly S3Stub? _stub = Environment.GetEnvironmentVariable("IPAHUB_TEST_S3") is { Length: > 0 } ? null : new S3Stub();
    private string Endpoint => _stub?.Endpoint ?? Environment.GetEnvironmentVariable("IPAHUB_TEST_S3")!;

    public void Dispose() => _stub?.Dispose();

    /// <summary>The public address: reads the bucket without a signature.</summary>
    private sealed class PublicFetcher(string endpoint) : ISafeFetcher
    {
        public bool Broken { get; init; }

        public async Task<FetchResponse> GetAsync(FetchRequest request, CancellationToken ct)
        {
            if (Broken) return new FetchResponse { Status = FetchStatus.Failed, ErrorCode = "http_404" };
            using var http = new HttpClient();
            return new FetchResponse { Status = FetchStatus.Ok, Body = await http.GetByteArrayAsync(endpoint + "/bucket" + new Uri(request.Url).AbsolutePath, ct) };
        }

        public Task<LinkProbeResult> ProbeAsync(string url, TimeSpan deadline, CancellationToken ct) => throw new NotSupportedException();
    }

    private static async IAsyncEnumerable<byte[]> Parts(byte[] content, bool fail = false)
    {
        for (var i = 0; i < content.Length; i += 512 * 1024)
        {
            await Task.Yield();
            if (fail && i > 0) throw new IOException("lost");
            yield return content[i..Math.Min(content.Length, i + 512 * 1024)];
        }
    }

    [Fact]
    public async Task A_file_of_several_parts_arrives_whole_and_can_be_deleted()
    {
        var storage = new R2FileStorage(new PublicFetcher(Endpoint), Endpoint);
        var content = RandomNumberGenerator.GetBytes(16 * 1024 * 1024 + 700_001);
        var key = $"telegram/{Guid.NewGuid():N}/a.ipa";
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(content)),
            await storage.UploadAsync(Settings, key, "a.ipa", content.Length, Parts(content), CancellationToken.None));

        using var http = new HttpClient();
        using var got = await http.GetAsync($"{Endpoint}/bucket/{key}");
        Assert.Equal(content, await got.Content.ReadAsByteArrayAsync());
        await storage.DeleteAsync(Settings, key, CancellationToken.None);
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync($"{Endpoint}/bucket/{key}")).StatusCode);
    }

    [Fact]
    public async Task An_incomplete_file_is_not_stored()
    {
        var storage = new R2FileStorage(new PublicFetcher(Endpoint), Endpoint);
        var content = new byte[1024 * 1024];
        var key = $"telegram/{Guid.NewGuid():N}/a.ipa";
        await Assert.ThrowsAsync<IOException>(() => storage.UploadAsync(Settings, key, "a.ipa", content.Length, Parts(content, fail: true), CancellationToken.None));
        await Assert.ThrowsAsync<InvalidDataException>(() => storage.UploadAsync(Settings, key, "a.ipa", content.Length + 1, Parts(content), CancellationToken.None));
        using var http = new HttpClient();
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync($"{Endpoint}/bucket/{key}")).StatusCode);
        if (_stub is not null) Assert.Empty(_stub.Uploads);
    }

    [Fact]
    public async Task The_check_needs_the_bucket_and_its_public_address()
    {
        Assert.Null(await new R2FileStorage(new PublicFetcher(Endpoint), Endpoint).CheckAsync(Settings, CancellationToken.None));
        Assert.Contains("http_404", await new R2FileStorage(new PublicFetcher(Endpoint) { Broken = true }, Endpoint).CheckAsync(Settings, CancellationToken.None), StringComparison.Ordinal);
        Assert.Contains("did not accept", await new R2FileStorage(new PublicFetcher(Endpoint), Endpoint).CheckAsync(Settings with { Bucket = "missing" }, CancellationToken.None),
            StringComparison.Ordinal);
    }

    /// <summary>The few S3 calls the client makes. It refuses what R2 refuses: chunked signing and checksum trailers.</summary>
    private sealed class S3Stub : IDisposable
    {
        private readonly HttpListener _http = new();
        private readonly Dictionary<string, byte[]> _objects = [];
        public Dictionary<string, SortedDictionary<int, byte[]>> Uploads { get; } = [];
        public string Endpoint { get; }

        public S3Stub()
        {
            using (var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0))
            {
                probe.Start();
                Endpoint = $"http://127.0.0.1:{((IPEndPoint)probe.LocalEndpoint).Port}";
            }

            _http.Prefixes.Add(Endpoint + "/");
            _http.Start();
            _ = Task.Run(async () =>
            {
                while (_http.IsListening)
                {
                    try { Answer(await _http.GetContextAsync()); }
                    catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException) { }
                }
            });
        }

        private void Answer(HttpListenerContext c)
        {
            var key = c.Request.Url!.AbsolutePath;
            using var body = new MemoryStream();
            c.Request.InputStream.CopyTo(body);
            var id = c.Request.QueryString["uploadId"];
            var (status, answer) = (200, Array.Empty<byte>());
            if (!key.StartsWith("/bucket/", StringComparison.Ordinal)) (status, answer) = (404, Xml("<Error><Code>NoSuchBucket</Code><Message>x</Message></Error>"));
            else if (c.Request.Headers["x-amz-content-sha256"]?.StartsWith("STREAMING", StringComparison.Ordinal) == true || c.Request.Headers["x-amz-trailer"] is not null)
                (status, answer) = (501, Xml("<Error><Code>NotImplemented</Code><Message>x</Message></Error>"));
            else
                switch (c.Request.HttpMethod)
                {
                    case "POST" when id is null:
                        Uploads["u" + (Uploads.Count + 1)] = [];
                        answer = Xml($"<InitiateMultipartUploadResult><Bucket>bucket</Bucket><Key>k</Key><UploadId>{Uploads.Last().Key}</UploadId></InitiateMultipartUploadResult>");
                        break;
                    case "PUT":
                        Uploads[id!][int.Parse(c.Request.QueryString["partNumber"]!, System.Globalization.CultureInfo.InvariantCulture)] = body.ToArray();
                        c.Response.Headers["ETag"] = "\"e\"";
                        break;
                    case "POST":
                        _objects[key] = Uploads[id!].Values.SelectMany(p => p).ToArray();
                        Uploads.Remove(id!);
                        answer = Xml("<CompleteMultipartUploadResult><Key>k</Key><ETag>\"e\"</ETag></CompleteMultipartUploadResult>");
                        break;
                    case "DELETE":
                        if (id is null) _objects.Remove(key); else Uploads.Remove(id);
                        status = 204;
                        break;
                    default:
                        (status, answer) = _objects.TryGetValue(key, out var found) ? (200, found) : (404, []);
                        break;
                }

            c.Response.StatusCode = status;
            if (answer.Length > 0) c.Response.OutputStream.Write(answer);
            c.Response.Close();
        }

        private static byte[] Xml(string s) => Encoding.UTF8.GetBytes("<?xml version=\"1.0\" encoding=\"UTF-8\"?>" + s);

        public void Dispose() => _http.Close();
    }
}
