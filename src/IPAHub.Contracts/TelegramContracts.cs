namespace IPAHub.Contracts.Admin;

// Telegram channels as sources (/api/v1/admin/telegram, ADR 0016). The account's sign-in is
// write-only: stored encrypted, and never returned, logged or audited. Reading needs admin.read; changes are Owner only.

public static class TelegramLimits
{
    public const int SecretMax = 200;
    public const string ApiHashPattern = "^[0-9a-f]{32}$";
    public const string AccountIdPattern = "^[0-9a-f]{32}$";
    public const string BucketPattern = "^[a-z0-9][a-z0-9-]{1,61}[a-z0-9]$";
    public const string KeyPattern = "^[A-Za-z0-9]{16,128}$";
}

/// <summary>Where the files of approved channels are kept: the setting <c>Telegram:Storage</c> for all channels, which a channel
/// can override. <c>Telegram</c>: the account's private channel, streamed through Sideload. <c>Cloudflare</c>: an R2 bucket.
/// <c>Both</c>: a copy in each; downloads come from Cloudflare, or from Telegram when that copy cannot be reached.</summary>
public static class TelegramStorageModes
{
    public const string Telegram = "Telegram";
    public const string Cloudflare = "Cloudflare";
    public const string Both = "Both";
    public static readonly IReadOnlyList<string> All = [Telegram, Cloudflare, Both];
}

/// <summary>How fast channels are read and files copied, the setting <c>Telegram:Pace</c>. <c>Smart</c>: a pause that grows when
/// Telegram asks the account to wait and shrinks again. <c>Fixed</c>: always <c>Telegram:PauseSeconds</c>. <c>Rapid</c>: no pause. Waits that
/// Telegram asks for are kept in each.</summary>
public static class TelegramPaces
{
    public const string Smart = "Smart";
    public const string Fixed = "Fixed";
    public const string Rapid = "Rapid";
    public static readonly IReadOnlyList<string> All = [Smart, Fixed, Rapid];
}

/// <summary>What Telegram asks for next during a sign-in.</summary>
public static class TelegramSignInSteps
{
    public const string Code = "code";
    public const string Password = "password";
    public const string Done = "done";
    public static readonly IReadOnlyList<string> All = [Code, Password, Done];
}

/// <summary>Where a file stands: <c>waiting</c> (its details are not read yet), <c>unreadable</c>, <c>linked</c> (hosted
/// elsewhere, listed by its address), <c>stored</c>, <c>to-copy</c>, <c>not-copied</c> (its source is not approved, a newer
/// version replaced it, or it was taken down), <c>too-large</c>, <c>storage-full</c> (Cloudflare holds as much as the settings allow).</summary>
public static class TelegramFileStates
{
    public const string Waiting = "waiting";
    public const string Unreadable = "unreadable";
    public const string Linked = "linked";
    public const string Stored = "stored";
    public const string ToCopy = "to-copy";
    public const string NotCopied = "not-copied";
    public const string TooLarge = "too-large";
    public const string StorageFull = "storage-full";
    public static readonly IReadOnlyList<string> All = [Waiting, Unreadable, Linked, Stored, ToCopy, NotCopied, TooLarge, StorageFull];
}

/// <summary><c>Readable</c> is false when the stored sign-in can no longer be decrypted: sign in again. <c>PhoneHint</c> is the
/// number with its middle hidden, or null while it is not known. <c>Waiting</c>: the problem is only a wait Telegram asked for, and
/// Sideload continues by itself at <c>PausedUntil</c>.</summary>
public sealed record TelegramAccountDto(string DisplayName, string? PhoneHint, bool Readable, DateTimeOffset SignedInAt, string? Problem, DateTimeOffset? PausedUntil, bool Waiting);

/// <summary>The Cloudflare R2 bucket. The keys are never returned. <c>Readable</c> is false when they can no longer be decrypted.</summary>
public sealed record TelegramCloudDto(string? AccountId, string? Bucket, string? PublicBaseUrl, bool Readable, DateTimeOffset UpdatedAt);

/// <summary><c>Storage</c> is the channel's own choice, or null when it follows the setting for all channels.</summary>
public sealed record TelegramChannelDto(long SourceId, string Url, string? Title, string Status, bool MayCopy, int Files, int Stored, string? Storage,
    bool Complete, DateTimeOffset? ScannedAt, string? ErrorMessage);

