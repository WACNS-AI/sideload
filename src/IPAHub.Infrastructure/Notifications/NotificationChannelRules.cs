using System.Text.RegularExpressions;
using IPAHub.Contracts.Admin;

namespace IPAHub.Infrastructure.Notifications;

/// <summary>
/// Input rules for notification channels written through the admin API. Pure, so they are unit-tested without a
/// database. Stricter than the sender (which also has to accept secrets configured by hand), so a secret stored through
/// the API always has the shape the sender accepts. Error messages never contain the submitted secret.
/// </summary>
public static partial class NotificationChannelRules
{
    public const int SecretMax = NotificationLimits.SecretMax;
    /// <summary>NotificationChannels.Name is VARCHAR(100), narrower than the general admin name limit (200).</summary>
    public const int NameMax = NotificationLimits.NameMax;
    public const int TargetMax = NotificationLimits.TargetMax;
    public const int HintLength = 4;

    /// <summary>Hosts a Discord webhook may point at.</summary>
    public static readonly IReadOnlySet<string> DiscordHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "discord.com", "discordapp.com" };

    [GeneratedRegex(@"^[0-9]{5,12}:[A-Za-z0-9_-]{30,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex TelegramTokenPattern();

    [GeneratedRegex(@"^(-?[0-9]{1,20}|@[A-Za-z][A-Za-z0-9_]{4,31})$", RegexOptions.CultureInvariant)]
    private static partial Regex TelegramChatPattern();

    [GeneratedRegex(@"^/api/webhooks/[0-9]{1,25}/[A-Za-z0-9_-]{20,100}$", RegexOptions.CultureInvariant)]
    private static partial Regex DiscordPathPattern();

    public static bool IsTelegramToken(string? secret) => secret is not null && TelegramTokenPattern().IsMatch(secret);

    public static bool IsTelegramChat(string? target) => target is not null && TelegramChatPattern().IsMatch(target);

    /// <summary>https, default port, no user info, query or fragment, host discord.com or discordapp.com, path
    /// /api/webhooks/{id}/{token}.</summary>
    public static bool IsDiscordWebhook(string? secret) =>
        secret is not null && Uri.TryCreate(secret, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort
        && string.IsNullOrEmpty(uri.UserInfo) && string.IsNullOrEmpty(uri.Query) && string.IsNullOrEmpty(uri.Fragment) && DiscordHosts.Contains(uri.Host)
        && !secret.Contains('?') && !secret.Contains('#') && DiscordPathPattern().IsMatch(uri.AbsolutePath);

    /// <summary>"…" and the last four characters: enough to tell two secrets apart, far too little to use one.</summary>
    public static string Hint(string secret) => secret.Length <= HintLength * 2 ? "…" : "…" + secret[^HintLength..];

    /// <summary>The canonical kind, or null when it is not one of <see cref="NotificationChannelKinds.All"/>.</summary>
    public static string? CanonicalKind(string? kind) =>
        NotificationChannelKinds.All.FirstOrDefault(k => k.Equals(kind?.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>Null when the name is non-empty and fits the column (at most <see cref="NameMax"/> characters after
    /// trimming), otherwise an error message.</summary>
    public static string? CheckName(string? name)
    {
        var n = name?.Trim();
        if (string.IsNullOrEmpty(n)) return "The name must not be empty.";
        return n.Length > NameMax ? $"The name must be at most {NameMax} characters." : null;
    }

    /// <summary>Null when the secret suits the kind, otherwise an error message (without the secret).</summary>
    public static string? CheckSecret(string kind, string? secret)
    {
        if (string.IsNullOrWhiteSpace(secret)) return "The secret is required.";
        if (secret.Length > SecretMax) return $"The secret must be at most {SecretMax} characters.";
        return kind switch
        {
            NotificationChannelKinds.Telegram when !IsTelegramToken(secret) =>
                "The secret must be a Telegram bot token (digits, a colon and 30-64 letters, digits, '-' or '_').",
            NotificationChannelKinds.Discord when !IsDiscordWebhook(secret) =>
                "The secret must be a Discord webhook URL: https://discord.com/api/webhooks/{id}/{token} (or discordapp.com), without query or fragment.",
            _ => null,
        };
    }

    /// <summary>Null when the target suits the kind, otherwise an error message. Telegram needs a chat; Discord takes none.</summary>
    public static string? CheckTarget(string kind, string? target)
    {
        if (kind == NotificationChannelKinds.Discord)
            return string.IsNullOrWhiteSpace(target) ? null : "A Discord channel takes no target: the webhook URL decides where messages go.";
        if (string.IsNullOrWhiteSpace(target)) return "A Telegram channel needs a target chat (a numeric chat id such as -100123, or @channelname).";
        return target.Length <= TargetMax && IsTelegramChat(target)
            ? null
            : "The target must be a Telegram chat id (-?digits, at most 20) or @name (5-32 letters, digits or '_').";
    }

    /// <summary>The target as stored: trimmed, or null for none.</summary>
    public static string? NormalizeTarget(string? target) => string.IsNullOrWhiteSpace(target) ? null : target.Trim();

    /// <summary>
    /// The events in canonical spelling, distinct and in <see cref="NotificationEvents.All"/> order, or an error message
    /// when one is unknown. An empty list is allowed (the channel receives nothing until events are added).
    /// </summary>
    public static (IReadOnlyList<string>? Events, string? Error) CheckEvents(IReadOnlyList<string>? events)
    {
        if (events is null) return (null, "events is required (use [] for none).");
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var e in events)
        {
            var canonical = NotificationEvents.All.FirstOrDefault(k => k.Equals(e?.Trim(), StringComparison.OrdinalIgnoreCase));
            if (canonical is null)
                return (null, $"Unknown event '{Cap(e, 64)}'; known events: {string.Join(", ", NotificationEvents.All)}.");
            set.Add(canonical);
        }

        return (NotificationEvents.All.Where(set.Contains).ToList(), null);
    }

    /// <summary>True when a free-text field contains the secret (or a long enough piece of it to matter).</summary>
    public static bool Leaks(string? text, string? secret)
    {
        if (string.IsNullOrEmpty(text) || string.IsNullOrWhiteSpace(secret)) return false;
        var s = secret.Trim();
        if (text.Contains(s, StringComparison.Ordinal)) return true;
        // The token part alone (after the Telegram ':' or the last '/' of a webhook URL) is the actual credential.
        var cut = Math.Max(s.LastIndexOf(':'), s.LastIndexOf('/'));
        var credential = cut >= 0 ? s[(cut + 1)..] : s;
        return credential.Length >= 16 && text.Contains(credential, StringComparison.Ordinal);
    }

    private static string Cap(string? s, int max) => s is null ? "" : s.Length <= max ? s : s[..max];
}
