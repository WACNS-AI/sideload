using System.Diagnostics;
using Dapper;
using IPAHub.Application.Ports;
using IPAHub.Contracts.Admin;
using IPAHub.Infrastructure.Admin;
using IPAHub.Infrastructure.Persistence;
using Microsoft.Extensions.Configuration;
using MySqlConnector;

namespace IPAHub.Infrastructure.Settings;

/// <summary>Outcome of a settings use case. <see cref="Field"/> names the request field an Invalid outcome is about.</summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1000:Do not declare static members on generic types",
    Justification = "Typed factories read naturally at call sites, like AdminResult<T>.")]
public sealed record SettingsResult<T>(AdminStatus Status, T? Value, string? Error, string? Field)
{
    public static SettingsResult<T> Ok(T value) => new(AdminStatus.Ok, value, null, null);
    public static SettingsResult<T> Invalid(string error, string field) => new(AdminStatus.Invalid, default, error, field);
    public static SettingsResult<T> NotFound(string error) => new(AdminStatus.NotFound, default, error, null);
    public static SettingsResult<T> Conflict(string error) => new(AdminStatus.Conflict, default, error, null);
    public static SettingsResult<T> Forbidden(string error) => new(AdminStatus.Forbidden, default, error, null);
}

/// <summary>
/// Settings admin use cases: the settings page (registry settings with their effective value and where it comes from),
/// saving and resetting a database value with optimistic concurrency and an audit entry carrying the value before and
/// after, and the restart request. Only registry keys are read or written; other SystemSettings rows are never touched.
/// </summary>
public sealed class SettingsService(
    Db db,
    SettingsRegistry registry,
    IConfiguration config,
    IAuditLog audit,
    IApplicationRestarter restarter,
    TimeProvider clock)
{
    public const string UpdateAction = "settings.update";
    public const string ResetAction = "settings.reset";
    public const string RestartAction = "system.restart";
    public const string TargetType = "Setting";

    private static readonly Lazy<DateTimeOffset> ProcessStartedAt = new(() =>
    {
        using var p = Process.GetCurrentProcess();
        return new DateTimeOffset(p.StartTime.ToUniversalTime(), TimeSpan.Zero);
    });

    private sealed class Row
    {
        public string Key { get; set; } = "";
        public string Value { get; set; } = "";
        public int Version { get; set; }
        public DateTime UpdatedAt { get; set; }
        public string? UpdatedBy { get; set; }
    }

    private sealed record Effective(string Value, string Source);

    // ------------------------------------------------------------------ read

    public async Task<SettingsPageDto> GetPageAsync(CancellationToken ct)
    {
        var rows = await ReadRowsAsync(ct);
        var settings = registry.Definitions.Select(d => ToDto(d, rows.GetValueOrDefault(d.Key))).ToList();
        var pending = PendingKeys(rows);
        return new SettingsPageDto(settings, pending.Count > 0, pending);
    }

    /// <summary>
    /// Restart-only settings whose database value differs from the one this process started with (a save or a reset
    /// after start-up). Without a database layer, a row changed after the process started; when the start-up load
    /// failed, every database value (none of them is applied).
    /// </summary>
    private List<string> PendingKeys(IReadOnlyDictionary<string, Row> rows)
    {
        var layer = SystemSettingsConfiguration.Find(config);
        var pending = new List<string>();
        foreach (var d in registry.Definitions.Where(d => !d.Live))
        {
            var row = rows.GetValueOrDefault(d.Key);
            var now = row is not null && SettingsRegistry.Check(d, row.Value, clamp: true) is { Ok: true } check ? check.Value : null;
            var isPending = layer switch
            {
                null => row is not null && AdminSupport.Utc(row.UpdatedAt) > ProcessStartedAt.Value,
                { StartupValues: null } => now is not null,
                { StartupValues: var started } => !string.Equals(started.GetValueOrDefault(d.Key), now, StringComparison.Ordinal),
            };
            if (isPending) pending.Add(d.Key);
        }

        return pending;
    }

    // ------------------------------------------------------------------ save

    /// <summary>Stores a database value. ExpectedVersion is the row version (0 when there is no row yet).
    /// Without <paramref name="isOwner"/> (an API key) an owner-only setting is refused.</summary>
    public async Task<SettingsResult<SettingDefinitionDto>> SaveAsync(SaveSettingRequest? req, AdminActor actor, bool isOwner, CancellationToken ct)
    {
        if (req is null) return SettingsResult<SettingDefinitionDto>.Invalid("A request body is required.", "body");
        if (AdminValidation.CheckReason(req.Reason) is { } reasonError) return SettingsResult<SettingDefinitionDto>.Invalid(reasonError, "reason");
        if (registry.Find(req.Key) is not { } d) return SettingsResult<SettingDefinitionDto>.NotFound(UnknownKey(req.Key));
        if (d.OwnerOnly && !isOwner) return SettingsResult<SettingDefinitionDto>.Forbidden($"Only a signed-in owner can change '{d.Key}'.");
        if (req.ExpectedVersion < 0)
            return SettingsResult<SettingDefinitionDto>.Invalid("expectedVersion must be 0 (no stored value yet) or the current version.", "expectedVersion");
        var check = SettingsRegistry.Check(d, req.Value);
        if (!check.Ok) return SettingsResult<SettingDefinitionDto>.Invalid($"{d.Label}: {check.Error}", "value");
        var value = check.Value!;

        var now = clock.GetUtcNow();
        Row written;
        try
        {
            written = await db.InTransactionAsync(async (c, tx) =>
            {
                var current = await LockRowAsync(c, tx, d.Key, ct);
                var currentVersion = current?.Version ?? 0;
                if (currentVersion != req.ExpectedVersion)
                    throw AdminRejection.Conflict($"Setting '{d.Key}' is at version {currentVersion}, not {req.ExpectedVersion}; reload and retry.");

                var others = await ReadRowsAsync(c, tx, ct);
                if (registry.CheckRelations(d.Key, value, other => EffectiveValue(other, others.GetValueOrDefault(other.Key)).Value) is { } relationError)
                    throw AdminRejection.Invalid(relationError);

                var before = EffectiveValue(d, current);
                if (current is null)
                    await c.ExecuteAsync(new CommandDefinition(
                        "INSERT INTO SystemSettings (`Key`, Value, Version, UpdatedAt, UpdatedBy) VALUES (@key, @value, 1, @now, @by)",
                        new { key = d.Key, value, now = now.UtcDateTime, by = actor.Name }, tx, cancellationToken: ct));
                else
                    await c.ExecuteAsync(new CommandDefinition(
                        "UPDATE SystemSettings SET Value = @value, Version = Version + 1, UpdatedAt = @now, UpdatedBy = @by WHERE `Key` = @key AND Version = @expected",
                        new { key = d.Key, value, now = now.UtcDateTime, by = actor.Name, expected = req.ExpectedVersion }, tx, cancellationToken: ct));
                var after = await c.QuerySingleAsync<Row>(new CommandDefinition(
                    "SELECT `Key`, Value, Version, UpdatedAt, UpdatedBy FROM SystemSettings WHERE `Key` = @key", new { key = d.Key }, tx, cancellationToken: ct));
                await audit.AuditAsync(c, tx, actor, UpdateAction, TargetType, d.Key, req.Reason,
                    AuditView(d, before, currentVersion), AuditView(d, new Effective(value, SettingSources.Db), after.Version), now);
                return after;
            }, ct);
        }
        catch (AdminRejection r)
        {
            return Rejected<SettingDefinitionDto>(r);
        }
        catch (MySqlException ex) when (AdminSupport.IsDuplicateKey(ex))
        {
            return SettingsResult<SettingDefinitionDto>.Conflict($"Setting '{d.Key}' was saved concurrently; reload and retry.");
        }

        return SettingsResult<SettingDefinitionDto>.Ok(ToDto(d, written));
    }

    // ------------------------------------------------------------------ reset

    /// <summary>Deletes the database value; the setting returns to its configuration or default value. Resetting a setting
    /// that has no database value (ExpectedVersion 0) changes nothing. Like a save, the value it returns to must satisfy
    /// the cross-setting rules (<see cref="SettingsRegistry.Relations"/>); otherwise 400 on the field <c>key</c>.</summary>
    public async Task<SettingsResult<SettingDefinitionDto>> ResetAsync(ResetSettingRequest? req, AdminActor actor, bool isOwner, CancellationToken ct)
    {
        if (req is null) return SettingsResult<SettingDefinitionDto>.Invalid("A request body is required.", "body");
        if (AdminValidation.CheckReason(req.Reason) is { } reasonError) return SettingsResult<SettingDefinitionDto>.Invalid(reasonError, "reason");
        if (registry.Find(req.Key) is not { } d) return SettingsResult<SettingDefinitionDto>.NotFound(UnknownKey(req.Key));
        if (d.OwnerOnly && !isOwner) return SettingsResult<SettingDefinitionDto>.Forbidden($"Only a signed-in owner can change '{d.Key}'.");
        if (req.ExpectedVersion < 0)
            return SettingsResult<SettingDefinitionDto>.Invalid("expectedVersion must be 0 (no stored value) or the current version.", "expectedVersion");

        var now = clock.GetUtcNow();
        try
        {
            await db.InTransactionAsync(async (c, tx) =>
            {
                var current = await LockRowAsync(c, tx, d.Key, ct);
                var currentVersion = current?.Version ?? 0;
                if (currentVersion != req.ExpectedVersion)
                    throw AdminRejection.Conflict($"Setting '{d.Key}' is at version {currentVersion}, not {req.ExpectedVersion}; reload and retry.");
                if (current is null) return 0;

                // The value the setting falls back to must satisfy the same cross-setting rules a save does (for example
                // resetting the Offline threshold below a Degraded threshold stored in the database).
                var fallback = EffectiveValue(d, null);
                var others = await ReadRowsAsync(c, tx, ct);
                if (registry.CheckRelations(d.Key, fallback.Value, other => EffectiveValue(other, others.GetValueOrDefault(other.Key)).Value) is { } relationError)
                    throw AdminRejection.Invalid($"Reset would set {d.Label} to {fallback.Value}: {relationError} Change the other setting first.");

                var before = EffectiveValue(d, current);
                await c.ExecuteAsync(new CommandDefinition("DELETE FROM SystemSettings WHERE `Key` = @key AND Version = @expected",
                    new { key = d.Key, expected = req.ExpectedVersion }, tx, cancellationToken: ct));
                await audit.AuditAsync(c, tx, actor, ResetAction, TargetType, d.Key, req.Reason,
                    AuditView(d, before, currentVersion), AuditView(d, EffectiveValue(d, null), 0), now);
                return 1;
            }, ct);
        }
        catch (AdminRejection r)
        {
            return Rejected<SettingDefinitionDto>(r, invalidField: "key");
        }

        return SettingsResult<SettingDefinitionDto>.Ok(ToDto(d, null));
    }

    // ------------------------------------------------------------------ restart

    /// <summary>Audits the request, then asks the host to stop gracefully (the container restart policy starts it again).</summary>
    public async Task<SettingsResult<RestartResponse>> RestartAsync(RestartRequest? req, AdminActor actor, CancellationToken ct)
    {
        if (req is null) return SettingsResult<RestartResponse>.Invalid("A request body is required.", "body");
        if (AdminValidation.CheckReason(req.Reason) is { } reasonError) return SettingsResult<RestartResponse>.Invalid(reasonError, "reason");
        var pending = PendingKeys(await ReadRowsAsync(ct));
        await audit.AuditAsync(actor, RestartAction, "System", null, req.Reason, new { restartPendingKeys = pending }, new { restarting = true },
            clock.GetUtcNow());
        restarter.RequestRestart();
        return SettingsResult<RestartResponse>.Ok(new RestartResponse(true));
    }

    // ------------------------------------------------------------------ helpers

    private SettingDefinitionDto ToDto(SettingDefinition d, Row? row)
    {
        var effective = EffectiveValue(d, row);
        return new SettingDefinitionDto(d.Key, d.Group, d.Label, d.Description, d.TypeName, d.Sensitive ? SettingValues.Hidden : d.DefaultValue, d.Min,
            d.Max, d.AllowedValues, d.Applies, d.Sensitive ? SettingValues.Hidden : effective.Value, effective.Source, row?.Version ?? 0,
            row is null ? null : AdminSupport.Utc(row.UpdatedAt), row?.UpdatedBy, d.Sensitive, d.OwnerOnly);
    }

    /// <summary>The value a setting has with <paramref name="row"/> as its database value: a valid row (clamped like the
    /// configuration layer does), else the configuration files and environment, else the code default.</summary>
    private Effective EffectiveValue(SettingDefinition d, Row? row)
    {
        if (row is not null && SettingsRegistry.Check(d, row.Value, clamp: true) is { Ok: true } check) return new Effective(check.Value!, SettingSources.Db);
        return SettingsLayers.LowerValue(config, d) is { } lower
            ? new Effective(lower, SettingSources.Config)
            : new Effective(d.DefaultValue, SettingSources.Default);
    }

    private static object AuditView(SettingDefinition d, Effective e, int version) =>
        new { value = d.Sensitive ? SettingValues.Hidden : e.Value, source = e.Source, version };

    private static string UnknownKey(string? key)
    {
        var k = key?.Trim() ?? "";
        return AdminValidation.IsValidSettingKey(k) ? $"Setting '{k}' does not exist or cannot be changed here." : "Unknown setting.";
    }

    private static SettingsResult<T> Rejected<T>(AdminRejection r, string invalidField = "value") => r.Status switch
    {
        AdminStatus.Invalid => SettingsResult<T>.Invalid(r.Message, invalidField),
        AdminStatus.NotFound => SettingsResult<T>.NotFound(r.Message),
        _ => SettingsResult<T>.Conflict(r.Message),
    };

    private static Task<Row?> LockRowAsync(MySqlConnection c, MySqlTransaction tx, string key, CancellationToken ct) =>
        c.QuerySingleOrDefaultAsync<Row?>(new CommandDefinition(
            "SELECT `Key`, Value, Version, UpdatedAt, UpdatedBy FROM SystemSettings WHERE `Key` = @key FOR UPDATE", new { key }, tx, cancellationToken: ct));

    private async Task<IReadOnlyDictionary<string, Row>> ReadRowsAsync(CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        return await ReadRowsAsync(c, null, ct);
    }

    /// <summary>Rows of registry keys, by the registry's spelling of the key.</summary>
    private async Task<IReadOnlyDictionary<string, Row>> ReadRowsAsync(MySqlConnection c, MySqlTransaction? tx, CancellationToken ct)
    {
        var rows = await c.QueryAsync<Row>(new CommandDefinition("SELECT `Key`, Value, Version, UpdatedAt, UpdatedBy FROM SystemSettings WHERE `Key` IN @keys",
            new { keys = registry.Keys }, tx, cancellationToken: ct));
        var byKey = new Dictionary<string, Row>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in rows)
            if (registry.Find(r.Key) is { } d)
                byKey[d.Key] = r;
        return byKey;
    }
}
