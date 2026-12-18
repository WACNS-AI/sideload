using System.Net;
using System.Security.Cryptography;
using IPAHub.Infrastructure.Notifications;
using IPAHub.Infrastructure.Operations;
using IPAHub.UnitTests.Operations;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using static IPAHub.UnitTests.Notifications.NotificationChannelRulesTests;

namespace IPAHub.UnitTests.Notifications;

/// <summary>
/// The database outage alerter with channels whose secret is stored (encrypted) in the database: it caches them with
/// the secret decrypted while MySQL answers, so alerts still go out while it is down.
/// </summary>
public sealed class NotificationOutageCacheTests
{
    private sealed class FakeProbe : IDatabaseProbe
    {
        public string? Next { get; set; }
        public Task<string?> ProbeAsync(TimeSpan timeout, CancellationToken ct) => Task.FromResult(Next);
    }

    private sealed class RecordStore : IDatabaseAlertStore
    {
        public bool Broken { get; set; }
        public IReadOnlyList<AlertChannelRecord> Records { get; set; } = [];
        public int Reads { get; private set; }

        public Task<IReadOnlyList<DatabaseAlertChannel>> ListAlertChannelsAsync(CancellationToken ct) =>
            throw new InvalidOperationException("the alerter must read the records with stored secrets");

        public Task<IReadOnlyList<AlertChannelRecord>> ListAlertChannelRecordsAsync(CancellationToken ct)
        {
            if (Broken) throw new InvalidOperationException("db down");
            Reads++;
            return Task.FromResult(Records);
        }

        public Task RecordOutageAsync(DatabaseOutage outage, CancellationToken ct) =>
            Broken ? throw new InvalidOperationException("db down") : Task.CompletedTask;
    }

    /// <summary>A store written before stored secrets existed: only the legacy method.</summary>
    private sealed class LegacyStore : IDatabaseAlertStore
    {
        public IReadOnlyList<DatabaseAlertChannel> Channels { get; set; } = [];

        public Task<IReadOnlyList<DatabaseAlertChannel>> ListAlertChannelsAsync(CancellationToken ct) => Task.FromResult(Channels);

        public Task RecordOutageAsync(DatabaseOutage outage, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class Monitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value;
        public T Get(string? name) => value;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }

    /// <summary>
    /// A key ring that can be made unreadable: protectors created before the switch (the sender builds its protector
    /// once) still encrypt, but every decryption then throws <see cref="CryptographicException"/>, like a key ring that
    /// was deleted, replaced or lost its permissions.
    /// </summary>
    private sealed class LosableKeyRing(IDataProtectionProvider inner) : IDataProtectionProvider
    {
        public bool Lost { get; set; }

        public IDataProtector CreateProtector(string purpose) => new Protector(this, inner.CreateProtector(purpose));

        private sealed class Protector(LosableKeyRing ring, IDataProtector inner) : IDataProtector
        {
            public IDataProtector CreateProtector(string purpose) => new Protector(ring, inner.CreateProtector(purpose));
            public byte[] Protect(byte[] plaintext) => inner.Protect(plaintext);

            public byte[] Unprotect(byte[] protectedData) =>
                ring.Lost ? throw new CryptographicException("The key ring is unreadable.") : inner.Unprotect(protectedData);
        }
    }

