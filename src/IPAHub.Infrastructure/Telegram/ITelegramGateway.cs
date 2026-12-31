namespace IPAHub.Infrastructure.Telegram;

/// <param name="ProtectedContent">The owner of the channel does not allow saving its files, so they are left alone.</param>
public sealed record TelegramChannelInfo(long Id, string Name, string Title, string? About, bool ProtectedContent, object Handle);

/// <summary>A private channel the account is a member of.</summary>
public sealed record TelegramJoinedChannel(long Id, string Title, bool ProtectedContent);

/// <param name="Channel">Null when the channel's admins must accept the account first.</param>
public sealed record TelegramJoin(TelegramJoinedChannel? Channel, string Title, bool WasMember);

public sealed record TelegramUpload(long FileId, string FileName, long Size, object Handle);

public sealed record TelegramPost(int Id, DateTimeOffset At, string? Text, bool ProtectedContent, TelegramUpload? File, IReadOnlyList<string> Links);

/// <summary>A failure Telegram explained. <see cref="RetryAfter"/>: it asked to be left alone for that long.
/// <see cref="SignedOut"/>: the stored sign-in is no longer valid.</summary>
public sealed class TelegramException(string code, string message, bool permanent = false, TimeSpan? retryAfter = null, bool signedOut = false)
    : Exception(message)
{
    public string Code { get; } = code;
    public bool Permanent { get; } = permanent;
    public TimeSpan? RetryAfter { get; } = retryAfter;
    public bool SignedOut { get; } = signedOut;
    /// <summary>It concerns the account or the connection, not one channel or file: nobody should try again before a pause.</summary>
    public bool ConcernsAccount => SignedOut || RetryAfter is not null || Code == "telegram_unreachable";
}

/// <summary>The only way to Telegram's client API. It reads public channels without joining them, joins a private one only
/// when an owner gives its invitation link, and writes only to the private storage channel it created.</summary>
public interface ITelegramGateway
{
    ITelegramSignIn BeginSignIn(int apiId, string apiHash);
    Task<ITelegramReader> OpenAsync(TelegramAccount account, CancellationToken ct);
    /// <summary>Ends the session at Telegram, so the stored sign-in is worthless from then on.</summary>
    Task SignOutAsync(TelegramAccount account, CancellationToken ct);
}

public interface ITelegramSignIn : IAsyncDisposable
{
    /// <summary>First the phone number, then what was asked for. Returns the next thing Telegram asks for
    /// (<c>verification_code</c>, <c>password</c>, …) or null when signed in.</summary>
    Task<string?> SendAsync(string value, CancellationToken ct);
    /// <summary>Valid once signed in.</summary>
    TelegramAccount Account { get; }
}

public interface ITelegramReader : IAsyncDisposable
{
    Task<TelegramChannelInfo> ResolveAsync(string name, CancellationToken ct);
    /// <summary>A channel the account is a member of. Fails with <see cref="TelegramSyncService.NotJoined"/> when it is not.</summary>
    Task<TelegramChannelInfo> ResolveJoinedAsync(long id, CancellationToken ct);
    /// <summary>The private channels the account has joined, without storage channels.</summary>
    Task<IReadOnlyList<TelegramJoinedChannel>> PrivateChannelsAsync(CancellationToken ct);
    /// <summary>Joins the private channel an invitation is for. Refuses groups, public channels and paid invitations without joining.</summary>
    Task<TelegramJoin> JoinAsync(string inviteKey, CancellationToken ct);
    /// <summary>Up to 100 posts, newest first: older than <paramref name="before"/> (0: from the newest) and newer than <paramref name="after"/>.</summary>
    Task<IReadOnlyList<TelegramPost>> HistoryAsync(TelegramChannelInfo channel, int before, int after, CancellationToken ct);
    /// <summary>Those of the posts (at most 100) that still exist.</summary>
    Task<IReadOnlyList<TelegramPost>> PostsAsync(TelegramChannelInfo channel, IReadOnlyCollection<int> ids, CancellationToken ct);
    /// <summary>Part of a file; fewer bytes only at its end. <paramref name="offset"/> is a multiple of <paramref name="length"/>, which is 256 or 512 KB.</summary>
    Task<byte[]> ReadAsync(TelegramChannelInfo channel, TelegramPost post, long offset, int length, CancellationToken ct);
    /// <summary>Creates a private channel that only this account can see.</summary>
    Task<TelegramStorage> CreateStorageAsync(CancellationToken ct);
    Task<bool> StorageExistsAsync(TelegramStorage storage, CancellationToken ct);
    TelegramChannelInfo StorageChannel(TelegramStorage storage);
    /// <summary>Copies the post's file into the storage channel, inside Telegram, without naming where it came from. Returns the new post's ID.</summary>
    Task<int> CopyAsync(TelegramChannelInfo from, TelegramPost post, TelegramStorage storage, CancellationToken ct);
    /// <summary>Deleting a post that is gone succeeds.</summary>
    Task DeleteAsync(TelegramStorage storage, int postId, CancellationToken ct);
    /// <summary>The session after use; Telegram may have changed it.</summary>
    byte[] Session { get; }
    /// <summary>How often Telegram asked for a short wait that was kept without an error.</summary>
    int Waits { get; }
    /// <summary>The account's phone number as Telegram knows it: digits with the country code.</summary>
    string? Phone { get; }
}
