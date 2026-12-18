using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using Dapper;
using IPAHub.Infrastructure.Notifications;
using IPAHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace IPAHub.Infrastructure.Operations;

public enum ChannelKind
{
    Telegram,
    Discord,
}

/// <summary>Outcome of one delivery attempt. <see cref="Error"/> is a short category, never a URL, token or exception text.</summary>
public sealed record DeliveryResult(bool Success, string? Error, TimeSpan? RetryAfter = null);

/// <summary>
/// Sends one message to Telegram or a Discord webhook (spec §15). Not an upstream fetch, so it does not go through the
/// SSRF-safe fetcher; instead the destination is fixed by kind and validated: https only, host on the allowlist, no
/// redirects. Secrets (bot token, webhook URL) come from the channel's encrypted stored secret
/// (<see cref="NotificationChannelSecretProtector"/>) or, as a fallback, from the configuration key named by its
/// SecretRef; they never appear in logs or stored errors, and the named HttpClient has its request logging removed for
/// the same reason. Without a Data Protection provider only configured secrets can be used.
/// </summary>
public sealed partial class NotificationSender(
    IHttpClientFactory http,
    IConfiguration config,
    IOptions<NotificationOptions> options,
    IDataProtectionProvider? dataProtection = null)
{
    public const string HttpClientName = "ipahub-notifications";
    public static readonly IReadOnlySet<string> AllowedHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { "api.telegram.org", "discord.com", "discordapp.com" };

    private NotificationSecretResolver? _secrets;

    /// <summary>Resolves a channel's secret: stored (decrypted) first, then the configured SecretRef.</summary>
    public NotificationSecretResolver Secrets => _secrets ??= new NotificationSecretResolver(
        dataProtection is null ? null : new NotificationChannelSecretProtector(dataProtection), config, options.Value);

    [GeneratedRegex(@"^[0-9]{5,16}:[A-Za-z0-9_-]{30,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex TelegramToken();

    [GeneratedRegex(@"^(-?[0-9]{1,20}|@[A-Za-z][A-Za-z0-9_]{4,31})$", RegexOptions.CultureInvariant)]
    private static partial Regex TelegramChat();

    [GeneratedRegex(@"^/api/webhooks/[0-9]{1,25}/[A-Za-z0-9_-]{20,100}$", RegexOptions.CultureInvariant)]
    private static partial Regex DiscordPath();

    /// <summary>Sends with the secret held by the configuration key <paramref name="secretRef"/> (legacy and break-glass channels).</summary>
    public Task<DeliveryResult> SendAsync(string kind, string secretRef, string? target, string body, CancellationToken ct)
    {
        if (!Enum.TryParse<ChannelKind>(kind, ignoreCase: true, out _)) return Task.FromResult(new DeliveryResult(false, "unsupported_channel_kind"));
        var secret = Secrets.FromConfiguration(secretRef, out var error);
        return secret is null ? Task.FromResult(new DeliveryResult(false, error)) : SendWithSecretAsync(kind, secret, target, body, ct);
    }

    /// <summary>Sends for a database channel: its stored secret when it decrypts, else its SecretRef. A channel whose
    /// stored secret cannot be decrypted and has no working fallback fails with <c>secret_undecryptable</c>.</summary>
    public Task<DeliveryResult> SendChannelAsync(string kind, byte[]? secretCiphertext, string? secretRef, string? target, string body, CancellationToken ct)
    {
        if (!Enum.TryParse<ChannelKind>(kind, ignoreCase: true, out _)) return Task.FromResult(new DeliveryResult(false, "unsupported_channel_kind"));
        var resolved = Secrets.Resolve(secretCiphertext, secretRef);
        return resolved.Value is null
            ? Task.FromResult(new DeliveryResult(false, resolved.Error ?? NotificationSecretErrors.Missing))
            : SendWithSecretAsync(kind, resolved.Value, target, body, ct);
    }

    /// <summary>Sends with a secret already resolved. The secret is validated for the kind and never logged.</summary>
    public async Task<DeliveryResult> SendWithSecretAsync(string kind, string secret, string? target, string body, CancellationToken ct)
    {
        if (!Enum.TryParse<ChannelKind>(kind, ignoreCase: true, out var channelKind)) return new DeliveryResult(false, "unsupported_channel_kind");
        secret = secret?.Trim() ?? "";
        if (secret.Length == 0) return new DeliveryResult(false, NotificationSecretErrors.Missing);

        Uri uri;
        HttpContent content;
        switch (channelKind)
        {
            case ChannelKind.Telegram:
                if (!TelegramToken().IsMatch(secret)) return new DeliveryResult(false, "secret_invalid");
                if (target is null || !TelegramChat().IsMatch(target.Trim())) return new DeliveryResult(false, "target_invalid");
                uri = new Uri("https://api.telegram.org/bot" + secret + "/sendMessage");
                content = JsonContent.Create(new TelegramMessage(target.Trim(), NotificationText.Sanitize(body, NotificationText.TelegramMax), true));
                break;
            default:
                if (!Uri.TryCreate(secret, UriKind.Absolute, out var hook) || !IsAllowedDestination(hook) || !DiscordPath().IsMatch(hook.AbsolutePath))
                    return new DeliveryResult(false, "secret_invalid");
                uri = hook;
                content = JsonContent.Create(new DiscordMessage(NotificationText.Sanitize(body, NotificationText.DiscordMax), new DiscordMentions([])));
                break;
        }

        if (!IsAllowedDestination(uri)) return new DeliveryResult(false, "destination_not_allowed");

        using var client = http.CreateClient(HttpClientName);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(options.Value.TimeoutSeconds, 2, 120)));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, uri) { Content = content };
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            var status = (int)response.StatusCode;
            if (status is >= 200 and < 300) return new DeliveryResult(true, null);
            var retryAfter = response.Headers.RetryAfter?.Delta;
            return new DeliveryResult(false, status == (int)HttpStatusCode.TooManyRequests ? "rate_limited" : $"http_{status}", retryAfter);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new DeliveryResult(false, "timeout");
        }
        catch (HttpRequestException ex)
        {
            return new DeliveryResult(false, "network_" + ex.HttpRequestError.ToString().ToLowerInvariant());
        }
        finally
        {
            content.Dispose();
        }
    }

    public static bool IsAllowedDestination(Uri uri) =>
        uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort && string.IsNullOrEmpty(uri.UserInfo) && AllowedHosts.Contains(uri.Host);

    private sealed record TelegramMessage(
        [property: System.Text.Json.Serialization.JsonPropertyName("chat_id")] string ChatId,
        [property: System.Text.Json.Serialization.JsonPropertyName("text")] string Text,
        [property: System.Text.Json.Serialization.JsonPropertyName("disable_web_page_preview")] bool DisablePreview);

    private sealed record DiscordMessage(
        [property: System.Text.Json.Serialization.JsonPropertyName("content")] string Content,
        [property: System.Text.Json.Serialization.JsonPropertyName("allowed_mentions")] DiscordMentions AllowedMentions);

    private sealed record DiscordMentions([property: System.Text.Json.Serialization.JsonPropertyName("parse")] string[] Parse);
}

