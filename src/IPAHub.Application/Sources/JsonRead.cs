using System.Globalization;
using System.Text.Json;
using IPAHub.Domain;

namespace IPAHub.Application.Sources;

/// <summary>Defensive readers for upstream JSON: wrong types become null, strings are length-capped.</summary>
public static class JsonRead
{
    public static JsonElement? Prop(JsonElement obj, string name)
    {
        if (obj.ValueKind != JsonValueKind.Object) return null;
        if (obj.TryGetProperty(name, out var v)) return v;
        // Upstreams are inconsistent with case ("downloadUrl" vs "downloadURL").
        foreach (var p in obj.EnumerateObject())
            if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)) return p.Value;
        return null;
    }

    public static JsonElement? FirstProp(JsonElement obj, params string[] names)
    {
        foreach (var n in names)
            if (Prop(obj, n) is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } v) return v;
        return null;
    }

    public static string? Str(JsonElement obj, int maxLength, params string[] names)
    {
        var v = FirstProp(obj, names);
        if (v is null) return null;
        var s = v.Value.ValueKind switch
        {
            JsonValueKind.String => v.Value.GetString(),
            JsonValueKind.Number => v.Value.GetRawText(),
            _ => null,
        };
        if (string.IsNullOrWhiteSpace(s)) return null;
        s = s.Trim();
        return s.Length > maxLength ? s[..maxLength] : s;
    }

    public static long? Long(JsonElement obj, params string[] names)
    {
        var v = FirstProp(obj, names);
        if (v is null) return null;
        if (v.Value.ValueKind == JsonValueKind.Number)
        {
            if (v.Value.TryGetInt64(out var l)) return l;
            if (v.Value.TryGetDouble(out var d) && d is >= 0 and < long.MaxValue) return (long)d;
            return null;
        }

        if (v.Value.ValueKind == JsonValueKind.String &&
            long.TryParse(v.Value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var p)) return p;
        return null;
    }

    public static bool? Bool(JsonElement obj, params string[] names)
    {
        var v = FirstProp(obj, names);
        return v?.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String => bool.TryParse(v.Value.GetString(), out var b) ? b : null,
            _ => null,
        };
    }

    private static readonly string[] DateFormats =
    [
        "yyyy-MM-dd'T'HH:mm:ssK", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK", "yyyy-MM-dd'T'HH:mm:ss", "yyyy-MM-dd",
        "yyyy-MM-dd HH:mm:ss", "yyyy/MM/dd", "dd/MM/yyyy", "MM/dd/yyyy",
    ];

    /// <summary>Parses ISO-8601-ish dates; unix seconds/milliseconds when numeric. Dates outside 2007–now+2y are
    /// rejected (iOS apps didn't exist before 2007; far-future dates are upstream errors).</summary>
    public static DateTimeOffset? Date(JsonElement obj, params string[] names)
    {
        var v = FirstProp(obj, names);
        if (v is null) return null;
        DateTimeOffset? result = null;
        if (v.Value.ValueKind == JsonValueKind.Number && v.Value.TryGetInt64(out var n))
        {
            result = n > 100_000_000_000 ? DateTimeOffset.FromUnixTimeMilliseconds(n) : DateTimeOffset.FromUnixTimeSeconds(n);
        }
        else if (v.Value.ValueKind == JsonValueKind.String)
        {
            var s = v.Value.GetString()?.Trim();
            if (string.IsNullOrEmpty(s)) return null;
            if (DateTimeOffset.TryParseExact(s, DateFormats, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var d)) result = d;
            else if (DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture,
                         DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var d2)) result = d2;
        }

        if (result is not { } r) return null;
        if (r.Year < 2007 || r > DateTimeOffset.UtcNow.AddYears(2)) return null;
        return r.ToUniversalTime();
    }

    /// <summary>An https (or http when allowed) URL, canonical form, or null.</summary>
    public static string? Url(JsonElement obj, params string[] names)
    {
        var s = Str(obj, UrlCanonicalizer.MaxUrlLength, names);
        return UrlCanonicalizer.TryCanonicalize(s, out var c, allowHttp: true) ? c : null;
    }

    public static string? UrlValue(string? s) =>
        UrlCanonicalizer.TryCanonicalize(s, out var c, allowHttp: true) ? c : null;

    /// <summary>Lower-case 64-char hex, or null.</summary>
    public static string? Sha256(JsonElement obj, params string[] names)
    {
        var s = Str(obj, 128, names);
        if (s is null || s.Length != 64) return null;
        foreach (var ch in s)
            if (!Uri.IsHexDigit(ch)) return null;
        return s.ToLowerInvariant();
    }

    public static IEnumerable<JsonElement> Array(JsonElement obj, params string[] names)
    {
        var v = FirstProp(obj, names);
        if (v is not { ValueKind: JsonValueKind.Array } arr) yield break;
        foreach (var e in arr.EnumerateArray()) yield return e;
    }

    /// <summary>Raw JSON of selected properties, capped at <paramref name="maxBytes"/> (spec §7 bounded JSON).</summary>
    public static string? Subset(JsonElement obj, IEnumerable<string> keep, int maxBytes = 4096)
    {
        if (obj.ValueKind != JsonValueKind.Object) return null;
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            var set = new HashSet<string>(keep, StringComparer.OrdinalIgnoreCase);
            foreach (var p in obj.EnumerateObject())
            {
                if (!set.Contains(p.Name)) continue;
                if (p.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array && p.Value.GetRawText().Length > 1024) continue;
                p.WriteTo(w);
            }

            w.WriteEndObject();
        }

        if (ms.Length > maxBytes || ms.Length <= 2) return null;
        return System.Text.Encoding.UTF8.GetString(ms.ToArray());
    }
}
