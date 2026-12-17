namespace IPAHub.Application.Sources;

/// <summary>
/// Reads a source's <c>Sources.SettingsJson</c> (spec §7) for building an <see cref="AdapterContext"/>.
/// Optional: ingestion works without an implementation, and adapters that need settings (GitHub releases) then fail
/// with a clear <see cref="SourceFormatException"/>.
/// </summary>
public interface ISourceSettingsReader
{
    /// <summary>The raw settings JSON, or null when the source has none.</summary>
    Task<string?> GetSettingsJsonAsync(long sourceId, CancellationToken ct);
}
