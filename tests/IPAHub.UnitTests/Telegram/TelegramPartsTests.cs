using IPAHub.Contracts.Admin;
using System.Text.Json;
using IPAHub.Application.Icons;
using IPAHub.Application.Sources;
using IPAHub.Application.Sources.Adapters;
using IPAHub.Domain;
using IPAHub.Infrastructure.Telegram;
using IPAHub.UnitTests.Icons;

namespace IPAHub.UnitTests.Telegram;

public sealed class TelegramPartsTests
{
    [Theory]
    [InlineData("https://t.me/Some_App", "some_app")]
    [InlineData("https://t.me/s/some_app", "some_app")]
    [InlineData("https://telegram.me/some_app/123?single", "some_app")]
    [InlineData("https://t.me/+AbCdEf", null)]
    [InlineData("https://t.me/joinchat/AbCdEf", null)]
    [InlineData("https://t.me/c/12345/6", null)]
    [InlineData("https://t.me/", null)]
    [InlineData("https://t.me/some_app/abc", null)]
    [InlineData("https://t.me.example.com/some_app", null)]
    [InlineData(null, null)]
    public void A_channel_has_one_address(string? url, string? name)
    {
        Assert.Equal(name is not null, TelegramChannelUrl.TryParse(url, out var canonical, out var parsed));
        Assert.Equal(name ?? "", parsed);
        Assert.Equal(name is null ? "" : "https://t.me/" + name, canonical);
    }

    [Fact]
    public async Task An_app_file_states_its_own_details()
    {
        var ipa = IconFixtures.Ipa(("Payload/A.app/Info.plist", IconFixtures.XmlInfo(
            "<key>CFBundleIdentifier</key><string>com.example.a</string><key>CFBundleName</key><string>A</string><key>CFBundleDisplayName</key><string>App A</string>"
            + "<key>CFBundleShortVersionString</key><string>1.2</string><key>CFBundleVersion</key><string>34</string><key>MinimumOSVersion</key><string>15.0</string>")));
        Assert.Equal(new IpaDetails("com.example.a", "App A", "1.2", "34", "15.0", null), await IpaDetails.ReadAsync(new MemoryStream(ipa), CancellationToken.None));
    }

    [Theory]
    [InlineData("<key>CFBundleIdentifier</key><string>com.example.a</string>")]
    [InlineData("<key>CFBundleShortVersionString</key><string>1.2</string>")]
    public async Task A_file_without_an_id_or_a_version_is_refused(string info) =>
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            IpaDetails.ReadAsync(new MemoryStream(IconFixtures.Ipa(("Payload/A.app/Info.plist", IconFixtures.XmlInfo(info)))), CancellationToken.None));

    [Fact]
    public void Files_of_one_app_are_versions_and_the_modification_is_only_what_the_settings_state()
    {
        var at = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        TelegramDocumentFile File(string id, string name, string version, int day) =>
            new(id, name, version, null, null, $"https://files.example.com/{version}.ipa", 5, null, null, "Cracked!", at.AddDays(day));
        var root = JsonSerializer.SerializeToElement(new TelegramDocument("Channel", null, "https://t.me/channel",
            [File("com.example.a", "A", "1.0", 0), File("com.example.b", "B++", "3.0", 1), File("com.Example.A", "A", "2.0", 2)]), TelegramAdapter.Json);

        var adapter = new TelegramAdapter();
        Assert.Equal(0, adapter.Detect(root));
        var parsed = adapter.Parse(root, ParseLimits.Default);
        Assert.Equal(["A", "B++"], parsed.Entries.Select(e => e.Name).Order());
        Assert.Equal(["2.0", "1.0"], parsed.Entries.Single(e => e.Name == "A").Versions.Select(v => v.VersionRaw));
        Assert.All(parsed.Entries, e => Assert.Equal(ModificationType.Unknown, e.ModificationHint));
        Assert.Throws<SourceFormatException>(() => adapter.Parse(JsonSerializer.SerializeToElement(new { apps = Array.Empty<int>() }), ParseLimits.Default));
    }

    [Fact]
    public void Secrets_are_never_printed()
    {
        Assert.DoesNotContain("hash-value", new TelegramAccount(1, "hash-value", 5, "x", [1]).ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("97312345678", new TelegramPhoneDto("97312345678").ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("secret-value", new FileStorageSettings("a", "b", "key", "secret-value", "https://x").ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(420, "FLOOD_WAIT_X", "telegram_wait", false, false)]
    [InlineData(401, "AUTH_KEY_UNREGISTERED", "telegram_signed_out", false, true)]
    [InlineData(400, "USERNAME_NOT_OCCUPIED", "channel_not_found", true, false)]
    [InlineData(400, "CHANNEL_PRIVATE", "channel_private", true, false)]
    [InlineData(500, "INTERNAL", "telegram_error", false, false)]
    public void Telegram_errors_are_sorted(int code, string message, string expected, bool permanent, bool signedOut)
    {
        var ex = WTelegramGateway.Translate(new TL.RpcException(code, message, 90));
        Assert.Equal((expected, permanent, signedOut), (ex.Code, ex.Permanent, ex.SignedOut));
        Assert.Equal(code == 420 ? TimeSpan.FromSeconds(90) : null, ex.RetryAfter);
    }
}
