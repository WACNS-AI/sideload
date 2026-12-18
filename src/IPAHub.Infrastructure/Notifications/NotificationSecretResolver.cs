using IPAHub.Infrastructure.Operations;
using Microsoft.Extensions.Configuration;

namespace IPAHub.Infrastructure.Notifications;

/// <summary>Where a channel's secret came from.</summary>
public enum SecretSource
{
    None,
    /// <summary>Decrypted from NotificationChannels.SecretCiphertext.</summary>
    Stored,
    /// <summary>Read from the configuration key named by the legacy SecretRef.</summary>
    Configuration,
}

/// <summary>
/// A resolved channel secret. <see cref="Value"/> is the plaintext and must never be logged; <see cref="Error"/> is a
/// short category (<see cref="NotificationSecretErrors"/>) when there is no usable secret. <see cref="StoredUnreadable"/>
/// is true when a stored secret exists but could not be decrypted (whether or not the fallback worked).
/// </summary>
public sealed record ResolvedSecret(string? Value, string? Error, SecretSource Source, bool StoredUnreadable)
{
    /// <summary>Never prints the secret.</summary>
    public override string ToString() =>
        $"ResolvedSecret {{ Value = {(Value is null ? "<none>" : "<redacted>")}, Error = {Error}, Source = {Source}, StoredUnreadable = {StoredUnreadable} }}";
}

/// <summary>Delivery error categories about the secret. Short, stable, never the value.</summary>
public static class NotificationSecretErrors
{
    /// <summary>A secret is stored but this key ring cannot decrypt it (lost or replaced key ring): enter it again.</summary>
    public const string Undecryptable = "secret_undecryptable";
    /// <summary>No stored secret and no configured value.</summary>
    public const string Missing = "secret_missing";
    /// <summary>The legacy SecretRef names a configuration key outside <see cref="NotificationOptions.SecretRefPrefix"/>.</summary>
    public const string RefNotAllowed = "secret_ref_not_allowed";
}

/// <summary>
/// Finds the secret a channel delivers with: the encrypted secret stored in the database first, then the legacy
/// configuration key named by SecretRef (which must lie under <see cref="NotificationOptions.SecretRefPrefix"/>, so a
/// channel can never be pointed at unrelated secrets such as the database connection string).
/// </summary>
public sealed class NotificationSecretResolver(NotificationChannelSecretProtector? protector, IConfiguration config, NotificationOptions options)
{
    public ResolvedSecret Resolve(byte[]? ciphertext, string? secretRef)
    {
        var stored = ciphertext is { Length: > 0 };
        if (stored)
        {
            var value = protector?.Unprotect(ciphertext);
            if (!string.IsNullOrEmpty(value)) return new ResolvedSecret(value, null, SecretSource.Stored, false);
        }

        if (string.IsNullOrWhiteSpace(secretRef))
            return new ResolvedSecret(null, stored ? NotificationSecretErrors.Undecryptable : NotificationSecretErrors.Missing, SecretSource.None, stored);

        var fromConfig = FromConfiguration(secretRef, out var error);
        if (fromConfig is not null) return new ResolvedSecret(fromConfig, null, SecretSource.Configuration, stored);
        // An unreadable stored secret is the more useful message: re-entering it fixes delivery.
        return new ResolvedSecret(null, stored ? NotificationSecretErrors.Undecryptable : error, SecretSource.None, stored);
    }

    /// <summary>The configured value named by <paramref name="secretRef"/>, or null with an error category.</summary>
    public string? FromConfiguration(string? secretRef, out string? error)
    {
        var prefix = options.SecretRefPrefix;
        if (string.IsNullOrWhiteSpace(secretRef) || !string.IsNullOrEmpty(prefix) && !secretRef.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            error = NotificationSecretErrors.RefNotAllowed;
            return null;
        }

        var value = config[secretRef]?.Trim();
        if (string.IsNullOrEmpty(value))
        {
            error = NotificationSecretErrors.Missing;
            return null;
        }

        error = null;
        return value;
    }
}
