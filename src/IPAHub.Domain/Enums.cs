namespace IPAHub.Domain;

// Every enum is stored in MySQL as its name (VARCHAR), never as its number, so a reorder here can't corrupt data.

/// <summary>Source lifecycle (spec §5). Disabled, Quarantined and Retired are administrative states.</summary>
public enum SourceStatus
{
    Discovered,
    Validating,
    PendingApproval,
    Active,
    Degraded,
    Offline,
    Disabled,
    Quarantined,
    Retired,
}

/// <summary>Security trust, independent of reachability and of rights (spec §10).</summary>
public enum TrustState
{
    Unreviewed,
    PublisherVerified,
    CommunityReviewed,
    Quarantined,
    Blocked,
}

/// <summary>Redistribution / listing rights. Only <see cref="Permitted"/> is publishable (spec §10).</summary>
public enum RightsState
{
    Unknown,
    Permitted,
    Restricted,
    Revoked,
}

/// <summary>
/// Whether an approved source appears on public surfaces. Stored as its name. The zero value is Unlisted on purpose:
/// EnumText.Parse returns the zero value for a missing/unknown text, so a forgotten column hides the source.
/// <para>An Unlisted source is ingested and approved like any other, but nothing of it is ever public: its listings are
/// exported only through its secret feed URL (<see cref="PublicationPolicy.SourceMayServePrivateFeed"/>).</para>
/// </summary>
public enum SourceVisibility
{
    Unlisted = 0,
    Listed = 1,
}

/// <summary>Upstream schema a source is parsed with. Feather, SideStore and LiveContainer read AltStore-format sources.</summary>
public enum SourceFormat
{
    Unknown,
    AltStore,
    ESign,
    Scarlet,
    GitHubReleases,
    GitLabReleases,
    /// <summary>A Telegram channel (ADR 0016). Not a document on the web: Sideload builds it from the channel's posts.</summary>
    Telegram,
}

public enum ModificationType
{
    Unknown,
    Original,
    OpenSource,
    Modified,
}

public enum ProvenanceState
{
    Unverified,
    PublisherClaimed,
    Verified,
    Conflicting,
}

/// <summary>Primary category. Unknown is a valid, publishable classification (spec §8).</summary>
public enum AppCategory
{
    Unknown,
    Games,
    Apps,
    Emulators,
    Utilities,
    DeveloperTools,
}

public enum LinkState
{
    Unknown,
    Available,
    Unavailable,
    Expired,
    Blocked,
}

/// <summary>Whether an observed version listing may be published.</summary>
public enum Eligibility
{
    PendingReview,
    Eligible,
    Excluded,
    Absent,
    TakenDown,
}

/// <summary>What became of one app file found in a project's releases (ADR 0017). Every file found has a state: none is dropped
/// without a record.</summary>
public enum AppFileState
{
    /// <summary>Found, not opened yet, or it could not be reached just now.</summary>
    Waiting,
    /// <summary>Its app is listed with it.</summary>
    Listed,
    /// <summary>Another build of an app that the same release already gives a file for.</summary>
    SameApp,
    /// <summary>Another source of the same project lists its app.</summary>
    OtherSource,
    /// <summary>It looks modified, or like someone else's app: nothing of it is listed until an administrator approves it.</summary>
    Quarantined,
    /// <summary>An administrator rejected its app.</summary>
    Rejected,
    /// <summary>Not a readable app file.</summary>
    Unreadable,
}

public enum FetchOutcome
{
    Changed,
    NotModified,
    Unchanged,
    TransientFailure,
    PermanentFailure,
    Rejected,
}

public enum JobState
{
    Pending,
    Leased,
    Succeeded,
    Failed,
    Cancelled,
    Dead,
}

public enum JobType
{
    FetchSource,
    Discovery,
    Publish,
    MirrorPublish,
    DownloadCheck,
    Retention,
    NotificationDelivery,
    QualityScore,
    TelegramSync,
}

public enum PublicationState
{
    Building,
    Validated,
    Current,
    Superseded,
    Failed,
    RolledBack,
}

public enum CandidateState
{
    Discovered,
    Validating,
    PendingReview,
    Approved,
    Rejected,
    Duplicate,
}

public enum Role
{
    Owner,
    Operator,
    Moderator,
    Auditor,
}
