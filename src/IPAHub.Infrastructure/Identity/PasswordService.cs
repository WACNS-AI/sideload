using System.Security.Cryptography;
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
    public const int MinLength = 12;
    public const int MaxLength = 256;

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

    /// <summary>Null when acceptable, otherwise a user-facing reason.</summary>
    public static string? Validate(string? password)
    {
        if (string.IsNullOrEmpty(password) || password.Length < MinLength) return $"Password must be at least {MinLength} characters.";
        if (password.Length > MaxLength) return $"Password must be at most {MaxLength} characters.";
        if (string.IsNullOrWhiteSpace(password)) return "Password must not be blank.";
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
