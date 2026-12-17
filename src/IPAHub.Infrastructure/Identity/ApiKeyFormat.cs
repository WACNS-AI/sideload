using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using IPAHub.Domain;

namespace IPAHub.Infrastructure.Identity;

/// <summary>
/// API keys (spec §12): <c>ihk_</c> + 8-character lookup prefix + <c>_</c> + 32 random bytes in base64url.
/// Only the SHA-256 (hex) of the whole key is stored; the prefix is kept in clear so owners can tell keys apart.
/// </summary>
public static partial class ApiKeyFormat
{
    public const string Marker = "ihk_";
    private const string PrefixAlphabet = "abcdefghijklmnopqrstuvwxyz0123456789";

    [GeneratedRegex("^ihk_([a-z0-9]{8})_([A-Za-z0-9_-]{43})$", RegexOptions.CultureInvariant)]
    private static partial Regex Shape();

    public sealed record GeneratedKey(string Secret, string Prefix, string Hash);

    public static GeneratedKey Generate()
    {
        var prefix = RandomNumberGenerator.GetString(PrefixAlphabet, 8);
        var secret = Marker + prefix + "_" + Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        return new GeneratedKey(secret, prefix, Hash(secret));
    }

    public static bool TryParse(string? value, out string prefix)
    {
        prefix = "";
        if (value is null || value.Length > 100) return false;
        var m = Shape().Match(value);
        if (!m.Success) return false;
        prefix = m.Groups[1].Value;
        return true;
    }

    public static string Hash(string key) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
}

/// <summary>The API key scope allowlist and how scopes map to role claims.</summary>
public static class ApiKeyScopes
{
    public const string QuotaHigh = "quota.high";
    public const string AdminRead = "admin.read";
    public const string AdminOperate = "admin.operate";
    public const string AdminModerate = "admin.moderate";
    public const string AdminPublish = "admin.publish";

    public static readonly IReadOnlyList<string> All = [QuotaHigh, AdminRead, AdminOperate, AdminModerate, AdminPublish];

    /// <summary>Role claims an API key with these scopes carries. Keys never carry Owner.</summary>
    public static IReadOnlyList<Role> RolesFor(IEnumerable<string> scopes)
    {
        var roles = new List<Role>();
        foreach (var s in scopes)
        {
            Role? r = s switch
            {
                AdminRead => Role.Auditor,
                AdminOperate => Role.Operator,
                AdminModerate => Role.Moderator,
                AdminPublish => Role.Operator,
                _ => null,
            };
            if (r is { } role && !roles.Contains(role)) roles.Add(role);
        }

        return roles;
    }

    /// <summary>Validates against the allowlist (exact, lower-case names), de-duplicates and orders as <see cref="All"/>.</summary>
    public static bool TryNormalize(IEnumerable<string>? scopes, out IReadOnlyList<string> normalized, out string? invalid)
    {
        normalized = [];
        invalid = null;
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in scopes ?? [])
        {
            var s = raw?.Trim() ?? "";
            if (!All.Contains(s, StringComparer.Ordinal))
            {
                invalid = s;
                return false;
            }

            set.Add(s);
        }

        if (set.Count == 0) return false;
        normalized = All.Where(set.Contains).ToList();
        return true;
    }

    public static string Join(IEnumerable<string> scopes) => string.Join(' ', scopes);

    public static IReadOnlyList<string> Split(string? stored) =>
        (stored ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(s => All.Contains(s, StringComparer.Ordinal)).ToList();
}
