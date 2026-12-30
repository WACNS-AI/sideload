using System.Security.Cryptography;
using System.Text;
using Dapper;
using IPAHub.Application.Icons;
using IPAHub.Application.Ports;
using IPAHub.Application.Publication;
using IPAHub.Application.Sources;
using IPAHub.Domain;
using IPAHub.Infrastructure.Persistence;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace IPAHub.Infrastructure.Icons;

/// <summary>
/// Reads icons out of app files with a few range requests (<see cref="RemoteFileStream"/>), stores them
/// (<see cref="AppIconFiles"/>) and remembers per source which file was read (<c>SourceIcons</c>). A file that cannot be
/// reached is tried again at the next fetches, <see cref="MaxAttempts"/> times in all.
/// </summary>
public sealed class AppIconReader(Db db, ISafeFetcher fetcher, AppIconFiles files, IOptions<PublicationOptions> publication, TimeProvider clock,
    ILogger<AppIconReader> log) : IAppIconReader
{
    public const int MaxAttempts = 5;
    private static readonly TimeSpan RequestDeadline = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan TotalDeadline = TimeSpan.FromSeconds(90);

    private sealed class Row
    {
        public string FileKey { get; set; } = "";
        public string? IconHash { get; set; }
        public int Attempts { get; set; }
        public bool Done { get; set; }
    }

    public async Task<AppIconResult> ReadAsync(long sourceId, ParsedVersion newest, CancellationToken ct)
    {
        if (newest.DownloadUrl is not { } url) return new AppIconResult(null, false);
        // A release can replace its file under the same address: size and digest tell.
        var key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{url}\n{newest.SizeBytes}\n{newest.Sha256Claimed}")));
        Row? known;
        await using (var c = await db.OpenAsync(ct))
            known = await c.QuerySingleOrDefaultAsync<Row>(new CommandDefinition(
                "SELECT FileKey, IconHash, Attempts, Done FROM SourceIcons WHERE SourceId = @sourceId", new { sourceId }, cancellationToken: ct));
        var previous = known?.IconHash is { } h && files.Find(h) is not null ? h : null;
        // A stored icon whose file is gone (restored database, new disk) is read again.
        if (known is not null && known.FileKey == key && known.Done && previous == known.IconHash) return new AppIconResult(Address(previous), false);

        var attempts = known?.FileKey == key && !known.Done ? known.Attempts + 1 : 1;
        var (png, done) = await ExtractAsync(sourceId, url, ct);
        done |= attempts >= MaxAttempts;
        var hash = png is null ? previous : await files.SaveAsync(png, ct);
        await using (var c = await db.OpenAsync(ct))
            await c.ExecuteAsync(new CommandDefinition("""
                INSERT INTO SourceIcons (SourceId, FileKey, IconHash, Attempts, Done, CheckedAt) VALUES (@sourceId, @key, @hash, @attempts, @done, @now)
                ON DUPLICATE KEY UPDATE FileKey = @key, IconHash = @hash, Attempts = @attempts, Done = @done, CheckedAt = @now
                """, new { sourceId, key, hash, attempts, done, now = clock.GetUtcNow().UtcDateTime }, cancellationToken: ct));
        return new AppIconResult(Address(hash), !done);
    }

    private string? Address(string? hash) => hash is null ? null : $"{publication.Value.BaseUrl.TrimEnd('/')}/icons/{hash}.png";

    /// <summary>The icon, and whether the answer is final for this file.</summary>
    private async Task<(byte[]? Png, bool Done)> ExtractAsync(long sourceId, string url, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TotalDeadline);
        try
        {
            await using var file = await RemoteFileStream.OpenAsync(fetcher, url, RequestDeadline, deadline.Token);
            return (await IpaIcon.ReadAsync(file, deadline.Token), true);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            log.LogInformation("Reading the icon of source {SourceId} from {Url} took too long", sourceId, UrlCanonicalizer.Redact(url));
            return (null, false);
        }
        catch (RemoteFileException ex)
        {
            log.LogInformation("Source {SourceId}: no icon from {Url}: {Message}", sourceId, UrlCanonicalizer.Redact(url), ex.Message);
            return (null, ex.Permanent);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The file is untrusted: whatever a damaged one makes the zip or list reader throw, it stays damaged.
            log.LogInformation(ex, "Source {SourceId}: {Url} is not a readable app file", sourceId, UrlCanonicalizer.Redact(url));
            return (null, true);
        }
    }
}
