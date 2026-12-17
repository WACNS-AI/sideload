using System.IO.Compression;
using System.Text.Json;
using IPAHub.Application.Ports;
using IPAHub.Application.Publication;
using IPAHub.Application.Publication.Custom;
using Microsoft.Extensions.Logging;

namespace IPAHub.Infrastructure.Storage;

/// <summary>Reads <see cref="PublishedCatalogSnapshot.RelativePath"/> from a sealed generation, preferring the smaller
/// .gz sibling the store writes next to every file.</summary>
public sealed class FilePublishedSnapshotSource(IPublicationStore store, ILogger<FilePublishedSnapshotSource> log) : IPublishedSnapshotSource
{
    public async Task<CatalogSnapshot?> LoadAsync(string generation, CancellationToken ct)
    {
        var path = store.Resolve(generation, PublishedCatalogSnapshot.RelativePath);
        if (path is null) return null;
        try
        {
            if (File.Exists(path + ".gz"))
            {
                await using var file = File.OpenRead(path + ".gz");
                await using var gz = new GZipStream(file, CompressionMode.Decompress);
                return await PublishedCatalogSnapshot.ReadAsync(gz, ct);
            }

            await using (var plain = File.OpenRead(path))
                return await PublishedCatalogSnapshot.ReadAsync(plain, ct);
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or IOException)
        {
            log.LogWarning(ex, "Catalog snapshot of generation {Generation} is unreadable", generation);
            return null;
        }
    }
}
