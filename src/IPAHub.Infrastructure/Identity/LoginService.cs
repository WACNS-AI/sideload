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

/// <summary>
/// Password + optional TOTP verification with per-account exponential lockout (<see cref="LockoutPolicy"/>).
/// Unknown users cost the same hashing work as real ones. Never logs passwords, codes or secrets.
/// </summary>
public sealed class LoginService(IUserStore users, PasswordService passwords, TotpSecretProtector secrets, TimeProvider clock, ILogger<LoginService> log)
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
        if (user.IsLockedAt(now))
        {
            passwords.VerifyDummy(password);
            log.LogWarning("Login refused for locked user {UserId} (locked until {LockedUntil:o})", user.Id, user.LockedUntil);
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
            await RecordFailureAsync(user, now, ct);
            return new LoginResult(LoginStatus.InvalidCredentials, null);
        }

        if (user.MfaEnabled)
        {
            if (string.IsNullOrWhiteSpace(totpCode)) return new LoginResult(LoginStatus.MfaRequired, null);
            if (!await VerifyTotpAsync(user, totpCode, now, ct))
            {
                await RecordFailureAsync(user, now, ct);
                return new LoginResult(LoginStatus.InvalidCode, null);
            }
        }

        var rehash = check == PasswordCheck.OkRehash ? passwords.Hash(password) : null;
        await users.RecordSuccessfulLoginAsync(user.Id, now, rehash, ct);
        if (rehash is not null) log.LogInformation("Upgraded the password hash of user {UserId}", user.Id);
        log.LogInformation("User {UserId} signed in", user.Id);
        return new LoginResult(LoginStatus.Success, user with { FailedLogins = 0, LockedUntil = null, LastLoginAt = now });
    }

    /// <summary>
    /// Re-authentication for sensitive changes by a signed-in user (e.g. turning MFA off): password and, when MFA is
    /// on, a fresh TOTP code. Failures count toward the lockout like a failed login.
    /// </summary>
    public async Task<bool> ReauthenticateAsync(UserRecord user, string? password, string? totpCode, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        if (user.IsLockedAt(now) || user.IsDisabled)
        {
            passwords.VerifyDummy(password);
            return false;
        }

        var ok = passwords.Verify(user.PasswordHash, password ?? "") != PasswordCheck.Failed
                 && (!user.MfaEnabled || await VerifyTotpAsync(user, totpCode, now, ct));
        if (!ok) await RecordFailureAsync(user, now, ct);
        return ok;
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

    private async Task RecordFailureAsync(UserRecord user, DateTimeOffset now, CancellationToken ct)
    {
        var failures = await users.IncrementFailedLoginsAsync(user.Id, ct);
        if (LockoutPolicy.LockoutFor(failures) is { } d)
        {
            await users.LockAsync(user.Id, now + d, ct);
            log.LogWarning("User {UserId} locked for {Minutes} minutes after {Failures} consecutive failed sign-ins", user.Id, d.TotalMinutes, failures);
        }
        else
        {
            log.LogInformation("Failed sign-in for user {UserId} ({Failures} consecutive)", user.Id, failures);
        }
    }
}
