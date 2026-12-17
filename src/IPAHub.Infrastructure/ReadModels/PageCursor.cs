using System.Buffers.Text;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace IPAHub.Infrastructure.ReadModels;

/// <summary>
/// Opaque keyset cursor (spec §12): the sort it belongs to, the last row's sort key and its id. Encoded as base64url
/// JSON. Clients must treat it as opaque; anything that does not decode, or belongs to another sort, is a 400.
/// The data behind every cursor is public, so a hand-edited but well-formed cursor only moves the page window.
/// </summary>
public sealed record PageCursor(string Sort, string Key, long Id)
{
    public const int MaxEncodedLength = 1024;

    private sealed record Wire(
        [property: JsonPropertyName("s")] string? Sort,
        [property: JsonPropertyName("k")] string? Key,
        [property: JsonPropertyName("i")] long Id);

    public static PageCursor Of(string sort, DateTime key, long id) => new(sort, key.Ticks.ToString(CultureInfo.InvariantCulture), id);

    public static PageCursor Of(string sort, string key, long id) => new(sort, key, id);

    public static PageCursor Of(string sort, long key, long id) => new(sort, key.ToString(CultureInfo.InvariantCulture), id);

    public static PageCursor Of(string sort, decimal key, long id) => new(sort, key.ToString(CultureInfo.InvariantCulture), id);

    public string Encode() =>
        Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(new Wire(Sort, Key, Id)));

    /// <summary>Decodes a cursor for <paramref name="expectedSort"/>; null when none was given.</summary>
    public static PageCursor? Decode(string? raw, string expectedSort)
    {
        if (string.IsNullOrEmpty(raw)) return null;
        if (raw.Length > MaxEncodedLength) throw Invalid();
        Wire? w;
        try
        {
            var bytes = Base64Url.DecodeFromChars(raw);
            w = JsonSerializer.Deserialize<Wire>(bytes);
        }
        catch (Exception e) when (e is FormatException or JsonException or ArgumentException or DecoderFallbackException)
        {
            throw Invalid();
        }

        if (w?.Sort is null || w.Key is null || w.Id <= 0) throw Invalid();
        if (!string.Equals(w.Sort, expectedSort, StringComparison.Ordinal))
            throw new QueryValidationException("cursor", "The cursor belongs to a different sort order or listing; start again without it.");
        return new PageCursor(w.Sort, w.Key, w.Id);
    }

    public DateTime KeyAsDateTime()
    {
        if (!long.TryParse(Key, NumberStyles.None, CultureInfo.InvariantCulture, out var ticks) || ticks < DateTime.MinValue.Ticks ||
            ticks > DateTime.MaxValue.Ticks) throw Invalid();
        return new DateTime(ticks, DateTimeKind.Utc);
    }

    public long KeyAsInt64() =>
        long.TryParse(Key, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var v) ? v : throw Invalid();

    public decimal KeyAsDecimal() =>
        decimal.TryParse(Key, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var v) ? v : throw Invalid();

    public string KeyAsString(int maxLength = 300) => Key.Length <= maxLength ? Key : throw Invalid();

    private static QueryValidationException Invalid() => new("cursor", "The cursor is not valid.");
}
