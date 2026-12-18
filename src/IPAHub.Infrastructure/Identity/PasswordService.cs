using System.Security.Cryptography;
using IPAHub.Contracts.Admin;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

namespace IPAHub.Infrastructure.Identity;

/// <summary>
/// Password hashing with ASP.NET Core Identity's PBKDF2 hasher (v3 format: HMAC-SHA512, salted). Hashes made with
/// fewer iterations or an older format verify as "rehash needed" so they are upgraded on the next successful login.
/// Unknown users are verified against a dummy hash so their response time matches a real user's.
/// </summary>
public sealed class PasswordService
{
    /// <summary>OWASP 2023 guidance for PBKDF2-HMAC-SHA512.</summary>
    public const int DefaultIterations = 210_000;
    public const int MinLength = PasswordRules.MinLength;
    public const int MaxLength = PasswordRules.MaxLength;

    private static readonly Subject Nobody = new();
    private readonly PasswordHasher<Subject> _hasher;
    private readonly string _dummyHash;

    public PasswordService() : this(DefaultIterations)
    {
    }

    public PasswordService(int iterations)
    {
        _hasher = new PasswordHasher<Subject>(Options.Create(new PasswordHasherOptions
        {
            CompatibilityMode = PasswordHasherCompatibilityMode.IdentityV3,
            IterationCount = iterations,
        }));
        _dummyHash = _hasher.HashPassword(Nobody, Convert.ToBase64String(RandomNumberGenerator.GetBytes(24)));
    }

    public string Hash(string password)
    {
        ArgumentException.ThrowIfNullOrEmpty(password);
        return _hasher.HashPassword(Nobody, password);
    }

    public PasswordCheck Verify(string storedHash, string password)
    {
        if (string.IsNullOrEmpty(password) || password.Length > MaxLength || string.IsNullOrEmpty(storedHash))
        {
            VerifyDummy(password);
            return PasswordCheck.Failed;
        }

        try
        {
            return _hasher.VerifyHashedPassword(Nobody, storedHash, password) switch
            {
                PasswordVerificationResult.Success => PasswordCheck.Ok,
                PasswordVerificationResult.SuccessRehashNeeded => PasswordCheck.OkRehash,
                _ => PasswordCheck.Failed,
            };
        }
        catch (FormatException)
        {
            return PasswordCheck.Failed;
        }
    }

    /// <summary>Spends the same work as a real verification and always fails (unknown user, locked account).</summary>
    public void VerifyDummy(string? password) =>
        _hasher.VerifyHashedPassword(Nobody, _dummyHash, string.IsNullOrEmpty(password) || password.Length > MaxLength ? "x" : password);

    /// <summary>
    /// The one password policy (<see cref="PasswordRules"/>) for user creation, owner resets and self-service changes.
    /// Null when acceptable, otherwise a user-facing reason. <paramref name="userName"/> (when known) may not be the
    /// password, case-insensitively; <paramref name="currentPassword"/> is passed only by a self-service change, where the
    /// user typed it, and the new password may not repeat it. An owner reset cannot compare with the current password
    /// (only its hash is stored), but the user then has to choose a new one anyway.
    /// </summary>
    public static string? Validate(string? password, string? userName = null, string? currentPassword = null)
    {
        if (string.IsNullOrEmpty(password) || password.Length < MinLength) return $"Password must be at least {MinLength} characters.";
        if (password.Length > MaxLength) return $"Password must be at most {MaxLength} characters.";
        if (string.IsNullOrWhiteSpace(password)) return "Password must not be blank.";
        if (!string.IsNullOrEmpty(userName) && string.Equals(password.Trim(), userName.Trim(), StringComparison.OrdinalIgnoreCase))
            return "Password must not be the user name.";
        if (currentPassword is not null && string.Equals(password, currentPassword, StringComparison.Ordinal))
            return "The new password must be different from the current password.";
        return null;
    }

    /// <summary>The hasher's TUser is unused by the v3 algorithm.</summary>
    private sealed class Subject;
}

public enum PasswordCheck
{
    Failed,
    Ok,
    /// <summary>Correct, but stored with old parameters: store a fresh hash.</summary>
    OkRehash,
}
