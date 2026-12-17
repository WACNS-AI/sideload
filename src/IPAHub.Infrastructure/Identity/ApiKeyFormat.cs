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

/// <summary>
/// The API key scope allowlist and what each scope authorizes. Admin scopes are capabilities named exactly like the
/// admin authorization policies (api-contract "Policies"); a key is authorized by its scopes, never by roles, so
/// <c>admin.publish</c> does not grant <c>admin.operate</c> or <c>admin.moderate</c> and vice versa (spec §12:
/// separate permissions for source approval, deployment and publication). Keys never satisfy the owner policy.
/// </summary>
public static class ApiKeyScopes
{
    public const string QuotaHigh = "quota.high";
    public const string AdminRead = "admin.read";
    public const string AdminOperate = "admin.operate";
    public const string AdminModerate = "admin.moderate";
    public const string AdminPublish = "admin.publish";

    public static readonly IReadOnlyList<string> All = [QuotaHigh, AdminRead, AdminOperate, AdminModerate, AdminPublish];

    /// <summary>The scopes that open the admin API. Each one also allows read-only admin access.</summary>
    public static readonly IReadOnlyList<string> Admin = [AdminRead, AdminOperate, AdminModerate, AdminPublish];

    /// <summary>
    /// Role claims an API key carries: none. Roles overlap by design (an Operator may also moderate and publish), so
    /// mapping scopes onto roles would widen a narrow key; authorization uses <see cref="Grants"/> instead.
    /// </summary>
    public static IReadOnlyList<Role> RolesFor(IEnumerable<string> scopes) => [];

    /// <summary>
    /// Whether a key with <paramref name="scopes"/> satisfies the admin policy named <paramref name="policy"/>:
    /// <c>admin.read</c> by any admin scope, <c>admin.operate</c>/<c>admin.moderate</c>/<c>admin.publish</c> only by the
    /// scope of the same name, anything else (including <c>admin.owner</c>) never.
    /// </summary>
    public static bool Grants(IEnumerable<string> scopes, string policy)
    {
        var held = scopes.Where(s => Admin.Contains(s, StringComparer.Ordinal)).ToList();
        return policy switch
        {
            AdminRead => held.Count > 0,
            AdminOperate or AdminModerate or AdminPublish => held.Contains(policy, StringComparer.Ordinal),
            _ => false,
        };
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
