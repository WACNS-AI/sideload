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
/// </summary>
public static class PublishedCatalogSnapshot
{
    /// <summary>Path inside a generation. Not matched by the public file pattern, so never served over HTTP.</summary>
    public const string RelativePath = "internal/catalog-snapshot.json";

    public const string Format = "ipahub-catalog-snapshot/1";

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

    private sealed record Envelope(string Format, CatalogSnapshot Snapshot);

    /// <summary>Writes the snapshot used for a publication into its staging directory. Call before sealing.</summary>
    public static void WriteTo(IPublicationStaging staging, CatalogSnapshot snapshot) =>
        staging.WriteFile(RelativePath, s => Write(s, snapshot));

    public static void Write(Stream output, CatalogSnapshot snapshot) =>
        JsonSerializer.Serialize(output, new Envelope(Format, snapshot), Options);

    /// <summary>Reads a snapshot written by <see cref="Write"/>. Throws <see cref="JsonException"/> or
    /// <see cref="InvalidDataException"/> when the content is not one.</summary>
    public static async Task<CatalogSnapshot> ReadAsync(Stream input, CancellationToken ct)
    {
        var envelope = await JsonSerializer.DeserializeAsync<Envelope>(input, Options, ct);
        if (envelope is null || envelope.Format != Format || envelope.Snapshot is null)
            throw new InvalidDataException($"Not a {Format} document.");
        if (envelope.Snapshot.Apps.Any(a => a.Versions is not { Count: > 0 }))
            throw new InvalidDataException("A listing has no versions.");
        return envelope.Snapshot;
    }
}

/// <summary>Loads the catalog snapshot stored with a generation (<see cref="PublishedCatalogSnapshot.RelativePath"/>).</summary>
public interface IPublishedSnapshotSource
{
    /// <summary>The snapshot, or null when the generation has none (built before snapshots were stored) or it is
    /// unreadable.</summary>
    Task<CatalogSnapshot?> LoadAsync(string generation, CancellationToken ct);
}
