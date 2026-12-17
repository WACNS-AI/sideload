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
    public IReadOnlyList<Role> Roles { get; init; } = [];

    public bool IsLockedAt(DateTimeOffset now) => LockedUntil is { } until && until > now;
}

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

/// <summary>A key found by hash, with whether its owning user (if any) is disabled.</summary>
public sealed record ApiKeyMatch(ApiKeyRecord Key, bool OwnerDisabled);

/// <summary>Owner-requested change to a user; null fields are left unchanged.</summary>
public sealed record UserChange(IReadOnlyCollection<Role>? Roles, bool? Disabled, string? NewPasswordHash);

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
