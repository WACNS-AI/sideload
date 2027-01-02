using System.ComponentModel;
using System.Text.Json.Serialization;

namespace IPAHub.Contracts.Admin;

// Admin API contract (/api/v1/admin). Every mutation requires a reason (spec §13) and is audited.
// Cookie-authenticated mutations must send the CSRF header X-CSRF-Token with the value from GET /api/v1/auth/csrf.

/// <summary>GET /api/v1/auth/me. <c>Scopes</c> lists the scopes of an API key (empty for signed-in users, whose access
/// comes from <c>Roles</c>); for an API key <c>Id</c> is 0, <c>Roles</c> is empty and <c>CsrfToken</c> is empty.
/// <c>MustChangePassword</c> is true after an owner created the account or reset its password: until the user changes it
/// with POST /api/v1/auth/password, every other admin and auth call answers 403 <see cref="AuthErrors.PasswordChangeRequired"/>.</summary>
public sealed record MeDto(long Id, string UserName, IReadOnlyList<string> Roles, bool MfaEnabled, string CsrfToken, IReadOnlyList<string>? Scopes = null,
    bool MustChangePassword = false);

public sealed record LoginRequest(string UserName, string Password, string? TotpCode);

/// <summary>POST /api/v1/auth/login: 200 with Success=true, otherwise 401 with Error from <see cref="LoginErrors"/>
/// (400 problem details for a malformed request, 429 when rate-limited). <c>MustChangePassword</c> is true on a successful
/// sign-in whose account must choose a new password first (see <see cref="MeDto"/>).</summary>
public sealed record LoginResponse(bool Success, bool MfaRequired, string? Error, bool MustChangePassword = false);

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
    DateTimeOffset CreatedAt,
    string? SettingsJson = null,
    string Visibility = SourceVisibilities.Listed,
    PrivateFeedInfoDto? PrivateFeed = null);

/// <summary>GET /admin/sources: one page by id. <c>NextCursor</c> is the id of the last item, null on the last page;
/// <c>Total</c> counts every source that matches the filters, not only this page.</summary>
public sealed record AdminSourcePageDto(
    [property: Description("The sources of this page.")] IReadOnlyList<AdminSourceDto> Items,
    [property: Description("Send it as cursor to get the next page. Null on the last page.")] string? NextCursor,
    [property: Description("Every source that matches the filters, not only this page.")] long Total,
    long CatalogRevision);

/// <summary>What the admin pages may show of a source's private feed token: that one exists, never the token itself.</summary>
public sealed record PrivateFeedInfoDto(string Prefix, DateTimeOffset CreatedAt);

/// <summary>One installer's private feed URL and, where the installer has one, its add-source link (null: copy only).</summary>
public sealed record PrivateFeedLinkDto(string Installer, string Url, string? AddLink);

/// <summary>Answer of POST /admin/sources/{id}/feed-token. The only place the token is ever returned. ToString() is
/// overridden and prints neither Token nor Feeds.</summary>
public sealed record PrivateFeedCreatedDto(long SourceId, string Token, string Prefix, DateTimeOffset CreatedAt, bool Rotated,
    IReadOnlyList<PrivateFeedLinkDto> Feeds)
{
    /// <summary>Never prints the token or the feed URLs that carry it (records print every property by default).</summary>
    public override string ToString() =>
        $"PrivateFeedCreatedDto {{ SourceId = {SourceId}, Token = <redacted>, Prefix = {Prefix}, CreatedAt = {CreatedAt:O}, Rotated = {Rotated}, Feeds = <redacted> }}";
}

/// <summary>POST /admin/sources: adds a source directly. It always enters PendingApproval with Unknown rights.
/// <c>SettingsJson</c> is the optional adapter settings object (keys in <see cref="SourceSettingsKeys"/>).
/// <c>Visibility</c> is one of <see cref="SourceVisibilities"/>; null means Listed.</summary>
public sealed record CreateSourceRequest(string Url, string? Name, string? Format, string Reason, string? SettingsJson = null, string? Visibility = null);

