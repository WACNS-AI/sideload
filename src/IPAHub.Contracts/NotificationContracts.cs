namespace IPAHub.Contracts.Admin;

// Notification channels (/api/v1/admin/notifications/channels). The channel secret (Telegram bot token or Discord webhook
// URL) is write-only: it is accepted by create and update, stored encrypted, and never returned, logged or audited.

/// <summary>Length limits of notification channel fields, shared by the server rules and the admin UI contract.</summary>
public static class NotificationLimits
{
    /// <summary>NotificationChannels.Name is VARCHAR(100), narrower than the general admin name limit (<see cref="AdminLimits.NameMax"/>).</summary>
    public const int NameMax = 100;
    /// <summary>Longest Telegram target (chat id or @name) accepted before the shape check.</summary>
    public const int TargetMax = 200;
    /// <summary>Longest channel secret (bot token or webhook URL).</summary>
    public const int SecretMax = 512;
}

/// <summary>
/// A Telegram or Discord channel. <c>Kind</c> is one of <see cref="NotificationChannelKinds"/>. <c>HasSecret</c> says a
/// secret is stored in the database (it may still fail to decrypt if the key ring was lost: delivery then reports
/// <c>secret_undecryptable</c> and the secret can be entered again). <c>SecretHint</c> is "…" plus the last four
/// characters of the stored secret. <c>SecretRef</c> is the legacy configuration key used as a fallback, read-only.
/// <c>Events</c> are names from <see cref="NotificationEvents"/>.
/// </summary>
public sealed record ChannelDto(
    long Id,
    string Kind,
    string Name,
    string? Target,
    bool Enabled,
    bool HasSecret,
    string? SecretHint,
    DateTimeOffset? SecretUpdatedAt,
    string? SecretRef,
    IReadOnlyList<string> Events,
    DateTimeOffset CreatedAt);

/// <summary>POST /notifications/channels (Owner). <c>Target</c> is the Telegram chat id (<c>-100123</c> or <c>@name</c>);
/// Discord takes none. <c>Secret</c> is the bot token or the webhook URL.</summary>
public sealed record CreateChannelRequest(string Kind, string Name, string? Target, string Secret, IReadOnlyList<string> Events, string Reason)
{
    /// <summary>Never prints the secret (records print every property by default).</summary>
    public override string ToString() =>
        $"CreateChannelRequest {{ Kind = {Kind}, Name = {Name}, Target = {Target}, Secret = {(string.IsNullOrEmpty(Secret) ? "<none>" : "<redacted>")}, Events = [{string.Join(", ", Events ?? [])}], Reason = {Reason} }}";
}

/// <summary>PATCH /notifications/channels/{id} (Owner). Null fields are left unchanged; <c>Secret</c> null keeps the
/// stored secret. <c>Events</c>, when given, replaces the channel's subscriptions. The kind cannot change.</summary>
public sealed record UpdateChannelRequest(string? Name, string? Target, string? Secret, bool? Enabled, IReadOnlyList<string>? Events, string Reason)
{
    /// <summary>Never prints the secret (records print every property by default).</summary>
    public override string ToString() =>
        $"UpdateChannelRequest {{ Name = {Name}, Target = {Target}, Secret = {(Secret is null ? "<unchanged>" : "<redacted>")}, Enabled = {Enabled}, Events = {(Events is null ? "<unchanged>" : "[" + string.Join(", ", Events) + "]")}, Reason = {Reason} }}";
}

/// <summary>POST /notifications/channels/{id}/test. <c>Error</c> is a short category such as <c>http_401</c>,
/// <c>secret_undecryptable</c> or <c>timeout</c>, never a URL or token.</summary>
public sealed record ChannelTestResultDto(bool Delivered, string? Error);

/// <summary>The events a channel can subscribe to: the event types the incident code emits.</summary>
public static class NotificationEvents
{
    public const string IncidentOpened = "incident.opened";
    public const string IncidentResolved = "incident.resolved";

    public static readonly IReadOnlyList<string> All = [IncidentOpened, IncidentResolved];
}
