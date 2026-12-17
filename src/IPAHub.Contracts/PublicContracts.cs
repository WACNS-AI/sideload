namespace IPAHub.Contracts;

// Public API contract (/api/v1). JSON is camelCase; times are UTC ISO 8601; enums are strings.
// These records are the single source of truth for the public web UI and the API module.

/// <summary>Cursor page (spec §12): default 50, max 200. <c>NextCursor</c> is opaque; null on the last page.</summary>
public sealed record Page<T>(IReadOnlyList<T> Items, string? NextCursor, long CatalogRevision);

public sealed record AppSummary(
    long Id,
    string Name,
    string BundleId,
    string? Developer,
    string? Subtitle,
    string? IconUrl,
    string Category,
    string? LatestVersion,
    DateTimeOffset? LatestReleaseDate,
    int VariantCount,
    int SourceCount,
    bool Verified,
    double? QualityScore,
    DateTimeOffset UpdatedAt);

public sealed record AppDetail(
    long Id,
    string Name,
    string BundleId,
    string? Developer,
    string? Subtitle,
    string? Description,
    string? IconUrl,
    string Category,
    IReadOnlyList<string> Tags,
    IReadOnlyList<string> Screenshots,
    IReadOnlyList<VariantDto> Variants,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record VariantDto(
    long Id,
    string Key,
    string Label,
    string Modification,
    string Provenance,
    bool Verified,
    string? LatestVersion,
    DateTimeOffset? LatestReleaseDate,
    int VersionCount);

public sealed record VersionDto(
    long Id,
    long VariantId,
    string Version,
    string? Build,
    DateTimeOffset? ReleaseDate,
    string? MinOS,
    string? Changelog,
    DateTimeOffset FirstSeenAt,
    IReadOnlyList<DownloadDto> Downloads);

/// <summary>An authorized upstream link. <c>State</c>: Unknown, Available, Unavailable, Expired. Sha256 is the
/// claimed hash unless <c>Sha256Observed</c> is true. Never a safety claim.</summary>
public sealed record DownloadDto(
    long Id,
    long SourceId,
    string SourceName,
    string Url,
    long? SizeBytes,
    string? Sha256,
    bool Sha256Observed,
    string State,
    DateTimeOffset? LastCheckedAt);

/// <summary>Provenance: which sources list this application, since when.</summary>
public sealed record AppSourceDto(long SourceId, string SourceName, string SourceUrl, string Trust, int VersionCount, DateTimeOffset FirstSeenAt,
    DateTimeOffset LastSeenAt, bool Absent);

public sealed record CategoryDto(string Slug, string Name, int AppCount);

public sealed record TagDto(string Slug, string Name, int AppCount);

public sealed record SourceSummary(
    long Id,
    string Name,
    string Url,
    string Format,
    string Status,
    string Trust,
    string? IconUrl,
    string? Description,
    int EntryCount,
    DateTimeOffset? LastSuccessAt,
    DateTimeOffset? LastChangedAt,
    double? QualityScore,
    string QualityBand,
    int QualitySamples);

public sealed record SourceDetail(
    SourceSummary Source,
    string? Website,
    string ActivityTier,
    DateTimeOffset? NextRunAt,
    int ConsecutiveFailures,
    DateTimeOffset CreatedAt);

public sealed record FetchSampleDto(DateTimeOffset StartedAt, int DurationMs, int? HttpStatus, string Result, long? Bytes, string? ErrorCode,
    int? EntryCount);

public sealed record SourceHealthDto(long SourceId, double? AvailabilityPercent, int Samples, IReadOnlyList<FetchSampleDto> Recent);

/// <summary>One recently released version (updates feed).</summary>
public sealed record UpdateDto(long AppId, string AppName, string BundleId, string? IconUrl, string Category, long VariantId, string VariantLabel,
    string Version, DateTimeOffset? ReleaseDate, DateTimeOffset FirstSeenAt);

/// <summary>Real counts only (spec §13: no fake statistics).</summary>
public sealed record StatisticsDto(
    long Applications,
    long Variants,
    long Versions,
    long DownloadLinks,
    long ActiveSources,
    long TotalSources,
    IReadOnlyList<CategoryDto> Categories,
    DateTimeOffset? LastPublicationAt,
    long CatalogRevision);

/// <summary>Operational status (GET /api/v1/status, /status.json). <c>Commit</c> is the running build's commit
/// (APP_COMMIT), null when the deployment does not set it.</summary>
public sealed record StatusDto(
    string Status,
    string Database,
    PublicationStatusDto? Publication,
    long CatalogRevision,
    DateTimeOffset? CatalogDirtySince,
    int QueueDepth,
    double? OldestJobAgeSeconds,
    int SourcesActive,
    int SourcesDegraded,
    int SourcesOffline,
    DateTimeOffset GeneratedAt,
    string? Commit = null);

public sealed record PublicationStatusDto(long Id, string Generation, long CatalogRevision, DateTimeOffset CreatedAt, double AgeSeconds, int Listings);

public sealed record PublicationDto(long Id, long CatalogRevision, string State, string Generation, string? ManifestHash, int EntryCount, long TotalBytes,
    DateTimeOffset CreatedAt, DateTimeOffset? CompletedAt);

/// <summary>A published repository URL an installer can add.</summary>
public sealed record RepositoryLinkDto(string Key, string Title, string Url, string Format, int Entries, long SizeBytes, string? Description);

/// <summary>Body of POST /api/v1/sources/submit.</summary>
public sealed record SubmitSourceRequest(string Url, string? Note, string? Contact, bool RightsConfirmed);

public sealed record SubmitSourceResponse(long CandidateId, string State, string Message);

/// <summary>Body of POST /api/v1/reports. Kind: abuse, correction, takedown, broken_link, other.</summary>
public sealed record ReportRequest(string Kind, string TargetType, long? TargetId, string Message, string? Contact);

public sealed record ReportResponse(long Id, string State);

/// <summary>Installer formats the custom builder accepts (spec §11).</summary>
public static class InstallerKeys
{
    public const string AltStore = "altstore";
    public const string SideStore = "sidestore";
    public const string LiveContainer = "livecontainer";
    public const string Feather = "feather";
    public const string ESign = "esign";
    public const string KSign = "ksign";
    public const string Scarlet = "scarlet";

    public static readonly IReadOnlyList<string> All = [AltStore, SideStore, LiveContainer, Feather, ESign, KSign, Scarlet];
}
