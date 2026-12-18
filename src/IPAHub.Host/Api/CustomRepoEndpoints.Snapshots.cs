using System.IO.Compression;
using IPAHub.Application.Ports;
using IPAHub.Application.Publication.Custom;

namespace IPAHub.Host.Api;

/// <summary>
/// Opens <see cref="PublishedCatalogSnapshot.RelativePath"/> of a sealed generation for reading one listing at a time.
/// The plain file is preferred (no decompression on every streamed build); the .gz sibling the store writes is used
/// when only it exists.
/// </summary>
public sealed class PublishedSnapshotFiles(IPublicationStore store) : IPublishedSnapshotFiles
{
    private const int BufferSize = 64 * 1024;

    public Stream? Open(string generation)
    {
        try
        {
            if (store.Resolve(generation, PublishedCatalogSnapshot.RelativePath) is { } plain)
                return new FileStream(plain, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, BufferSize,
                    FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (store.Resolve(generation, PublishedCatalogSnapshot.RelativePath + ".gz") is { } compressed)
                return new GZipStream(new FileStream(compressed, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, BufferSize,
                    FileOptions.Asynchronous | FileOptions.SequentialScan), CompressionMode.Decompress);
        }
        catch (FileNotFoundException)
        {
            // Pruned between Resolve and open: the generation no longer has a snapshot.
        }
        catch (DirectoryNotFoundException)
        {
        }

        return null;
    }
}
