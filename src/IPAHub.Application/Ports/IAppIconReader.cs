using IPAHub.Application.Sources;

namespace IPAHub.Application.Ports;

/// <param name="Url">The public address of the app's icon; null: it has none that is known.</param>
/// <param name="Retry">The file could not be reached just now: ask again at the next fetch.</param>
public sealed record AppIconResult(string? Url, bool Retry);

/// <summary>The icon of an app whose source states none, read from the app file itself (ADR 0015).</summary>
public interface IAppIconReader
{
    /// <summary>The icon in the file of <paramref name="newest"/>. The answer is remembered per source, so an unchanged
    /// file is not read again. A file without a readable icon keeps the icon of the version before it.</summary>
    Task<AppIconResult> ReadAsync(long sourceId, ParsedVersion newest, CancellationToken ct);
}
