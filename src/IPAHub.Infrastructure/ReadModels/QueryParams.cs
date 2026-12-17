using System.Globalization;

namespace IPAHub.Infrastructure.ReadModels;

/// <summary>
/// Strict parsing of query-string values for the public API (spec §12: 400 on invalid filters). Every parser accepts
/// null/empty as "not given" and throws <see cref="QueryValidationException"/> for anything malformed or out of range,
/// rather than silently clamping.
/// </summary>
public static class QueryParams
{
    public const int DefaultLimit = 50;
    public const int MaxLimit = 200;

    public static int Limit(string? raw, int defaultLimit = DefaultLimit, int max = MaxLimit) =>
        Int(raw, "limit", 1, max) ?? defaultLimit;

    public static int? Int(string? raw, string name, int min, int max)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        if (!int.TryParse(raw.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var v))
            throw new QueryValidationException(name, $"'{name}' must be a whole number.");
        if (v < min || v > max) throw new QueryValidationException(name, $"'{name}' must be between {min} and {max}.");
        return v;
    }

    public static long? Id(string? raw, string name)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        if (!long.TryParse(raw.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var v) || v <= 0)
            throw new QueryValidationException(name, $"'{name}' must be a positive id.");
        return v;
    }

    public static double? Double(string? raw, string name, double min, double max)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        if (!double.TryParse(raw.Trim(), NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var v)
            || double.IsNaN(v) || double.IsInfinity(v))
            throw new QueryValidationException(name, $"'{name}' must be a number.");
        if (v < min || v > max) throw new QueryValidationException(name, $"'{name}' must be between {min} and {max}.");
        return v;
    }

    public static bool? Bool(string? raw, string name)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        return raw.Trim().ToLowerInvariant() switch
        {
            "true" or "1" => true,
            "false" or "0" => false,
            _ => throw new QueryValidationException(name, $"'{name}' must be true or false."),
        };
    }

    /// <summary>One of <paramref name="allowed"/> (case-insensitive); returns the allowed spelling.</summary>
    public static string? OneOf(string? raw, string name, IReadOnlyList<string> allowed)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var v = raw.Trim();
        foreach (var a in allowed)
            if (string.Equals(a, v, StringComparison.OrdinalIgnoreCase)) return a;
        throw new QueryValidationException(name, $"'{name}' must be one of: {string.Join(", ", allowed)}.");
    }

    /// <summary>An enum value by name (case-insensitive). Numbers are rejected so the API never depends on enum order.</summary>
    public static T? Enum<T>(string? raw, string name, IReadOnlyCollection<T>? allowed = null) where T : struct, System.Enum
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var v = raw.Trim();
        var choices = allowed ?? System.Enum.GetValues<T>();
        foreach (var c in choices)
            if (string.Equals(c.ToString(), v, StringComparison.OrdinalIgnoreCase)) return c;
        throw new QueryValidationException(name, $"'{name}' must be one of: {string.Join(", ", choices)}.");
    }

    /// <summary>An iOS version such as "15", "15.4" or "16.1.2", as a comparable key (major*10000 + minor*100 + patch).</summary>
    public static int? OsVersion(string? raw, string name)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var parts = raw.Trim().Split('.');
        if (parts.Length > 3) throw new QueryValidationException(name, $"'{name}' must look like 15, 15.4 or 15.4.1.");
        var nums = new int[3];
        for (var i = 0; i < parts.Length; i++)
        {
            if (parts[i].Length is 0 or > 2 || !int.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out nums[i]))
                throw new QueryValidationException(name, $"'{name}' must look like 15, 15.4 or 15.4.1.");
        }

        if (nums[0] is < 1 or > 99) throw new QueryValidationException(name, $"'{name}' major version must be between 1 and 99.");
        return nums[0] * 10000 + nums[1] * 100 + nums[2];
    }

    /// <summary>Free text for LIKE filters: trimmed, length-limited, with LIKE wildcards escaped (escape char '\').</summary>
    public static string? LikeText(string? raw, string name, int maxLength = 100)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var v = raw.Trim();
        if (v.Length > maxLength) throw new QueryValidationException(name, $"'{name}' must be at most {maxLength} characters.");
        return EscapeLike(v);
    }

    public static string EscapeLike(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal);
}
