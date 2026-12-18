using System.Globalization;

namespace IPAHub.Infrastructure.Settings;

/// <summary>Outcome of checking a value against its definition. <see cref="Value"/> is the normalized value to store
/// (invariant numbers, lowercase booleans, canonical enum names, trimmed text, a list joined with commas).</summary>
public sealed record SettingCheck(bool Ok, string? Value, string? Error, bool Clamped = false)
{
    public static SettingCheck Valid(string value, bool clamped = false) => new(true, value, null, clamped);
    public static SettingCheck Invalid(string error) => new(false, null, error);
}

/// <summary>
/// Every setting the owner may change from the admin UI (the code registry), with validation. Pure: no I/O.
/// Keys are matched case-insensitively, like configuration keys.
/// </summary>
public sealed class SettingsRegistry
{
    /// <summary>Most items in a list setting.</summary>
    public const int ListMaxItems = 100;

    private readonly Dictionary<string, SettingDefinition> _byKey;

    public SettingsRegistry(IEnumerable<SettingDefinition> definitions, IEnumerable<SettingRelation>? relations = null)
    {
        var list = new List<SettingDefinition>();
        _byKey = new Dictionary<string, SettingDefinition>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in definitions)
        {
            if (!_byKey.TryAdd(d.Key, d)) throw new ArgumentException($"Setting '{d.Key}' is defined twice.", nameof(definitions));
            list.Add(d);
        }