/// <summary>PATCH /admin/sources/{id}: any null field is left unchanged. <c>SettingsJson</c> "" or "{}" clears the settings.
/// <c>Visibility</c> is one of <see cref="SourceVisibilities"/>.</summary>
public sealed record UpdateSourceRequest(
    string? Name,
    string? Status,
    string? Trust,
    string? Rights,
    string? RightsEvidence,
    string? Format,
    int? PollOverrideMinutes,
    bool? ClearPollOverride,
    string Reason,
    string? SettingsJson = null,
    string? Visibility = null);

/// <summary>POST /admin/sources/bulk: preview=true returns the affected count without changing anything (spec §13).
/// Action is one of <see cref="SourceBulkActions"/>. Value is the target state of the set-rights, set-trust and
/// set-visibility actions (a RightsState, TrustState or SourceVisibility name) and must be empty for the others.
/// RightsEvidence goes with set-rights only and is required when Value is Permitted.</summary>
public sealed record BulkSourceRequest(IReadOnlyList<long> Ids, string Action, string Reason, bool Preview, string? Value = null,
    string? RightsEvidence = null);

/// <summary>Affected: sources changed (or, in a preview, that would change). Failed: sources a set-* action could not
/// change when applied (each source is its own transaction); always 0 in a preview and for the status actions.</summary>
public sealed record BulkResultDto(int Affected, bool Applied, int Failed = 0);

/// <summary>POST /admin/sources/bulk-update: sets the same values on every source that matches a filter. <c>DryRun</c> is
/// true unless it is sent as false; a real run needs <c>ExpectedCount</c>, the <c>Matched</c> of the dry run. An unknown
/// field anywhere in the request is refused.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SourceBulkUpdateRequest(
    [property: Description("Which sources: those that match every given field. At least one field.")] SourceBulkFields? Filter,
    [property: Description("The values to set. At least one field.")] SourceBulkFields? Set,
    [property: Description("Why you are making this change, 3 to 1000 characters. Kept in the audit log.")] string? Reason,
    [property: Description("True when left out: only count, change nothing. Send false to make the change.")] bool? DryRun = null,
    [property: Description("Required when dryRun is false: the matched count of the dry run. 409 when it is no longer the number of matches.")] int? ExpectedCount = null);

/// <summary>The fields a bulk update can filter on and set; null fields are left out. <c>Status</c> is a SourceStatus,
/// <c>Rights</c> a RightsState and <c>VerificationStatus</c> a TrustState name ("Verified" is short for PublisherVerified).
/// <c>Published</c> is the visibility: true is Listed, false is Unlisted.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SourceBulkFields(
    [property: Description("Source status, for example PendingApproval or Active.")] string? Status = null,
    [property: Description("Unknown, Permitted, Restricted or Revoked.")] string? Rights = null,
    [property: Description("The trust of the source: Unreviewed, PublisherVerified (or Verified), CommunityReviewed, Quarantined or Blocked.")] string? VerificationStatus = null,
    [property: Description("The visibility: true is Listed, false is Unlisted. Status, rights and trust must also allow publication.")] bool? Published = null);

