using System.Globalization;
using System.Text.Json;
using IPAHub.Domain;

namespace IPAHub.Application.Sources;

/// <summary>
/// Defensive readers for upstream JSON: wrong types become null, strings are length-capped without splitting a
/// surrogate pair, malformed escapes (lone surrogates) read as null, URLs must be https without userinfo, dates and
/// numbers outside sane ranges read as null. None of these methods throw on any well-formed JSON input.
/// </summary>
public static class JsonRead
{
    /// <summary>Unix seconds for 2007-01-01 and 9999-12-31; anything outside is not a usable timestamp.</summary>
    private const long MinUnixSeconds = 1_167_609_600;
    private const long MaxUnixSeconds = 253_402_300_799;

    /// <summary>How far past the current time a release date may lie: time zones and clock skew between the upstream and
    /// this host, nothing more. A later date is an upstream error (a mistyped year) and would pin the build as the newest
    /// for months, so it reads as unknown.</summary>
    public static readonly TimeSpan MaxFutureSkew = TimeSpan.FromDays(2);

    public static JsonElement? Prop(JsonElement obj, string name)
    {
        if (obj.ValueKind != JsonValueKind.Object) return null;
        try
        {
            if (obj.TryGetProperty(name, out var v)) return v;
        }
        catch (InvalidOperationException)
        {
            // A sibling property name holds an invalid escape (lone surrogate); fall back to the safe scan below.
        }

        // Exact match first, then case-insensitive: upstreams are inconsistent with case ("downloadUrl" vs "downloadURL").
        JsonElement? caseInsensitive = null;
        foreach (var p in obj.EnumerateObject())
        {
            var n = SafeName(p);
            if (n is null) continue;
            if (string.Equals(n, name, StringComparison.Ordinal)) return p.Value;
            if (caseInsensitive is null && string.Equals(n, name, StringComparison.OrdinalIgnoreCase)) caseInsensitive = p.Value;
        }

        return caseInsensitive;
    }

    public static bool Has(JsonElement obj, string name) => Prop(obj, name) is not null;

    /// <summary>Property with exactly this (case-sensitive) name. Used where case carries meaning, e.g. a Scarlet
    /// section called "Apps" is not an AltStore <c>apps</c> array.</summary>
    public static JsonElement? PropExact(JsonElement obj, string name)
    {
        if (obj.ValueKind != JsonValueKind.Object) return null;
        try
        {
            return obj.TryGetProperty(name, out var v) ? v : null;
        }
        catch (InvalidOperationException)
        {
            foreach (var p in obj.EnumerateObject())
                if (string.Equals(SafeName(p), name, StringComparison.Ordinal)) return p.Value;
            return null;
        }
    }

    /// <summary>Property name, or null when it holds an escape that is not valid UTF-16 (lone surrogate).</summary>
    public static string? SafeName(JsonProperty p)
    {
        try
        {
            return p.Name;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>String value, or null when not a string or its escapes are not valid UTF-16. Any lone surrogate
    /// that does get through is replaced with U+FFFD so later Unicode normalization cannot fail.</summary>
    public static string? SafeString(JsonElement e)
    {
        if (e.ValueKind != JsonValueKind.String) return null;
        string? s;
        try
        {
            s = e.GetString();
        }
        catch (InvalidOperationException)
        {
            return null;
        }

        return s is not null && HasLoneSurrogate(s) ? ReplaceLoneSurrogates(s) : s;
    }

    private static string ReplaceLoneSurrogates(string s)
    {
        var chars = s.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            if (char.IsHighSurrogate(chars[i]) && i + 1 < chars.Length && char.IsLowSurrogate(chars[i + 1])) i++;
            else if (char.IsSurrogate(chars[i])) chars[i] = '\uFFFD';
        }

        return new string(chars);
    }

    public static JsonElement? FirstProp(JsonElement obj, params string[] names)
    {
        foreach (var n in names)
            if (Prop(obj, n) is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } v) return v;
        return null;
    }