/// <summary>GET /telegram. <c>Storage</c> is the setting for all channels. A file kept in both places counts in both.
/// <c>PauseSeconds</c> is the pause between two steps now, <c>Waits</c> how often Telegram asked for a wait
/// in the last 24 hours. <c>SafePauseSeconds</c>: the pause Smart does not go below since Telegram asked to wait. A day starts at midnight
/// UTC; a most of 0 is no limit. <c>RestUntil</c>: Telegram asked for too many waits, so reading and copying stops until then.</summary>
public sealed record TelegramPageDto(TelegramAccountDto? Account, string Storage, int TelegramFiles, long TelegramBytes, int ActiveDownloads, int MaxDownloads,
    TelegramCloudDto? Cloud, int CloudFiles, long CloudBytes, long MaxCloudBytes, string Pace, double PauseSeconds, int Waits,
    double? SafePauseSeconds, int ReadsToday, int MaxReadsPerDay, int CopiesToday, int MaxCopiesPerDay, DateTimeOffset? RestUntil,
    IReadOnlyList<TelegramChannelDto> Channels);

/// <summary>A file of a channel. <c>Error</c> is the last problem with it.</summary>
public sealed record TelegramFileDto(long Id, int MessageId, string FileName, long? SizeBytes, DateTimeOffset PostedAt, string? AppName, string? BundleId,
    string? Version, string State, bool InTelegram, bool InCloudflare, string? Error);

/// <summary>POST /telegram/sign-in (Owner). Telegram then sends a code to the account.</summary>
public sealed record StartTelegramSignInRequest(int ApiId, string ApiHash, string Phone, string Reason)
{
    /// <summary>Never prints the values.</summary>
    public override string ToString() => nameof(StartTelegramSignInRequest);
}

/// <summary>POST /telegram/sign-in/continue (Owner): the code or the password Telegram asked for.</summary>
public sealed record ContinueTelegramSignInRequest(string Value)
{
    /// <summary>Never prints the value.</summary>
    public override string ToString() => nameof(ContinueTelegramSignInRequest);
}

public sealed record TelegramSignInDto(string Next);

/// <summary>DELETE /telegram/account. False: Sideload forgot the sign-in, but Telegram could not be told to end it.</summary>
public sealed record TelegramSignedOutDto(bool EndedAtTelegram);

/// <summary>PUT /telegram/cloud (Owner). The keys belong to a token that can read and write objects of this bucket only.</summary>
public sealed record SaveTelegramCloudRequest(string AccountId, string Bucket, string AccessKeyId, string SecretAccessKey, string PublicBaseUrl, string Reason)
{
    /// <summary>Never prints the keys.</summary>
    public override string ToString() => nameof(SaveTelegramCloudRequest);
}

/// <summary>POST /telegram/resume (Owner): ends the rest.</summary>
public sealed record ResumeTelegramRequest(string Reason);

/// <summary>PUT /telegram/channels/{id}/storage (Owner). Null: the channel follows the setting for all channels.</summary>
public sealed record SetTelegramChannelStorageRequest(string? Storage, string Reason);

/// <summary>GET /telegram/account/phone (Owner): the full number, asked for only when an owner wants to see it.</summary>
public sealed record TelegramPhoneDto(string Phone)
{
    /// <summary>Never prints the number.</summary>
    public override string ToString() => nameof(TelegramPhoneDto);
}

/// <summary>What came of an invitation link. <c>requested</c>: the channel's admins must accept the account first.</summary>
public static class TelegramJoinResults
{
    public const string Joined = "joined";
    public const string AlreadyJoined = "already-joined";
    public const string Requested = "requested";
    public static readonly IReadOnlyList<string> All = [Joined, AlreadyJoined, Requested];
}

/// <summary>GET /telegram/private-channels (Owner): a private channel the account has joined. <c>Url</c> is the address to add it
/// with. <c>Protected</c>: it does not allow saving its files, so none would be copied. <c>SourceId</c>: it is a source already.</summary>
public sealed record TelegramPrivateChannelDto(string Url, string Title, bool Protected, long? SourceId);

/// <summary>POST /telegram/private-channels/join (Owner). The link lets anyone join, so it is neither stored nor logged.</summary>
public sealed record JoinTelegramChannelRequest(string Link, string Reason)
{
    /// <summary>Never prints the link.</summary>
    public override string ToString() => nameof(JoinTelegramChannelRequest);
}

public sealed record TelegramJoinDto(string Result, string Title, TelegramPrivateChannelDto? Channel);
