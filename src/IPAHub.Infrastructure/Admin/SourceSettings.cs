using System.Text;
using System.Text.Json;
using IPAHub.Contracts.Admin;
using IPAHub.Domain;

namespace IPAHub.Infrastructure.Admin;

/// <summary>Outcome of checking a SettingsJson input. <c>Provided</c> is false when the field was null (leave unchanged);
/// a provided value with <c>Json</c> null clears the settings.</summary>
public sealed record SourceSettingsInput(bool Provided, string? Json, string? Error)
{
    public static SourceSettingsInput Unchanged { get; } = new(false, null, null);
}

/// <summary>
/// Validation of a source's adapter settings (Sources.SettingsJson, docs/formats/source-formats.md). The adapter
/// (<c>AdapterContext.FromSettings</c>) is the source of truth for which settings exist: <see cref="SourceSettingsKeys"/>
/// lists every one it reads, under its canonical name. The admin API accepts only a flat JSON object of at most
/// <see cref="AdminLimits.SourceSettingsMaxBytes"/> UTF-8 bytes whose keys are exactly those names, each with a value of
/// the right type and shape. The adapter reads settings leniently (aliases, any letter case, an "adapter" sub-object;
/// wrong types become null); the admin API rejects all of that instead, so a mistake is seen when it is made.
/// The stored form is re-serialized compactly with the keys in their documented order. Pure.
/// </summary>
public static class SourceSettings
{
    public static SourceSettingsInput Check(string? input)
    {
        if (input is null) return SourceSettingsInput.Unchanged;
        if (string.IsNullOrWhiteSpace(input)) return new SourceSettingsInput(true, null, null);
        if (Encoding.UTF8.GetByteCount(input) > AdminLimits.SourceSettingsMaxBytes)
            return Invalid($"settingsJson must be at most {AdminLimits.SourceSettingsMaxBytes} bytes.");

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(input, new JsonDocumentOptions { MaxDepth = 4 });
        }
        catch (JsonException)
        {
            return Invalid("settingsJson must be valid JSON.");
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return Invalid("settingsJson must be a JSON object.");
            var values = new Dictionary<string, object>(StringComparer.Ordinal);
            foreach (var p in root.EnumerateObject())
            {
                if (!SourceSettingsKeys.All.Contains(p.Name, StringComparer.Ordinal))
                    return Invalid($"Unknown settings key '{Cap(p.Name)}'. Keys: {string.Join(", ", SourceSettingsKeys.All)}.");
                if (values.ContainsKey(p.Name)) return Invalid($"Settings key '{p.Name}' appears more than once.");
                if (Value(p.Name, p.Value, out var error) is not { } value) return Invalid(error!);
                values[p.Name] = value;
            }

            if (values.Count == 0) return new SourceSettingsInput(true, null, null);
            return new SourceSettingsInput(true, Serialize(values), null);
        }
    }

    private static object? Value(string key, JsonElement v, out string? error)
    {
        error = null;
        if (key == SourceSettingsKeys.IncludePrereleases)
        {
            if (v.ValueKind is JsonValueKind.True or JsonValueKind.False) return v.GetBoolean();
            error = "includePrereleases must be true or false.";
            return null;
        }

        if (v.ValueKind != JsonValueKind.String || v.GetString()!.Trim() is not { Length: > 0 } text)
        {
            error = $"{key} must be a non-empty string (omit the key to leave it unset).";
            return null;
        }

        switch (key)
        {
            case SourceSettingsKeys.BundleId:
                if (BundleIdentifier.IsValid(text)) return text;
                error = "bundleId must be a reverse-DNS bundle identifier such as com.example.app.";
                return null;
            case SourceSettingsKeys.IconUrl:
                if (UrlCanonicalizer.TryCanonicalize(text, out var icon)) return icon;
                error = "iconUrl must be an absolute https URL.";
                return null;
            case SourceSettingsKeys.Category:
                if (AdminValidation.TryParseName<AppCategory>(text, out var category)) return category.ToString();
                error = $"category must be one of: {string.Join(", ", Enum.GetNames<AppCategory>())}.";
                return null;
            case SourceSettingsKeys.Modification:
                if (AdminValidation.TryParseName<ModificationType>(text, out var modification)) return modification.ToString();
                error = $"modification must be one of: {string.Join(", ", Enum.GetNames<ModificationType>())}.";
                return null;
            case SourceSettingsKeys.Subtitle:
                if (text.Length <= AdminLimits.SourceSettingsSubtitleMax && !text.Any(char.IsControl)) return text;
                error = $"subtitle must be at most {AdminLimits.SourceSettingsSubtitleMax} characters without control characters.";
                return null;
            case SourceSettingsKeys.Description:
                // Multi-line text: line breaks and tabs are fine, other control characters are not. Its length is bounded
                // by the settings size limit (the adapter would keep far more).
                if (!text.Any(ch => char.IsControl(ch) && ch is not ('\n' or '\r' or '\t'))) return text;
                error = "description must not contain control characters other than line breaks and tabs.";
                return null;
            default: // name, developer, assetPattern
                if (text.Length <= AdminLimits.SourceSettingsTextMax && !text.Any(char.IsControl)) return text;
                error = $"{key} must be at most {AdminLimits.SourceSettingsTextMax} characters without control characters.";
                return null;
        }
    }

    private static string Serialize(Dictionary<string, object> values)
    {
        using var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            foreach (var key in SourceSettingsKeys.All)
            {
                if (!values.TryGetValue(key, out var value)) continue;
                if (value is bool b) w.WriteBoolean(key, b);
                else w.WriteString(key, (string)value);
            }

            w.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    /// <summary>Audit-safe view of stored settings: the icon URL is redacted (signed query strings). Null when unset or unreadable.</summary>
    public static Dictionary<string, object?>? AuditView(string? json) => Parse(json, redact: true);

    private static Dictionary<string, object?>? Parse(string? json, bool redact)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            var view = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var p in doc.RootElement.EnumerateObject())
                view[p.Name] = p.Value.ValueKind switch
                {
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    JsonValueKind.String when redact && p.Name == SourceSettingsKeys.IconUrl => UrlCanonicalizer.Redact(p.Value.GetString()!),
                    JsonValueKind.String => p.Value.GetString(),
                    _ => p.Value.GetRawText(),
                };
            return view;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>True when both are unset or both hold the same keys and values (MySQL JSON reorders and re-spaces).</summary>
    public static bool SameSettings(string? a, string? b)
    {
        var x = Parse(a, redact: false);
        var y = Parse(b, redact: false);
        if (x is null || y is null) return x is null && y is null;
        return x.Count == y.Count && x.All(kv => y.TryGetValue(kv.Key, out var other) && Equals(kv.Value, other));
    }

    private static SourceSettingsInput Invalid(string error) => new(true, null, error);

    private static string Cap(string s) => s.Length <= 64 ? s : s[..64] + "…";
}
