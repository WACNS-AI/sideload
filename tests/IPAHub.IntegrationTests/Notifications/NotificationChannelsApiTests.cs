using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Dapper;
using IPAHub.Contracts.Admin;
using IPAHub.Domain;
using IPAHub.Infrastructure.Notifications;
using IPAHub.Infrastructure.Operations;
using IPAHub.IntegrationTests.Admin;
using IPAHub.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using static IPAHub.IntegrationTests.Admin.AdminTestData;
using ContractEvents = IPAHub.Contracts.Admin.NotificationEvents;

namespace IPAHub.IntegrationTests.Notifications;

/// <summary>
/// Notification channels managed through /api/v1/admin/notifications/channels: CRUD, validation, roles, write-only
/// secrets (never returned, logged or audited), encryption at rest, test-send, the configuration fallback, an
/// undecryptable secret, and routing of incident notifications through the new subscriptions.
/// </summary>
public sealed class NotificationChannelsApiTests(MySqlFixture db) : IClassFixture<MySqlFixture>
{
    private const string Token = "123456789:AAH-abcdefghijklmnopqrstuvwxyz0123456";
    private const string TokenCredential = "AAH-abcdefghijklmnopqrstuvwxyz0123456";
    private const string Rotated = "123456789:ROTATED-zyxwvutsrqponmlkjihgfedcba98765";
    private const string Hook = "https://discord.com/api/webhooks/1234567890/abcdefghijklmnopqrstuvwxyz_ABCDEFG";
    private const string LegacyToken = "777777777:LEGACY-abcdefghijklmnopqrstuvwxyz012";
    private const string Channels = "/notifications/channels";

    /// <summary>Every request the notification HttpClient sends, recorded instead of reaching Telegram or Discord.</summary>
    private sealed class Outbound
    {
        public ConcurrentQueue<(Uri Uri, string Body)> Requests { get; } = new();
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
    }

