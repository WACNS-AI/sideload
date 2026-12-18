using System.Net;
using System.Text;
using IPAHub.Contracts.Admin;
using IPAHub.Infrastructure.Identity;
using IPAHub.Infrastructure.Notifications;
using IPAHub.Infrastructure.Operations;
using IPAHub.UnitTests.Operations;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using static IPAHub.UnitTests.Notifications.NotificationChannelRulesTests;

namespace IPAHub.UnitTests.Notifications;

/// <summary>Encryption of channel secrets, resolution (stored first, configuration fallback) and sending with them.</summary>
public sealed class NotificationSecretTests
{
    private readonly EphemeralDataProtectionProvider _keys = new();

    private static IConfiguration Config(Dictionary<string, string?>? values = null) =>
        new ConfigurationBuilder().AddInMemoryCollection(values ?? new Dictionary<string, string?>
        {
            ["Notifications:Telegram:Fallback"] = "987654321:FALLBACK-abcdefghijklmnopqrstuvwxyz",
            ["Database:ConnectionString"] = "Server=db;Password=hunter2",
        }).Build();

    private NotificationSecretResolver Resolver(IDataProtectionProvider? keys = null) =>
        new(new NotificationChannelSecretProtector(keys ?? _keys), Config(), new NotificationOptions());

    [Fact]
    public void Protect_round_trips_and_the_ciphertext_does_not_contain_the_secret()
    {
        var protector = new NotificationChannelSecretProtector(_keys);
        var ciphertext = protector.Protect(Token);
        Assert.Equal(Token, protector.Unprotect(ciphertext));
        Assert.DoesNotContain(Token, Encoding.UTF8.GetString(ciphertext), StringComparison.Ordinal);
        Assert.DoesNotContain("abcdefghijklmnop", Encoding.Latin1.GetString(ciphertext), StringComparison.Ordinal);
        Assert.Null(protector.Unprotect(null));
        Assert.Null(protector.Unprotect([]));
    }

    [Fact]
    public void Another_key_ring_or_tampered_bytes_or_another_purpose_cannot_decrypt()
    {
        var ciphertext = new NotificationChannelSecretProtector(_keys).Protect(Token);
        Assert.Null(new NotificationChannelSecretProtector(new EphemeralDataProtectionProvider()).Unprotect(ciphertext)); // lost key ring

        var tampered = (byte[])ciphertext.Clone();
        tampered[^1] ^= 0x5a;
        Assert.Null(new NotificationChannelSecretProtector(_keys).Unprotect(tampered));

        // TOTP secrets share the key ring but not the purpose: neither ciphertext opens with the other protector.
        var totp = new TotpSecretProtector(_keys);
        Assert.Null(totp.Unprotect(System.Buffers.Text.Base64Url.EncodeToString(ciphertext)));
        var totpCipher = totp.Protect(Encoding.UTF8.GetBytes("totp-secret-bytes"));
        Assert.Null(new NotificationChannelSecretProtector(_keys).Unprotect(System.Buffers.Text.Base64Url.DecodeFromChars(totpCipher)));
    }

    [Fact]
    public void Resolve_prefers_the_stored_secret_then_falls_back_to_the_configured_ref()
    {
        var stored = new NotificationChannelSecretProtector(_keys).Protect(Token);
        var lost = new NotificationChannelSecretProtector(new EphemeralDataProtectionProvider()).Protect(Token);

        var r = Resolver().Resolve(stored, "Notifications:Telegram:Fallback");
        Assert.Equal((Token, SecretSource.Stored, false), (r.Value, r.Source, r.StoredUnreadable));

        r = Resolver().Resolve(lost, "Notifications:Telegram:Fallback");
        Assert.Equal(("987654321:FALLBACK-abcdefghijklmnopqrstuvwxyz", SecretSource.Configuration, true), (r.Value, r.Source, r.StoredUnreadable));

        r = Resolver().Resolve(lost, null);
        Assert.Equal((null, NotificationSecretErrors.Undecryptable, true), (r.Value, r.Error, r.StoredUnreadable));
        // A broken fallback still reports the unreadable stored secret: re-entering it is the fix.
        Assert.Equal(NotificationSecretErrors.Undecryptable, Resolver().Resolve(lost, "Notifications:Telegram:Unset").Error);

        Assert.Equal(NotificationSecretErrors.RefNotAllowed, Resolver().Resolve(null, "Database:ConnectionString").Error);
        Assert.Null(Resolver().Resolve(null, "Database:ConnectionString").Value);
        Assert.Equal(NotificationSecretErrors.Missing, Resolver().Resolve(null, "Notifications:Telegram:Unset").Error);
        Assert.Equal(NotificationSecretErrors.Missing, Resolver().Resolve(null, null).Error);
        Assert.Equal(SecretSource.Configuration, Resolver().Resolve(null, "Notifications:Telegram:Fallback").Source);
    }

