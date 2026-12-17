using IPAHub.Domain;

namespace IPAHub.Infrastructure.Identity;

/// <summary>Users and their roles (tables Users, UserRoles).</summary>
public interface IUserStore
{
    Task<UserRecord?> FindByIdAsync(long id, CancellationToken ct);
    /// <summary>User names compare case-insensitively (column collation).</summary>
    Task<UserRecord?> FindByNameAsync(string userName, CancellationToken ct);
    Task<IReadOnlyList<UserRecord>> ListAsync(CancellationToken ct);
    /// <summary>Returns the new id, or null when the user name is taken.</summary>
    Task<long?> CreateAsync(string userName, string passwordHash, IReadOnlyCollection<Role> roles, DateTimeOffset now, CancellationToken ct);
    Task<bool> AnyOwnerAsync(CancellationToken ct);

    /// <summary>Adds one to the consecutive-failure counter and returns the new count.</summary>
    Task<int> IncrementFailedLoginsAsync(long id, CancellationToken ct);
    Task LockAsync(long id, DateTimeOffset until, CancellationToken ct);
    /// <summary>Resets failures and lock, stamps LastLoginAt, and stores <paramref name="newPasswordHash"/> when given (rehash).</summary>
    Task RecordSuccessfulLoginAsync(long id, DateTimeOffset now, string? newPasswordHash, CancellationToken ct);

    /// <summary>Atomically records <paramref name="step"/> as used if it is later than the last used step. False on replay.</summary>
    Task<bool> TryConsumeTotpStepAsync(long id, long step, CancellationToken ct);
    Task SetPendingTotpAsync(long id, string protectedSecret, CancellationToken ct);
    /// <summary>Activates MFA with the pending secret, records the step used to confirm it and rotates the security stamp.</summary>
    Task EnableTotpAsync(long id, string protectedSecret, long usedStep, string newSecurityStamp, CancellationToken ct);
    Task DisableTotpAsync(long id, string newSecurityStamp, CancellationToken ct);

    /// <summary>Applies an owner's change under row locks, enforcing <see cref="UserAdminRules"/>. Password or disable
    /// changes rotate the security stamp (signs the user out everywhere).</summary>
    Task<UserUpdateResult> UpdateAsync(long id, UserChange change, long? actingUserId, DateTimeOffset now, CancellationToken ct);

    /// <summary>Creates the "owner" account, or restores it when it exists without the Owner role, unless some Owner
    /// already exists. Serialized with a named lock. Returns true when an account was created or restored.</summary>
    Task<bool> BootstrapOwnerAsync(string userName, string passwordHash, DateTimeOffset now, CancellationToken ct);
}

/// <summary>API keys (table ApiKeys).</summary>
public interface IApiKeyStore
{
    Task<long> CreateAsync(string name, string prefix, string keyHash, IReadOnlyList<string> scopes, long? ownerUserId, DateTimeOffset? expiresAt,
        DateTimeOffset now, CancellationToken ct);
    Task<IReadOnlyList<ApiKeyRecord>> ListAsync(CancellationToken ct);
    Task<ApiKeyRecord?> GetAsync(long id, CancellationToken ct);
    Task<ApiKeyMatch?> FindByHashAsync(string keyHash, CancellationToken ct);
    /// <summary>True when the key was active and is now revoked.</summary>
    Task<bool> RevokeAsync(long id, DateTimeOffset now, CancellationToken ct);
    /// <summary>Stamps LastUsedAt unless it was stamped within <paramref name="minInterval"/>.</summary>
    Task TouchAsync(long id, DateTimeOffset now, TimeSpan minInterval, CancellationToken ct);
}
