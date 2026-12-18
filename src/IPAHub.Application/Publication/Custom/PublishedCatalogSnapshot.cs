using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using IPAHub.Application.Ports;

namespace IPAHub.Application.Publication.Custom;

/// <summary>
/// The catalog snapshot a generation was built from, stored inside that generation (spec §11: custom repositories
/// follow the published generation). It is lossless — unlike repo.full.json it keeps ids, modification, verification,
/// quality score and source ids, which the custom filters need — and it is not a public file: its path is outside the
/// names the publication endpoints serve.
/// <para>
/// Format 2 (written now) is a sequence of JSON values, one per line: a header (format, revision, generation time,
/// sources, listing count) and then one <c>{"App":{...}}</c> value per listing, so a reader can go through a large
/// catalog one listing at a time (<see cref="OpenAsync"/>) instead of holding all of it. Format 1 (one document) is
/// still read for generations published before format 2, which a rollback can make current again.
/// </para>
/// </summary>
public static class PublishedCatalogSnapshot
{
    /// <summary>Path inside a generation. Not matched by the public file pattern, so never served over HTTP.</summary>
    public const string RelativePath = "internal/catalog-snapshot.json";

    /// <summary>The format written now: a header line, then one line per listing.</summary>
    public const string Format = "ipahub-catalog-snapshot/2";

    /// <summary>The earlier single-document format, still readable.</summary>
    public const string FormatV1 = "ipahub-catalog-snapshot/1";

    private static readonly JsonSerializerOptions Options = new()
    {
        Converters = { new JsonStringEnumConverter() }, // enums as names
        TypeInfoResolver = new DefaultJsonTypeInfoResolver
        {
            Modifiers =
            {
                static ti =>
                {
                    // Derived getters are recomputed on load; writing them would only duplicate data.
                    if (ti.Type != typeof(ExportApp)) return;
                    for (var i = ti.Properties.Count - 1; i >= 0; i--)
                        if (ti.Properties[i].Name is nameof(ExportApp.ListingId) or nameof(ExportApp.Latest)) ti.Properties.RemoveAt(i);
                },
            },
        },
    };

    private sealed record Header(string Format, long CatalogRevision, DateTimeOffset GeneratedAt, IReadOnlyList<ExportSource> Sources, int Listings);

    private sealed record AppLine(ExportApp App);

    /// <summary>Any top-level value of either format: the format 1 envelope, the format 2 header, or a listing line.</summary>
    internal sealed record Line
    {
        public string? Format { get; init; }
        public CatalogSnapshot? Snapshot { get; init; }
        public long? CatalogRevision { get; init; }
        public DateTimeOffset? GeneratedAt { get; init; }
        public IReadOnlyList<ExportSource>? Sources { get; init; }
        public int? Listings { get; init; }
        public ExportApp? App { get; init; }
    }

    /// <summary>Writes the snapshot used for a publication into its staging directory. Call before sealing.</summary>
    public static void WriteTo(IPublicationStaging staging, CatalogSnapshot snapshot) =>
        staging.WriteFile(RelativePath, s => Write(s, snapshot));

    /// <summary>Writes <paramref name="snapshot"/> in the current format (2).</summary>
    public static void Write(Stream output, CatalogSnapshot snapshot)
    {
        using var writer = new Utf8JsonWriter(output);
        JsonSerializer.Serialize(writer, new Header(Format, snapshot.CatalogRevision, snapshot.GeneratedAt, snapshot.Sources, snapshot.Apps.Count), Options);
        writer.Flush();
        output.WriteByte((byte)'\n');
        foreach (var app in snapshot.Apps)
        {
            writer.Reset();
            JsonSerializer.Serialize(writer, new AppLine(app), Options);
            writer.Flush();
            output.WriteByte((byte)'\n');
        }
    }

    /// <summary>Reads a whole snapshot written by <see cref="Write"/> (or the earlier format 1). Throws
    /// <see cref="JsonException"/> or <see cref="InvalidDataException"/> when the content is not one.</summary>
    public static async Task<CatalogSnapshot> ReadAsync(Stream input, CancellationToken ct)
    {
        await using var reader = await OpenAsync(input, ct);
        var apps = new List<ExportApp>(reader.Listings);
        await foreach (var app in reader.ReadListingsAsync(ct)) apps.Add(app);
        return reader.Header with { Apps = apps };
    }