    [Fact]
    public void Resolved_secret_and_requests_never_print_the_secret()
    {
        var r = Resolver().Resolve(new NotificationChannelSecretProtector(_keys).Protect(Token), null);
        Assert.DoesNotContain(Token, r.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(Hook, new CreateChannelRequest("Discord", "Ops", null, Hook, ["incident.opened"], "new hook").ToString(),
            StringComparison.Ordinal);
        Assert.DoesNotContain(Token, new UpdateChannelRequest(null, null, Token, null, null, "rotate").ToString(), StringComparison.Ordinal);
        Assert.Contains("<unchanged>", new UpdateChannelRequest("x", null, null, null, null, "rename").ToString(), StringComparison.Ordinal);
    }

    private NotificationSender Sender(NotificationSenderTests.RecordingHandler handler, IDataProtectionProvider? keys) =>
        new(new NotificationSenderTests.Factory(handler), Config(), Options.Create(new NotificationOptions()), keys);

    [Fact]
    public async Task Channel_delivery_uses_the_stored_secret_then_the_fallback_and_reports_an_unreadable_one()
    {
        var h = new NotificationSenderTests.RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        var sender = Sender(h, _keys);
        var stored = new NotificationChannelSecretProtector(_keys).Protect(Token);
        var lost = new NotificationChannelSecretProtector(new EphemeralDataProtectionProvider()).Protect(Token);

        Assert.True((await sender.SendChannelAsync("Telegram", stored, null, "-100123", "hi", CancellationToken.None)).Success);
        Assert.Equal("/bot" + Token + "/sendMessage", h.Requests[^1].Uri.AbsolutePath);

        Assert.True((await sender.SendChannelAsync("telegram", lost, "Notifications:Telegram:Fallback", "-100123", "hi", CancellationToken.None)).Success);
        Assert.Equal("/bot987654321:FALLBACK-abcdefghijklmnopqrstuvwxyz/sendMessage", h.Requests[^1].Uri.AbsolutePath);

        var count = h.Requests.Count;
        var failed = await sender.SendChannelAsync("Telegram", lost, null, "-100123", "hi", CancellationToken.None);
        Assert.Equal((false, NotificationSecretErrors.Undecryptable), (failed.Success, failed.Error));
        Assert.Equal(count, h.Requests.Count);

        // Without a Data Protection provider a stored secret cannot be read; the configured fallback still works.
        var noKeys = Sender(h, null);
        Assert.Equal(NotificationSecretErrors.Undecryptable, (await noKeys.SendChannelAsync("Telegram", stored, null, "-1", "x", CancellationToken.None)).Error);
        Assert.Equal("unsupported_channel_kind", (await sender.SendChannelAsync("Slack", stored, null, null, "x", CancellationToken.None)).Error);
    }

    [Fact]
    public async Task Send_with_secret_validates_the_secret_and_target_like_configured_secrets()
    {
        var h = new NotificationSenderTests.RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.NoContent));
        var sender = Sender(h, _keys);
        Assert.True((await sender.SendWithSecretAsync("Discord", Hook, null, "hi", CancellationToken.None)).Success);
        Assert.Equal("discord.com", h.Requests[^1].Uri.Host);
        Assert.Equal("secret_invalid", (await sender.SendWithSecretAsync("Discord", "https://evil.example.com/api/webhooks/1/abcdefghijklmnopqrstuvwxyz", null, "x",
            CancellationToken.None)).Error);
        Assert.Equal("target_invalid", (await sender.SendWithSecretAsync("Telegram", Token, "not a chat", "x", CancellationToken.None)).Error);
        Assert.Equal(NotificationSecretErrors.Missing, (await sender.SendWithSecretAsync("Telegram", " ", "-1", "x", CancellationToken.None)).Error);
        Assert.Single(h.Requests);
    }
}
