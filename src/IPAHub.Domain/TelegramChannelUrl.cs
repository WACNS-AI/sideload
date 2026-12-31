using System.Text.RegularExpressions;

namespace IPAHub.Domain;

/// <summary>The address of a public Telegram channel: <c>https://t.me/{name}</c>, lower case, because Telegram names are not
/// case-sensitive. Invitation links (<c>t.me/+…</c>, <c>t.me/joinchat/…</c>) and links to private channels (<c>t.me/c/…</c>)
/// name no public channel.</summary>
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
}
