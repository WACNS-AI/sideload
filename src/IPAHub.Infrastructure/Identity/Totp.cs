using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace IPAHub.Infrastructure.Identity;

/// <summary>
/// Time-based one-time passwords (RFC 6238 over RFC 4226 HOTP). IPAHub uses SHA-1, 30-second steps and 6 digits
/// (what authenticator apps support universally) and accepts the adjacent step on either side for clock drift.
/// A code is accepted only for a step later than the last one used, so a captured code cannot be replayed.
/// </summary>
public static class Totp
{
    public const int StepSeconds = 30;
    public const int Digits = 6;
    public const int SecretBytes = 20;
    public const int DriftSteps = 1;

    public static long StepAt(DateTimeOffset time) => Math.DivRem(time.ToUnixTimeSeconds(), StepSeconds) switch
    {
        var (q, r) when r < 0 => q - 1,
        var (q, _) => q,
    };

    public static byte[] NewSecret() => RandomNumberGenerator.GetBytes(SecretBytes);

    /// <summary>The HOTP value for one step (RFC 4226 §5.3 dynamic truncation), zero-padded to <paramref name="digits"/>.</summary>
    public static string Compute(ReadOnlySpan<byte> key, long step, int digits = Digits, HashAlgorithmName? algorithm = null)
    {
        if (digits is < 6 or > 9) throw new ArgumentOutOfRangeException(nameof(digits));
        Span<byte> counter = stackalloc byte[8];
        System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(counter, step);

        var alg = algorithm ?? HashAlgorithmName.SHA1;
        Span<byte> mac = stackalloc byte[64];
        int written;
#pragma warning disable CA5350 // RFC 6238 and every authenticator app use HMAC-SHA1; HMAC is not weakened by SHA-1 collisions.
        if (alg == HashAlgorithmName.SHA1) written = HMACSHA1.HashData(key, counter, mac);
#pragma warning restore CA5350
        else if (alg == HashAlgorithmName.SHA256) written = HMACSHA256.HashData(key, counter, mac);
        else if (alg == HashAlgorithmName.SHA512) written = HMACSHA512.HashData(key, counter, mac);
        else throw new ArgumentOutOfRangeException(nameof(algorithm));

        var offset = mac[written - 1] & 0x0F;
        var binary = ((mac[offset] & 0x7F) << 24) | (mac[offset + 1] << 16) | (mac[offset + 2] << 8) | mac[offset + 3];
        var modulo = (int)Math.Pow(10, digits);
        return (binary % modulo).ToString(CultureInfo.InvariantCulture).PadLeft(digits, '0');
    }

    /// <summary>
    /// Returns the matching step when <paramref name="code"/> is valid at <paramref name="now"/> (±1 step) and later
    /// than <paramref name="lastUsedStep"/>; otherwise null. Comparison is constant-time per candidate.
    /// </summary>
    public static long? Match(ReadOnlySpan<byte> key, string? code, DateTimeOffset now, long? lastUsedStep)
    {
        var normalized = Normalize(code);
        if (normalized is null) return null;
        var current = StepAt(now);
        long? found = null;
        for (var s = current - DriftSteps; s <= current + DriftSteps; s++)
        {
            if (lastUsedStep is { } last && s <= last) continue;
            var expected = Compute(key, s);
            if (CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expected), Encoding.ASCII.GetBytes(normalized)) && found is null)
                found = s;
        }

        return found;
    }

    /// <summary>Strips spaces and dashes; returns null unless exactly six ASCII digits remain.</summary>
    public static string? Normalize(string? code)
    {
        if (string.IsNullOrWhiteSpace(code) || code.Length > 20) return null;
        var sb = new StringBuilder(Digits);
        foreach (var ch in code)
        {
            if (ch is ' ' or '-') continue;
            if (ch is < '0' or > '9') return null;
            sb.Append(ch);
        }

        return sb.Length == Digits ? sb.ToString() : null;
    }

    /// <summary>Key URI for authenticator apps (Google Authenticator "Key Uri Format").</summary>
    public static string OtpAuthUri(string issuer, string accountName, string base32Secret)
    {
        var label = Uri.EscapeDataString(issuer) + ":" + Uri.EscapeDataString(accountName);
        return $"otpauth://totp/{label}?secret={base32Secret}&issuer={Uri.EscapeDataString(issuer)}&algorithm=SHA1&digits={Digits}&period={StepSeconds}";
    }
}

/// <summary>RFC 4648 base32 (upper-case alphabet, no padding on output; decoding ignores case, spaces and padding).</summary>
public static class Base32
{
    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    public static string Encode(ReadOnlySpan<byte> data)
    {
        var sb = new StringBuilder((data.Length * 8 + 4) / 5);
        int buffer = 0, bits = 0;
        foreach (var b in data)
        {
            buffer = (buffer << 8) | b;
            bits += 8;
            while (bits >= 5)
            {
                sb.Append(Alphabet[(buffer >> (bits - 5)) & 31]);
                bits -= 5;
            }
        }

        if (bits > 0) sb.Append(Alphabet[(buffer << (5 - bits)) & 31]);
        return sb.ToString();
    }

    public static bool TryDecode(string? text, out byte[] data)
    {
        data = [];
        if (text is null) return false;
        var output = new List<byte>(text.Length * 5 / 8);
        int buffer = 0, bits = 0;
        foreach (var raw in text)
        {
            if (raw is ' ' or '=' or '-') continue;
            var idx = Alphabet.IndexOf(char.ToUpperInvariant(raw), StringComparison.Ordinal);
            if (idx < 0) return false;
            buffer = (buffer << 5) | idx;
            bits += 5;
            if (bits >= 8)
            {
                output.Add((byte)((buffer >> (bits - 8)) & 0xFF));
                bits -= 8;
            }

            buffer &= (1 << bits) - 1;
        }

        data = [.. output];
        return true;
    }
}
