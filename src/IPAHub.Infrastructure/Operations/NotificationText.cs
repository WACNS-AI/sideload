using System.Text;
using System.Text.RegularExpressions;
using IPAHub.Domain;

namespace IPAHub.Infrastructure.Operations;

/// <summary>Event types emitted by the incident code (the same values as the admin contract's
/// <see cref="Contracts.Admin.NotificationEvents"/>) and the subscription wildcards that match them.</summary>
public static class NotificationEvents
{
    public const string IncidentOpened = Contracts.Admin.NotificationEvents.IncidentOpened;
    public const string IncidentResolved = Contracts.Admin.NotificationEvents.IncidentResolved;
    /// <summary>Subscription wildcards: every incident event, or every event.</summary>
    public const string AnyIncident = "incident.*";
    public const string Any = "*";

    public static string[] MatchingSubscriptions(string eventType) =>
        eventType.StartsWith("incident.", StringComparison.Ordinal) ? [eventType, AnyIncident, Any] : [eventType, Any];
}

/// <summary>
/// Text that leaves the system for Telegram/Discord (spec §15: no private metadata to notification providers). Plain
/// text only (no Telegram parse mode, Discord mentions disabled); control characters removed; URLs reduced to scheme,
/// host and path (query strings and fragments can carry signed tokens); everything length-capped.
/// </summary>
public static partial class NotificationText
{
    public const int TelegramMax = 4096;
    public const int DiscordMax = 2000;

    [GeneratedRegex(@"[a-zA-Z][a-zA-Z0-9+.-]{1,15}://[^\s<>""']+", RegexOptions.CultureInvariant)]
    private static partial Regex Url();

    public static string Sanitize(string? text, int maxLength)
    {
        if (string.IsNullOrEmpty(text) || maxLength <= 0) return string.Empty;
        var sb = new StringBuilder(Math.Min(text.Length, maxLength + 16));
        foreach (var ch in text)
        {
            if (ch == '\n' || !char.IsControl(ch) && !IsInvisibleFormat(ch)) sb.Append(ch);
            else if (ch is '\t' or '\r') sb.Append(' ');
        }

        var cleaned = Url().Replace(sb.ToString(), m => StripQuery(m.Value));
        return Cap(cleaned.Trim(), maxLength);
    }

    /// <summary>The message for an incident event. Only kind, severity, our own generated title and times are used.</summary>
    public static (string Title, string Body) ForIncident(string eventType, string kind, IncidentSeverity severity, string title, DateTimeOffset at)
    {
        var verb = eventType == NotificationEvents.IncidentResolved ? "Resolved" : "Open";
        var head = Sanitize($"[IPAHub] {severity} incident {verb.ToLowerInvariant()}: {title}", 300);
        var body = Sanitize(
            $"{head}\nKind: {kind}\nSeverity: {severity}\nState: {verb}\nAt: {at.UtcDateTime:yyyy-MM-dd HH:mm} UTC", 4000);
        return (head, body);
    }

    private static string StripQuery(string url)
    {
        var redacted = UrlCanonicalizer.Redact(url);
        // Redact keeps "?…" as a marker; drop it entirely along with any fragment.
        var cut = redacted.IndexOfAny(['?', '#']);
        return cut < 0 ? redacted : redacted[..cut];
    }

    /// <summary>Zero-width, bidi-override and line/paragraph separator characters: invisible, and able to disguise text.</summary>
    private static bool IsInvisibleFormat(char ch) =>
        char.GetUnicodeCategory(ch) is System.Globalization.UnicodeCategory.Format or System.Globalization.UnicodeCategory.LineSeparator
            or System.Globalization.UnicodeCategory.ParagraphSeparator;

    internal static string Cap(string s, int max)
    {
        if (s.Length <= max) return s;
        var cut = max - 1;
        if (cut > 0 && char.IsHighSurrogate(s[cut - 1])) cut--;
        return s[..cut] + "…";
    }
}

/// <summary>Retry schedule for outbox deliveries: 1, 2, 4 … minutes, capped at 6 h, at most 8 attempts (spec §15).</summary>
public static class NotificationBackoff
{
    public static readonly TimeSpan Cap = TimeSpan.FromHours(6);

    public static TimeSpan After(int attempts, TimeSpan? retryAfter = null)
    {
        var exp = Math.Clamp(attempts - 1, 0, 20);
        var delay = TimeSpan.FromTicks((long)Math.Min(Cap.Ticks, TimeSpan.FromMinutes(1).Ticks * Math.Pow(2, exp)));
        if (retryAfter is { } ra && ra > delay) delay = ra > Cap ? Cap : ra;
        return delay;
    }

    public static bool Exhausted(int attempts, int maxAttempts) => attempts >= maxAttempts;
}
