using IPAHub.Domain;

namespace IPAHub.Infrastructure.Identity;

/// <summary>Users and their roles (tables Users, UserRoles).</summary>
public interface IUserStore
{
    Task<UserRecord?> FindByIdAsync(long id, CancellationToken ct);
    /// <summary>User names compare case-insensitively (column collation).</summary>
    Task<UserRecord?> FindByNameAsync(string userName, CancellationToken ct);
    Task<IReadOnlyList<UserRecord>> ListAsync(CancellationToken ct);
    /// <summary>Returns the new id, or null when the user name is taken. <paramref name="mustChangePassword"/>: the user has
    /// to choose a new password at their first sign-in (an owner chose this one).</summary>
    Task<long?> CreateAsync(string userName, string passwordHash, IReadOnlyCollection<Role> roles, DateTimeOffset now, CancellationToken ct,
        bool mustChangePassword = false);
    Task<bool> AnyOwnerAsync(CancellationToken ct);

    /// <summary>Throttle state of the account from <paramref name="network"/> (<see cref="LoginNetwork"/>);
    /// <see cref="LoginThrottle.None"/> when there is none.</summary>
    Task<LoginThrottle> GetLoginThrottleAsync(long id, string network, CancellationToken ct);

    /// <summary>Counts one failed sign-in from <paramref name="network"/> on both the network and the account-wide
    /// counter, each restarting at 1 when its previous failure is older than <see cref="LockoutPolicy.FailureWindow"/>.
    /// Prunes the account's throttle rows idle for longer than <see cref="LockoutPolicy.KnownNetworkRetention"/>.</summary>
    Task<LoginFailureCounts> RecordLoginFailureAsync(long id, string network, DateTimeOffset now, CancellationToken ct);

    /// <summary>Locks <paramref name="network"/> out of the account until <paramref name="until"/>.</summary>
    Task LockNetworkAsync(long id, string network, DateTimeOffset until, CancellationToken ct);

    /// <summary>Sets the account-wide soft restriction (<see cref="UserRecord.LockedUntil"/>).</summary>
    Task LockAsync(long id, DateTimeOffset until, CancellationToken ct);

    /// <summary>Resets the account-wide counter and restriction and the counter and lock of <paramref name="network"/>
    /// (marking it known), stamps LastLoginAt, and stores <paramref name="newPasswordHash"/> when given (rehash).
    /// Other networks keep their locks.</summary>
    Task RecordSuccessfulLoginAsync(long id, string network, DateTimeOffset now, string? newPasswordHash, CancellationToken ct);

    /// <summary>Atomically records <paramref name="step"/> as used if it is later than the last used step. False on replay.</summary>
    Task<bool> TryConsumeTotpStepAsync(long id, long step, CancellationToken ct);
    Task SetPendingTotpAsync(long id, string protectedSecret, CancellationToken ct);
    /// <summary>Activates MFA with the pending secret, records the step used to confirm it and rotates the security stamp.</summary>
    Task EnableTotpAsync(long id, string protectedSecret, long usedStep, string newSecurityStamp, CancellationToken ct);
    /// <summary>Turns MFA off and clears the active and pending secrets and the last used step, rotating the security
    /// stamp. Used by the user's own disable and by an owner's MFA reset.</summary>
    Task DisableTotpAsync(long id, string newSecurityStamp, CancellationToken ct);

    /// <summary>Replaces the security stamp only while it still equals <paramref name="expectedStamp"/> (sign-out of a
    /// session: every session issued with that stamp ends; a stale session cannot end newer ones). False otherwise.</summary>
    Task<bool> RotateSecurityStampAsync(long id, string expectedStamp, string newSecurityStamp, CancellationToken ct);

    /// <summary>
    /// A user's own password change: stores <paramref name="newPasswordHash"/> only while the stored hash still equals
    /// <paramref name="expectedPasswordHash"/> (so two concurrent changes cannot both win), the stored security stamp still
    /// equals <paramref name="expectedSecurityStamp"/> (the calling session's: a session revoked by a stamp rotation cannot
    /// change the password) and the user is not disabled. Rotates the security stamp to <paramref name="newSecurityStamp"/>
    /// (every other session ends at its next re-validation), clears MustChangePassword and every sign-in counter and lock of
    /// the user. False when any of those changed meanwhile.
    /// </summary>
    Task<bool> ChangeOwnPasswordAsync(long id, string expectedPasswordHash, string expectedSecurityStamp, string newPasswordHash,
        string newSecurityStamp, DateTimeOffset now, CancellationToken ct);

    /// <summary>Applies an owner's change under row locks, enforcing <see cref="UserAdminRules"/>. Password or disable
    /// changes rotate the security stamp (signs the user out everywhere). A password reset also clears every sign-in
    /// lock of the user, per network and account-wide, and stores <see cref="UserChange.MustChangePassword"/>.</summary>
    Task<UserUpdateResult> UpdateAsync(long id, UserChange change, long? actingUserId, DateTimeOffset now, CancellationToken ct);

    /// <summary>Creates the "owner" account, or restores it when it exists without the Owner role, unless some Owner
    /// already exists. Restoring also turns its MFA off (the authenticator or the key ring may be what was lost).
    /// Serialized with a named lock. Returns true when an account was created or restored.</summary>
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
