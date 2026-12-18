using System.Globalization;
using Dapper;
using IPAHub.Application.Ports;
using IPAHub.Contracts.Admin;
using IPAHub.Infrastructure.Admin;
using IPAHub.Infrastructure.Operations;
using IPAHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging;
using MySqlConnector;
using ContractEvents = IPAHub.Contracts.Admin.NotificationEvents;
using OpsEvents = IPAHub.Infrastructure.Operations.NotificationEvents;

namespace IPAHub.Infrastructure.Notifications;

/// <summary>
/// Notification channels managed from the admin API: list, create, update, delete and test-send. The secret (Telegram
/// bot token or Discord webhook URL) is write-only: encrypted with <see cref="NotificationChannelSecretProtector"/>
/// before it reaches the database, never returned (only a four-character hint), never logged and never audited (the
/// audit records <c>secretChanged: true</c>). Subscriptions are one row per channel and event; a channel's events are
/// replaced as a whole. Every change is audited in its own transaction and bumps <see cref="NotificationChannelChanges"/>
/// after the commit so the database outage alerter refreshes its cached channels.
/// </summary>
public sealed class NotificationChannelService(
    Db db,
    IAuditLog audit,
    NotificationSender sender,
    IDataProtectionProvider dataProtection,
    TimeProvider clock,
    ILogger<NotificationChannelService> log,
    NotificationChannelChanges? changes = null)
{
    public const string TargetType = "NotificationChannel";

    private readonly NotificationChannelSecretProtector _protector = new(dataProtection);
    private readonly NotificationChannelChanges _changes = changes ?? NotificationChannelChanges.Shared;

    private sealed class ChannelRow
    {
        public long Id { get; set; }
        public string Kind { get; set; } = "";
        public string Name { get; set; } = "";
        public string? SecretRef { get; set; }
        public long HasSecret { get; set; }
        public string? SecretHint { get; set; }
        public DateTime? SecretUpdatedAt { get; set; }
        public string? Target { get; set; }
        public bool IsEnabled { get; set; }
        public DateTime CreatedAt { get; set; }

        public string CanonicalKind => AdminValidation.Canonical(Kind, NotificationChannelKinds.All);
    }

    private sealed class SubscriptionRow
    {
        public long Id { get; set; }
        public long ChannelId { get; set; }
        public string EventType { get; set; } = "";
        public string? FilterJson { get; set; }
        public bool IsEnabled { get; set; }
    }

    private const string ChannelColumns =
        "Id, Kind, Name, SecretRef, (SecretCiphertext IS NOT NULL) AS HasSecret, SecretHint, SecretUpdatedAt, Target, IsEnabled, CreatedAt";

    // ------------------------------------------------------------------ read

    /// <summary>Every channel, ordered by id. Needs only the database (nothing is decrypted).</summary>
    public static async Task<IReadOnlyList<ChannelDto>> ListChannelsAsync(Db db, CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        var rows = (await c.QueryAsync<ChannelRow>(new CommandDefinition(
            $"SELECT {ChannelColumns} FROM NotificationChannels ORDER BY Id", cancellationToken: ct))).ToList();
        var subs = (await c.QueryAsync<SubscriptionRow>(new CommandDefinition(
            "SELECT Id, ChannelId, EventType, FilterJson, IsEnabled FROM Subscriptions WHERE IsEnabled = 1 ORDER BY Id", cancellationToken: ct))).ToList();
        var byChannel = subs.ToLookup(s => s.ChannelId);
        return rows.Select(r => ToDto(r, Events(byChannel[r.Id]))).ToList();
    }

    public Task<IReadOnlyList<ChannelDto>> ListAsync(CancellationToken ct) => ListChannelsAsync(db, ct);

    public async Task<AdminResult<ChannelDto>> GetAsync(long id, CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        var row = await LoadAsync(c, null, id, forUpdate: false, ct);
        if (row is null) return AdminResult<ChannelDto>.NotFound($"Notification channel {id} does not exist.");
        return AdminResult<ChannelDto>.Ok(ToDto(row, Events(await SubscriptionsAsync(c, null, id, forUpdate: false, ct))));
    }

    // ------------------------------------------------------------------ create

    public async Task<AdminResult<ChannelDto>> CreateAsync(CreateChannelRequest req, AdminActor actor, CancellationToken ct)
    {
        if (req is null) return AdminResult<ChannelDto>.Invalid("A request body is required.");
        if (AdminValidation.CheckReason(req.Reason) is { } reasonError) return AdminResult<ChannelDto>.Invalid(reasonError);
        var kind = NotificationChannelRules.CanonicalKind(req.Kind);
        if (kind is null) return AdminResult<ChannelDto>.Invalid($"kind must be one of: {string.Join(", ", NotificationChannelKinds.All)}.");
        if (AdminValidation.CheckName(req.Name) is { } nameError) return AdminResult<ChannelDto>.Invalid(nameError);
        var secret = req.Secret?.Trim();
        if (NotificationChannelRules.CheckSecret(kind, secret) is { } secretError) return AdminResult<ChannelDto>.Invalid(secretError);
        if (NotificationChannelRules.CheckTarget(kind, req.Target) is { } targetError) return AdminResult<ChannelDto>.Invalid(targetError);
        var (events, eventsError) = NotificationChannelRules.CheckEvents(req.Events);
        if (eventsError is not null) return AdminResult<ChannelDto>.Invalid(eventsError);
        if (LeakError(secret, req.Reason, req.Name, req.Target) is { } leak) return AdminResult<ChannelDto>.Invalid(leak);

        var now = clock.GetUtcNow();
        var name = req.Name.Trim();
        var target = NotificationChannelRules.NormalizeTarget(req.Target);
        var ciphertext = _protector.Protect(secret!);
        var hint = NotificationChannelRules.Hint(secret!);
        var dto = await db.InTransactionAsync(async (c, tx) =>
        {
            var id = await c.ExecuteScalarAsync<long>(new CommandDefinition("""
                INSERT INTO NotificationChannels (Kind, Name, SecretRef, SecretCiphertext, SecretHint, SecretUpdatedAt, Target, IsEnabled, CreatedAt, UpdatedAt)
                VALUES (@kind, @name, NULL, @ciphertext, @hint, @now, @target, 1, @now, @now);
                SELECT LAST_INSERT_ID();
                """, new { kind, name, ciphertext, hint, target, now = now.UtcDateTime }, tx, cancellationToken: ct));
            foreach (var e in events!)
                await InsertSubscriptionAsync(c, tx, id, e, null, now, ct);
            var row = (await LoadAsync(c, tx, id, forUpdate: false, ct))!;
            await audit.AuditAsync(c, tx, actor, "notification.channel.create", TargetType, Id(id), req.Reason, null,
                AuditView(row, events!, secretChanged: true), now);
            return ToDto(row, events!);
        }, ct);
        _changes.Bump();
        log.LogInformation("Notification channel {ChannelId} ({Kind}) created by {Actor}", dto.Id, kind, actor.Name);
        return AdminResult<ChannelDto>.Ok(dto);
    }

    // ------------------------------------------------------------------ update

    public async Task<AdminResult<ChannelDto>> UpdateAsync(long id, UpdateChannelRequest req, AdminActor actor, CancellationToken ct)
    {
        if (req is null) return AdminResult<ChannelDto>.Invalid("A request body is required.");
        if (AdminValidation.CheckReason(req.Reason) is { } reasonError) return AdminResult<ChannelDto>.Invalid(reasonError);
        if (req.Name is null && req.Target is null && req.Secret is null && req.Enabled is null && req.Events is null)
            return AdminResult<ChannelDto>.Invalid("Nothing to change: give at least one of name, target, secret, enabled or events.");
        if (req.Name is not null && AdminValidation.CheckName(req.Name) is { } nameError) return AdminResult<ChannelDto>.Invalid(nameError);
        IReadOnlyList<string>? events = null;
        if (req.Events is not null)
        {
            var (checkedEvents, eventsError) = NotificationChannelRules.CheckEvents(req.Events);
            if (eventsError is not null) return AdminResult<ChannelDto>.Invalid(eventsError);
            events = checkedEvents;
        }

        var secret = req.Secret?.Trim();
        if (req.Secret is not null && string.IsNullOrEmpty(secret))
            return AdminResult<ChannelDto>.Invalid("secret must not be empty; leave it out to keep the stored secret.");
        if (LeakError(secret, req.Reason, req.Name, req.Target) is { } leak) return AdminResult<ChannelDto>.Invalid(leak);

        var now = clock.GetUtcNow();
        ChannelDto dto;
        try
        {
            dto = await db.InTransactionAsync(async (c, tx) =>
            {
                var before = await LoadAsync(c, tx, id, forUpdate: true, ct) ?? throw AdminRejection.NotFound($"Notification channel {id} does not exist.");
                var kind = before.CanonicalKind;
                if ((secret is not null || req.Target is not null) && NotificationChannelRules.CanonicalKind(kind) is null)
                    throw AdminRejection.Invalid($"Channel kind '{kind}' is not supported; delete the channel and create a new one.");
                if (secret is not null && NotificationChannelRules.CheckSecret(kind, secret) is { } secretError) throw AdminRejection.Invalid(secretError);
                var target = before.Target;
                if (req.Target is not null)
                {
                    if (NotificationChannelRules.CheckTarget(kind, req.Target) is { } targetError) throw AdminRejection.Invalid(targetError);
                    target = NotificationChannelRules.NormalizeTarget(req.Target);
                }

                var subsBefore = await SubscriptionsAsync(c, tx, id, forUpdate: true, ct);
                var eventsBefore = Events(subsBefore.Where(s => s.IsEnabled));
                IReadOnlyList<string> eventsAfter = eventsBefore;
                if (events is not null && !events.ToHashSet(StringComparer.Ordinal).SetEquals(eventsBefore))
                {
                    await ReplaceSubscriptionsAsync(c, tx, id, subsBefore, events, now, ct);
                    eventsAfter = events;
                }

                await c.ExecuteAsync(new CommandDefinition("""
                    UPDATE NotificationChannels SET Name = @name, Target = @target, IsEnabled = @enabled, UpdatedAt = @now WHERE Id = @id
                    """, new { id, name = req.Name?.Trim() ?? before.Name, target, enabled = req.Enabled ?? before.IsEnabled, now = now.UtcDateTime }, tx,
                    cancellationToken: ct));
                if (secret is not null)
                    await c.ExecuteAsync(new CommandDefinition("""
                        UPDATE NotificationChannels SET SecretCiphertext = @ciphertext, SecretHint = @hint, SecretUpdatedAt = @now WHERE Id = @id
                        """, new { id, ciphertext = _protector.Protect(secret), hint = NotificationChannelRules.Hint(secret), now = now.UtcDateTime }, tx,
                        cancellationToken: ct));

                var after = (await LoadAsync(c, tx, id, forUpdate: false, ct))!;
                await audit.AuditAsync(c, tx, actor, "notification.channel.update", TargetType, Id(id), req.Reason,
                    AuditView(before, eventsBefore, secretChanged: null), AuditView(after, eventsAfter, secretChanged: secret is not null), now);
                return ToDto(after, eventsAfter);
            }, ct);
        }
        catch (AdminRejection r)
        {
            return r.ToResult<ChannelDto>();
        }

        _changes.Bump();
        log.LogInformation("Notification channel {ChannelId} updated by {Actor}", id, actor.Name);
        return AdminResult<ChannelDto>.Ok(dto);
    }

    // ------------------------------------------------------------------ delete

    /// <summary>Deletes the channel with its subscriptions and outbox rows (pending notifications to it are dropped).</summary>
    public async Task<AdminResult<bool>> DeleteAsync(long id, string? reason, AdminActor actor, CancellationToken ct)
    {
        if (AdminValidation.CheckReason(reason) is { } reasonError) return AdminResult<bool>.Invalid(reasonError);
        var now = clock.GetUtcNow();
        try
        {
            await db.InTransactionAsync(async (c, tx) =>
            {
                var before = await LoadAsync(c, tx, id, forUpdate: true, ct) ?? throw AdminRejection.NotFound($"Notification channel {id} does not exist.");
                var events = Events((await SubscriptionsAsync(c, tx, id, forUpdate: true, ct)).Where(s => s.IsEnabled));
                await c.ExecuteAsync(new CommandDefinition("DELETE FROM NotificationChannels WHERE Id = @id", new { id }, tx, cancellationToken: ct));
                await audit.AuditAsync(c, tx, actor, "notification.channel.delete", TargetType, Id(id), reason!, AuditView(before, events, secretChanged: null),
                    null, now);
                return 0;
            }, ct);
        }
        catch (AdminRejection r)
        {
            return r.ToResult<bool>();
        }

        _changes.Bump();
        log.LogInformation("Notification channel {ChannelId} deleted by {Actor}", id, actor.Name);
        return AdminResult<bool>.Ok(true);
    }

    // ------------------------------------------------------------------ test

    /// <summary>The fixed text of a test message: no actor, host or other private metadata (spec §15).</summary>
    public static string TestMessage(DateTimeOffset now) => string.Create(CultureInfo.InvariantCulture,
        $"[Sideload] Test notification: this channel is set up to receive Sideload alerts. Sent {now.UtcDateTime:yyyy-MM-dd HH:mm} UTC.");

    /// <summary>
    /// Sends <see cref="TestMessage"/> now, directly (not through the outbox), with the secret delivery would use: the
    /// stored one, else the configuration fallback. A failed delivery is a normal result (Delivered false and a short
    /// error category such as <c>secret_undecryptable</c> or <c>http_401</c>). Works on disabled channels. Audited.
    /// </summary>
    public async Task<AdminResult<ChannelTestResultDto>> TestAsync(long id, string? reason, AdminActor actor, CancellationToken ct)
    {
        if (AdminValidation.CheckReason(reason) is { } reasonError) return AdminResult<ChannelTestResultDto>.Invalid(reasonError);
        (string Kind, string? SecretRef, byte[]? Ciphertext, string? Target)? channel;
        await using (var c = await db.OpenAsync(ct))
            channel = await c.QuerySingleOrDefaultAsync<(string, string?, byte[]?, string?)?>(new CommandDefinition(
                "SELECT Kind, SecretRef, SecretCiphertext, Target FROM NotificationChannels WHERE Id = @id", new { id }, cancellationToken: ct));
        if (channel is not { } ch) return AdminResult<ChannelTestResultDto>.NotFound($"Notification channel {id} does not exist.");

        var now = clock.GetUtcNow();
        DeliveryResult result;
        var resolved = sender.Secrets.Resolve(ch.Ciphertext, ch.SecretRef);
        if (resolved.Value is null)
            result = new DeliveryResult(false, resolved.Error ?? NotificationSecretErrors.Missing);
        else
        {
            try
            {
                result = await sender.SendWithSecretAsync(ch.Kind, resolved.Value, ch.Target, TestMessage(now), ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                result = new DeliveryResult(false, ex.GetType().Name);
            }
        }

        if (!result.Success)
            log.LogWarning("Test notification to channel {ChannelId} failed: {Error}", id, result.Error);
        var dto = new ChannelTestResultDto(result.Success, result.Success ? null : result.Error);
        await audit.AuditAsync(actor, "notification.channel.test", TargetType, Id(id), reason!, null,
            new { dto.Delivered, dto.Error, SecretSource = resolved.Source.ToString(), resolved.StoredUnreadable }, now);
        return AdminResult<ChannelTestResultDto>.Ok(dto);
    }

    // ------------------------------------------------------------------ helpers

    private static async Task<ChannelRow?> LoadAsync(MySqlConnection c, MySqlTransaction? tx, long id, bool forUpdate, CancellationToken ct) =>
        await c.QuerySingleOrDefaultAsync<ChannelRow>(new CommandDefinition(
            $"SELECT {ChannelColumns} FROM NotificationChannels WHERE Id = @id" + (forUpdate ? " FOR UPDATE" : ""), new { id }, tx, cancellationToken: ct));

    private static async Task<List<SubscriptionRow>> SubscriptionsAsync(MySqlConnection c, MySqlTransaction? tx, long channelId, bool forUpdate,
        CancellationToken ct) =>
        (await c.QueryAsync<SubscriptionRow>(new CommandDefinition(
            "SELECT Id, ChannelId, EventType, FilterJson, IsEnabled FROM Subscriptions WHERE ChannelId = @channelId ORDER BY Id" +
            (forUpdate ? " FOR UPDATE" : ""), new { channelId }, tx, cancellationToken: ct))).ToList();

    private static Task<int> InsertSubscriptionAsync(MySqlConnection c, MySqlTransaction tx, long channelId, string eventType, string? filterJson,
        DateTimeOffset now, CancellationToken ct) =>
        c.ExecuteAsync(new CommandDefinition("""
            INSERT INTO Subscriptions (ChannelId, EventType, FilterJson, IsEnabled, CreatedAt) VALUES (@channelId, @eventType, @filterJson, 1, @now)
            """, new { channelId, eventType, filterJson, now = now.UtcDateTime }, tx, cancellationToken: ct));

    /// <summary>
    /// Makes the channel's subscriptions exactly <paramref name="events"/>: a row for a kept event stays (with its
    /// filter) and is enabled; wildcard rows written by hand (<c>*</c>, <c>incident.*</c>) and rows for other events are
    /// removed; a new event takes the filter of the wildcard row that covered it, so narrowing a wildcard keeps its filter.
    /// </summary>
    private static async Task ReplaceSubscriptionsAsync(MySqlConnection c, MySqlTransaction tx, long channelId, List<SubscriptionRow> existing,
        IReadOnlyList<string> events, DateTimeOffset now, CancellationToken ct)
    {
        var wanted = events.ToHashSet(StringComparer.Ordinal);
        var kept = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in existing)
        {
            if (wanted.Contains(row.EventType))
            {
                kept.Add(row.EventType);
                if (!row.IsEnabled)
                    await c.ExecuteAsync(new CommandDefinition("UPDATE Subscriptions SET IsEnabled = 1 WHERE Id = @Id", new { row.Id }, tx, cancellationToken: ct));
                continue;
            }

            await c.ExecuteAsync(new CommandDefinition("DELETE FROM Subscriptions WHERE Id = @Id", new { row.Id }, tx, cancellationToken: ct));
        }

        foreach (var e in events.Where(e => !kept.Contains(e)))
        {
            var covering = existing.Where(r => r.IsEnabled && r.EventType != e && OpsEvents.MatchingSubscriptions(e).Contains(r.EventType))
                .OrderBy(r => r.EventType == OpsEvents.Any ? 1 : 0).ThenBy(r => r.Id).FirstOrDefault();
            await InsertSubscriptionAsync(c, tx, channelId, e, covering?.FilterJson, now, ct);
        }
    }

    /// <summary>
    /// The events enabled subscriptions deliver, in <see cref="ContractEvents.All"/> order: wildcard rows written by
    /// hand count as every event they match; unknown event types written by hand are listed as they are, after the rest.
    /// </summary>
    private static List<string> Events(IEnumerable<SubscriptionRow> enabled)
    {
        var types = enabled.Where(s => s.IsEnabled).Select(s => s.EventType).ToHashSet(StringComparer.Ordinal);
        var known = ContractEvents.All.Where(e => OpsEvents.MatchingSubscriptions(e).Any(types.Contains));
        var unknown = types.Where(t => t != OpsEvents.Any && t != OpsEvents.AnyIncident && !ContractEvents.All.Contains(t)).Order(StringComparer.Ordinal);
        return known.Concat(unknown).ToList();
    }

    private static ChannelDto ToDto(ChannelRow r, IReadOnlyList<string> events) => new(
        r.Id, r.CanonicalKind, r.Name, r.Target, r.IsEnabled, r.HasSecret != 0, r.HasSecret != 0 ? r.SecretHint : null, AdminSupport.Utc(r.SecretUpdatedAt),
        string.IsNullOrWhiteSpace(r.SecretRef) ? null : r.SecretRef, events, AdminSupport.Utc(r.CreatedAt));

    /// <summary>What the audit log records about a channel: never the secret, its ciphertext or its hint.</summary>
    private static object AuditView(ChannelRow r, IReadOnlyList<string> events, bool? secretChanged) => new
    {
        Kind = r.CanonicalKind,
        r.Name,
        r.Target,
        Enabled = r.IsEnabled,
        HasSecret = r.HasSecret != 0,
        SecretUpdatedAt = AdminSupport.Utc(r.SecretUpdatedAt),
        r.SecretRef,
        Events = events,
        SecretChanged = secretChanged,
    };

    private static string? LeakError(string? secret, string? reason, string? name, string? target)
    {
        if (string.IsNullOrEmpty(secret)) return null;
        if (NotificationChannelRules.Leaks(reason, secret)) return "Do not paste the secret into the reason.";
        if (NotificationChannelRules.Leaks(name, secret)) return "Do not paste the secret into the name.";
        if (NotificationChannelRules.Leaks(target, secret)) return "Do not paste the secret into the target.";
        return null;
    }

    private static string Id(long id) => id.ToString(CultureInfo.InvariantCulture);
}