public sealed record OutboxDrainResult(int Attempted, int Sent, int Retrying, int Failed);

/// <summary>
/// Drains the notification outbox: due Pending rows are claimed (by pushing NextAttemptAt forward, so a concurrent
/// drainer skips them), sent, and marked Sent; failures back off exponentially and give up after
/// <see cref="NotificationOptions.MaxAttempts"/> attempts (state Failed). The channel (and so its secret) is read at
/// drain time: a secret entered again after a failure is used by the next attempt, and a secret that cannot be decrypted
/// is retried like any other failure (LastError <c>secret_undecryptable</c>), so restoring the key ring also recovers.
/// </summary>
public sealed class NotificationDispatcher(
    Db db,
    NotificationSender sender,
    OperationsMetrics metrics,
    IOptions<NotificationOptions> options,
    TimeProvider clock,
    ILogger<NotificationDispatcher> log)
{
    private static readonly TimeSpan ClaimFor = TimeSpan.FromMinutes(5);

    private sealed class OutboxRow
    {
        public long Id { get; set; }
        public long ChannelId { get; set; }
        public string Body { get; set; } = "";
        public int Attempts { get; set; }
        public string Kind { get; set; } = "";
        public string? SecretRef { get; set; }
        public byte[]? SecretCiphertext { get; set; }
        public string? Target { get; set; }
        public bool ChannelEnabled { get; set; }
    }

    public async Task<bool> HasDueAsync(DateTimeOffset now, CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        return await c.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT EXISTS (SELECT 1 FROM NotificationOutbox WHERE State = 'Pending' AND NextAttemptAt <= @now)", new { now = now.UtcDateTime },
            cancellationToken: ct)) == 1;
    }

    public async Task<OutboxDrainResult> DrainAsync(CancellationToken ct)
    {
        var o = options.Value;
        var now = clock.GetUtcNow();
        List<OutboxRow> rows;
        await using (var c = await db.OpenAsync(ct))
            rows = (await c.QueryAsync<OutboxRow>(new CommandDefinition("""
                SELECT o.Id, o.ChannelId, o.Body, o.Attempts, ch.Kind, ch.SecretRef, ch.SecretCiphertext, ch.Target, ch.IsEnabled AS ChannelEnabled
                FROM NotificationOutbox o JOIN NotificationChannels ch ON ch.Id = o.ChannelId
                WHERE o.State = 'Pending' AND o.NextAttemptAt <= @now
                ORDER BY o.NextAttemptAt, o.Id
                LIMIT @limit
                """, new { now = now.UtcDateTime, limit = Math.Clamp(o.BatchSize, 1, 500) }, cancellationToken: ct))).ToList();

        int sent = 0, retrying = 0, failed = 0, attempted = 0;
        foreach (var row in rows)
        {
            if (!await ClaimAsync(row.Id, now, ct)) continue;
            attempted++;
            var result = row.ChannelEnabled
                ? await sender.SendChannelAsync(row.Kind, row.SecretCiphertext, row.SecretRef, row.Target, row.Body, ct)
                : new DeliveryResult(false, "channel_disabled");
            var at = clock.GetUtcNow();
            var attempts = row.Attempts + 1;
            await using var c = await db.OpenAsync(ct);
            if (result.Success)
            {
                await c.ExecuteAsync(new CommandDefinition(
                    "UPDATE NotificationOutbox SET State = 'Sent', Attempts = @attempts, SentAt = @at, LastError = NULL WHERE Id = @id",
                    new { id = row.Id, attempts, at = at.UtcDateTime }, cancellationToken: ct));
                sent++;
            }
            else if (!row.ChannelEnabled || NotificationBackoff.Exhausted(attempts, Math.Max(1, o.MaxAttempts)))
            {
                await c.ExecuteAsync(new CommandDefinition(
                    "UPDATE NotificationOutbox SET State = 'Failed', Attempts = @attempts, LastError = @error WHERE Id = @id",
                    new { id = row.Id, attempts, error = result.Error }, cancellationToken: ct));
                failed++;
            }
            else
            {
                var next = at + NotificationBackoff.After(attempts, result.RetryAfter);
                await c.ExecuteAsync(new CommandDefinition(
                    "UPDATE NotificationOutbox SET Attempts = @attempts, LastError = @error, NextAttemptAt = @next WHERE Id = @id",
                    new { id = row.Id, attempts, error = result.Error, next = next.UtcDateTime }, cancellationToken: ct));
                retrying++;
            }

            metrics.NotificationsDelivered.Add(1, new KeyValuePair<string, object?>("outcome", result.Success ? "sent" : "failed"));
            if (!result.Success)
                log.LogWarning("Notification {OutboxId} to channel {ChannelId} failed: {Error} (attempt {Attempt})", row.Id, row.ChannelId, result.Error,
                    attempts);
        }

        return new OutboxDrainResult(attempted, sent, retrying, failed);
    }

    private async Task<bool> ClaimAsync(long id, DateTimeOffset now, CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        return await c.ExecuteAsync(new CommandDefinition(
            "UPDATE NotificationOutbox SET NextAttemptAt = @until WHERE Id = @id AND State = 'Pending' AND NextAttemptAt <= @now",
            new { id, now = now.UtcDateTime, until = (now + ClaimFor).UtcDateTime }, cancellationToken: ct)) == 1;
    }
}
