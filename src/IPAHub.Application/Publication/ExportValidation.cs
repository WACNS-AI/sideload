using System.Text.Json;

namespace IPAHub.Application.Publication;

/// <summary>
/// The top-level shape of an export document, checked before a generation is activated (spec §11 "validate schema and
/// invariants"). The root must be an object holding every <see cref="Required"/> property with its kind; the elements of
/// the <see cref="EntryArrays"/> (each one listing) are counted and must be objects.
/// </summary>
/// <param name="Required">Top-level properties that must be present, with the JSON kind each must have
/// (<see cref="JsonValueKind.True"/> accepts either boolean).</param>
/// <param name="EntryArrays">Top-level arrays whose elements are the listings of the file.</param>
/// <param name="EntryArraysRequired">True when every entry array must be present (Scarlet omits empty sections).</param>
public sealed record ExportDocumentShape(IReadOnlyDictionary<string, JsonValueKind> Required, IReadOnlyList<string> EntryArrays, bool EntryArraysRequired)
{
    /// <summary>AltStore-style sources (AltStore, SideStore, Feather, KSign, LiveContainer) and ESign: name, identifier
    /// and sourceURL strings and the <c>apps</c> array.</summary>
    public static ExportDocumentShape SourceWithApps { get; } = new(new Dictionary<string, JsonValueKind>(StringComparer.Ordinal)
    {
        ["name"] = JsonValueKind.String,
        ["identifier"] = JsonValueKind.String,
        ["sourceURL"] = JsonValueKind.String,
        ["apps"] = JsonValueKind.Array,
    }, ["apps"], true);

    /// <summary>sources.json written by every publication.</summary>
    public static ExportDocumentShape SourcesFile { get; } = new(new Dictionary<string, JsonValueKind>(StringComparer.Ordinal)
    {
        ["catalogRevision"] = JsonValueKind.Number,
        ["generatedAt"] = JsonValueKind.String,
        ["sources"] = JsonValueKind.Array,
    }, ["sources"], true);
}

/// <summary>Optional capability of an <see cref="ICatalogExporter"/>: the shape of the documents it writes. An exporter
/// without it is only checked to write one well-formed JSON value.</summary>
public interface IShapedCatalogExporter : ICatalogExporter
{
    ExportDocumentShape Shape { get; }
}

/// <summary>
/// Checks an export document as it is written (push-based and streaming: files can be hundreds of megabytes, and the
/// bytes are checked on their way to disk, so no file is read back): one well-formed JSON value with the given
/// <see cref="ExportDocumentShape"/>, whose entry arrays hold exactly the number of listings the publication records
/// for the file. Feed it with <see cref="Append"/> (or wrap the output in <see cref="ValidatingStream"/>), then call
/// <see cref="Complete"/>. Pure.
/// </summary>
public sealed class ExportDocumentValidator(ExportDocumentShape? shape)
{
    private byte[] _buffer = new byte[64 * 1024];
    private int _length;
    private JsonReaderState _state = new(new JsonReaderOptions { CommentHandling = JsonCommentHandling.Disallow, MaxDepth = 256 });
    private readonly Scan _scan = new(shape);
    private JsonException? _malformed;
    private bool _completed;

    /// <summary>Validates a whole document read from <paramref name="input"/>.</summary>
    public static void Validate(Stream input, ExportDocumentShape? shape, int expectedEntries, string name)
    {
        var validator = new ExportDocumentValidator(shape);
        var chunk = new byte[64 * 1024];
        int n;
        while ((n = input.Read(chunk, 0, chunk.Length)) > 0) validator.Append(chunk.AsSpan(0, n));
        validator.Complete(expectedEntries, name);
    }

    /// <summary>Largest slice of input copied into the buffer before it is consumed. The buffer only holds the
    /// unfinished token at the end of what was read plus one slice, so it stays near this size however large a single
    /// write is (it grows only for one token longer than that, e.g. a very long string).</summary>
    internal const int SliceSize = 64 * 1024;

    /// <summary>Current capacity of the internal buffer, for tests.</summary>
    internal int BufferCapacity => _buffer.Length;

    /// <summary>Feeds the next bytes of the document. A large span is consumed in bounded slices, never copied whole.</summary>
    public void Append(ReadOnlySpan<byte> data)
    {
        if (_completed) throw new InvalidOperationException("The document was already completed.");
        while (_malformed is null && !data.IsEmpty)
        {
            var slice = data[..Math.Min(SliceSize, data.Length)];
            data = data[slice.Length..];
            if (_buffer.Length - _length < slice.Length) Array.Resize(ref _buffer, Math.Max(_buffer.Length * 2, _length + slice.Length));
            slice.CopyTo(_buffer.AsSpan(_length));
            _length += slice.Length;
            Consume(final: false);
        }
    }

