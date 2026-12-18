using IPAHub.Domain;

namespace IPAHub.Infrastructure.Identity;

/// <summary>An admin account (table Users + UserRoles). <see cref="TotpSecret"/> is Data Protection ciphertext.</summary>
public sealed record UserRecord
{
    public long Id { get; init; }
    public required string UserName { get; init; }
    public required string PasswordHash { get; init; }
    public required string SecurityStamp { get; init; }
    public bool IsDisabled { get; init; }
    public int FailedLogins { get; init; }
    public DateTimeOffset? LockedUntil { get; init; }
    public DateTimeOffset? LastLoginAt { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public bool MfaEnabled { get; init; }
    public string? TotpSecret { get; init; }
    public string? TotpPendingSecret { get; init; }
    public long? TotpLastStep { get; init; }
    /// <summary>The user has to choose a new password before using the admin API (set by an owner's create or reset).</summary>
    public bool MustChangePassword { get; init; }
    public IReadOnlyList<Role> Roles { get; init; } = [];

    /// <summary>True while the account-wide soft limit of <see cref="LockoutPolicy"/> restricts sign-in to known
    /// networks and MFA. Per-network locks are in <see cref="LoginThrottle"/>.</summary>
    public bool IsLockedAt(DateTimeOffset now) => LockedUntil is { } until && until > now;
}

/// <summary>Sign-in throttling state of one account from one client network (table LoginThrottles).</summary>
public sealed record LoginThrottle(int FailedLogins, DateTimeOffset? LockedUntil, DateTimeOffset? LastFailureAt, DateTimeOffset? LastSuccessAt)
{
    public static readonly LoginThrottle None = new(0, null, null, null);

    public bool IsLockedAt(DateTimeOffset now) => LockedUntil is { } until && until > now;

    /// <summary>The account signed in successfully from this network recently enough to bypass the account-wide soft limit.</summary>
    public bool IsKnownAt(DateTimeOffset now) => LastSuccessAt is { } at && at > now - LockoutPolicy.KnownNetworkRetention;

    /// <summary>A failure from this network still counts toward its consecutive-failure counter (within
    /// <see cref="LockoutPolicy.FailureWindow"/>).</summary>
    public bool HasRecentFailureAt(DateTimeOffset now) => LastFailureAt is { } at && at >= now - LockoutPolicy.FailureWindow;
}

/// <summary>Consecutive failures after recording one: from the client network, and across all networks.</summary>
public sealed record LoginFailureCounts(int Network, int Account);

/// <summary>An API key row. Only the SHA-256 of the full key is stored; the secret is shown once at creation.</summary>
public sealed record ApiKeyRecord(
    long Id,
    string Name,
    string Prefix,
    IReadOnlyList<string> Scopes,
    long? OwnerUserId,
    DateTimeOffset? ExpiresAt,
    DateTimeOffset? RevokedAt,
    DateTimeOffset? LastUsedAt,
    DateTimeOffset CreatedAt)
{
    public bool IsActiveAt(DateTimeOffset now) => RevokedAt is null && (ExpiresAt is null || ExpiresAt > now);
}

/// <summary>A key found by hash. <paramref name="CreatorDisabledOrDemoted"/> is true when the user who created the key can
/// no longer vouch for it: the user is disabled, deleted or no longer holds the Owner role (keys are created by owners
/// only). Keys without a creating user are not affected.</summary>
public sealed record ApiKeyMatch(ApiKeyRecord Key, bool CreatorDisabledOrDemoted);

/// <summary>Owner-requested change to a user; null fields are left unchanged. With a <see cref="NewPasswordHash"/>,
/// <see cref="MustChangePassword"/> is stored too: true when an owner resets another user's password, false for their own.</summary>
public sealed record UserChange(IReadOnlyCollection<Role>? Roles, bool? Disabled, string? NewPasswordHash, bool MustChangePassword = false);

public enum UserUpdateStatus
{
    Updated,
    NotFound,
    /// <summary>The change would leave no enabled Owner.</summary>
    LastOwner,
    /// <summary>An owner tried to disable their own account.</summary>
    SelfDisable,
}

public sealed record UserUpdateResult(UserUpdateStatus Status, UserRecord? Before, UserRecord? After);
