using Microsoft.Extensions.Logging;

namespace IPAHub.Infrastructure.Identity;

public enum LoginStatus
{
    Success,
    /// <summary>Unknown user, wrong password, locked or disabled account: deliberately indistinguishable.</summary>
    InvalidCredentials,
    /// <summary>Password correct; the account has MFA and no code was sent. Not counted as a failure.</summary>
    MfaRequired,
    /// <summary>Password correct; the TOTP code was wrong or already used. Counted as a failure.</summary>
    InvalidCode,
}

public sealed record LoginResult(LoginStatus Status, UserRecord? User);

/// <summary>Outcome of <see cref="LoginService.VerifyForPasswordChangeAsync"/>.</summary>
public enum PasswordChangeCheck
{
    Ok,
    /// <summary>Wrong current password, locked client network or disabled account.</summary>
    InvalidPassword,
    /// <summary>MFA is on and the code is missing, wrong or already used.</summary>
    InvalidCode,
    /// <summary>The current password (and, while the account is restricted, the code) checked out, but the new password
    /// breaks <see cref="PasswordService.Validate"/>. Unless restricted, no code was used up.</summary>
    WeakPassword,
}

/// <summary>
/// Password + optional TOTP verification with login throttling per (account, client network) and an account-wide soft
/// limit (<see cref="LockoutPolicy"/> explains the design and why it resists lockout denial of service).
/// Unknown users cost the same hashing work as real ones. Never logs passwords, codes, secrets or client addresses.
/// </summary>
public sealed class LoginService(
    IUserStore users,
    PasswordService passwords,
    TotpSecretProtector secrets,
    ILoginClientAddress client,
    TimeProvider clock,
    ILogger<LoginService> log)
{
    public async Task<LoginResult> LoginAsync(string userName, string password, string? totpCode, CancellationToken ct)
    {
        var name = userName.Trim();
        var user = name.Length is > 0 and <= 100 ? await users.FindByNameAsync(name, ct) : null;
        if (user is null)
        {
            passwords.VerifyDummy(password);
            return new LoginResult(LoginStatus.InvalidCredentials, null);
        }

        var now = clock.GetUtcNow();
        var network = LoginNetwork.Of(client.RemoteAddress);
        var throttle = await users.GetLoginThrottleAsync(user.Id, network, ct);
        if (throttle.IsLockedAt(now))
        {
            passwords.VerifyDummy(password);
            log.LogWarning("Login refused for user {UserId}: the client network is locked until {LockedUntil:o}", user.Id, throttle.LockedUntil);
            return new LoginResult(LoginStatus.InvalidCredentials, null);
        }

        // Account-wide soft limit: a network that already failed recently and is not known only gets through with a
        // correct password plus a valid TOTP code. Known networks and networks without recent failures are evaluated.
        var restricted = user.IsLockedAt(now) && !throttle.IsKnownAt(now) && throttle.HasRecentFailureAt(now);
        if (restricted && (!user.MfaEnabled || string.IsNullOrWhiteSpace(totpCode)))
        {
            passwords.VerifyDummy(password);
            log.LogWarning("Login refused for user {UserId}: sign-in from networks with recent failures needs MFA until {LockedUntil:o}",
                user.Id, user.LockedUntil);
            return new LoginResult(LoginStatus.InvalidCredentials, null);
        }

        var check = passwords.Verify(user.PasswordHash, password);
        if (user.IsDisabled)
        {
            log.LogWarning("Login refused for disabled user {UserId}", user.Id);
            return new LoginResult(LoginStatus.InvalidCredentials, null);
        }

        if (check == PasswordCheck.Failed)
        {
            await RecordFailureAsync(user, network, now, ct);
            return new LoginResult(LoginStatus.InvalidCredentials, null);
        }

        if (user.MfaEnabled)
        {
            if (string.IsNullOrWhiteSpace(totpCode)) return new LoginResult(LoginStatus.MfaRequired, null);
            if (!await VerifyTotpAsync(user, totpCode, now, ct))
            {
                await RecordFailureAsync(user, network, now, ct);
                // While restricted, do not tell a guesser from a fresh network that the password was right.
                return new LoginResult(restricted ? LoginStatus.InvalidCredentials : LoginStatus.InvalidCode, null);
            }
        }

        var rehash = check == PasswordCheck.OkRehash ? passwords.Hash(password) : null;
        await users.RecordSuccessfulLoginAsync(user.Id, network, now, rehash, ct);
        if (rehash is not null) log.LogInformation("Upgraded the password hash of user {UserId}", user.Id);
        log.LogInformation("User {UserId} signed in", user.Id);
        return new LoginResult(LoginStatus.Success, user with { FailedLogins = 0, LockedUntil = null, LastLoginAt = now });
    }

    /// <summary>
    /// Re-authentication for sensitive changes by a signed-in user (e.g. turning MFA off): password and, when MFA is
    /// on, a fresh TOTP code. Refused while the client network is locked; the account-wide soft limit does not apply
    /// (the caller already holds a valid session). Failures count toward the lockout like a failed login.
    /// </summary>
    public async Task<bool> ReauthenticateAsync(UserRecord user, string? password, string? totpCode, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var network = LoginNetwork.Of(client.RemoteAddress);
        var throttle = await users.GetLoginThrottleAsync(user.Id, network, ct);
        if (throttle.IsLockedAt(now) || user.IsDisabled)
        {
            passwords.VerifyDummy(password);
            return false;
        }

        var ok = passwords.Verify(user.PasswordHash, password ?? "") != PasswordCheck.Failed
                 && (!user.MfaEnabled || await VerifyTotpAsync(user, totpCode, now, ct));
        if (!ok) await RecordFailureAsync(user, network, now, ct);
        return ok;
    }

    /// <summary>
    /// Re-authentication for a self-service password change (POST /auth/password), with the same verifier, throttling,
    /// account-wide soft limit and TOTP replay protection as sign-in, but distinguishable outcomes for the user who already
    /// holds a session. A locked client network, a disabled account or a wrong password is
    /// <see cref="PasswordChangeCheck.InvalidPassword"/>; a wrong password counts as a failed sign-in, so this route cannot
    /// be used to guess passwords. While the account is restricted (<see cref="LockoutPolicy"/>), a network that is not
    /// known and already failed recently is refused without the password being evaluated unless MFA is on and a code was
    /// sent, exactly as at sign-in, so a stolen session cookie gives no more guesses than the sign-in form.
    /// <paramref name="newPassword"/> is checked against <see cref="PasswordService.Validate"/> after the current password
    /// (a wrong current password always counts) but before the TOTP code, so a refused new password does not use up a
    /// code (<see cref="PasswordChangeCheck.WeakPassword"/>). While restricted the code is checked first instead, so a
    /// policy answer cannot confirm the password to a network without the second factor. With MFA on, a missing code is
    /// <see cref="PasswordChangeCheck.InvalidCode"/> without counting (as <see cref="LoginStatus.MfaRequired"/> is not
    /// counted at sign-in); a wrong or replayed code counts (and while restricted gets the wrong-password answer).
    /// </summary>
    public async Task<PasswordChangeCheck> VerifyForPasswordChangeAsync(UserRecord user, string currentPassword, string? newPassword, string? totpCode,
        CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var network = LoginNetwork.Of(client.RemoteAddress);
        var throttle = await users.GetLoginThrottleAsync(user.Id, network, ct);
        if (throttle.IsLockedAt(now))
        {
            passwords.VerifyDummy(currentPassword);
            log.LogWarning("Password change refused for user {UserId}: the client network is locked until {LockedUntil:o}", user.Id, throttle.LockedUntil);
            return PasswordChangeCheck.InvalidPassword;
        }

        // The account-wide soft limit, as in LoginAsync.
        var restricted = user.IsLockedAt(now) && !throttle.IsKnownAt(now) && throttle.HasRecentFailureAt(now);
        if (restricted && (!user.MfaEnabled || string.IsNullOrWhiteSpace(totpCode)))
        {
            passwords.VerifyDummy(currentPassword);
            log.LogWarning("Password change refused for user {UserId}: networks with recent failures need MFA until {LockedUntil:o}",
                user.Id, user.LockedUntil);
            return PasswordChangeCheck.InvalidPassword;
        }

        var check = passwords.Verify(user.PasswordHash, currentPassword);
        if (user.IsDisabled) return PasswordChangeCheck.InvalidPassword;
        if (check == PasswordCheck.Failed)
        {
            await RecordFailureAsync(user, network, now, ct);
            return PasswordChangeCheck.InvalidPassword;
        }

        var weak = PasswordService.Validate(newPassword, user.UserName, currentPassword) is not null;
        if (weak && !restricted) return PasswordChangeCheck.WeakPassword;

        if (user.MfaEnabled)
        {
            if (string.IsNullOrWhiteSpace(totpCode)) return PasswordChangeCheck.InvalidCode;
            if (!await VerifyTotpAsync(user, totpCode, now, ct))
            {
                await RecordFailureAsync(user, network, now, ct);
                // While restricted, do not tell a guesser from a failed network that the password was right.
                return restricted ? PasswordChangeCheck.InvalidPassword : PasswordChangeCheck.InvalidCode;
            }
        }

        return weak ? PasswordChangeCheck.WeakPassword : PasswordChangeCheck.Ok;
    }

    private async Task<bool> VerifyTotpAsync(UserRecord user, string? code, DateTimeOffset now, CancellationToken ct)
    {
        var key = secrets.Unprotect(user.TotpSecret);
        if (key is null)
        {
            log.LogError("The TOTP secret of user {UserId} cannot be decrypted (Data Protection key ring changed?)", user.Id);
            return false;
        }

        var step = Totp.Match(key, code, now, user.TotpLastStep);
        return step is { } s && await users.TryConsumeTotpStepAsync(user.Id, s, ct);
    }

    private async Task RecordFailureAsync(UserRecord user, string network, DateTimeOffset now, CancellationToken ct)
    {
        var counts = await users.RecordLoginFailureAsync(user.Id, network, now, ct);
        if (LockoutPolicy.LockoutFor(counts.Network) is { } d)
        {
            await users.LockNetworkAsync(user.Id, network, now + d, ct);
            log.LogWarning("User {UserId}: client network locked for {Minutes} minutes after {Failures} consecutive failed sign-ins from it",
                user.Id, d.TotalMinutes, counts.Network);
        }
        else
        {
            log.LogInformation("Failed sign-in for user {UserId} ({Failures} consecutive from this network, {AccountFailures} in all)",
                user.Id, counts.Network, counts.Account);
        }

        if (LockoutPolicy.AccountRestrictionFor(counts.Account) is { } r)
        {
            await users.LockAsync(user.Id, now + r, ct);
            log.LogWarning("User {UserId}: {Failures} failed sign-ins across networks; networks with recent failures need MFA until {Until:o}",
                user.Id, counts.Account, now + r);
        }
    }
}