    private sealed class RecordingHandler(Outbound outbound) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            outbound.Requests.Enqueue((request.RequestUri!, request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken)));
            return new HttpResponseMessage(outbound.Status);
        }
    }

    /// <summary>Every log message the host writes, formatted, to prove the secret never reaches a log.</summary>
    private sealed class CapturingLogs : ILoggerProvider
    {
        public ConcurrentQueue<string> Messages { get; } = new();

        public ILogger CreateLogger(string categoryName) => new Logger(this);

        public void Dispose()
        {
        }

        private sealed class Logger(CapturingLogs owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                owner.Messages.Enqueue(formatter(state, exception) + " " + exception);
        }
    }

    private sealed record Host(HostFactory Root, WebApplicationFactory<Program> Factory, Outbound Outbound, CapturingLogs Logs) : IDisposable
    {
        public HttpClient As(string user, string role) => Client(Factory, user, role);

        public void Dispose()
        {
            Factory.Dispose();
            Root.Dispose();
        }
    }

    private Host Start()
    {
        var outbound = new Outbound();
        var logs = new CapturingLogs();
        var root = new HostFactory(db);
        var factory = root.WithWebHostBuilder(b =>
        {
            b.UseSetting("Notifications:Telegram:Legacy", LegacyToken);
            b.ConfigureTestServices(s =>
            {
                s.AddSingleton<ILoggerProvider>(logs);
                s.AddHttpClient(NotificationSender.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => new RecordingHandler(outbound));
            });
        });
        return new Host(root, factory, outbound, logs);
    }

    private static object Create(string kind = NotificationChannelKinds.Telegram, string? name = null, string? target = "-100123", string secret = Token,
        string[]? events = null, string reason = "ops alerts") =>
        new { kind, name = name ?? Unique("chan-"), target, secret, events = events ?? [ContractEvents.IncidentOpened], reason };

    private static async Task<JsonElement> CreateAsync(HttpClient owner, object body) =>
        await (await owner.PostJson(Channels, body)).JsonAsync(HttpStatusCode.Created);

    private static Task<HttpResponseMessage> DeleteAsync(HttpClient c, long id, string? reason) =>
        c.DeleteAsync($"{Base}{Channels}/{id}" + (reason is null ? "" : "?reason=" + Uri.EscapeDataString(reason)));

    private async Task<T> Scalar<T>(string sql, object? p = null)
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        return (await c.ExecuteScalarAsync<T>(sql, p))!;
    }

    private static void AssertNoSecret(string text)
    {
        Assert.DoesNotContain(Token, text, StringComparison.Ordinal);
        Assert.DoesNotContain(TokenCredential, text, StringComparison.Ordinal);
        Assert.DoesNotContain("ROTATED-zyxwvutsrqponmlkjihgfedcba", text, StringComparison.Ordinal);
        Assert.DoesNotContain("abcdefghijklmnopqrstuvwxyz_ABCDEFG", text, StringComparison.Ordinal);
    }

    [MySqlFact]
    public async Task Owner_creates_updates_tests_and_deletes_a_channel_and_the_secret_never_leaves_encrypted_storage()
    {
        using var host = Start();
        using var owner = host.As("olivia", "Owner");

        // Create: 201 with Location; the secret is not echoed, only a four-character hint.
        var response = await owner.PostJson(Channels, Create(name: "Ops chat"));
        var createdText = await response.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        AssertNoSecret(createdText);
        var created = JsonDocument.Parse(createdText).RootElement;
        var id = created.GetProperty("id").GetInt64();
        Assert.Equal($"{Base}{Channels}/{id}", response.Headers.Location?.OriginalString);
        // The Location header leads to the channel (a GET route, not only PATCH/DELETE), without the secret.
        var fetched = await owner.GetAsync(response.Headers.Location);
        var fetchedText = await fetched.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, fetched.StatusCode);
        AssertNoSecret(fetchedText);
        var fetchedChannel = JsonDocument.Parse(fetchedText).RootElement;
        Assert.Equal((id, "Ops chat", "…3456"), (fetchedChannel.GetProperty("id").GetInt64(), fetchedChannel.GetProperty("name").GetString(),
            fetchedChannel.GetProperty("secretHint").GetString()));
        Assert.Equal([ContractEvents.IncidentOpened], fetchedChannel.GetProperty("events").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(NotificationChannelKinds.Telegram, created.GetProperty("kind").GetString());
        Assert.Equal("Ops chat", created.GetProperty("name").GetString());
        Assert.Equal("-100123", created.GetProperty("target").GetString());
        Assert.True(created.GetProperty("enabled").GetBoolean());
        Assert.True(created.GetProperty("hasSecret").GetBoolean());
        Assert.Equal("…3456", created.GetProperty("secretHint").GetString());
        Assert.NotEqual(JsonValueKind.Null, created.GetProperty("secretUpdatedAt").ValueKind);
        Assert.Equal(JsonValueKind.Null, created.GetProperty("secretRef").ValueKind);
        Assert.Equal([ContractEvents.IncidentOpened], created.GetProperty("events").EnumerateArray().Select(e => e.GetString()));
        Assert.False(created.TryGetProperty("secret", out _));

        // Stored encrypted: the row holds ciphertext only; it decrypts with the host's key ring.
        var ciphertext = await Scalar<byte[]>("SELECT SecretCiphertext FROM NotificationChannels WHERE Id = @id", new { id });
        Assert.DoesNotContain(TokenCredential, Encoding.Latin1.GetString(ciphertext), StringComparison.Ordinal);
        var protector = new NotificationChannelSecretProtector(host.Factory.Services.GetRequiredService<IDataProtectionProvider>());
        Assert.Equal(Token, protector.Unprotect(ciphertext));
        Assert.Equal(1, await Scalar<int>("SELECT COUNT(*) FROM Subscriptions WHERE ChannelId = @id AND EventType = 'incident.opened' AND IsEnabled = 1",
            new { id }));

        // Listed under both routes, without the secret.
        foreach (var path in new[] { Channels, "/notifications" })
        {
            var listResponse = await owner.Get(path);
            var listText = await listResponse.Content.ReadAsStringAsync();
            Assert.Equal(HttpStatusCode.OK, listResponse.StatusCode);
            AssertNoSecret(listText);
            Assert.Contains(JsonDocument.Parse(listText).RootElement.EnumerateArray(), ch => ch.GetProperty("id").GetInt64() == id);
        }

        // Test-send uses the stored secret and a fixed message.
        var test = await (await owner.PostJson($"{Channels}/{id}/test", new { reason = "check the bot" })).JsonAsync(HttpStatusCode.OK);
        Assert.True(test.GetProperty("delivered").GetBoolean());
        Assert.Equal(JsonValueKind.Null, test.GetProperty("error").ValueKind);
        var (uri, body) = Assert.Single(host.Outbound.Requests);
        Assert.Equal("/bot" + Token + "/sendMessage", uri.AbsolutePath);
        using (var doc = JsonDocument.Parse(body))
        {
            Assert.Equal("-100123", doc.RootElement.GetProperty("chat_id").GetString());
            Assert.StartsWith("[Sideload] Test notification", doc.RootElement.GetProperty("text").GetString(), StringComparison.Ordinal);
            Assert.DoesNotContain("olivia", doc.RootElement.GetProperty("text").GetString(), StringComparison.Ordinal);
        }

        // A provider error is a normal result with a short category.
        host.Outbound.Status = HttpStatusCode.Unauthorized;
        var refused = await (await owner.PostJson($"{Channels}/{id}/test", new { reason = "check again" })).JsonAsync(HttpStatusCode.OK);
        Assert.Equal((false, "http_401"), (refused.GetProperty("delivered").GetBoolean(), refused.GetProperty("error").GetString()));
        host.Outbound.Status = HttpStatusCode.OK;

        // Update: rename, disable, both events, new secret (the hint changes, the value never shows).
        var updated = await (await owner.PatchJson($"{Channels}/{id}", new
        {
            name = "Ops chat 2",
            secret = Rotated,
            enabled = false,
            events = new[] { "incident.resolved", "INCIDENT.OPENED" },
            reason = "rotate the bot token",
        })).JsonAsync(HttpStatusCode.OK);
        AssertNoSecret(updated.GetRawText());
        Assert.Equal("Ops chat 2", updated.GetProperty("name").GetString());
        Assert.False(updated.GetProperty("enabled").GetBoolean());
        Assert.Equal("…8765", updated.GetProperty("secretHint").GetString());
        Assert.Equal(ContractEvents.All, updated.GetProperty("events").EnumerateArray().Select(e => e.GetString()!).ToList());
        Assert.Equal("-100123", updated.GetProperty("target").GetString());
        Assert.Equal(Rotated, protector.Unprotect(await Scalar<byte[]>("SELECT SecretCiphertext FROM NotificationChannels WHERE Id = @id", new { id })));

        // Secret left out: kept. Events narrowed: the other subscription row is removed.
        var renamed = await (await owner.PatchJson($"{Channels}/{id}", new { target = "@ops_channel", events = new[] { "incident.resolved" }, reason = "move chat" }))
            .JsonAsync(HttpStatusCode.OK);
        Assert.Equal("@ops_channel", renamed.GetProperty("target").GetString());
        Assert.Equal("…8765", renamed.GetProperty("secretHint").GetString());
        Assert.Equal(["incident.resolved"], await EventsAsync(id));

        // Audit: every change recorded with its reason; "secretChanged" instead of any part of the secret.
        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
        {
            var rows = (await c.QueryAsync<(string Action, string? Reason, string? Before, string? After)>(
                "SELECT Action, Reason, BeforeJson, AfterJson FROM AuditLogs WHERE TargetType = 'NotificationChannel' AND TargetId = @id ORDER BY Id",
                new { id = id.ToString(System.Globalization.CultureInfo.InvariantCulture) })).ToList();
            Assert.Equal(["notification.channel.create", "notification.channel.test", "notification.channel.test", "notification.channel.update",
                "notification.channel.update"], rows.Select(r => r.Action));
            foreach (var r in rows)
            {
                AssertNoSecret(r.Reason + r.Before + r.After);
                Assert.DoesNotContain("…", r.Before + r.After, StringComparison.Ordinal); // not even the hint
            }

            static JsonElement Prop(string? json, string name) => JsonDocument.Parse(json!).RootElement.GetProperty(name);
            Assert.True(Prop(rows[0].After, "secretChanged").GetBoolean());
            Assert.True(Prop(rows[3].After, "secretChanged").GetBoolean());
            Assert.False(Prop(rows[4].After, "secretChanged").GetBoolean());
            Assert.True(Prop(rows[1].After, "delivered").GetBoolean());
            Assert.False(Prop(rows[2].After, "delivered").GetBoolean());
            Assert.Equal("http_401", Prop(rows[2].After, "error").GetString());
            Assert.False(Prop(rows[4].Before, "enabled").GetBoolean());
            Assert.Equal(2, Prop(rows[4].Before, "events").GetArrayLength());
            Assert.Equal("rotate the bot token", rows[3].Reason);
        }

        // Delete cascades to subscriptions and pending deliveries; afterwards the channel is gone.
        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
            await c.ExecuteAsync("""
                INSERT INTO NotificationOutbox (ChannelId, DedupKey, EventType, Title, Body, State, Attempts, NextAttemptAt, CreatedAt)
                VALUES (@id, 'test:pending', 'incident.opened', 't', 'b', 'Pending', 0, UTC_TIMESTAMP(6), UTC_TIMESTAMP(6))
                """, new { id });
        await (await DeleteAsync(owner, id, null)).AssertProblemAsync(HttpStatusCode.BadRequest);
        Assert.Equal(HttpStatusCode.NoContent, (await DeleteAsync(owner, id, "channel retired")).StatusCode);
        Assert.Equal(0, await Scalar<int>("SELECT COUNT(*) FROM NotificationChannels WHERE Id = @id", new { id }));
        Assert.Equal(0, await Scalar<int>("SELECT COUNT(*) FROM Subscriptions WHERE ChannelId = @id", new { id }));
        Assert.Equal(0, await Scalar<int>("SELECT COUNT(*) FROM NotificationOutbox WHERE ChannelId = @id", new { id }));
        Assert.Equal(1, await AuditCountAsync(db.Db, "notification.channel.delete", id.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        await (await DeleteAsync(owner, id, "again")).AssertProblemAsync(HttpStatusCode.NotFound);
        await (await owner.PatchJson($"{Channels}/{id}", new { name = "x", reason = "gone" })).AssertProblemAsync(HttpStatusCode.NotFound);
        await (await owner.Get($"{Channels}/{id}")).AssertProblemAsync(HttpStatusCode.NotFound);
        await (await owner.PostJson($"{Channels}/{id}/test", new { reason = "gone" })).AssertProblemAsync(HttpStatusCode.NotFound);

        // Never logged.
        foreach (var message in host.Logs.Messages) AssertNoSecret(message);
    }

    private async Task<List<string>> EventsAsync(long id)
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        return (await c.QueryAsync<string>("SELECT EventType FROM Subscriptions WHERE ChannelId = @id ORDER BY EventType", new { id })).ToList();
    }

    [MySqlFact]
    public async Task Writes_and_test_send_are_owner_only_and_reads_need_an_admin_role()
    {
        using var host = Start();
        using var owner = host.As("olivia", "Owner");
        using var op = host.As("oscar", "Operator");
        using var auditor = host.As("audrey", "Auditor");
        using var anonymous = host.Factory.CreateClient();
        var id = (await CreateAsync(owner, Create(kind: NotificationChannelKinds.Discord, target: null, secret: Hook))).GetProperty("id").GetInt64();

        Assert.Equal(HttpStatusCode.OK, (await auditor.Get(Channels)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await auditor.Get($"{Channels}/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync($"{Base}{Channels}/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await op.Get("/notifications")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(Base + Channels)).StatusCode);
        foreach (var client in new[] { op, auditor })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PostJson(Channels, Create())).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PatchJson($"{Channels}/{id}", new { name = "x", reason = "rename it" })).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PostJson($"{Channels}/{id}/test", new { reason = "try it" })).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await DeleteAsync(client, id, "remove it")).StatusCode);
        }

        Assert.Empty(host.Outbound.Requests);
        Assert.Equal(1, await Scalar<int>("SELECT COUNT(*) FROM NotificationChannels WHERE Id = @id", new { id }));
    }

    [MySqlFact]
    public async Task Invalid_requests_are_rejected_without_echoing_the_secret()
    {
        using var host = Start();
        using var owner = host.As("olivia", "Owner");
        var before = await Scalar<long>("SELECT COUNT(*) FROM NotificationChannels");

        object[] invalid =
        [
            Create(kind: "Slack"),
            Create(secret: "not-a-token"),
            Create(secret: Hook), // a webhook URL is not a Telegram token
            Create(target: null),
            Create(target: "my chat"),
            Create(kind: NotificationChannelKinds.Discord, target: null, secret: Token),
            Create(kind: NotificationChannelKinds.Discord, target: "-100123", secret: Hook),
            Create(kind: NotificationChannelKinds.Discord, target: null, secret: "https://evil.example.com/api/webhooks/1234567890/abcdefghijklmnopqrstuvwxyz_ABCDEFG"),
            Create(kind: NotificationChannelKinds.Discord, target: null, secret: "http://discord.com/api/webhooks/1234567890/abcdefghijklmnopqrstuvwxyz_ABCDEFG"),
            Create(events: ["incident.*"]),
            Create(events: ["source.failing"]),
            Create(reason: "x"),
            Create(reason: "pasting " + Token + " by mistake"),
            Create(name: "bot " + TokenCredential),
            Create(name: "   "),
            Create(name: new string('n', NotificationChannelRules.NameMax + 1)), // the column is VARCHAR(100): a 400, not a 500
            Create(name: new string('n', 150)),
            new { kind = "Telegram", name = "n", target = "-1", secret = Token, reason = "no events given" },
        ];
        foreach (var body in invalid)
        {
            var response = await owner.PostJson(Channels, body);
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.BadRequest, $"{(int)response.StatusCode} for {JsonSerializer.Serialize(body)}: {text}");
            AssertNoSecret(text);
        }

        Assert.Equal(before, await Scalar<long>("SELECT COUNT(*) FROM NotificationChannels"));

        var id = (await CreateAsync(owner, Create())).GetProperty("id").GetInt64();
        object[] invalidUpdates =
        [
            new { reason = "nothing to change" },
            new { secret = "", reason = "clear it" },
            new { secret = "bad", reason = "bad secret" },
            new { secret = Rotated, reason = "rotating " + Rotated },
            new { target = "", reason = "no chat" },
            new { events = new[] { "*" }, reason = "everything" },
            new { name = "ok", reason = "" },
            new { name = new string('n', NotificationChannelRules.NameMax + 1), reason = "too long a name" },
        ];
        foreach (var body in invalidUpdates)
        {
            var response = await owner.PatchJson($"{Channels}/{id}", body);
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.BadRequest, $"{(int)response.StatusCode} for {JsonSerializer.Serialize(body)}: {text}");
            AssertNoSecret(text);
        }

        await (await owner.PostJson($"{Channels}/{id}/test", new { reason = "" })).AssertProblemAsync(HttpStatusCode.BadRequest);

        // The longest name the column holds is accepted, on create and on update.
        var longest = new string('n', NotificationChannelRules.NameMax);
        var longId = (await CreateAsync(owner, Create(name: longest))).GetProperty("id").GetInt64();
        Assert.Equal(longest, (await (await owner.PatchJson($"{Channels}/{id}", new { name = longest, reason = "longest name" })).JsonAsync(HttpStatusCode.OK))
            .GetProperty("name").GetString());
        Assert.Equal(longest, await Scalar<string>("SELECT Name FROM NotificationChannels WHERE Id = @longId", new { longId }));
        Assert.Empty(host.Outbound.Requests);
        Assert.Equal(Token, new NotificationChannelSecretProtector(host.Factory.Services.GetRequiredService<IDataProtectionProvider>())
            .Unprotect(await Scalar<byte[]>("SELECT SecretCiphertext FROM NotificationChannels WHERE Id = @id", new { id })));
        foreach (var message in host.Logs.Messages) AssertNoSecret(message);
    }

    [MySqlFact]
    public async Task An_undecryptable_secret_reports_HasSecret_fails_clearly_and_can_be_entered_again_and_legacy_refs_still_work()
    {
        using var host = Start();
        using var owner = host.As("olivia", "Owner");
        var foreign = new NotificationChannelSecretProtector(new EphemeralDataProtectionProvider()).Protect(Token); // e.g. a dump restored without its key ring
        long lost, legacy;
        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
        {
            lost = await c.ExecuteScalarAsync<long>("""
                INSERT INTO NotificationChannels (Kind, Name, SecretRef, SecretCiphertext, SecretHint, SecretUpdatedAt, Target, IsEnabled, CreatedAt)
                VALUES ('Telegram', 'Restored', NULL, @foreign, '…3456', UTC_TIMESTAMP(6), '-100555', 1, UTC_TIMESTAMP(6));
                SELECT LAST_INSERT_ID();
                """, new { foreign });
            legacy = await c.ExecuteScalarAsync<long>("""
                INSERT INTO NotificationChannels (Kind, Name, SecretRef, Target, IsEnabled, CreatedAt)
                VALUES ('telegram', 'Legacy', 'Notifications:Telegram:Legacy', '-100666', 1, UTC_TIMESTAMP(6));
                SELECT LAST_INSERT_ID();
                """);
            await c.ExecuteAsync("INSERT INTO Subscriptions (ChannelId, EventType, FilterJson, IsEnabled, CreatedAt) VALUES (@legacy, '*', NULL, 1, UTC_TIMESTAMP(6))",
                new { legacy });
        }

        var list = await (await owner.Get(Channels)).JsonAsync(HttpStatusCode.OK);
        var restored = list.EnumerateArray().Single(ch => ch.GetProperty("id").GetInt64() == lost);
        Assert.True(restored.GetProperty("hasSecret").GetBoolean());
        var old = list.EnumerateArray().Single(ch => ch.GetProperty("id").GetInt64() == legacy);
        Assert.Equal((false, "Notifications:Telegram:Legacy", NotificationChannelKinds.Telegram),
            (old.GetProperty("hasSecret").GetBoolean(), old.GetProperty("secretRef").GetString(), old.GetProperty("kind").GetString()));
        Assert.Equal(ContractEvents.All, old.GetProperty("events").EnumerateArray().Select(e => e.GetString()!).ToList()); // '*' covers every event

        var failed = await (await owner.PostJson($"{Channels}/{lost}/test", new { reason = "after restore" })).JsonAsync(HttpStatusCode.OK);
        Assert.Equal((false, NotificationSecretErrors.Undecryptable), (failed.GetProperty("delivered").GetBoolean(), failed.GetProperty("error").GetString()));
        Assert.Empty(host.Outbound.Requests);

        await (await owner.PatchJson($"{Channels}/{lost}", new { secret = Token, reason = "re-enter after restore" })).JsonAsync(HttpStatusCode.OK);
        var fixedResult = await (await owner.PostJson($"{Channels}/{lost}/test", new { reason = "after re-entering" })).JsonAsync(HttpStatusCode.OK);
        Assert.True(fixedResult.GetProperty("delivered").GetBoolean());
        Assert.Equal("/bot" + Token + "/sendMessage", host.Outbound.Requests.Last().Uri.AbsolutePath);

        // The legacy channel delivers with its configuration key, until a secret is stored for it.
        Assert.True((await (await owner.PostJson($"{Channels}/{legacy}/test", new { reason = "legacy check" })).JsonAsync(HttpStatusCode.OK))
            .GetProperty("delivered").GetBoolean());
        Assert.Equal("/bot" + LegacyToken + "/sendMessage", host.Outbound.Requests.Last().Uri.AbsolutePath);

        // Narrowing a hand-written wildcard replaces it with the concrete event.
        var narrowed = await (await owner.PatchJson($"{Channels}/{legacy}", new { events = new[] { "incident.opened" }, reason = "only openings" }))
            .JsonAsync(HttpStatusCode.OK);
        Assert.Equal(["incident.opened"], narrowed.GetProperty("events").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal(["incident.opened"], await EventsAsync(legacy));
    }

    [MySqlFact]
    public async Task Narrowing_events_never_narrows_a_kept_event_that_an_unfiltered_wildcard_covered()
    {
        using var host = Start();
        using var owner = host.As("olivia", "Owner");
        var id = (await CreateAsync(owner, Create())).GetProperty("id").GetInt64();
        // Written by hand: the exact row is filtered to disk_usage, but an unfiltered '*' row delivers every incident.
        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
        {
            await c.ExecuteAsync("UPDATE Subscriptions SET FilterJson = '{\"kinds\":[\"disk_usage\"]}' WHERE ChannelId = @id AND EventType = 'incident.opened'",
                new { id });
            await c.ExecuteAsync("INSERT INTO Subscriptions (ChannelId, EventType, FilterJson, IsEnabled, CreatedAt) VALUES (@id, '*', NULL, 1, UTC_TIMESTAMP(6))",
                new { id });
        }

        var before = await (await owner.Get($"{Channels}/{id}")).JsonAsync(HttpStatusCode.OK);
        Assert.Equal(ContractEvents.All, before.GetProperty("events").EnumerateArray().Select(e => e.GetString()!).ToList());

        // Stop resolved messages only: every incident opening must still be delivered, so the kept row loses its filter.
        var narrowed = await (await owner.PatchJson($"{Channels}/{id}", new { events = new[] { "incident.opened" }, reason = "no resolved messages" }))
            .JsonAsync(HttpStatusCode.OK);
        Assert.Equal(["incident.opened"], narrowed.GetProperty("events").EnumerateArray().Select(e => e.GetString()));
        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
        {
            var rows = (await c.QueryAsync<(string EventType, string? FilterJson, bool IsEnabled)>(
                "SELECT EventType, CAST(FilterJson AS CHAR), IsEnabled FROM Subscriptions WHERE ChannelId = @id", new { id })).ToList();
            Assert.Equal(("incident.opened", (string?)null, true), Assert.Single(rows));
        }

        // A filtered wildcard replaced by concrete events: each new row carries the wildcard's filter.
        var other = (await CreateAsync(owner, Create(events: []))).GetProperty("id").GetInt64();
        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
            await c.ExecuteAsync("""
                INSERT INTO Subscriptions (ChannelId, EventType, FilterJson, IsEnabled, CreatedAt) VALUES (@other, '*', '{"minSeverity":"Critical"}', 1, UTC_TIMESTAMP(6))
                """, new { other });
        await (await owner.PatchJson($"{Channels}/{other}", new { events = new[] { "incident.opened" }, reason = "openings only" })).JsonAsync(HttpStatusCode.OK);
        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
        {
            var rows = (await c.QueryAsync<(string EventType, string? FilterJson, bool IsEnabled)>(
                "SELECT EventType, CAST(FilterJson AS CHAR), IsEnabled FROM Subscriptions WHERE ChannelId = @other", new { other })).ToList();
            var row = Assert.Single(rows);
            Assert.Equal(("incident.opened", true), (row.EventType, row.IsEnabled));
            Assert.Contains("Critical", row.FilterJson, StringComparison.Ordinal);
        }
    }

    [MySqlFact]
    public async Task Incident_notifications_are_routed_by_subscription_and_delivered_with_the_stored_secret()
    {
        using var host = Start();
        using var owner = host.As("olivia", "Owner");
        var opened = (await CreateAsync(owner, Create(target: "-100001", events: [ContractEvents.IncidentOpened]))).GetProperty("id").GetInt64();
        var resolvedOnly = (await CreateAsync(owner, Create(target: "-100002", events: [ContractEvents.IncidentResolved]))).GetProperty("id").GetInt64();
        var none = (await CreateAsync(owner, Create(target: "-100003", events: []))).GetProperty("id").GetInt64();
        var disabled = (await CreateAsync(owner, Create(target: "-100004", events: [ContractEvents.IncidentOpened]))).GetProperty("id").GetInt64();
        await (await owner.PatchJson($"{Channels}/{disabled}", new { enabled = false, reason = "muted" })).JsonAsync(HttpStatusCode.OK);

        // The outage alerter's channel list: subscribed to incident.opened, enabled, with the stored secret and no ref.
        var store = new IncidentStore(db.Db, NullLogger<IncidentStore>.Instance);
        var records = await store.ListAlertChannelRecordsAsync(CancellationToken.None);
        var record = Assert.Single(records, r => r.Id == opened);
        Assert.Null(record.SecretRef);
        Assert.NotNull(record.SecretCiphertext);
        Assert.DoesNotContain(records, r => r.Id == resolvedOnly || r.Id == none || r.Id == disabled);
        Assert.DoesNotContain(await store.ListAlertChannelsAsync(CancellationToken.None), c => c.Target == "-100001"); // legacy view: refs only

        // An incident opens: only the incident.opened subscriber gets an outbox row.
        var plan = new IncidentPlan([new IncidentCondition(IncidentKinds.DiskUsage, Unique("disk:"), IncidentSeverity.Major, "Disk nearly full", null)], [], []);
        await store.ApplyAsync(plan, DateTimeOffset.UtcNow.AddMinutes(-1), CancellationToken.None);
        var queued = (await QueryAsync<long>("SELECT ChannelId FROM NotificationOutbox WHERE ChannelId IN @ids", new { ids = new[] { opened, resolvedOnly, none, disabled } }));
        Assert.Equal([opened], queued);

        // The dispatcher delivers it with the decrypted stored secret.
        var drained = await host.Factory.Services.GetRequiredService<NotificationDispatcher>().DrainAsync(CancellationToken.None);
        Assert.True(drained.Sent >= 1);
        Assert.Contains(host.Outbound.Requests, r => r.Uri.AbsolutePath == "/bot" + Token + "/sendMessage" && r.Body.Contains("-100001", StringComparison.Ordinal));
        Assert.Equal("Sent", await Scalar<string>("SELECT State FROM NotificationOutbox WHERE ChannelId = @opened", new { opened }));
    }

    [MySqlFact]
    public async Task Delivery_with_an_undecryptable_secret_backs_off_with_a_category_and_never_the_value()
    {
        using var host = Start();
        var foreign = new NotificationChannelSecretProtector(new EphemeralDataProtectionProvider()).Protect(Token);
        long id, outbox;
        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
        {
            id = await c.ExecuteScalarAsync<long>("""
                INSERT INTO NotificationChannels (Kind, Name, SecretCiphertext, SecretHint, SecretUpdatedAt, Target, IsEnabled, CreatedAt)
                VALUES ('Telegram', 'Lost ring', @foreign, '…3456', UTC_TIMESTAMP(6), '-100777', 1, UTC_TIMESTAMP(6));
                SELECT LAST_INSERT_ID();
                """, new { foreign });
            outbox = await c.ExecuteScalarAsync<long>("""
                INSERT INTO NotificationOutbox (ChannelId, DedupKey, EventType, Title, Body, State, Attempts, NextAttemptAt, CreatedAt)
                VALUES (@id, 'undecryptable', 'incident.opened', 't', 'b', 'Pending', 0, UTC_TIMESTAMP(6) - INTERVAL 1 MINUTE, UTC_TIMESTAMP(6));
                SELECT LAST_INSERT_ID();
                """, new { id });
        }

        await host.Factory.Services.GetRequiredService<NotificationDispatcher>().DrainAsync(CancellationToken.None);
        var (state, attempts, error) = (await QueryAsync<(string, int, string)>("SELECT State, Attempts, LastError FROM NotificationOutbox WHERE Id = @outbox",
            new { outbox })).Single();
        Assert.Equal(("Pending", 1, NotificationSecretErrors.Undecryptable), (state, attempts, error));
        Assert.DoesNotContain(host.Outbound.Requests, r => r.Body.Contains("-100777", StringComparison.Ordinal));
        foreach (var message in host.Logs.Messages) AssertNoSecret(message);
    }

    [MySqlFact]
    public async Task Schema_requires_a_secret_or_a_ref_and_keeps_one_subscription_per_channel_and_event()
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        await Assert.ThrowsAsync<MySqlConnector.MySqlException>(() => c.ExecuteAsync("""
            INSERT INTO NotificationChannels (Kind, Name, SecretRef, SecretCiphertext, Target, IsEnabled, CreatedAt)
            VALUES ('Telegram', 'No secret', NULL, NULL, '-1', 1, UTC_TIMESTAMP(6))
            """));
        var id = await c.ExecuteScalarAsync<long>("""
            INSERT INTO NotificationChannels (Kind, Name, SecretRef, Target, IsEnabled, CreatedAt) VALUES ('Telegram', 'Ref', 'Notifications:X', '-1', 1, UTC_TIMESTAMP(6));
            SELECT LAST_INSERT_ID();
            """);
        await c.ExecuteAsync("INSERT INTO Subscriptions (ChannelId, EventType, IsEnabled, CreatedAt) VALUES (@id, 'incident.opened', 1, UTC_TIMESTAMP(6))", new { id });
        var duplicate = await Assert.ThrowsAsync<MySqlConnector.MySqlException>(() =>
            c.ExecuteAsync("INSERT INTO Subscriptions (ChannelId, EventType, IsEnabled, CreatedAt) VALUES (@id, 'incident.opened', 1, UTC_TIMESTAMP(6))", new { id }));
        Assert.Equal(MySqlConnector.MySqlErrorCode.DuplicateKeyEntry, duplicate.ErrorCode);
        await Assert.ThrowsAsync<MySqlConnector.MySqlException>(() =>
            c.ExecuteAsync("INSERT INTO Subscriptions (ChannelId, EventType, IsEnabled, CreatedAt) VALUES (-5, 'incident.opened', 1, UTC_TIMESTAMP(6))"));
        await c.ExecuteAsync("DELETE FROM NotificationChannels WHERE Id = @id", new { id });
        Assert.Equal(0, await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM Subscriptions WHERE ChannelId = @id", new { id }));
    }

    private async Task<List<T>> QueryAsync<T>(string sql, object? p = null)
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        return (await c.QueryAsync<T>(sql, p)).ToList();
    }
}
