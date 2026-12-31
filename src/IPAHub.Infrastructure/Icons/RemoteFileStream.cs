using IPAHub.Application.Ports;

namespace IPAHub.Infrastructure.Icons;

/// <summary>A part of a remote file could not be read. <see cref="Permanent"/>: trying again soon will not help.</summary>
public sealed class RemoteFileException(string code, bool permanent) : Exception($"Could not read the file: {code}.")
{
    public bool Permanent { get; } = permanent;
}

/// <summary>One block of a remote file and the size of the whole file. Throws <see cref="RemoteFileException"/>.</summary>
public delegate Task<(byte[] Body, long Total)> RemoteBlockReader(long from, int length, CancellationToken ct);

/// <summary>
/// A remote file as a seekable stream that fetches only the blocks read, with range requests through
/// <see cref="ISafeFetcher"/> or any other <see cref="RemoteBlockReader"/>, and never more than <see cref="MaxBlocks"/> of them. A server without range support is
/// refused before its body is read. A synchronous read blocks its thread for the request: .NET's zip reader loads the
/// directory of an archive that way, a handful of blocks per file. It ends with the token the file was opened with.
/// </summary>
public sealed class RemoteFileStream : Stream
{
    public const int BlockSize = 256 * 1024;
    /// <summary>12 MB: the directory of a very large app plus its icon.</summary>
    public const int MaxBlocks = 48;

    private readonly RemoteBlockReader _read;
    private readonly Dictionary<long, byte[]> _blocks = [];
    private readonly CancellationToken _opened;
    private long _length;

    private RemoteFileStream(RemoteBlockReader read, CancellationToken opened) => (_read, _opened) = (read, opened);

    public static Task<RemoteFileStream> OpenAsync(ISafeFetcher fetcher, string url, TimeSpan requestDeadline, CancellationToken ct) =>
        OpenAsync(async (from, length, token) =>
        {
            var response = await fetcher.GetAsync(new FetchRequest(url, null, null, length, length, requestDeadline, new ByteRange(from, length)), token);
            return response.Status == FetchStatus.Ok && response.Body is { } body && response.TotalLength is { } total
                ? (body, total)
                : throw new RemoteFileException(response.ErrorCode ?? "no_body", response.Permanent);
        }, ct);

    public static async Task<RemoteFileStream> OpenAsync(RemoteBlockReader read, CancellationToken ct)
    {
        var file = new RemoteFileStream(read, ct);
        await file.BlockAsync(0, ct);
        return file;
    }

    private async ValueTask<byte[]> BlockAsync(long index, CancellationToken ct)
    {
        if (_blocks.TryGetValue(index, out var block)) return block;
        if (_blocks.Count >= MaxBlocks) throw new RemoteFileException("too_many_reads", permanent: true);
        var (body, total) = await _read(index * BlockSize, BlockSize, ct);
        if (_blocks.Count == 0) _length = total;
        // Replaced between two reads, or cut short: the parts would not fit together.
        if (total != _length || body.Length != Math.Min(BlockSize, total - index * BlockSize))
            throw new RemoteFileException("file_changed", permanent: false);
        return _blocks[index] = body;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.IsEmpty || Position >= _length) return 0;
        var block = await BlockAsync(Position / BlockSize, cancellationToken);
        var from = (int)(Position % BlockSize);
        var n = Math.Min(buffer.Length, block.Length - from);
        block.AsMemory(from, n).CopyTo(buffer);
        Position += n;
        return n;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => _length;
    public override long Position { get; set; }

    public override long Seek(long offset, SeekOrigin origin)
    {
        var target = offset + origin switch { SeekOrigin.Begin => 0, SeekOrigin.Current => Position, _ => _length };
        if (target < 0) throw new IOException("Seek before the start of the file.");
        return Position = target;
    }

    public override int Read(byte[] buffer, int offset, int count) =>
        ReadAsync(buffer.AsMemory(offset, count), _opened).AsTask().GetAwaiter().GetResult();
    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
