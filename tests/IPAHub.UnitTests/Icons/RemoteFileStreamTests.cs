using System.Globalization;
using System.Text.RegularExpressions;
using IPAHub.Application.Icons;
using IPAHub.Infrastructure.Http;
using IPAHub.Infrastructure.Icons;
using IPAHub.UnitTests.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace IPAHub.UnitTests.Icons;

/// <summary>Reading parts of a remote app file through the real fetcher.</summary>
public class RemoteFileStreamTests
{
    private static SafeFetcher Fetcher() => new(Options.Create(new FetcherOptions { AllowHttp = true, AllowPrivateHosts = ["127.0.0.1"] }),
        NullLogger<SafeFetcher>.Instance);

    private static LoopbackHttpServer Server(byte[] file, bool ranges = true)
    {
        LoopbackHttpServer server = null!;
        server = new LoopbackHttpServer(async (_, path, s) =>
        {
            if (path == "/moved")
            {
                await LoopbackHttpServer.WriteAsync(s, 302, "Found", [], "Location: /app.ipa");
                return;
            }

            var range = Regex.Match(server.Heads.Last(), @"Range: bytes=(\d+)-(\d+)", RegexOptions.IgnoreCase);
            if (!ranges || !range.Success)
            {
                await LoopbackHttpServer.WriteAsync(s, 200, "OK", file);
                return;
            }

            var from = int.Parse(range.Groups[1].Value, CultureInfo.InvariantCulture);
            var to = Math.Min(int.Parse(range.Groups[2].Value, CultureInfo.InvariantCulture), file.Length - 1);
            await LoopbackHttpServer.WriteAsync(s, 206, "Partial Content", file[from..(to + 1)], $"Content-Range: bytes {from}-{to}/{file.Length}");
        });
        return server;
    }

    private static byte[] LargeIpa()
    {
        var filler = new byte[6 * 1024 * 1024];
        new Random(1).NextBytes(filler);
        return IconFixtures.Ipa(("Payload/A.app/A", filler), ("Payload/A.app/Info.plist", IconFixtures.BinaryInfo),
            ("Payload/A.app/AppIcon60x60@2x.png", IconFixtures.ApplePng), ("Payload/A.app/Z", filler));
    }

    [Fact]
    public async Task Only_the_parts_needed_are_fetched_also_after_a_redirect()
    {
        var ipa = LargeIpa();
        await using var server = Server(ipa);
        using var fetcher = Fetcher();

        await using var file = await RemoteFileStream.OpenAsync(fetcher, server.Url("/moved"), TimeSpan.FromSeconds(10), CancellationToken.None);
        var icon = await IpaIcon.ReadAsync(file, CancellationToken.None);

        Assert.Equal(IconPng.Normalize(IconFixtures.ApplePng), icon);
        Assert.Equal(ipa.Length, file.Length);
        var reads = server.Requests.Count(r => r == "GET /app.ipa");
        Assert.InRange(reads, 2, 5); // of 48 blocks
        Assert.DoesNotContain(server.Heads, h => h.Contains("Accept-Encoding", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task A_server_that_would_send_the_whole_file_is_refused()
    {
        await using var server = Server(LargeIpa(), ranges: false);
        using var fetcher = Fetcher();
        var ex = await Assert.ThrowsAsync<RemoteFileException>(() =>
            RemoteFileStream.OpenAsync(fetcher, server.Url("/app.ipa"), TimeSpan.FromSeconds(10), CancellationToken.None));
        Assert.True(ex.Permanent);
        Assert.Contains("range_unsupported", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Reading_stops_at_the_block_limit()
    {
        await using var server = Server(new byte[(RemoteFileStream.MaxBlocks + 2) * RemoteFileStream.BlockSize]);
        using var fetcher = Fetcher();
        await using var file = await RemoteFileStream.OpenAsync(fetcher, server.Url("/app.ipa"), TimeSpan.FromSeconds(10), CancellationToken.None);
        var ex = await Assert.ThrowsAsync<RemoteFileException>(() => file.CopyToAsync(Stream.Null));
        Assert.True(ex.Permanent);
        Assert.Equal(RemoteFileStream.MaxBlocks, server.Requests.Count);
    }
}