    /// <summary>First of <paramref name="names"/> that holds a non-blank string (or number), trimmed and capped.</summary>
    public static string? Str(JsonElement obj, int maxLength, params string[] names)
    {
        foreach (var n in names)
        {
            if (Prop(obj, n) is not { } v) continue;
            var s = v.ValueKind switch
            {
                JsonValueKind.String => SafeString(v),
                JsonValueKind.Number => v.GetRawText(),
                _ => null,
            };
            if (string.IsNullOrWhiteSpace(s)) continue;
            return Cap(s.Trim(), maxLength);
        }

        return null;
    }

    /// <summary>A string value itself (not a property), trimmed and capped; null when blank or not a string.</summary>
    public static string? StrValue(JsonElement e, int maxLength)
    {
        var s = SafeString(e);
        return string.IsNullOrWhiteSpace(s) ? null : Cap(s.Trim(), maxLength);
    }

    /// <summary>Cuts to <paramref name="maxLength"/> UTF-16 units without leaving half of a surrogate pair.</summary>
    public static string Cap(string s, int maxLength)
    {
        if (maxLength <= 0) return string.Empty;
        if (s.Length <= maxLength) return s;
        var cut = maxLength;
        if (char.IsHighSurrogate(s[cut - 1])) cut--;
        return s[..cut];
    }

    public static long? Long(JsonElement obj, params string[] names)
    {
        var v = FirstProp(obj, names);
        if (v is null) return null;
        if (v.Value.ValueKind == JsonValueKind.Number)
        {
            if (v.Value.TryGetInt64(out var l)) return l;
            if (v.Value.TryGetDouble(out var d) && double.IsFinite(d) && d is >= 0 and < 9.2e18) return (long)d;
            return null;
        }

        if (v.Value.ValueKind == JsonValueKind.String &&
            long.TryParse(SafeString(v.Value)?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var p)) return p;
        return null;
    }

    /// <summary>A byte size: a positive integer (number or numeric string), else null. Zero and negatives are unknown.</summary>
    public static long? Size(JsonElement obj, params string[] names) => Long(obj, names) is > 0 and var s ? s : null;

