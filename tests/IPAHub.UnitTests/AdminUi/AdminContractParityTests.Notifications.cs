using System.Reflection;
using System.Text.RegularExpressions;
using IPAHub.Contracts.Admin;

namespace IPAHub.UnitTests.AdminUi;

/// <summary>
/// The notification-channel part of contract.js (routes, event types, secret shape checks, delivery error texts) against
/// the server code that defines the same values.
/// </summary>
public partial class AdminContractParityTests
{
    private const string TelegramTokenContract = @"^[0-9]{5,12}:[A-Za-z0-9_-]{30,64}$";

    [Fact]
    public void Notification_routes_are_the_channel_routes()
    {
        Assert.Equal("/admin/notifications/channels", JsString("channels"));
        Assert.Contains("notificationRoutes: Object.freeze({", Contract, StringComparison.Ordinal);
    }

    [Fact]
    public void Notification_events_are_exactly_the_event_types_the_server_emits()
    {
        // The concrete event types queued by IncidentStore and the outage alerter (the wildcards "incident.*" and "*" are
        // subscription-only). Literals, so this test does not depend on where the server keeps its constant class.
        string[] emitted = ["incident.opened", "incident.resolved"];
        var src = Path.Combine(AdminUiFiles.RepoRoot, "src");
        var sources = string.Join("\n", Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories).Select(File.ReadAllText));
        Assert.All(emitted, e => Assert.Contains("\"" + e + "\"", sources, StringComparison.Ordinal));
        Assert.Equal(emitted, JsList("notificationEvents"));
        Assert.Equal(emitted.Order(), JsMapKeys("notificationEventHelp").Order());

        // Once the Contracts constant class exists (NotificationContracts.cs), its All list must be the same.
        var contractsType = typeof(NotificationChannelKinds).Assembly.GetTypes().SingleOrDefault(t => t.Name == "NotificationEvents");
        if (contractsType is null) return;
        var all = (object?)contractsType.GetProperty("All", BindingFlags.Public | BindingFlags.Static)?.GetValue(null)
                  ?? contractsType.GetField("All", BindingFlags.Public | BindingFlags.Static)?.GetValue(null);
        Assert.NotNull(all);
        Assert.Equal(((IEnumerable<string>)all).Order(), JsList("notificationEvents").Order());
    }

    [Fact]
    public void Notification_kinds_have_a_secret_shape_and_help_in_the_page()
    {
        var page = AdminUiFiles.Read("js/pages/notifications.js");
        foreach (var kind in NotificationChannelKinds.All)
            Assert.Contains("    " + kind + ": {", page, StringComparison.Ordinal);
    }

    [Fact]
    public void Telegram_token_pattern_is_the_contract_pattern_and_accepts_only_bot_tokens()
    {
        var pattern = JsRegex("notificationTelegramTokenPattern");
        Assert.Equal(TelegramTokenContract, pattern.ToString());
        Assert.Matches(pattern, "123456789:AAHdqTcvCH1vGWJxfSeofSAs0K5PALDsaw0");
        Assert.Matches(pattern, "12345:" + new string('a', 30));
        Assert.DoesNotMatch(pattern, "1234:" + new string('a', 30));                // bot id too short
        Assert.DoesNotMatch(pattern, "123456789:" + new string('a', 29));          // secret part too short
        Assert.DoesNotMatch(pattern, "123456789:" + new string('a', 65));          // too long
        Assert.DoesNotMatch(pattern, "bot123456789:AAHdqTcvCH1vGWJxfSeofSAs0K5PALDsaw0");
        Assert.DoesNotMatch(pattern, "123456789:AAHdqTcvCH1vGWJxfSeofSAs0K5PALD saw0");
    }

    [Fact]
    public void Telegram_chat_pattern_accepts_numeric_ids_and_public_names_only()
    {
        var pattern = JsRegex("notificationTelegramChatPattern");
        foreach (var ok in new[] { "-1001234567890", "123456789", "@sideload_alerts", "@abcde" })
            Assert.Matches(pattern, ok);
        foreach (var bad in new[] { "", "@abc", "@1abcde", "sideload_alerts", "-", "123456789012345678901", "https://t.me/sideload" })
            Assert.DoesNotMatch(pattern, bad);
    }

    [Fact]
    public void Discord_webhook_pattern_accepts_only_discord_webhook_urls()
    {
        var pattern = JsRegex("notificationDiscordWebhookPattern");
        var token = new string('x', 68);
        Assert.Matches(pattern, "https://discord.com/api/webhooks/1234567890/" + token);
        Assert.Matches(pattern, "https://discordapp.com/api/webhooks/1234567890/" + token);
        foreach (var bad in new[]
                 {
                     "http://discord.com/api/webhooks/1234567890/" + token,
                     "https://evil.example/api/webhooks/1234567890/" + token,
                     "https://discord.com.evil.example/api/webhooks/1234567890/" + token,
                     "https://discordxcom/api/webhooks/1234567890/" + token,
                     "https://discord.com:8443/api/webhooks/1234567890/" + token,
                     "https://user@discord.com/api/webhooks/1234567890/" + token,
                     "https://discord.com/api/webhooks/1234567890/" + token + "?wait=true",
                     "https://discord.com/api/webhooks/1234567890/" + token + "#x",
                     "https://discord.com/api/channels/1234567890/" + token,
                 })
            Assert.DoesNotMatch(pattern, bad);
        Assert.True(JsInt("notificationSecretMaxLength") >= 512);
    }

    [Fact]
    public void Every_delivery_error_category_the_server_returns_has_a_message()
    {
        // Literal categories in `new DeliveryResult(false, "...")` across the operations code; http_NNN and network_* are
        // prefixes handled by the page itself.
        var dir = Path.Combine(AdminUiFiles.RepoRoot, "src", "IPAHub.Infrastructure", "Operations");
        var categories = Directory.EnumerateFiles(dir, "*.cs")
            .SelectMany(f => DeliveryErrorLiteral().Matches(File.ReadAllText(f)).Select(m => m.Groups[1].Value))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        Assert.Contains("secret_invalid", categories);
        var messages = JsMapKeys("notificationDeliveryErrorMessages");
        Assert.All(categories, c => Assert.Contains(c, messages));
        Assert.Contains("secret_undecryptable", messages);
        var page = AdminUiFiles.Read("js/pages/notifications.js");
        Assert.Contains(@"/^http_(\d{3})$/", page, StringComparison.Ordinal);
        Assert.Contains("/^network_/", page, StringComparison.Ordinal);
    }

    /// <summary>A pattern string of contract.js as the browser sees it (JavaScript string escapes removed).</summary>
    private static Regex JsRegex(string name) => new(JsString(name).Replace(@"\\", @"\", StringComparison.Ordinal), RegexOptions.CultureInvariant);

    [GeneratedRegex(@"new DeliveryResult\(false, ""([a-z_]*[a-z])""")]
    private static partial Regex DeliveryErrorLiteral();
}
