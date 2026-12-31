using System.Globalization;
using System.Text.RegularExpressions;

namespace IPAHub.Domain;

/// <summary>The address of a Telegram channel. A public one: <c>https://t.me/{name}</c>, lower case, because Telegram names are
/// not case-sensitive. A private one has no name: <c>https://t.me/c/{id}</c>, as Telegram's own links to its posts, which open for
/// members only. An invitation link (<c>t.me/+…</c>, <c>t.me/joinchat/…</c>) is a key to a channel, not its address.</summary>
public static partial class TelegramChannelUrl
{
    [GeneratedRegex(@"\A[a-z][a-z0-9_]{3,31}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Name();

    private static readonly HashSet<string> Reserved = ["joinchat", "addstickers", "addlist", "share", "proxy", "socks", "login", "iv"];

    /// <summary>True for any address on Telegram's link hosts, whether or not it names a channel.</summary>
    public static bool IsTelegramHost(string? url) =>
        Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri) && uri.IdnHost.ToLowerInvariant() is "t.me" or "telegram.me" or "www.t.me";

    /// <summary>Accepts the channel's address, its preview (<c>/s/name</c>) and a link to one of its posts (<c>/name/123</c>).</summary>
    public static bool TryParse(string? url, out string canonical, out string name)
    {
        canonical = name = string.Empty;
        if (!IsTelegramHost(url)) return false;
        var parts = new Uri(url!.Trim()).AbsolutePath.ToLowerInvariant().Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length > 1 && parts[0] == "s") parts = parts[1..];
        if (parts.Length is 0 or > 2 || !Name().IsMatch(parts[0]) || Reserved.Contains(parts[0])) return false;
        if (parts.Length == 2 && !parts[1].All(char.IsAsciiDigit)) return false;
        name = parts[0];
        canonical = $"https://t.me/{name}";
        return true;
    }

    public static string OfPrivate(long id) => string.Create(CultureInfo.InvariantCulture, $"https://t.me/c/{id}");

    /// <summary>Accepts a private channel's address and links to its posts (<c>/c/123/45</c>).</summary>
    public static bool TryParsePrivate(string? url, out string canonical, out long id)
    {
        (canonical, id) = (string.Empty, 0);
        if (!IsTelegramHost(url)) return false;
        var parts = new Uri(url!.Trim()).AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length is < 2 or > 4 || parts[0] is not ("c" or "C") || !parts[1..].All(p => p.All(char.IsAsciiDigit))) return false;
        if (!long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out id) || id == 0) return false;
        canonical = OfPrivate(id);
        return true;
    }

    [GeneratedRegex(@"\A[A-Za-z0-9_-]{8,64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex InviteKey();

    /// <summary>The key in an invitation link. Digits only after the plus sign is a phone number, not an invitation.</summary>
    public static bool TryParseInvite(string? link, out string key)
    {
        key = string.Empty;
        var url = link?.Trim() ?? "";
        if (!url.Contains("://", StringComparison.Ordinal)) url = "https://" + url;
        if (!IsTelegramHost(url)) return false;
        var parts = new Uri(url).AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var found = parts switch
        {
            [['+', .. var rest]] when !rest.All(char.IsAsciiDigit) => rest,
            [var word, var rest] when word.Equals("joinchat", StringComparison.OrdinalIgnoreCase) => rest,
            _ => "",
        };
        if (!InviteKey().IsMatch(found)) return false;
        key = found;
        return true;
    }
}
