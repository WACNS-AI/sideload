using System.Text.RegularExpressions;
using IPAHub.Contracts.Admin;

namespace IPAHub.Infrastructure.Admin;

/// <summary>Input rules shared by every admin use case. Pure, so they are unit-tested without a database.</summary>
public static partial class AdminValidation
{
    public const int ReasonMin = AdminLimits.ReasonMin;
    public const int ReasonMax = AdminLimits.ReasonMax;
    public const int NameMax = AdminLimits.NameMax;
    public const int BulkMax = 500;
    /// <summary>Poll override bounds: the 5-minute floor of <see cref="Domain.PollingPolicy"/> up to one day.</summary>
    public const int PollOverrideMin = AdminLimits.PollOverrideMin;
    public const int PollOverrideMax = AdminLimits.PollOverrideMax;
    public const int DescriptionMax = 20_000;
    public const int SettingValueMax = AdminLimits.SettingValueMax;

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._:-]{0,99}$", RegexOptions.CultureInvariant)]
    private static partial Regex SettingKeyPattern();

    /// <summary>Every mutation needs a reason of 3..1000 characters (spec §13: destructive actions require a reason).</summary>
    public static string? CheckReason(string? reason)
    {
        var r = reason?.Trim();
        if (string.IsNullOrEmpty(r)) return "A reason is required.";
        if (r.Length < ReasonMin) return $"The reason must be at least {ReasonMin} characters.";
        if (r.Length > ReasonMax) return $"The reason must be at most {ReasonMax} characters.";
        return null;
    }

    /// <summary>Parses an enum name case-insensitively. Numbers are rejected so clients cannot depend on enum order.</summary>
    public static bool TryParseName<T>(string? value, out T result) where T : struct, Enum
    {
        result = default;
        var v = value?.Trim();
        if (string.IsNullOrEmpty(v) || v.Any(c => !char.IsAsciiLetter(c))) return false;
        return Enum.TryParse(v, ignoreCase: true, out result) && Enum.IsDefined(result);
    }

    /// <summary>Optional enum filter: null/empty means "no filter"; anything else must be a valid name.</summary>
    public static bool TryParseFilter<T>(string? value, out T? result) where T : struct, Enum
    {
        result = null;
        if (string.IsNullOrWhiteSpace(value)) return true;
        if (!TryParseName<T>(value, out var parsed)) return false;
        result = parsed;
        return true;
    }

    /// <summary>Optional string filter over a fixed set: null/blank means "no filter"; otherwise matched case-insensitively and
    /// returned in its canonical spelling.</summary>
    public static bool TryOneOf(string? value, IReadOnlyList<string> allowed, out string? canonical)
    {
        canonical = null;
        if (string.IsNullOrWhiteSpace(value)) return true;
        canonical = allowed.FirstOrDefault(a => a.Equals(value.Trim(), StringComparison.OrdinalIgnoreCase));
        return canonical is not null;
    }

    /// <summary>A stored value in its canonical spelling when it matches one of <paramref name="known"/> case-insensitively,
    /// otherwise unchanged (data written outside the admin API is shown as it is).</summary>
    public static string Canonical(string value, IReadOnlyList<string> known) =>
        known.FirstOrDefault(k => k.Equals(value, StringComparison.OrdinalIgnoreCase)) ?? value;

    public static string? CheckName(string? name, string field = "name")
    {
        var n = name?.Trim();
        if (string.IsNullOrEmpty(n)) return $"The {field} must not be empty.";
        if (n.Length > NameMax) return $"The {field} must be at most {NameMax} characters.";
        return null;
    }

    public static bool IsValidSettingKey(string? key) => key is not null && SettingKeyPattern().IsMatch(key);

    /// <summary>Settings whose value must never be written to the audit log or shown in full.</summary>
    public static bool IsSensitiveSettingKey(string key)
    {
        var k = key.ToLowerInvariant();
        return k.Contains("secret") || k.Contains("token") || k.Contains("password") || k.Contains("apikey") || k.Contains("api_key")
               || k.Contains("webhook") || k.EndsWith("key", StringComparison.Ordinal);
    }

    /// <summary>Escapes LIKE wildcards so a search term is matched literally.</summary>
    public static string LikeContains(string term) =>
        "%" + term.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal) + "%";
}
