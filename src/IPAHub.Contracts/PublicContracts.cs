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
    int VersionCount,
    // Additions (optional, trailing). BundleId: bundle id of the application that owns the variant (a merged
    // application's variant keeps its own). Channel: null = not stated; "Beta" when the upstream marks the build as beta.
    // SourceIds: public sources with a published listing of this variant, ascending. VerifiedSourceIds: the subset whose
    // listing is verified (publisher-verified source and verified provenance); provenance only, never a safety claim.
    string? BundleId = null,
    string? Channel = null,
    IReadOnlyList<long>? SourceIds = null,
    IReadOnlyList<long>? VerifiedSourceIds = null);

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
/// claimed hash unless <c>Sha256Observed</c> is true. Never a safety claim. <c>SourceTrust</c> is the trust state of the
/// link's source. <c>Preferred</c> is true for the one link per version the export rule chooses under the current
/// catalog (a published feed can lag until the next publication); false for the others.</summary>
public sealed record DownloadDto(
    long Id,
    long SourceId,
    string SourceName,
    string Url,
    long? SizeBytes,
    string? Sha256,
    bool Sha256Observed,
    string State,
    DateTimeOffset? LastCheckedAt,
    string? SourceTrust = null,
    bool? Preferred = null);

/// <summary>Provenance: which sources list this application, since when. <c>Status</c> is the source's fetch status;
/// <c>VariantIds</c> are the variants of this application the source lists, ascending.</summary>
public sealed record AppSourceDto(long SourceId, string SourceName, string SourceUrl, string Trust, int VersionCount, DateTimeOffset FirstSeenAt,
    DateTimeOffset LastSeenAt, bool Absent, string? Status = null, IReadOnlyList<long>? VariantIds = null);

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
    int QualitySamples,
    // Additions (optional, trailing); the API always fills them, clients treat a missing or null value as unknown.
    // LastFetchAt: last fetch attempt, success or failure; null = never attempted. Rights: "Permitted" for every public
    // source. PublishedAppCount: distinct published applications (merge-resolved) this source lists; equals the number
    // of items of /sources/{id}/apps. Categories: only categories with at least one such application, in display order.
    DateTimeOffset? LastFetchAt = null,
    int? ConsecutiveFailures = null,
    string? Rights = null,
    int? PublishedAppCount = null,
    IReadOnlyList<SourceCategoryCount>? Categories = null);

/// <summary>Published applications of one source in one category.</summary>
public sealed record SourceCategoryCount(string Slug, string Name, int AppCount);

/// <summary>One value of a filter with the number of sources it would list.</summary>
public sealed record FacetCount(string Key, int Count);

/// <summary>GET /api/v1/sources/summary. <c>Total</c>: all public sources. <c>Matching</c>: sources matching q, status,
/// trust and category (the length of the /sources list with the same filters). Each facet list is counted with the
/// other three filters applied and its own left out, and always carries every key (zero counts included).</summary>
public sealed record SourcesSummaryDto(int Total, int Matching, IReadOnlyList<FacetCount> ByStatus, IReadOnlyList<FacetCount> ByTrust,
    IReadOnlyList<FacetCount> ByCategory, long CatalogRevision);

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