    private const string OtherToken = "555555555:ROTATED-abcdefghijklmnopqrstuvwxyz";

    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 18, 9, 0, 0, TimeSpan.Zero));
    private readonly FakeProbe _probe = new();
    private readonly RecordStore _store = new();
    private readonly LosableKeyRing _keys = new(new EphemeralDataProtectionProvider());
    private readonly NotificationChannelChanges _changes = new();
    private readonly NotificationSenderTests.RecordingHandler _handler;

    public NotificationOutageCacheTests() => _handler = new(r => Respond(r));

    /// <summary>The provider's answer to each request; OK unless a test changes it.</summary>
    private Func<HttpRequestMessage, HttpResponseMessage> Respond { get; set; } = _ => new HttpResponseMessage(HttpStatusCode.OK);

    private byte[] Encrypt(string secret, IDataProtectionProvider? keys = null) => new NotificationChannelSecretProtector(keys ?? _keys).Protect(secret);

    private DatabaseOutageAlerter Alerter(DatabaseAlertOptions o, IDatabaseAlertStore? store = null) => new(
        _probe, store ?? _store,
        new NotificationSender(new NotificationSenderTests.Factory(_handler), new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Notifications:Telegram:Ops"] = "111111111:CONFIGURED-abcdefghijklmnopqrstuvwxyz",
            ["Database:ConnectionString"] = "Server=db;Password=hunter2",
        }).Build(), Options.Create(new NotificationOptions()), _keys),
        new Monitor<DatabaseAlertOptions>(o), _clock, NullLogger<DatabaseOutageAlerter>.Instance, _changes);

    private async Task<DatabaseProbeResult> GoDownAsync(DatabaseOutageAlerter alerter)
    {
        _store.Broken = true;
        _probe.Next = "mysql_unabletoconnecttohost";
        _clock.Advance(TimeSpan.FromSeconds(30));
        return await alerter.ProbeOnceAsync(CancellationToken.None);
    }

    private List<string> TelegramPaths() => _handler.Requests.Where(r => r.Uri.Host == "api.telegram.org").Select(r => r.Uri.AbsolutePath).ToList();

    [Fact]
    public async Task A_channel_with_only_a_stored_secret_is_alerted_while_the_database_is_down()
    {
        _store.Records = [new AlertChannelRecord(7, "Telegram", null, "-100123", Encrypt(Token)), new AlertChannelRecord(8, "Discord", null, null, Encrypt(Hook))];
        var alerter = Alerter(new DatabaseAlertOptions { FailuresToAlert = 1 });
        await alerter.ProbeOnceAsync(CancellationToken.None);
        Assert.Equal(1, _store.Reads);
        Assert.Empty(_handler.Requests);

        var down = await GoDownAsync(alerter);
        Assert.Equal((DatabaseState.Down, 2, 0), (down.State, down.Sent, down.Failed));
        Assert.Equal(["/bot" + Token + "/sendMessage"], TelegramPaths());
        Assert.Equal(new Uri(Hook), _handler.Requests.Single(r => r.Uri.Host == "discord.com").Uri);
    }

    [Fact]
    public async Task The_cache_survives_a_key_ring_that_becomes_unreadable_because_it_holds_the_decrypted_secret()
    {
        var ciphertext = Encrypt(Token);
        _store.Records = [new AlertChannelRecord(7, "Telegram", null, "-100123", ciphertext)];
        var alerter = Alerter(new DatabaseAlertOptions { FailuresToAlert = 1 });
        await alerter.ProbeOnceAsync(CancellationToken.None);

        // The key ring becomes unreadable: the same ciphertext no longer decrypts, so an alerter that cached the
        // ciphertext (and decrypted it at send time) would have nothing to send with.
        _keys.Lost = true;
        Assert.Null(new NotificationChannelSecretProtector(_keys).Unprotect(ciphertext));

        var down = await GoDownAsync(alerter);
        Assert.Equal((1, 0), (down.Sent, down.Failed));
        Assert.Equal(["/bot" + Token + "/sendMessage"], TelegramPaths());
    }

    [Fact]
    public async Task Rotating_the_secret_keeps_the_channel_identity_so_Down_is_not_sent_twice()
    {
        _store.Records = [new AlertChannelRecord(7, "Telegram", null, "-100123", Encrypt(Token))];
        var alerter = Alerter(new DatabaseAlertOptions { FailuresToAlert = 1, ChannelRefreshMinutes = 60, SuccessesToRecover = 5 });
        await alerter.ProbeOnceAsync(CancellationToken.None);
        Assert.Equal(1, (await GoDownAsync(alerter)).Sent);

        // A short blip of good probes (not enough to recover) in which the secret is replaced in the admin UI.
        _store.Broken = false;
        _probe.Next = null;
        _store.Records = [new AlertChannelRecord(7, "Telegram", null, "-100123", Encrypt(OtherToken))];
        _changes.Bump();
        _clock.Advance(TimeSpan.FromSeconds(30));
        var blip = await alerter.ProbeOnceAsync(CancellationToken.None);
        Assert.Equal(2, _store.Reads); // the change signal forced a refresh long before ChannelRefreshMinutes
        Assert.Equal(DatabaseState.Down, blip.State);
        Assert.Equal(0, blip.Sent); // same channel ("db:7"), already told
        Assert.Single(_handler.Requests);
    }

    [Fact]
    public async Task Without_a_change_the_cache_is_refreshed_only_every_ChannelRefreshMinutes()
    {
        _store.Records = [new AlertChannelRecord(7, "Telegram", null, "-100123", Encrypt(Token))];
        var alerter = Alerter(new DatabaseAlertOptions { ChannelRefreshMinutes = 5 });
        await alerter.ProbeOnceAsync(CancellationToken.None);
        _clock.Advance(TimeSpan.FromMinutes(1));
        await alerter.ProbeOnceAsync(CancellationToken.None);
        Assert.Equal(1, _store.Reads);
        _changes.Bump();
        _clock.Advance(TimeSpan.FromSeconds(30));
        await alerter.ProbeOnceAsync(CancellationToken.None);
        Assert.Equal(2, _store.Reads);
        _clock.Advance(TimeSpan.FromMinutes(5));
        await alerter.ProbeOnceAsync(CancellationToken.None);
        Assert.Equal(3, _store.Reads);
    }

    [Fact]
    public async Task An_unreadable_stored_secret_falls_back_to_its_ref_or_fails_with_a_clear_error()
    {
        var lostRing = new EphemeralDataProtectionProvider();
        _store.Records =
        [
            new AlertChannelRecord(7, "Telegram", "Notifications:Telegram:Ops", "-100123", Encrypt(Token, lostRing)),
            new AlertChannelRecord(8, "Telegram", null, "-100999", Encrypt(Token, lostRing)),
        ];
        var alerter = Alerter(new DatabaseAlertOptions { FailuresToAlert = 1 });
        await alerter.ProbeOnceAsync(CancellationToken.None);
        var down = await GoDownAsync(alerter);
        Assert.Equal((1, 1), (down.Sent, down.Failed));
        Assert.Equal(["/bot111111111:CONFIGURED-abcdefghijklmnopqrstuvwxyz/sendMessage"], TelegramPaths());
    }

    [Fact]
    public async Task A_database_ref_channel_and_an_identical_configured_channel_get_one_message()
    {
        _store.Records = [new AlertChannelRecord(9, "Telegram", "Notifications:Telegram:Ops", "-100123", null)];
        var alerter = Alerter(new DatabaseAlertOptions
        {
            FailuresToAlert = 1,
            Channels = [new DatabaseAlertChannel { Kind = "telegram", SecretRef = "Notifications:Telegram:Ops", Target = "-100123" }],
        });
        await alerter.ProbeOnceAsync(CancellationToken.None);
        Assert.Equal(1, (await GoDownAsync(alerter)).Sent);
        Assert.Single(_handler.Requests);
    }

    [Fact]
    public async Task A_database_channel_with_a_stored_secret_and_a_ref_dedupes_with_an_identical_configured_channel_and_uses_the_stored_secret()
    {
        _store.Records = [new AlertChannelRecord(9, "Telegram", "Notifications:Telegram:Ops", "-100123", Encrypt(Token))];
        var alerter = Alerter(new DatabaseAlertOptions
        {
            FailuresToAlert = 1,
            Channels = [new DatabaseAlertChannel { Kind = "telegram", SecretRef = "Notifications:Telegram:Ops", Target = "-100123" }],
        });
        await alerter.ProbeOnceAsync(CancellationToken.None);
        Assert.Equal(1, (await GoDownAsync(alerter)).Sent);
        // One message to the chat, with the secret stored in the admin UI rather than the (possibly stale) configured one.
        Assert.Equal(["/bot" + Token + "/sendMessage"], TelegramPaths());
    }

    [Fact]
    public async Task A_refused_stored_secret_falls_back_to_the_configured_secret_of_the_same_chat()
    {
        // The stored token was revoked (Telegram answers 401); the configured break-glass token still works.
        Respond = r => new HttpResponseMessage(r.RequestUri!.AbsolutePath.Contains(Token, StringComparison.Ordinal)
            ? HttpStatusCode.Unauthorized : HttpStatusCode.OK);
        _store.Records = [new AlertChannelRecord(9, "Telegram", "Notifications:Telegram:Ops", "-100123", Encrypt(Token))];
        var alerter = Alerter(new DatabaseAlertOptions
        {
            FailuresToAlert = 1,
            Channels = [new DatabaseAlertChannel { Kind = "telegram", SecretRef = "Notifications:Telegram:Ops", Target = "-100123" }],
        });
        await alerter.ProbeOnceAsync(CancellationToken.None);
        var down = await GoDownAsync(alerter);
        Assert.Equal((1, 0), (down.Sent, down.Failed));
        Assert.Equal(["/bot" + Token + "/sendMessage", "/bot111111111:CONFIGURED-abcdefghijklmnopqrstuvwxyz/sendMessage"], TelegramPaths());

        // Without a SecretRef there is nothing to fall back to: the refusal is the result.
        _handler.Requests.Clear();
        _store.Broken = false;
        _store.Records = [new AlertChannelRecord(10, "Telegram", null, "-100999", Encrypt(Token))];
        var alone = Alerter(new DatabaseAlertOptions { FailuresToAlert = 1 });
        _probe.Next = null;
        await alone.ProbeOnceAsync(CancellationToken.None);
        var refused = await GoDownAsync(alone);
        Assert.Equal((0, 1), (refused.Sent, refused.Failed));
        Assert.Equal(["/bot" + Token + "/sendMessage"], TelegramPaths());
    }

    [Fact]
    public async Task Storing_a_secret_on_a_ref_channel_during_an_outage_keeps_its_identity_so_Down_is_not_sent_again()
    {
        _store.Records = [new AlertChannelRecord(9, "Telegram", "Notifications:Telegram:Ops", "-100123", null)];
        var alerter = Alerter(new DatabaseAlertOptions
        {
            FailuresToAlert = 1, SuccessesToRecover = 5, ChannelRefreshMinutes = 60, MinMessageIntervalSeconds = 10,
            Channels = [new DatabaseAlertChannel { Kind = "telegram", SecretRef = "Notifications:Telegram:Ops", Target = "-100123" }],
        });
        await alerter.ProbeOnceAsync(CancellationToken.None);
        Assert.Equal(1, (await GoDownAsync(alerter)).Sent);

        // A blip of good probes (not enough to recover) in which the owner stores the secret (the documented recovery
        // path: PATCH with the secret; the SecretRef stays).
        _store.Broken = false;
        _probe.Next = null;
        _store.Records = [new AlertChannelRecord(9, "Telegram", "Notifications:Telegram:Ops", "-100123", Encrypt(Token))];
        _changes.Bump();
        _clock.Advance(TimeSpan.FromSeconds(30));
        var blip = await alerter.ProbeOnceAsync(CancellationToken.None);
        Assert.Equal(2, _store.Reads);
        Assert.Equal((DatabaseState.Down, 0), (blip.State, blip.Sent));
        Assert.Single(_handler.Requests);

        // Recovery is announced once to the chat, with the stored secret.
        for (var i = 0; i < 5; i++)
        {
            _clock.Advance(TimeSpan.FromSeconds(30));
            await alerter.ProbeOnceAsync(CancellationToken.None);
        }

        Assert.Equal(DatabaseState.Up, alerter.State);
        Assert.Equal(["/bot111111111:CONFIGURED-abcdefghijklmnopqrstuvwxyz/sendMessage", "/bot" + Token + "/sendMessage"], TelegramPaths());
    }

    [Fact]
    public async Task Stores_without_stored_secrets_keep_working_through_the_legacy_list()
    {
        var legacy = new LegacyStore { Channels = [new DatabaseAlertChannel { Kind = "Telegram", SecretRef = "Notifications:Telegram:Ops", Target = "-1" }] };
        var records = await ((IDatabaseAlertStore)legacy).ListAlertChannelRecordsAsync(CancellationToken.None);
        var record = Assert.Single(records);
        Assert.Equal((null, "Telegram", "Notifications:Telegram:Ops", "-1", null), (record.Id, record.Kind, record.SecretRef, record.Target, record.SecretCiphertext));

        var alerter = Alerter(new DatabaseAlertOptions { FailuresToAlert = 1 }, legacy);
        await alerter.ProbeOnceAsync(CancellationToken.None);
        _probe.Next = "timeout";
        _clock.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(1, (await alerter.ProbeOnceAsync(CancellationToken.None)).Sent);
    }
}
