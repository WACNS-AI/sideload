using System.IO.Compression;
using System.Text.RegularExpressions;
using Dapper;
using IPAHub.Application.Ports;
using IPAHub.Infrastructure.Persistence;
using Microsoft.Extensions.Options;

namespace IPAHub.Infrastructure.Storage;

/// <summary>Raw upstream documents, gzip-compressed, keyed by source and content hash; bounded per source.</summary>
public sealed partial class FileSnapshotStore(IOptions<StorageOptions> options, Db db) : ISnapshotStore
{
    private readonly string _root = Path.GetFullPath(Path.Combine(options.Value.Root, "snapshots"));

    [GeneratedRegex("^[0-9a-f]{64}$")]
    private static partial Regex Hex64();

    public async Task<string> SaveAsync(long sourceId, string contentHash, ReadOnlyMemory<byte> body, CancellationToken ct)
    {
        if (!Hex64().IsMatch(contentHash)) throw new ArgumentException("Bad content hash.", nameof(contentHash));
        var key = $"{sourceId}/{contentHash}.json.gz";
        var full = Path.Combine(_root, key.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        if (!File.Exists(full))
        {
            var tmp = full + ".tmp";
            await using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write))
            await using (var gz = new GZipStream(fs, CompressionLevel.Optimal))
                await gz.WriteAsync(body, ct);
            File.Move(tmp, full, overwrite: true);
        }

        var now = DateTime.UtcNow;
        await using var c = await db.OpenAsync(ct);
        await c.ExecuteAsync(new CommandDefinition("""
            INSERT INTO SourceSnapshots (SourceId, ContentHash, StorageKey, SizeBytes, CreatedAt) VALUES (@sourceId, @contentHash, @key, @size, @now)
            ON DUPLICATE KEY UPDATE CreatedAt = @now
            """, new { sourceId, contentHash, key, size = body.Length, now }, cancellationToken: ct));

        // Keep the newest N per source.
        var keep = Math.Max(1, options.Value.SnapshotsPerSource);
        var old = (await c.QueryAsync<(long Id, string StorageKey)>(new CommandDefinition(
            "SELECT Id, StorageKey FROM SourceSnapshots WHERE SourceId = @sourceId ORDER BY CreatedAt DESC, Id DESC LIMIT 1000 OFFSET @keep",
            new { sourceId, keep }, cancellationToken: ct))).ToList();
        foreach (var (id, storageKey) in old)
        {
            var path = Path.Combine(_root, storageKey.Replace('/', Path.DirectorySeparatorChar));
            try { File.Delete(path); } catch (IOException) { }
            await c.ExecuteAsync(new CommandDefinition("DELETE FROM SourceSnapshots WHERE Id = @id", new { id }, cancellationToken: ct));
        }

        return key;
    }

    public async Task<byte[]?> LoadAsync(string storageKey, CancellationToken ct)
    {
        if (storageKey.Contains("..", StringComparison.Ordinal)) return null;
        var full = Path.Combine(_root, storageKey.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(full)) return null;
        await using var fs = File.OpenRead(full);
        await using var gz = new GZipStream(fs, CompressionMode.Decompress);
        using var ms = new MemoryStream();
        await gz.CopyToAsync(ms, ct);
        return ms.ToArray();
    }
}
