namespace IPAHub.Contracts.Admin;

// Admin API contract (/api/v1/admin). Every mutation requires a reason (spec §13) and is audited.
// Cookie-authenticated mutations must send the CSRF header X-CSRF-Token with the value from GET /api/v1/auth/csrf.

public sealed record MeDto(long Id, string UserName, IReadOnlyList<string> Roles, bool MfaEnabled, string CsrfToken);

public sealed record LoginRequest(string UserName, string Password, string? TotpCode);

public sealed record LoginResponse(bool Success, bool MfaRequired, string? Error);

/// <summary>Overview tiles (spec §13 admin overview). Values are measured, never estimated.</summary>
public sealed record AdminOverviewDto(
    double? CpuPercent,
    long? MemoryUsedBytes,
    long? MemoryLimitBytes,
    long? DiskFreeBytes,
    long? DiskTotalBytes,
    int SourcesTotal,
    IReadOnlyDictionary<string, int> SourcesByStatus,
    int CandidatesPending,
    int ReportsOpen,
    int IncidentsOpen,
    double? PublicationAgeSeconds,
    int QueueDepth,
    double? OldestDueJobSeconds,
    int DeadJobs);

public sealed record AdminSourceDto(
    long Id,
    string Name,
    string Url,
    string Format,
    string Status,
    string Trust,
    string Rights,
    string? RightsEvidence,
    string ActivityTier,
    int? PollOverrideMinutes,
    DateTimeOffset? NextRunAt,
    DateTimeOffset? LastFetchAt,
    DateTimeOffset? LastSuccessAt,
    DateTimeOffset? LastChangedAt,
    int ConsecutiveFailures,
    int EntryCount,
    double? QualityScore,
    DateTimeOffset CreatedAt);

/// <summary>POST /admin/sources: adds a source directly (enters PendingApproval unless Status is given by an Owner/Operator).</summary>
public sealed record CreateSourceRequest(string Url, string? Name, string? Format, string Reason);

/// <summary>PATCH /admin/sources/{id}: any null field is left unchanged.</summary>
public sealed record UpdateSourceRequest(
    string? Name,
    string? Status,
    string? Trust,
    string? Rights,
    string? RightsEvidence,
    string? Format,
    int? PollOverrideMinutes,
    bool? ClearPollOverride,
    string Reason);

/// <summary>POST /admin/sources/bulk: preview=true returns the affected count without changing anything (spec §13).</summary>
public sealed record BulkSourceRequest(IReadOnlyList<long> Ids, string Action, string Reason, bool Preview);

public sealed record BulkResultDto(int Affected, bool Applied);

public sealed record CandidateDto(
    long Id,
    string Url,
    string State,
    string? DiscoveredFrom,
    string? SubmittedBy,
    string? DetectedFormat,
    string? DetectedName,
    int? DetectedEntryCount,
    string? Evidence,
    string? ReviewNote,
    DateTimeOffset FirstSeenAt,
    DateTimeOffset LastSeenAt);

/// <summary>Approving creates the source. Rights must be stated explicitly; Unknown keeps listings unpublished.</summary>
public sealed record ApproveCandidateRequest(string Reason, string Rights, string? RightsEvidence, string? Trust, string? Name);

public sealed record RejectCandidateRequest(string Reason);

public sealed record ReasonRequest(string Reason);

/// <summary>Moderation of a listing: action = exclude | include | takedown | restore. Target is a version-source
/// observation, a variant, an application or a source.</summary>
public sealed record ModerationRequest(string TargetType, long TargetId, string Action, string Reason, long? ReportId);

/// <summary>Merge application <c>SourceId</c> into <c>TargetId</c> (reversible: records MergedIntoId).</summary>
public sealed record MergeApplicationsRequest(long SourceId, long TargetId, string Reason);

/// <summary>Move the given variants out of their application into a new application (split).</summary>
public sealed record SplitApplicationRequest(long ApplicationId, IReadOnlyList<long> VariantIds, string NewName, string Reason);

/// <summary>Metadata correction; null fields unchanged. Category change locks the category against upstream updates.</summary>
public sealed record CorrectApplicationRequest(string? Name, string? Description, string? IconUrl, string? Category, bool? UnlockCategory,
    string Reason);

public sealed record UpdateVariantRequest(string? Label, string? Modification, string? Provenance, string Reason);

public sealed record JobDto(long Id, string Type, long? EntityId, string State, int Priority, DateTimeOffset DueAt, string? LeaseOwner,
    DateTimeOffset? LeaseExpiresAt, int Attempts, int MaxAttempts, string? LastError, DateTimeOffset UpdatedAt);

public sealed record AuditDto(long Id, DateTimeOffset At, string Actor, string Action, string TargetType, string? TargetId, string? Reason,
    string? BeforeJson, string? AfterJson);

public sealed record IncidentDto(long Id, string Kind, string Severity, string State, string Title, string? Evidence, DateTimeOffset OpenedAt,
    DateTimeOffset LastSeenAt, DateTimeOffset? ResolvedAt);

public sealed record ReportDto(long Id, string Kind, string TargetType, long? TargetId, string Message, string? Contact, string State,
    DateTimeOffset CreatedAt, DateTimeOffset? ResolvedAt, string? Resolution);

public sealed record ResolveReportRequest(string Resolution, string State, string Reason);

public sealed record SettingDto(string Key, string Value, int Version, DateTimeOffset UpdatedAt, string? UpdatedBy);

/// <summary>PATCH /admin/settings: optimistic concurrency on Version.</summary>
public sealed record UpdateSettingRequest(string Key, string Value, int ExpectedVersion, string Reason);

public sealed record DownloadHealthDto(long LinkId, long VersionId, string AppName, string Version, long SourceId, string SourceName, string UrlRedacted,
    string State, DateTimeOffset? LastCheckedAt, int ConsecutiveFailures);

public sealed record PublicationFileDto(string Path, string Format, string FilterKey, long SizeBytes, string Sha256, int EntryCount);

public sealed record UserDto(long Id, string UserName, IReadOnlyList<string> Roles, bool Disabled, bool MfaEnabled, DateTimeOffset? LastLoginAt,
    DateTimeOffset CreatedAt);

public sealed record CreateUserRequest(string UserName, string Password, IReadOnlyList<string> Roles, string Reason);

public sealed record UpdateUserRequest(IReadOnlyList<string>? Roles, bool? Disabled, string? NewPassword, string Reason);

public sealed record ApiKeyDto(long Id, string Name, string Prefix, IReadOnlyList<string> Scopes, DateTimeOffset? ExpiresAt, DateTimeOffset? RevokedAt,
    DateTimeOffset? LastUsedAt, DateTimeOffset CreatedAt);

/// <summary>The full key is returned once, at creation.</summary>
public sealed record CreateApiKeyRequest(string Name, IReadOnlyList<string> Scopes, int? ExpiresInDays, string Reason);

public sealed record CreatedApiKeyDto(ApiKeyDto Key, string Secret);

public sealed record NotificationChannelDto(long Id, string Kind, string Name, string SecretRef, string? Target, bool Enabled);

public sealed record BackupDto(long Id, DateTimeOffset StartedAt, DateTimeOffset? FinishedAt, string State, long? SizeBytes, string? Sha256,
    DateTimeOffset? RestoreTestedAt, string? RestoreStatus, string? Note);
