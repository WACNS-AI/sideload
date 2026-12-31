using IPAHub.Application.Sources;
using IPAHub.Application.Sources.Releases;

namespace IPAHub.Application.Ports;

/// <param name="Apps">The app of each file to list, by <see cref="AppFile.Key"/>.</param>
/// <param name="Pending">Not every file is settled yet: ask again at the next fetch.</param>
/// <param name="Missing">An app the source lists has no file here (its own, or one found earlier).</param>
public sealed record AppFilesResult(IReadOnlyDictionary<string, ListedApp> Apps, bool Pending, bool Missing);

/// <summary>Finds out which app each file of a project's releases holds, by opening the files, and keeps a record of every
/// file found, listed or not (ADR 0017).</summary>
public interface IAppFileReader
{
    /// <summary><paramref name="files"/>: every app file of the document. Files opened before are not opened again.</summary>
    Task<AppFilesResult> ReadAsync(SourceRecord source, AdapterContext context, IReadOnlyList<AppFile> files, CancellationToken ct);
}