    /// <summary>Ends the document and throws <see cref="InvalidDataException"/> naming <paramref name="name"/> when it is
    /// not one well-formed JSON value, does not have the shape (when one was given), or its entry arrays do not hold
    /// exactly <paramref name="expectedEntries"/> elements.</summary>
    public void Complete(int expectedEntries, string name)
    {
        if (!_completed)
        {
            _completed = true;
            if (_malformed is null) Consume(final: true);
        }

        if (_malformed is not null) throw new InvalidDataException($"{name} is not well-formed JSON: {_malformed.Message}", _malformed);
        if (!_scan.SawRoot) throw new InvalidDataException($"{name} is empty.");
        if (shape is null) return;
        if (_scan.Error is { } error) throw new InvalidDataException($"{name}: {error}");

        foreach (var (property, kind) in shape.Required)
        {
            if (!_scan.Found.TryGetValue(property, out var actual))
                throw new InvalidDataException($"{name} has no top-level \"{property}\".");
            var matches = kind is JsonValueKind.True or JsonValueKind.False ? actual is JsonValueKind.True or JsonValueKind.False : actual == kind;
            if (!matches) throw new InvalidDataException($"{name}: \"{property}\" is {actual}, expected {kind}.");
        }

        foreach (var array in shape.EntryArrays)
        {
            if (_scan.Found.TryGetValue(array, out var kind))
            {
                if (kind != JsonValueKind.Array) throw new InvalidDataException($"{name}: \"{array}\" is {kind}, expected an array.");
            }
            else if (shape.EntryArraysRequired)
            {
                throw new InvalidDataException($"{name} has no top-level \"{array}\" array.");
            }
        }

        if (_scan.Entries != expectedEntries)
            throw new InvalidDataException($"{name} holds {_scan.Entries} listings but the publication recorded {expectedEntries}.");
    }

    private void Consume(bool final)
    {
        try
        {
            var reader = new Utf8JsonReader(_buffer.AsSpan(0, _length), final, _state);
            while (reader.Read()) _scan.Visit(ref reader);
            // With the final block read to its end there is one complete value and nothing after it.
            var consumed = (int)reader.BytesConsumed;
            _state = reader.CurrentState;
            Buffer.BlockCopy(_buffer, consumed, _buffer, 0, _length - consumed);
            _length -= consumed;
        }
        catch (JsonException ex)
        {
            _malformed = ex;
        }
    }

    private sealed class Scan(ExportDocumentShape? shape)
    {
        public bool SawRoot { get; private set; }
        public int Entries { get; private set; }
        public string? Error { get; private set; }
        public Dictionary<string, JsonValueKind> Found { get; } = new(StringComparer.Ordinal);

        private string? _property;
        private bool _inEntries;

        public void Visit(ref Utf8JsonReader reader)
        {
            var type = reader.TokenType;
            if (!SawRoot)
            {
                SawRoot = true;
                if (shape is not null && type != JsonTokenType.StartObject) Error ??= "the document is not a JSON object.";
                return;
            }

            if (shape is null || Error is not null) return;
            var depth = reader.CurrentDepth;
            if (depth == 1)
            {
                if (type == JsonTokenType.PropertyName)
                {
                    _property = reader.GetString();
                    return;
                }

                if (_property is not null && Kind(type) is { } kind)
                {
                    Found[_property] = kind;
                    _inEntries = type == JsonTokenType.StartArray && shape.EntryArrays.Contains(_property, StringComparer.Ordinal);
                    _property = null;
                    return;
                }

                if (type == JsonTokenType.EndArray) _inEntries = false;
                return;
            }

            if (depth == 2 && _inEntries && Kind(type) is { } element)
            {
                Entries++;
                if (element != JsonValueKind.Object) Error ??= $"a listing is {element}, expected an object.";
            }
        }

        /// <summary>The kind of value a token starts, or null for end and property-name tokens.</summary>
        private static JsonValueKind? Kind(JsonTokenType type) => type switch
        {
            JsonTokenType.StartObject => JsonValueKind.Object,
            JsonTokenType.StartArray => JsonValueKind.Array,
            JsonTokenType.String => JsonValueKind.String,
            JsonTokenType.Number => JsonValueKind.Number,
            JsonTokenType.True => JsonValueKind.True,
            JsonTokenType.False => JsonValueKind.False,
            JsonTokenType.Null => JsonValueKind.Null,
            _ => null,
        };
    }
}

/// <summary>A write-only pass-through that feeds every byte written to <paramref name="inner"/> to a validator as well.
/// Disposing it does not dispose <paramref name="inner"/>.</summary>
public sealed class ValidatingStream(Stream inner, ExportDocumentValidator validator) : Stream
{
    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        inner.Write(buffer);
        validator.Append(buffer);
    }

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        await inner.WriteAsync(buffer, cancellationToken);
        validator.Append(buffer.Span);
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Flush() => inner.Flush();
    public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
