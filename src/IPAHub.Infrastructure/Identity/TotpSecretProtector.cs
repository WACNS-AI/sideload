using System.Buffers.Text;
using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;

namespace IPAHub.Infrastructure.Identity;

/// <summary>Encrypts TOTP shared secrets at rest with ASP.NET Core Data Protection (keys under {Storage:Root}/keys).</summary>
public sealed class TotpSecretProtector(IDataProtectionProvider provider)
{
    private readonly IDataProtector _protector = provider.CreateProtector("IPAHub.Identity.TotpSecret.v1");

    public string Protect(ReadOnlySpan<byte> secret) => Base64Url.EncodeToString(_protector.Protect(secret.ToArray()));

    /// <summary>Null when the value cannot be decrypted (wrong or lost key ring, tampered value).</summary>
    public byte[]? Unprotect(string? protectedValue)
    {
        if (string.IsNullOrEmpty(protectedValue)) return null;
        try
        {
            return _protector.Unprotect(Base64Url.DecodeFromChars(protectedValue));
        }
        catch (CryptographicException)
        {
            return null;
        }
        catch (FormatException)
        {
            return null;
        }
    }
}
