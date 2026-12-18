using IPAHub.Application.Normalization;
using IPAHub.Application.Sources;

namespace IPAHub.Infrastructure.Persistence;

/// <summary>
/// The per-version metadata a source states and the catalog keeps (<c>Versions.ReleaseDate</c>, <c>MinOS</c>,
/// <c>Changelog</c>), as the writer compares it: release dates at the column's microsecond precision, text ordinally (a
/// case-only correction is a correction, whatever the column collation).
/// </summary>
public sealed record VersionMetadata(DateTime? ReleaseDate, string? MinOS, string? Changelog)
{
    /// <summary>What <paramref name="v"/> states, observed at <paramref name="observedAt"/> (UTC). A release date more
    /// than <see cref="JsonRead.MaxFutureSkew"/> after the observation is an upstream error: unknown.</summary>
    public static VersionMetadata Of(NormalizedVersion v, DateTime observedAt) =>
        new(v.ReleaseDate is { } d && d.UtcDateTime <= observedAt + JsonRead.MaxFutureSkew ? Microseconds(d.UtcDateTime) : null, v.MinOS, v.Changelog);

    /// <summary>A UTC time truncated to whole microseconds, the precision of a <c>DATETIME(6)</c> column, so a value
    /// written and read back compares equal.</summary>
    public static DateTime Microseconds(DateTime utc) => new(utc.Ticks - utc.Ticks % 10, DateTimeKind.Utc);

    /// <summary>
    /// The metadata kept after a source stating <paramref name="incoming"/> observes a version stored as
    /// <paramref name="stored"/>. Without <paramref name="correct"/> (any source) only unknown fields are filled; with it
    /// (the version's authority: its only current source, or the application's display provider) every value the source
    /// states replaces the stored one. A field the source leaves unknown never erases a known value.
    /// </summary>
    public static VersionMetadata Merge(VersionMetadata stored, VersionMetadata incoming, bool correct) => correct
        ? new(incoming.ReleaseDate ?? stored.ReleaseDate, incoming.MinOS ?? stored.MinOS, incoming.Changelog ?? stored.Changelog)
        : new(stored.ReleaseDate ?? incoming.ReleaseDate, stored.MinOS ?? incoming.MinOS, stored.Changelog ?? incoming.Changelog);
}