    public static bool? Bool(JsonElement obj, params string[] names)
    {
        var v = FirstProp(obj, names);
        return v?.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String => SafeString(v.Value)?.Trim() switch
            {
                { } s when bool.TryParse(s, out var b) => b,
                "1" => true,
                "0" => false,
                _ => null,
            },
            JsonValueKind.Number => v.Value.TryGetInt64(out var n) ? n switch { 1 => true, 0 => false, _ => null } : null,
            _ => null,
        };
    }

    private static readonly string[] DateFormats =
    [
        "yyyy-MM-dd'T'HH:mm:ssK", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK", "yyyy-MM-dd'T'HH:mm:ss", "yyyy-MM-dd",
        "yyyy-MM-dd HH:mm:ss", "yyyy/MM/dd", "dd/MM/yyyy", "MM/dd/yyyy",
    ];

    /// <summary>Parses ISO-8601-ish dates; unix seconds/milliseconds when numeric. The first of
    /// <paramref name="names"/> holding a usable date wins. Dates before 2007 or more than <see cref="MaxFutureSkew"/>
    /// after now are rejected (iOS apps didn't exist before 2007; future dates are upstream errors).</summary>
    public static DateTimeOffset? Date(JsonElement obj, params string[] names)
    {
        foreach (var n in names)
            if (Prop(obj, n) is { } v && DateValue(v) is { } d)
                return d;
        return null;
    }

    public static DateTimeOffset? DateValue(JsonElement v) => DateValue(v, DateTimeOffset.UtcNow);

    /// <summary><see cref="DateValue(JsonElement)"/> against an explicit current time.</summary>
    public static DateTimeOffset? DateValue(JsonElement v, DateTimeOffset now)
    {
        DateTimeOffset? result = null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n))
        {
            var seconds = n > 100_000_000_000 ? n / 1000 : n;
            if (seconds is < MinUnixSeconds or > MaxUnixSeconds) return null;
            result = n > 100_000_000_000 ? DateTimeOffset.FromUnixTimeMilliseconds(n) : DateTimeOffset.FromUnixTimeSeconds(n);
        }
        else if (v.ValueKind == JsonValueKind.String)
        {
            var s = SafeString(v)?.Trim();
            if (string.IsNullOrEmpty(s) || s.Length > 64) return null;
            if (DateTimeOffset.TryParseExact(s, DateFormats, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var d)) result = d;
            else if (DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture,
                         DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var d2)) result = d2;
        }

        if (result is not { } r) return null;
        if (r.Year < 2007 || r > now + MaxFutureSkew) return null;
        return r.ToUniversalTime();
    }

    /// <summary>An https URL in canonical form, or null. http, javascript:, data:, relative and userinfo URLs are
    /// rejected (spec §14: https by default, no userinfo).</summary>
    public static string? Url(JsonElement obj, params string[] names)
    {
        foreach (var n in names)
        {
            if (Prop(obj, n) is not { ValueKind: JsonValueKind.String } v) continue;
            if (UrlValue(SafeString(v)) is { } url) return url;
        }

        return null;
    }

    public static string? UrlValue(string? s) =>
        s is not null && s.Length <= UrlCanonicalizer.MaxUrlLength && UrlCanonicalizer.TryCanonicalize(s, out var c) ? c : null;

    /// <summary>Lower-case 64-char hex, or null. Accepts an optional "sha256:" prefix (GitHub asset digests).</summary>
    public static string? Sha256(JsonElement obj, params string[] names)
    {
        var s = Str(obj, 128, names);
        return Sha256Value(s);
    }

    public static string? Sha256Value(string? s)
    {
        if (s is null) return null;
        if (s.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)) s = s[7..];
        if (s.Length != 64) return null;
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

    /// <summary>Raw JSON of selected properties, capped at <paramref name="maxBytes"/> (spec §7 bounded JSON).
    /// Properties are kept in document order; a property that would push the output over the cap is skipped.</summary>
    public static string? Subset(JsonElement obj, IEnumerable<string> keep, int maxBytes = 4096)
    {
        if (obj.ValueKind != JsonValueKind.Object) return null;
        var set = new HashSet<string>(keep, StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            foreach (var p in obj.EnumerateObject())
            {
                var name = SafeName(p);
                if (name is null || HasLoneSurrogate(name) || !set.Contains(name) || !seen.Add(name)) continue;
                // Validate first: GetRawText throws on invalid UTF-8 inside a string, which the parser lets through.
                if (!IsCleanText(p.Value, 0)) continue;
                var raw = p.Value.GetRawText();
                if (raw.Length > 1024) continue;
                w.Flush();
                if (ms.Length + name.Length + raw.Length + 8 > maxBytes) continue;
                w.WritePropertyName(name);
                w.WriteRawValue(raw, skipInputValidation: true);
            }

            w.WriteEndObject();
        }

        if (ms.Length > maxBytes || ms.Length <= 2) return null;
        return System.Text.Encoding.UTF8.GetString(ms.ToArray());
    }

    /// <summary>True when every string and property name in <paramref name="e"/> is valid UTF-8 in the document and
    /// valid UTF-16 once read (no lone surrogates), so the value can be copied raw and stored in a MySQL JSON column.</summary>
    private static bool IsCleanText(JsonElement e, int depth)
    {
        if (depth > 16) return false;
        switch (e.ValueKind)
        {
            case JsonValueKind.String:
                return SafeString(e) is not null && !HasLoneSurrogateEscape(e);
            case JsonValueKind.Array:
                foreach (var x in e.EnumerateArray())
                    if (!IsCleanText(x, depth + 1)) return false;
                return true;
            case JsonValueKind.Object:
                foreach (var p in e.EnumerateObject())
                    if (SafeName(p) is null || !IsCleanText(p.Value, depth + 1)) return false;
                return true;
            default:
                return true;
        }
    }

    private static bool HasLoneSurrogate(string s)
    {
        for (var i = 0; i < s.Length; i++)
        {
            if (char.IsHighSurrogate(s[i]))
            {
                if (i + 1 >= s.Length || !char.IsLowSurrogate(s[i + 1])) return true;
                i++;
            }
            else if (char.IsLowSurrogate(s[i])) return true;
        }

        return false;
    }

    private static bool HasLoneSurrogateEscape(JsonElement e)
    {
        try
        {
            return e.GetString() is { } s && HasLoneSurrogate(s);
        }
        catch (InvalidOperationException)
        {
            return true;
        }
    }
}