    /// <summary>Reads the header of a snapshot; the listings follow from <see cref="SnapshotReader.ReadListingsAsync"/>,
    /// one at a time. The caller keeps ownership of <paramref name="input"/>.</summary>
    public static async Task<SnapshotReader> OpenAsync(Stream input, CancellationToken ct)
    {
        var lines = JsonSerializer.DeserializeAsyncEnumerable<Line>(input, topLevelValues: true, Options, ct).GetAsyncEnumerator(ct);
        try
        {
            if (!await lines.MoveNextAsync() || lines.Current is not { } first)
                throw new InvalidDataException($"Not a {Format} document.");

            if (first.Format == FormatV1)
            {
                if (first.Snapshot is not { Apps: not null } whole) throw new InvalidDataException($"Not a {FormatV1} document.");
                if (whole.Apps.Any(a => a.Versions is not { Count: > 0 })) throw new InvalidDataException("A listing has no versions.");
                await lines.DisposeAsync();
                return new SnapshotReader(whole with { Apps = [] }, whole.Apps.Count, null, whole.Apps);
            }

            if (first.Format != Format || first.CatalogRevision is not { } revision || first.GeneratedAt is not { } generatedAt
                || first.Listings is not { } listings || listings < 0 || first.App is not null)
                throw new InvalidDataException($"Not a {Format} document.");

            return new SnapshotReader(new CatalogSnapshot(revision, generatedAt, [], first.Sources ?? []), listings, lines, null);
        }
        catch
        {
            await lines.DisposeAsync();
            throw;
        }
    }

    /// <summary>A snapshot being read: its header, and its listings one at a time.</summary>
    public sealed class SnapshotReader : IAsyncDisposable
    {
        private IAsyncEnumerator<Line?>? _lines;
        private readonly IReadOnlyList<ExportApp>? _held;
        private bool _read;

        internal SnapshotReader(CatalogSnapshot header, int listings, IAsyncEnumerator<Line?>? lines, IReadOnlyList<ExportApp>? held)
        {
            Header = header;
            Listings = listings;
            _lines = lines;
            _held = held;
        }

        /// <summary>Revision, generation time and sources; <see cref="CatalogSnapshot.Apps"/> is empty.</summary>
        public CatalogSnapshot Header { get; }

        /// <summary>How many listings the snapshot holds.</summary>
        public int Listings { get; }

        /// <summary>True for format 2, which is read one listing at a time. A format 1 document was read whole by
        /// <see cref="OpenAsync"/>.</summary>
        public bool Streams => _held is null;

        /// <summary>The listings in stored order. Can be enumerated once. Throws <see cref="InvalidDataException"/>
        /// when a line is not a listing, a listing has no versions, or the count differs from the header (a truncated
        /// file).</summary>
        public async IAsyncEnumerable<ExportApp> ReadListingsAsync([EnumeratorCancellation] CancellationToken ct)
        {
            if (_read) throw new InvalidOperationException("The listings have already been read.");
            _read = true;
            if (_held is not null)
            {
                foreach (var app in _held)
                {
                    ct.ThrowIfCancellationRequested();
                    yield return app;
                }

                yield break;
            }

            var count = 0;
            while (await _lines!.MoveNextAsync())
            {
                ct.ThrowIfCancellationRequested();
                if (_lines.Current is not { App: { } app } line || line.Format is not null)
                    throw new InvalidDataException("A line of the snapshot is not a listing.");
                if (app.Versions is not { Count: > 0 }) throw new InvalidDataException("A listing has no versions.");
                if (++count > Listings) throw new InvalidDataException("The snapshot holds more listings than its header says.");
                yield return app;
            }

            if (count != Listings) throw new InvalidDataException($"The snapshot holds {count} listings; its header says {Listings}.");
        }

        public async ValueTask DisposeAsync()
        {
            if (_lines is { } lines)
            {
                _lines = null;
                await lines.DisposeAsync();
            }
        }
    }
}

/// <summary>Loads the catalog snapshot stored with a generation (<see cref="PublishedCatalogSnapshot.RelativePath"/>).</summary>
public interface IPublishedSnapshotSource
{
    /// <summary>The snapshot, or null when the generation has none (built before snapshots were stored) or it is
    /// unreadable.</summary>
    Task<CatalogSnapshot?> LoadAsync(string generation, CancellationToken ct);
}

/// <summary>Opens the catalog snapshot stored with a generation as a stream, so it can be read one listing at a time
/// (<see cref="PublishedCatalogSnapshot.OpenAsync"/>).</summary>
public interface IPublishedSnapshotFiles
{
    /// <summary>A new readable stream over the snapshot (the caller disposes it), or null when the generation has
    /// none.</summary>
    Stream? Open(string generation);
}
