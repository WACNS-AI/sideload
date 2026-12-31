using System.Collections.Concurrent;
using Dapper;
using IPAHub.Application.Ports;
using IPAHub.Domain;
using IPAHub.Infrastructure.Persistence;
using Microsoft.Extensions.Options;

namespace IPAHub.Infrastructure.Telegram;

/// <summary>A file that may be downloaded now. At least one of its copies exists.</summary>
public sealed record TelegramDownload(long FileId, string Key, string FileName, long Size, long TelegramFileId, int? StorageMessageId, bool InCloud);

/// <summary>Finds the copy a visitor gets: the one in Cloudflare by its address, or the one in the private storage channel
/// streamed through Sideload, a limited number at a time.</summary>
public sealed class TelegramDownloads(Db db, TelegramStore store, TelegramConnection connection, IntegrationSecretStore secrets, ISafeFetcher fetcher,
    IOptionsMonitor<TelegramOptions> options, TimeProvider clock)
{
    private static readonly TimeSpan ProbeLimit = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan TrustFor = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan DoubtFor = TimeSpan.FromMinutes(1);

    private readonly ConcurrentDictionary<string, (bool Works, DateTimeOffset Until)> _probes = new();
    private readonly Lock _lock = new();
    private readonly Dictionary<string, int> _byClient = [];
    private int _active;

    public int Active => Volatile.Read(ref _active);

    private sealed class Row
    {
        public long Id { get; set; }
        public string FileKey { get; set; } = "";
        public long SizeBytes { get; set; }
        public long TelegramFileId { get; set; }
        public int? StorageMessageId { get; set; }
        public string CloudState { get; set; } = "";
        public SourceStatus Status { get; set; }
        public TrustState TrustState { get; set; }
        public RightsState RightsState { get; set; }
    }

    /// <summary>The stored file under this key, or null when there is none or it may not be offered (any more). Asked at every
    /// request, so a takedown or a quarantine works at once.</summary>
    public async Task<TelegramDownload?> FindAsync(string key, CancellationToken ct)
    {
        Row? row;
        await using (var c = await db.OpenAsync(ct))
            row = await c.QuerySingleOrDefaultAsync<Row>(new CommandDefinition("""
                SELECT f.Id, f.FileKey, f.SizeBytes, f.TelegramFileId, f.StorageMessageId, f.CloudState, s.Status, s.TrustState, s.RightsState
                FROM TelegramFiles f JOIN Sources s ON s.Id = f.SourceId
                WHERE f.FileKey = @key AND (f.StorageMessageId IS NOT NULL OR f.CloudState = 'Copied') AND f.RemovedAt IS NULL
                """, new { key }, cancellationToken: ct));
        if (row is null || row.FileKey != key || !PublicationPolicy.SourceMeetsRightsRule(row.Status, row.TrustState, row.RightsState)) return null;
        if ((await store.TakenDownAsync(row.Id, ct)).Count > 0) return null;
        return new TelegramDownload(row.Id, key, key[(key.IndexOf('/') + 1)..], row.SizeBytes, row.TelegramFileId, row.StorageMessageId,
            row.CloudState == TelegramCloudStates.Copied);
    }

    /// <summary>The address of the copy in Cloudflare, or null when the visitor must get the one in Telegram. When both exist,
    /// Cloudflare is asked first whether its copy is there, and the answer is remembered for a while.</summary>
    public async Task<string?> CloudUrlAsync(TelegramDownload file, CancellationToken ct)
    {
        if (!file.InCloud || (await secrets.GetAsync<FileStorageSettings>(IntegrationSecretStore.Cloud, ct))?.Value is not { } cloud) return null;
        var url = cloud.UrlOf(FileStorageSettings.ObjectKey(file.Key));
        if (file.StorageMessageId is null) return url;
        var now = clock.GetUtcNow();
        if (_probes.TryGetValue(url, out var known) && known.Until > now) return known.Works ? url : null;
        var works = (await fetcher.ProbeAsync(url, ProbeLimit, ct)).State == LinkState.Available;
        if (_probes.Count > 10_000) _probes.Clear();
        _probes[url] = (works, now + (works ? TrustFor : DoubtFor));
        return works ? url : null;
    }

    /// <summary>Opens the file for one visitor. Null when too many downloads are going on.</summary>
    /// <exception cref="TelegramException">Telegram cannot be used now, or (<c>file_missing</c>) no longer has the file.</exception>
    public async Task<Stream?> OpenAsync(TelegramDownload file, string client, CancellationToken ct)
    {
        if (file.StorageMessageId is not { } postId) throw new TelegramException("storage_unreadable", "The file is in Cloudflare, but its address is not known.");
        if (!Enter(client)) return null;
        TelegramConnection.Lease? lease = null;
        try
        {
            lease = await connection.UseAsync(ct);
            var storage = await connection.StorageAsync(ct) ?? throw new TelegramException("file_missing", "There is no storage channel.");
            var channel = lease.Reader.StorageChannel(storage);
            if ((await lease.Reader.PostsAsync(channel, [postId], ct)).FirstOrDefault(p => p.File?.FileId == file.TelegramFileId) is not { } post)
            {
                // Deleted by hand in the storage channel: the next sync copies it again while the original exists.
                await using var c = await db.OpenAsync(ct);
                await c.ExecuteAsync(new CommandDefinition(
                    "UPDATE TelegramFiles SET StorageMessageId = NULL WHERE Id = @FileId AND StorageMessageId = @StorageMessageId", file, cancellationToken: ct));
                throw new TelegramException("file_missing", "The stored file was deleted.");
            }

            var used = lease;
            return new TelegramFileStream(file.Size, async (offset, length, token) =>
            {
                try
                {
                    return await used.Reader.ReadAsync(channel, post, offset, length, token);
                }
                catch (TelegramException ex) when (ex.ConcernsAccount)
                {
                    await used.ReportAsync(ex);
                    throw;
                }
            }, async () =>
            {
                Leave(client);
                await used.DisposeAsync();
            });
        }
        catch (Exception ex)
        {
            Leave(client);
            if (lease is not null)
            {
                if (ex is TelegramException { ConcernsAccount: true } problem) await lease.ReportAsync(problem);
                await lease.DisposeAsync();
            }

            throw;
        }
    }

    /// <summary>One client gets at most half of the places, so that it cannot keep everyone else out.</summary>
    private bool Enter(string client)
    {
        var max = Math.Max(1, options.CurrentValue.MaxDownloads);
        lock (_lock)
        {
            var mine = _byClient.GetValueOrDefault(client);
            if (_active >= max || mine >= (max + 1) / 2) return false;
            _active++;
            _byClient[client] = mine + 1;
            return true;
        }
    }

    private void Leave(string client)
    {
        lock (_lock)
        {
            _active--;
            if (--_byClient[client] == 0) _byClient.Remove(client);
        }
    }
}