/// <summary>A real run answers <c>Matched</c> and <c>Updated</c> only. A dry run answers <c>Matched</c>, how many of them
/// would change (<c>WouldUpdate</c>), how many cannot take the requested status (<c>NotAllowed</c>; a real run is refused
/// while there are any) and the matched sources counted by their current values.</summary>
public sealed record SourceBulkUpdateResultDto(
    [property: Description("The sources that match the filter now.")] int Matched,
    [property: Description("Real run: the sources changed. Those already in the target state are skipped.")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Updated = null,
    [property: Description("Dry run: the matches that would change.")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? WouldUpdate = null,
    [property: Description("Dry run: the matches that cannot move to the requested status. A real run answers 409 while there are any.")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? NotAllowed = null,
    [property: Description("Dry run: matches by current status.")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyDictionary<string, int>? ByStatus = null,
    [property: Description("Dry run: matches by current rights.")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyDictionary<string, int>? ByRights = null,
    [property: Description("Dry run: matches by current trust.")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyDictionary<string, int>? ByVerificationStatus = null);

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

/// <summary>Approving creates the source. Rights must be stated explicitly; Unknown keeps listings unpublished.
/// Trust is empty (Unreviewed) or one of <see cref="ApprovalTrustStates"/>. <c>Visibility</c> is one of
/// <see cref="SourceVisibilities"/>; null means Listed.</summary>
public sealed record ApproveCandidateRequest(string Reason, string Rights, string? RightsEvidence, string? Trust, string? Name, string? Visibility = null);

public sealed record RejectCandidateRequest(string Reason);

public sealed record ReasonRequest(string Reason);

/// <summary>Moderation of listings. TargetType is one of <see cref="ModerationTargetTypes"/> and Action one of
/// <see cref="ModerationActions"/> (both lower-case).</summary>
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

/// <summary>State is one of <see cref="IncidentStates"/>; Severity one of <see cref="IncidentSeverities"/>.</summary>
public sealed record IncidentDto(long Id, string Kind, string Severity, string State, string Title, string? Evidence, DateTimeOffset OpenedAt,
    DateTimeOffset LastSeenAt, DateTimeOffset? ResolvedAt);

/// <summary>Kind: <see cref="ReportKinds"/>; TargetType: <see cref="ReportTargetTypes"/>; State: <see cref="ReportStates"/>.</summary>
public sealed record ReportDto(long Id, string Kind, string TargetType, long? TargetId, string Message, string? Contact, string State,
    DateTimeOffset CreatedAt, DateTimeOffset? ResolvedAt, string? Resolution);

/// <summary>State is one of <see cref="ReportStates.Closed"/>.</summary>
public sealed record ResolveReportRequest(string Resolution, string State, string Reason);

public sealed record SettingDto(string Key, string Value, int Version, DateTimeOffset UpdatedAt, string? UpdatedBy);

/// <summary>PATCH /admin/settings: optimistic concurrency on Version. ExpectedVersion 0 creates a key that does not exist
/// yet (409 if it does); no keys are seeded.</summary>
public sealed record UpdateSettingRequest(string Key, string Value, int ExpectedVersion, string Reason);

public sealed record DownloadHealthDto(long LinkId, long VersionId, string AppName, string Version, long SourceId, string SourceName, string UrlRedacted,
    string State, DateTimeOffset? LastCheckedAt, int ConsecutiveFailures);

/// <summary>An app file found in the releases of a GitHub or GitLab source. <c>State</c> is an AppFileState name and <c>Reason</c>
/// says why; <c>InList</c>: the project still offers the file. <c>OwnApp</c>: the app the source's settings describe, which needs no
/// decision. <c>Sign</c>: what in the file looks copied or modified, also when the app is listed.</summary>
public sealed record AppFileDto(long Id, long SourceId, string SourceName, string FileName, string UrlRedacted, string ReleaseTag, long? SizeBytes,
    DateTimeOffset? PublishedAt, string? BundleId, string? AppName, string? AppVersion, string State, string? Reason, bool InList, bool OwnApp,
    DateTimeOffset FirstSeenAt, DateTimeOffset UpdatedAt, string? Sign = null);

/// <summary><c>Approve</c>: true lists the app of the file, false rejects it. It holds for every file of that app in the same source.</summary>
public sealed record DecideAppFileRequest(bool? Approve, string Reason);

public sealed record PublicationFileDto(string Path, string Format, string FilterKey, long SizeBytes, string Sha256, int EntryCount);

/// <summary><c>MustChangePassword</c>: the user has to choose a new password at their next sign-in (set by an owner's
/// create or password reset, cleared by the user's own change).</summary>
public sealed record UserDto(long Id, string UserName, IReadOnlyList<string> Roles, bool Disabled, bool MfaEnabled, DateTimeOffset? LastLoginAt,
    DateTimeOffset CreatedAt, bool MustChangePassword = false);

public sealed record CreateUserRequest(string UserName, string Password, IReadOnlyList<string> Roles, string Reason);

public sealed record UpdateUserRequest(IReadOnlyList<string>? Roles, bool? Disabled, string? NewPassword, string Reason);

public sealed record ApiKeyDto(long Id, string Name, string Prefix, IReadOnlyList<string> Scopes, DateTimeOffset? ExpiresAt, DateTimeOffset? RevokedAt,
    DateTimeOffset? LastUsedAt, DateTimeOffset CreatedAt);

/// <summary>The full key is returned once, at creation. Scopes are names from <see cref="ApiKeyScopeNames"/>.</summary>
public sealed record CreateApiKeyRequest(string Name, IReadOnlyList<string> Scopes, int? ExpiresInDays, string Reason);

public sealed record CreatedApiKeyDto(ApiKeyDto Key, string Secret);

/// <summary>Kind is one of <see cref="NotificationChannelKinds"/> when recognised.</summary>
public sealed record NotificationChannelDto(long Id, string Kind, string Name, string SecretRef, string? Target, bool Enabled);

/// <summary>State is one of <see cref="BackupStates"/>; RestoreStatus one of <see cref="RestoreStatuses"/> or null (never tested).</summary>
public sealed record BackupDto(long Id, DateTimeOffset StartedAt, DateTimeOffset? FinishedAt, string State, long? SizeBytes, string? Sha256,
    DateTimeOffset? RestoreTestedAt, string? RestoreStatus, string? Note);

// ---------------------------------------------------------------- auth (/api/v1/auth)

/// <summary>GET /api/v1/auth/csrf.</summary>
public sealed record CsrfTokenDto(string Token);

/// <summary>POST /api/v1/auth/mfa/setup: shown once; the secret is not retrievable afterwards.</summary>
public sealed record MfaSetupDto(string Secret, string OtpAuthUri);

/// <summary>POST /api/v1/auth/mfa/setup: the current password re-authenticates the session before a new secret is
/// issued (a wrong password counts toward the sign-in lockout).</summary>
public sealed record MfaSetupRequest(string Password);

/// <summary>POST /api/v1/auth/mfa/enable → 204: the current password plus a code from the secret issued by setup.</summary>
public sealed record MfaEnableRequest(string Password, string Code);

/// <summary>POST /api/v1/auth/mfa/disable → 204: requires the password and a current code.</summary>
public sealed record MfaDisableRequest(string Password, string Code);

/// <summary>POST /api/v1/auth/password → 200 <see cref="MeDto"/> (with a fresh CSRF token): a signed-in user changes their
/// own password. <c>TotpCode</c> is required when MFA is on. Errors are 400 problem details whose <c>code</c> is one of
/// <see cref="AuthErrors"/>; the new password follows <see cref="PasswordRules"/>.</summary>
public sealed record ChangePasswordRequest(string CurrentPassword, string NewPassword, string? TotpCode);

// ---------------------------------------------------------------- admin catalog and operations views

/// <summary>POST /api/v1/admin/catalog/unmerge: clears MergedIntoId of <c>ApplicationId</c> (the application that was
/// merged away) so it is listed on its own again.</summary>
public sealed record UnmergeApplicationRequest(long ApplicationId, string Reason);

/// <summary>Result of a merge, unmerge, split or correction: the application as it now is. <c>UnlistedOnly</c> (trailing,
/// optional): the application is a placeholder that only unlisted sources list (never public, never a merge target, adopted
/// by the first Listed source that lists it).</summary>
public sealed record AdminApplicationView(long Id, string BundleId, string Name, string? Description, string? IconUrl, string Category,
    bool CategoryLocked, long? MergedIntoId, int VariantCount, DateTimeOffset UpdatedAt, bool UnlistedOnly = false);

/// <summary>Result of PATCH /admin/catalog/variants/{id}.</summary>
public sealed record AdminVariantView(long Id, long ApplicationId, string Key, string Label, string Modification, string Provenance,
    DateTimeOffset UpdatedAt);

/// <summary>Moderation outcome: how many version-source observations changed eligibility, and whether a publication was
/// queued at once (takedowns only).</summary>
public sealed record ModerationResultView(string TargetType, long TargetId, string Action, int Affected, bool PublishQueued);

/// <summary>One fetch attempt in GET /admin/sources/{id}/history (admin.read), newest first. The public
/// <c>FetchSampleDto</c> plus <c>ContentHash</c>: the 64-character lowercase hexadecimal SHA-256 of the document received
/// (null when no document was received or it is unknown). On a <c>suspicious_shrink</c> row it is the hash an Owner passes to
/// POST /admin/sources/{id}/accept-shrink, and <c>EntryCount</c> is the number of listings in that rejected document. The
/// hash is admin-only: the public source health API does not carry it.</summary>
public sealed record AdminFetchSampleDto(DateTimeOffset StartedAt, int DurationMs, int? HttpStatus, string Result, long? Bytes, string? ErrorCode,
    int? EntryCount, string? ContentHash);

/// <summary>202 body for queued work (refresh, generate). <c>Created</c> is false when an identical job was already queued.</summary>
public sealed record QueuedView(string Job, long? EntityId, bool Created);

/// <summary>Rollback outcome (spec §11): the restored publication, now current and pinned (<c>Pin</c>) until an operator
/// unpins or a later takedown, exclusion or source revocation releases it. A rollback past such a revocation is refused
/// (409) instead, and nothing is republished by a rollback, so <c>RepublishQueued</c> is always false.</summary>
public sealed record RollbackView(PublicationDto Publication, bool RepublishQueued, PublicationPinDto? Pin = null);

/// <summary>GET /api/v1/admin/publications/pin: whether a rollback pins publication, and to which publication. While
/// pinned the scheduler does not replace that generation; POST /api/v1/admin/publications/unpin ends it. When not pinned
/// only <c>Pinned</c> (false) is set.</summary>
public sealed record PublicationPinDto(bool Pinned, long? PublicationId, string? Generation, DateTimeOffset? PinnedAt, string? PinnedBy);

/// <summary>GET /api/v1/admin/catalog/apps/{id}: any application, published or not (moderation view).
/// <c>MergedIntoId</c> is set when this application was merged into another; <c>MergedFromIds</c> lists the applications
/// merged into this one (each can be unmerged). <c>Publishable</c> is true when the application is not merged away and
/// at least one observation is Eligible on a publishable source; link-level state is not considered.</summary>
public sealed record AdminCatalogAppDto(
    long Id,
    string BundleId,
    string Name,
    string? Developer,
    string? Subtitle,
    string? Description,
    string? IconUrl,
    string Category,
    bool CategoryLocked,
    long? MergedIntoId,
    IReadOnlyList<long> MergedFromIds,
    bool Publishable,
    IReadOnlyList<AdminCatalogVariantDto> Variants,
    IReadOnlyList<AdminCatalogSourceDto> Sources,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

/// <summary>A variant with every version-source observation counted by eligibility (keys: every name in
/// <see cref="ListingEligibilities"/>, zero included). <c>PublishableObservations</c> counts Eligible observations on
/// publishable sources.</summary>
public sealed record AdminCatalogVariantDto(
    long Id,
    string Key,
    string Label,
    string Modification,
    string Provenance,
    int VersionCount,
    string? LatestVersion,
    DateTimeOffset? LatestReleaseDate,
    IReadOnlyDictionary<string, int> Eligibility,
    int PublishableObservations,
    DateTimeOffset UpdatedAt);

/// <summary>A source that lists the application, with its observations of this application counted by eligibility.
/// <c>SourcePublishable</c> is the source-level rule of PublicationPolicy (status, trust, rights). The URL is redacted.</summary>
public sealed record AdminCatalogSourceDto(
    long SourceId,
    string SourceName,
    string SourceUrl,
    string Status,
    string Trust,
    string Rights,
    bool SourcePublishable,
    int VersionCount,
    IReadOnlyDictionary<string, int> Eligibility,
    DateTimeOffset FirstSeenAt,
    DateTimeOffset LastSeenAt,
    bool Absent);

// ---------------------------------------------------------------- enum-like string values (docs/api-contract.md)
// The admin UI mirrors every list below in wwwroot/admin/js/contract.js; a unit test keeps them identical.

/// <summary>ModerationRequest.TargetType. An observation is addressed by its download link id (one row per version,
/// source and URL), which identifies the version-source pair it belongs to.</summary>
public static class ModerationTargetTypes
{
    public const string Observation = "observation";
    public const string Version = "version";
    public const string Variant = "variant";
    public const string Application = "application";
    public const string Source = "source";

    public static readonly IReadOnlyList<string> All = [Observation, Version, Variant, Application, Source];
}

/// <summary>ModerationRequest.Action.</summary>
public static class ModerationActions
{
    public const string Exclude = "exclude";
    public const string Include = "include";
    public const string Takedown = "takedown";
    public const string Restore = "restore";

    public static readonly IReadOnlyList<string> All = [Exclude, Include, Takedown, Restore];
}

/// <summary>Whether a source appears on public surfaces (AdminSourceDto.Visibility and the Visibility of the source
/// requests). Names of the SourceVisibility enum. An Unlisted source is ingested and approved like any other, but its
/// listings are exported only through its private feed URL.</summary>
public static class SourceVisibilities
{
    public const string Listed = "Listed";
    public const string Unlisted = "Unlisted";

    public static readonly IReadOnlyList<string> All = [Listed, Unlisted];
}

/// <summary>The trust states a discovery candidate can be approved with (ApproveCandidateRequest.Trust; empty means
/// <see cref="Unreviewed"/>). Names of the TrustState enum. Quarantined and Blocked are not among them: a candidate that
/// must be kept out is rejected instead.</summary>
public static class ApprovalTrustStates
{
    public const string Unreviewed = "Unreviewed";
    public const string PublisherVerified = "PublisherVerified";
    public const string CommunityReviewed = "CommunityReviewed";

    public static readonly IReadOnlyList<string> All = [Unreviewed, PublisherVerified, CommunityReviewed];
}

/// <summary>BulkSourceRequest.Action.</summary>
public static class SourceBulkActions
{
    public const string Enable = "enable";
    public const string Disable = "disable";
    public const string Quarantine = "quarantine";
    public const string Retire = "retire";
    public const string Refresh = "refresh";
    /// <summary>Sets the rights of every selected source to Value, as PATCH does for one source.</summary>
    public const string SetRights = "set-rights";
    /// <summary>Sets the trust of every selected source to Value, as PATCH does for one source.</summary>
    public const string SetTrust = "set-trust";
    /// <summary>Sets the visibility of every selected source to Value, as PATCH does for one source.</summary>
    public const string SetVisibility = "set-visibility";

    public static readonly IReadOnlyList<string> All = [Enable, Disable, Quarantine, Retire, Refresh, SetRights, SetTrust, SetVisibility];

    /// <summary>The actions that take a Value.</summary>
    public static readonly IReadOnlyList<string> WithValue = [SetRights, SetTrust, SetVisibility];
}

/// <summary>ReportDto.State. Reports start Open; ResolveReportRequest.State is one of <see cref="Closed"/>.</summary>
public static class ReportStates
{
    public const string Open = "Open";
    public const string Resolved = "Resolved";
    public const string Dismissed = "Dismissed";
    public const string Duplicate = "Duplicate";

    public static readonly IReadOnlyList<string> Closed = [Resolved, Dismissed, Duplicate];
    public static readonly IReadOnlyList<string> All = [Open, Resolved, Dismissed, Duplicate];
}

/// <summary>ReportDto.Kind (set by the public POST /api/v1/reports).</summary>
public static class ReportKinds
{
    public const string Abuse = "abuse";
    public const string Correction = "correction";
    public const string Takedown = "takedown";
    public const string BrokenLink = "broken_link";
    public const string Other = "other";

    public static readonly IReadOnlyList<string> All = [Abuse, Correction, Takedown, BrokenLink, Other];
}

/// <summary>ReportDto.TargetType. A "download" target id is a download link id, i.e. the moderation target
/// <see cref="ModerationTargetTypes.Observation"/>; the other names equal their moderation target type.</summary>
public static class ReportTargetTypes
{
    public const string Application = "application";
    public const string Variant = "variant";
    public const string Version = "version";
    public const string Source = "source";
    public const string Download = "download";

    public static readonly IReadOnlyList<string> All = [Application, Variant, Version, Source, Download];

    /// <summary>The moderation target type a report target maps to.</summary>
    public static string? ModerationTarget(string? reportTargetType) => reportTargetType?.Trim().ToLowerInvariant() switch
    {
        Download => ModerationTargetTypes.Observation,
        Application => ModerationTargetTypes.Application,
        Variant => ModerationTargetTypes.Variant,
        Version => ModerationTargetTypes.Version,
        Source => ModerationTargetTypes.Source,
        _ => null,
    };
}

/// <summary>IncidentDto.State and the <c>state</c> filter of GET /admin/incidents.</summary>
public static class IncidentStates
{
    public const string Open = "Open";
    public const string Resolved = "Resolved";

    public static readonly IReadOnlyList<string> All = [Open, Resolved];
}

/// <summary>IncidentDto.Severity, least to most severe.</summary>
public static class IncidentSeverities
{
    public const string Warning = "Warning";
    public const string Major = "Major";
    public const string Critical = "Critical";

    public static readonly IReadOnlyList<string> All = [Warning, Major, Critical];
}

/// <summary>BackupDto.State, written by deploy/backup.sh.</summary>
public static class BackupStates
{
    public const string Succeeded = "Succeeded";
    public const string Failed = "Failed";

    public static readonly IReadOnlyList<string> All = [Succeeded, Failed];
}

/// <summary>BackupDto.RestoreStatus, written by deploy/restore-drill.sh; null means the backup was never restore-tested.</summary>
public static class RestoreStatuses
{
    public const string Passed = "Passed";
    public const string Failed = "Failed";

    public static readonly IReadOnlyList<string> All = [Passed, Failed];
}

/// <summary>API key scopes (exact, lower-case). Every admin scope allows read-only admin access; admin.operate,
/// admin.moderate, admin.publish and admin.settings each also allow only the policy of the same name (scopes never include one another).
/// quota.high only raises public rate limits. Keys carry no roles and never satisfy the owner policy
/// (see IPAHub.Infrastructure.Identity.ApiKeyScopes.Grants).</summary>
public static class ApiKeyScopeNames
{
    public const string QuotaHigh = "quota.high";
    public const string AdminRead = "admin.read";
    public const string AdminOperate = "admin.operate";
    public const string AdminModerate = "admin.moderate";
    public const string AdminPublish = "admin.publish";
    public const string AdminSettings = "admin.settings";

    public static readonly IReadOnlyList<string> All = [QuotaHigh, AdminRead, AdminOperate, AdminModerate, AdminPublish, AdminSettings];
}

/// <summary>NotificationChannelDto.Kind. Stored names are matched case-insensitively and reported in this spelling.</summary>
public static class NotificationChannelKinds
{
    public const string Telegram = "Telegram";
    public const string Discord = "Discord";

    public static readonly IReadOnlyList<string> All = [Telegram, Discord];
}

/// <summary>LoginResponse.Error.</summary>
public static class LoginErrors
{
    public const string InvalidCredentials = "invalid_credentials";
    public const string MfaRequired = "mfa_required";
    public const string InvalidCode = "invalid_code";

    public static readonly IReadOnlyList<string> All = [InvalidCredentials, MfaRequired, InvalidCode];
}

/// <summary>The <c>code</c> extension of problem details from the password routes and the must-change gate.</summary>
public static class AuthErrors
{
    /// <summary>400 from POST /auth/password: the current password is wrong (counts as a failed sign-in).</summary>
    public const string InvalidCurrentPassword = "invalid_current_password";
    /// <summary>400 from POST /auth/password: MFA is on and the code is missing, wrong or already used.</summary>
    public const string InvalidCode = "invalid_code";
    /// <summary>400 from POST /auth/password, POST /admin/users and PATCH /admin/users/{id}: the new password breaks
    /// <see cref="PasswordRules"/>; <c>detail</c> says which rule.</summary>
    public const string WeakPassword = "weak_password";
    /// <summary>403 from any other /api/v1/admin or /api/v1/auth call while the session's account must change its password.</summary>
    public const string PasswordChangeRequired = "password_change_required";

    public static readonly IReadOnlyList<string> All = [InvalidCurrentPassword, InvalidCode, WeakPassword, PasswordChangeRequired];
}

/// <summary>Password policy for user creation, owner resets and self-service changes: <see cref="MinLength"/> to
/// <see cref="MaxLength"/> characters, not blank, not the user name (case-insensitive) and, for a self-service change,
/// not the current password.</summary>
public static class PasswordRules
{
    public const int MinLength = 12;
    public const int MaxLength = 256;
}

/// <summary>Eligibility of a version-source observation (keys of AdminCatalogVariantDto.Eligibility).</summary>
public static class ListingEligibilities
{
    public const string PendingReview = "PendingReview";
    public const string Eligible = "Eligible";
    public const string Excluded = "Excluded";
    public const string Absent = "Absent";
    public const string TakenDown = "TakenDown";

    public static readonly IReadOnlyList<string> All = [PendingReview, Eligible, Excluded, Absent, TakenDown];
}

/// <summary>Keys accepted in a source's SettingsJson (docs/formats/source-formats.md): exactly the settings the
/// adapters read (<c>AdapterContext.FromSettings</c>), under their canonical names. bundleId is required by the
/// GitHubReleases and GitLabReleases adapters; includePrereleases is a boolean, every other value a non-empty string. <see cref="All"/> is
/// also the order of the stored form.</summary>
public static class SourceSettingsKeys
{
    public const string BundleId = "bundleId";
    public const string Name = "name";
    public const string Developer = "developer";
    public const string Subtitle = "subtitle";
    public const string Description = "description";
    public const string IconUrl = "iconUrl";
    public const string Category = "category";
    public const string Modification = "modification";
    public const string IncludePrereleases = "includePrereleases";
    public const string AssetPattern = "assetPattern";

    public static readonly IReadOnlyList<string> All =
        [BundleId, Name, Developer, Subtitle, Description, IconUrl, Category, Modification, IncludePrereleases, AssetPattern];
}

/// <summary>SettingDto.Value of a secret-looking key (names containing secret, token, password, apikey, webhook or ending
/// in "key"): the stored value is never returned.</summary>
public static class SettingValues
{
    public const string Hidden = "(hidden)";
}

/// <summary>Input limits the server enforces and the admin UI mirrors.</summary>
public static class AdminLimits
{
    public const int ReasonMin = 3;
    public const int ReasonMax = 1000;
    public const int NameMax = 200;
    public const int PollOverrideMin = 5;
    public const int PollOverrideMax = 1440;
    public const int SettingValueMax = 4000;
    public const int SourceSettingsMaxBytes = 4096;
    /// <summary>Longest name, developer and assetPattern in a source's settings (the adapter keeps 200 characters).</summary>
    public const int SourceSettingsTextMax = 200;
    /// <summary>Longest subtitle in a source's settings (the adapter keeps 300 characters). A description is bounded only
    /// by <see cref="SourceSettingsMaxBytes"/>.</summary>
    public const int SourceSettingsSubtitleMax = 300;
    public const int PageLimitDefault = 50;
}
