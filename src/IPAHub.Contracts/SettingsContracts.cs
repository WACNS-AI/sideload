namespace IPAHub.Contracts.Admin;

// Settings admin API (/api/v1/admin/settings, /api/v1/admin/system/restart). Only settings in the server's code
// registry are listed or editable; internal SystemSettings rows (the rollback pin, shrink acceptances) never appear here.
// A shrink acceptance is written only by POST /api/v1/admin/sources/{id}/accept-shrink.
// Reads need admin.read; saves, resets and the restart need admin.owner. Every mutation carries a reason (3..1000
// characters) and is audited with the value before and after.

/// <summary>One registry setting with its effective value.
/// <c>Type</c> is one of <see cref="SettingTypes"/>; <c>Applies</c> is <see cref="SettingApplies.Live"/> (consumers see a
/// change within about 15 seconds) or <see cref="SettingApplies.Restart"/> (takes effect after the next restart);
/// <c>Source</c> is one of <see cref="SettingSources"/>: where <c>CurrentValue</c> comes from (database row, configuration
/// file or environment, or the code default). <c>Version</c> is the database row's version, 0 when there is no row: send it
/// back as <c>ExpectedVersion</c>. <c>Min</c>/<c>Max</c> are inclusive bounds of numeric settings; <c>AllowedValues</c> lists
/// the choices of an enum setting. A <c>Sensitive</c> setting shows <see cref="SettingValues.Hidden"/> instead of its value.
/// </summary>
public sealed record SettingDefinitionDto(
    string Key,
    string Group,
    string Label,
    string Description,
    string Type,
    string DefaultValue,
    string? Min,
    string? Max,
    IReadOnlyList<string>? AllowedValues,
    string Applies,
    string CurrentValue,
    string Source,
    int Version,
    DateTimeOffset? UpdatedAt,
    string? UpdatedBy,
    bool Sensitive,
    bool OwnerOnly);

/// <summary>GET /admin/settings. <c>RestartPending</c> is true when a database value of a restart-only setting changed
/// after this process loaded its settings; <c>RestartPendingKeys</c> names those settings.</summary>
public sealed record SettingsPageDto(IReadOnlyList<SettingDefinitionDto> Settings, bool RestartPending, IReadOnlyList<string> RestartPendingKeys);

/// <summary>PUT /admin/settings: stores a database value. <c>ExpectedVersion</c> is the version from the settings page
/// (0 when the setting has no database row yet); 409 when it no longer matches.</summary>
public sealed record SaveSettingRequest(string Key, string Value, int ExpectedVersion, string Reason);

/// <summary>POST /admin/settings/reset: deletes the database value, so the setting returns to its configuration or
/// default value. 409 when <c>ExpectedVersion</c> no longer matches.</summary>
public sealed record ResetSettingRequest(string Key, int ExpectedVersion, string Reason);

/// <summary>POST /admin/system/restart: stops the application gracefully; the container restart policy starts it again.</summary>
public sealed record RestartRequest(string Reason);

/// <summary>202 answer of POST /admin/system/restart.</summary>
public sealed record RestartResponse(bool Restarting);

/// <summary>POST /admin/sources/{id}/accept-shrink (admin.owner): accepts the suspicious shrink of one source now.
/// <c>ContentHash</c> is the 64-character hexadecimal hash of the exact document to accept, as shown in the
/// <c>suspicious_shrink</c> rejection message and the fetch history; the next fetch of that document is applied. Audited
/// as <c>source.accept_shrink</c>. 404 for an unknown source.</summary>
public sealed record AcceptShrinkRequest(string ContentHash, string Reason);

/// <summary>200 answer of POST /admin/sources/{id}/accept-shrink. <c>FetchQueued</c> is true when an immediate fetch was
/// queued (approved, polled sources only); otherwise the acceptance applies at the source's next fetch.</summary>
public sealed record ShrinkAcceptanceDto(long SourceId, string ContentHash, bool FetchQueued);

/// <summary>Values of <see cref="SettingDefinitionDto.Type"/>.</summary>
public static class SettingTypes
{
    public const string Int = "int";
    public const string Long = "long";
    public const string Double = "double";
    public const string Bool = "bool";
    public const string String = "string";
    public const string Enum = "enum";
    public const string DurationSeconds = "duration-seconds";

    public static IReadOnlyList<string> All { get; } = [Int, Long, Double, Bool, String, Enum, DurationSeconds];
}

/// <summary>Values of <see cref="SettingDefinitionDto.Applies"/>.</summary>
public static class SettingApplies
{
    public const string Live = "live";
    public const string Restart = "restart";
}

/// <summary>Values of <see cref="SettingDefinitionDto.Source"/>.</summary>
public static class SettingSources
{
    public const string Default = "default";
    public const string Config = "config";
    public const string Db = "db";
}

/// <summary>The <c>code</c> extension of the 400 validation problem the settings routes return.</summary>
public static class SettingErrorCodes
{
    public const string InvalidSetting = "invalid_setting";
}
