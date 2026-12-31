using System.Text.Json.Serialization;
using IPAHub.Domain;

namespace IPAHub.Application.Publication;

/// <summary>A publishable build of one variant. Only eligible, rights-permitted links reach this type.</summary>
/// <param name="ReleaseDate">The release date the upstream declared; null when unknown.</param>
/// <param name="FirstSeenAt">When the catalog first saw this build (UTC); null when not known to the snapshot (snapshots
/// stored before this field existed). It is not a release date: only formats whose clients reject a version without a
/// date write it, as the date of an undated build (see <c>AltStoreExporter.RequireVersionDates</c>).</param>
public sealed record ExportVersion(
    long VersionId,
    string Version,
    string? Build,
    DateTimeOffset? ReleaseDate,
    string DownloadUrl,
    long? SizeBytes,
    string? MinOS,
    string? Sha256,
    string? Changelog,
    long SourceId,
    DateTimeOffset? FirstSeenAt = null)
{
    /// <summary>The best known date of this build: its release date, else the date it was first seen, else null. Never
    /// invented beyond that. Derived, so not stored with a published snapshot.</summary>
    [JsonIgnore]
    public DateTimeOffset? KnownDate => ReleaseDate ?? FirstSeenAt;
}

/// <summary>One file of a listing that repeats another: the source that links it here and the ones that link it there.</summary>
public sealed record RepeatedLink(long SourceId, IReadOnlyList<long> OriginalSourceIds);

/// <summary>
/// One listing in an export: an application variant with its versions newest-first. Distinct variants of the same
/// bundle ID are distinct listings (spec §8: never merge distinct mods).
/// </summary>
public sealed record ExportApp
{
    public required long ApplicationId { get; init; }
    public required long VariantId { get; init; }
    /// <summary>Stable listing id: "{ApplicationId}-{VariantId}".</summary>
    public string ListingId => $"{ApplicationId}-{VariantId}";
    public required string Name { get; init; }
    public required string BundleId { get; init; }
    public string? Developer { get; init; }
    public string? Subtitle { get; init; }
    public string? Description { get; init; }
    public string? IconUrl { get; init; }
    public AppCategory Category { get; init; }
    public string VariantKey { get; init; } = "default";
    public string? VariantLabel { get; init; }
    public ModificationType Modification { get; init; }
    public ProvenanceState Provenance { get; init; }
    /// <summary>The variant has Verified provenance and at least one version published by a publisher-verified source,
    /// that is <see cref="VerifiedVersions"/> is not null (the reader never sets it empty).</summary>
    public bool Verified { get; init; }
    public double? QualityScore { get; init; }
    public IReadOnlyList<string> Tags { get; init; } = [];
    public IReadOnlyList<string> Screenshots { get; init; } = [];
    public IReadOnlyList<long> SourceIds { get; init; } = [];
    /// <summary>Versions a publisher-verified source links first, then the others; each group newest first: by version, then build (both <see cref="VersionOrdering"/>), then release date (undated
    /// last), then first seen, then id. Each version carries one link from any publishing source.</summary>
    public required IReadOnlyList<ExportVersion> Versions { get; init; }
    /// <summary>Freshness of the listing: the latest of each published version's release date, or its first-seen time
    /// when undated (the rule of <c>Versions.UpdateKey</c>). Never moved by unpublished activity.</summary>
    public DateTimeOffset UpdatedAt { get; init; }
    public ExportVersion Latest => Versions[0];

    /// <summary>The versions as published by publisher-verified sources only, in the order of <see cref="Versions"/>,
    /// each with a link from such a source: what a verified-only edition must carry instead of <see cref="Versions"/>
    /// (a version or link from any other source never belongs in it). Null unless <see cref="Verified"/>, so listings that
    /// are not verified carry nothing extra.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ExportVersion>? VerifiedVersions { get; init; }
    /// <summary><see cref="UpdatedAt"/> over <see cref="VerifiedVersions"/>; null when there are none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? VerifiedUpdatedAt { get; init; }
    /// <summary>The variant whose files this listing only repeats under another name; null when it has a file of its own.
    /// <see cref="ExportFilter.Apply"/> leaves it out wherever that variant is in the output.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? DuplicateOfVariantId { get; init; }
    /// <summary>For a listing that repeats another (<see cref="DuplicateOfVariantId"/>): per version, its source and the
    /// sources through which the original publishes the same file. A source allowlist can remove that file from the
    /// original and leave it here; the listing then repeats nothing (<see cref="ExportFilter.StillRepeats"/>).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<RepeatedLink>? RepeatedLinks { get; init; }
    /// <summary>The publisher-verified source the application's page is taken from; null when that source is not
    /// publisher-verified.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? OfficialSourceId { get; init; }
    /// <summary>Those of <see cref="SourceIds"/> that are publisher-verified; null when none is.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<long>? PublisherSourceIds { get; init; }

    /// <summary>How official the listing is, 0 first: listed by <see cref="OfficialSourceId"/>, by another
    /// publisher-verified source, by neither. Judged on <see cref="SourceIds"/>, so a source allowlist applies.</summary>
    [JsonIgnore]
    public int OfficialRank => OfficialSourceId is { } o && SourceIds.Contains(o) ? 0
        : PublisherSourceIds is { } p && p.Any(SourceIds.Contains) ? 1 : 2;
}

public sealed record ExportSource(long Id, string Name, string Url, SourceFormat Format, SourceStatus Status, TrustState Trust,
    DateTimeOffset? LastSuccessAt, int EntryCount, double? QualityScore);

/// <summary>A consistent, read-once view of the catalog for one revision (spec §11).</summary>
public sealed record CatalogSnapshot(
    long CatalogRevision,
    DateTimeOffset GeneratedAt,
    IReadOnlyList<ExportApp> Apps,
    IReadOnlyList<ExportSource> Sources);

/// <summary>Repository-level identity written into every export.</summary>
public sealed record RepositoryIdentity(
    string Name,
    string Identifier,
    string BaseUrl,
    string? IconUrl,
    string? Description,
    string? Website,
    string TintColor = "6366F1")
{
    /// <summary>True: without an <see cref="IconUrl"/> the repository takes the icon of its first listing by name that has one
    /// (one source's private feed). False: it takes the Sideload logo.</summary>
    public bool IconFromListings { get; init; }
}
