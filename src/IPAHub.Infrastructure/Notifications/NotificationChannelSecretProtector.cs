using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.DataProtection;

namespace IPAHub.Infrastructure.Notifications;

/// <summary>
/// Encrypts notification channel secrets (Telegram bot token, Discord webhook URL) at rest with ASP.NET Core Data
/// Protection: the same key ring as the auth cookie and TOTP secrets ({Storage:Root}/keys), under its own purpose, so a
/// ciphertext of one kind never opens as the other. Decryption needs only the local key ring, never MySQL.
/// </summary>
public sealed class NotificationChannelSecretProtector(IDataProtectionProvider provider)
{
    public const string Purpose = "Sideload.NotificationChannelSecret.v1";

    private readonly IDataProtector _protector = provider.CreateProtector(Purpose);

    public byte[] Protect(string secret)
    {
        ArgumentException.ThrowIfNullOrEmpty(secret);
        var plain = Encoding.UTF8.GetBytes(secret);
        try
        {
            return _protector.Protect(plain);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    /// <summary>The secret, or null when there is none or it cannot be decrypted (lost or different key ring, revoked key,
    /// tampered bytes).</summary>
    public string? Unprotect(byte[]? ciphertext)
    {
        if (ciphertext is not { Length: > 0 }) return null;
        byte[]? plain = null;
        try
        {
            plain = _protector.Unprotect(ciphertext);
            return Encoding.UTF8.GetString(plain);
        }
        catch (CryptographicException)
        {
            return null;
        }
        catch (FormatException)
        {
            return null;
        }
        finally
        {
            if (plain is not null) CryptographicOperations.ZeroMemory(plain);
        }
    }
}
