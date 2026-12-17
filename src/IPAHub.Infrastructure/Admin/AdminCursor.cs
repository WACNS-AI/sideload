using System.Buffers.Text;
using System.Globalization;
using System.Text;

namespace IPAHub.Infrastructure.Admin;

/// <summary>A validated page request: keyset on Id descending (newest first), so pages are stable while rows are added.</summary>
public sealed record PageRequest(long? BeforeId, int Limit);

/// <summary>
/// Opaque cursor for admin lists (spec §12: cursor pagination, default 50, max 200, stable order with id tie-break).
/// The cursor is the last row's id, versioned and base64url-encoded; clients must treat it as opaque.
/// </summary>
public static class AdminCursor
{
    public const int DefaultLimit = 50;
    public const int MaxLimit = 200;
    private const string Prefix = "a1:";

    public static string Encode(long lastId) =>
        Base64Url.EncodeToString(Encoding.UTF8.GetBytes(Prefix + lastId.ToString(CultureInfo.InvariantCulture)));

    public static bool TryDecode(string? cursor, out long lastId)
    {
        lastId = 0;
        if (string.IsNullOrEmpty(cursor) || cursor.Length > 64) return false;
        byte[] bytes;
        try
        {
            bytes = Base64Url.DecodeFromChars(cursor);
        }
        catch (FormatException)
        {
            return false;
        }

        var text = Encoding.UTF8.GetString(bytes);
        return text.StartsWith(Prefix, StringComparison.Ordinal)
               && long.TryParse(text.AsSpan(Prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out lastId)
               && lastId > 0;
    }

    /// <summary>Validates <paramref name="cursor"/> and <paramref name="limit"/>; returns an error message for a 400.</summary>
    public static string? TryCreate(string? cursor, int? limit, out PageRequest page)
    {
        page = new PageRequest(null, DefaultLimit);
        var l = limit ?? DefaultLimit;
        if (l < 1 || l > MaxLimit) return $"limit must be between 1 and {MaxLimit}.";
        long? before = null;
        if (!string.IsNullOrEmpty(cursor))
        {
            if (!TryDecode(cursor, out var id)) return "The cursor is not valid.";
            before = id;
        }

        page = new PageRequest(before, l);
        return null;
    }

    /// <summary>Given up to Limit+1 rows ordered by id descending, returns the page items and the next cursor.</summary>
    public static (IReadOnlyList<T> Items, string? Next) Slice<T>(IReadOnlyList<T> rows, PageRequest page, Func<T, long> id)
    {
        if (rows.Count <= page.Limit) return (rows, null);
        var items = rows.Take(page.Limit).ToList();
        return (items, Encode(id(items[^1])));
    }
}