        Definitions = list;
        Keys = list.Select(d => d.Key).ToArray();
        Relations = (relations ?? []).ToList();
        foreach (var r in Relations)
            if (!_byKey.ContainsKey(r.LowerKey) || !_byKey.ContainsKey(r.UpperKey))
                throw new ArgumentException($"Relation {r.LowerKey} / {r.UpperKey} names a setting that is not in the registry.", nameof(relations));
    }

    /// <summary>Definitions in display order.</summary>
    public IReadOnlyList<SettingDefinition> Definitions { get; }

    public IReadOnlyList<string> Keys { get; }

    public IReadOnlyList<SettingRelation> Relations { get; }

    public SettingDefinition? Find(string? key) => key is not null && _byKey.TryGetValue(key.Trim(), out var d) ? d : null;

    /// <summary>
    /// Checks and normalizes <paramref name="raw"/>. With <paramref name="clamp"/> a number outside the bounds is
    /// moved to the nearest bound instead of being rejected (used when loading rows written outside the API).
    /// </summary>
    public static SettingCheck Check(SettingDefinition d, string? raw, bool clamp = false)
    {
        if (raw is null) return SettingCheck.Invalid("A value is required.");
        var v = raw.Trim();
        switch (d.Type)
        {
            case SettingType.Int:
            case SettingType.Long:
            case SettingType.DurationSeconds:
            {
                if (!long.TryParse(v, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n))
                    return SettingCheck.Invalid(d.Type == SettingType.DurationSeconds ? "Enter a whole number of seconds." : "Enter a whole number.");
                var min = long.Parse(d.Min!, CultureInfo.InvariantCulture);
                var max = long.Parse(d.Max!, CultureInfo.InvariantCulture);
                if (n >= min && n <= max) return SettingCheck.Valid(n.ToString(CultureInfo.InvariantCulture));
                return clamp
                    ? SettingCheck.Valid(Math.Clamp(n, min, max).ToString(CultureInfo.InvariantCulture), clamped: true)
                    : SettingCheck.Invalid($"Enter a value from {d.Min} to {d.Max}.");
            }
            case SettingType.Double:
            {
                if (!double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) || !double.IsFinite(n))
                    return SettingCheck.Invalid("Enter a number (use a dot for decimals).");
                var min = double.Parse(d.Min!, CultureInfo.InvariantCulture);
                var max = double.Parse(d.Max!, CultureInfo.InvariantCulture);
                if (n >= min && n <= max) return SettingCheck.Valid(SettingDefinitions.Format(n));
                return clamp
                    ? SettingCheck.Valid(SettingDefinitions.Format(Math.Clamp(n, min, max)), clamped: true)
                    : SettingCheck.Invalid($"Enter a value from {d.Min} to {d.Max}.");
            }
            case SettingType.Bool:
                return bool.TryParse(v, out var b) ? SettingCheck.Valid(b ? "true" : "false") : SettingCheck.Invalid("Enter true or false.");
            case SettingType.Enum:
            {
                var match = d.AllowedValues?.FirstOrDefault(a => a.Equals(v, StringComparison.OrdinalIgnoreCase));
                return match is not null
                    ? SettingCheck.Valid(match)
                    : SettingCheck.Invalid("Choose one of: " + string.Join(", ", d.AllowedValues ?? []) + ".");
            }
            default:
                return d.IsList ? CheckList(d, v) : CheckText(d, v);
        }
    }

    private static SettingCheck CheckText(SettingDefinition d, string v)
    {
        if (v.Length > d.MaxLength) return SettingCheck.Invalid($"Enter at most {d.MaxLength} characters.");
        if (v.Any(char.IsControl)) return SettingCheck.Invalid("Line breaks and control characters are not allowed.");
        if (v.Length == 0) return d.Required ? SettingCheck.Invalid("A value is required.") : SettingCheck.Valid("");
        return d.Check?.Invoke(v) is { } error ? SettingCheck.Invalid(error) : SettingCheck.Valid(v);
    }

    private static SettingCheck CheckList(SettingDefinition d, string v)
    {
        if (v.Length > d.MaxLength) return SettingCheck.Invalid($"Enter at most {d.MaxLength} characters.");
        var items = SplitList(v);
        if (items.Count > ListMaxItems) return SettingCheck.Invalid($"Enter at most {ListMaxItems} items.");
        var normalized = new List<string>(items.Count);
        foreach (var item in items)
        {
            if (item.Any(char.IsControl)) return SettingCheck.Invalid("Line breaks and control characters are not allowed.");
            if (d.Check?.Invoke(item) is { } error) return SettingCheck.Invalid(error);
            if (!normalized.Contains(item, StringComparer.OrdinalIgnoreCase)) normalized.Add(item);
        }

        return SettingCheck.Valid(string.Join(",", normalized));
    }

    /// <summary>Items of a list value: separated by commas, semicolons or whitespace, trimmed, empty items dropped.</summary>
    public static IReadOnlyList<string> SplitList(string? value) =>
        (value ?? "").Split([',', ';', ' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>
    /// Checks the relations that involve <paramref name="key"/> when it takes <paramref name="value"/>; the other
    /// side's value comes from <paramref name="effective"/>. Returns an error message or null.
    /// </summary>
    public string? CheckRelations(string key, string value, Func<SettingDefinition, string?> effective)
    {
        foreach (var r in Relations)
        {
            var isLower = r.LowerKey.Equals(key, StringComparison.OrdinalIgnoreCase);
            var isUpper = r.UpperKey.Equals(key, StringComparison.OrdinalIgnoreCase);
            if (!isLower && !isUpper) continue;
            var lower = _byKey[r.LowerKey];
            var upper = _byKey[r.UpperKey];
            var lowerValue = isLower ? value : effective(lower);
            var upperValue = isUpper ? value : effective(upper);
            if (!double.TryParse(lowerValue, NumberStyles.Float, CultureInfo.InvariantCulture, out var lo)
                || !double.TryParse(upperValue, NumberStyles.Float, CultureInfo.InvariantCulture, out var hi)) continue;
            var ok = r.Strict ? lo < hi : lo <= hi;
            if (ok) continue;
            var relation = r.Strict ? "less than" : "at most";
            return isLower
                ? $"{lower.Label} must be {relation} {upper.Label} ({upperValue})."
                : $"{upper.Label} must be {(r.Strict ? "greater than" : "at least")} {lower.Label} ({lowerValue}).";
        }

        return null;
    }
}