/// <summary>A file at Telegram as a seekable stream. Reading asks for a few chunks ahead; nothing is kept once it was read.</summary>
public sealed class TelegramFileStream(long size, Func<long, int, CancellationToken, Task<byte[]>> read, Func<ValueTask> closed) : Stream
{
    public const int ChunkSize = 512 * 1024;
    public const int Ahead = 4;

    private readonly CancellationTokenSource _stop = new();
    private readonly Queue<(long Start, Task<byte[]> Bytes)> _coming = new();
    private byte[]? _chunk;
    private long _chunkStart;
    private long _next;
    private long _position;
    private bool _closed;

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => size;

    public override long Position
    {
        get => _position;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _position = value;
        }
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_position >= size || buffer.Length == 0) return 0;
        var start = _position / ChunkSize * ChunkSize;
        if (_chunk is null || _chunkStart != start)
        {
            // Not the chunk that comes next: a new range was asked for.
            if (_coming.Count == 0 || _coming.Peek().Start != start)
            {
                Forget();
                _next = start;
            }

            while (_coming.Count < Ahead && _next < size)
            {
                _coming.Enqueue((_next, read(_next, ChunkSize, _stop.Token)));
                _next += ChunkSize;
            }

            _chunk = null;
            var chunk = await _coming.Dequeue().Bytes.WaitAsync(cancellationToken);
            if (chunk.Length != Math.Min(ChunkSize, size - start)) throw new IOException("Telegram sent less than the whole file.");
            (_chunk, _chunkStart) = (chunk, start);
        }

        var from = (int)(_position - _chunkStart);
        var count = Math.Min(buffer.Length, _chunk.Length - from);
        _chunk.AsMemory(from, count).CopyTo(buffer);
        _position += count;
        return count;
    }

    /// <summary>Requests that nobody waits for any more must not surface as unobserved errors.</summary>
    private void Forget()
    {
        while (_coming.TryDequeue(out var t)) _ = t.Bytes.ContinueWith(x => _ = x.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
    }

    public override async ValueTask DisposeAsync()
    {
        if (!_closed)
        {
            _closed = true;
            await _stop.CancelAsync();
            Forget();
            await closed();
            _stop.Dispose();
        }

        GC.SuppressFinalize(this);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_closed) DisposeAsync().AsTask().GetAwaiter().GetResult();
        base.Dispose(disposing);
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override long Seek(long offset, SeekOrigin origin) => Position = origin switch
    {
        SeekOrigin.Begin => offset,
        SeekOrigin.Current => _position + offset,
        _ => size + offset,
    };

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
