using IPAHub.Contracts.Admin;
using IPAHub.Infrastructure.Notifications;

namespace IPAHub.UnitTests.Notifications;

public sealed class NotificationChannelRulesTests
{
    internal const string Token = "123456789:AAH-abcdefghijklmnopqrstuvwxyz0123456";
    internal const string Hook = "https://discord.com/api/webhooks/1234567890/abcdefghijklmnopqrstuvwxyz_ABCDEFG";

    [Theory]
    [InlineData(Token, true)]
    [InlineData("12345:abcdefghijklmnopqrstuvwxyz0123", true)]
    [InlineData("1234:abcdefghijklmnopqrstuvwxyz0123", false)] // bot id too short
    [InlineData("1234567890123:abcdefghijklmnopqrstuvwxyz0123", false)] // bot id too long (contract: 5-12 digits)
    [InlineData("123456789:short", false)]
    [InlineData("123456789:abcdefghijklmnopqrstuvwxyz01234!", false)]
    [InlineData(" 123456789:AAH-abcdefghijklmnopqrstuvwxyz0123456", false)]
    [InlineData("", false)]
    [InlineData("١٢٣٤٥٦٧٨٩:AAH-abcdefghijklmnopqrstuvwxyz0123456", false)] // non-ASCII digits
    public void Telegram_token_shape(string token, bool ok) => Assert.Equal(ok, NotificationChannelRules.IsTelegramToken(token));

    [Theory]
    [InlineData("-100123", true)]
    [InlineData("42", true)]
    [InlineData("@my_channel", true)]
    [InlineData("@abc", false)]
    [InlineData("@1channel", false)]
    [InlineData("-", false)]
    [InlineData("123456789012345678901", false)]
    [InlineData("https://t.me/x", false)]
    [InlineData("-١٠٠١٢٣", false)] // non-ASCII digits
    public void Telegram_chat_shape(string chat, bool ok) => Assert.Equal(ok, NotificationChannelRules.IsTelegramChat(chat));

    [Theory]
    [InlineData(Hook, true)]
    [InlineData("https://discordapp.com/api/webhooks/1234567890/abcdefghijklmnopqrstuvwxyz_ABCDEFG", true)]
    [InlineData("https://DISCORD.com/api/webhooks/1234567890/abcdefghijklmnopqrstuvwxyz_ABCDEFG", true)]
    [InlineData("http://discord.com/api/webhooks/1234567890/abcdefghijklmnopqrstuvwxyz_ABCDEFG", false)]
    [InlineData("https://discord.com:8443/api/webhooks/1234567890/abcdefghijklmnopqrstuvwxyz_ABCDEFG", false)]
    [InlineData("https://user:pw@discord.com/api/webhooks/1234567890/abcdefghijklmnopqrstuvwxyz_ABCDEFG", false)]
    [InlineData("https://discord.com/api/webhooks/1234567890/abcdefghijklmnopqrstuvwxyz_ABCDEFG?wait=true", false)]
    [InlineData("https://discord.com/api/webhooks/1234567890/abcdefghijklmnopqrstuvwxyz_ABCDEFG#x", false)]
    [InlineData("https://evil.example.com/api/webhooks/1234567890/abcdefghijklmnopqrstuvwxyz_ABCDEFG", false)]
    [InlineData("https://discord.com.evil.example/api/webhooks/1234567890/abcdefghijklmnopqrstuvwxyz_ABCDEFG", false)]
    [InlineData("https://canary.discord.com/api/webhooks/1234567890/abcdefghijklmnopqrstuvwxyz_ABCDEFG", false)]
    [InlineData("https://discord.com/api/webhooks/abc/abcdefghijklmnopqrstuvwxyz_ABCDEFG", false)]
    [InlineData("https://discord.com/api/v10/webhooks/1234567890/abcdefghijklmnopqrstuvwxyz_ABCDEFG", false)]
    [InlineData("not a url", false)]
    public void Discord_webhook_shape(string url, bool ok) => Assert.Equal(ok, NotificationChannelRules.IsDiscordWebhook(url));

    [Fact]
    public void Hint_is_the_last_four_characters_only()
    {
        Assert.Equal("…3456", NotificationChannelRules.Hint(Token));
        Assert.Equal("…DEFG", NotificationChannelRules.Hint(Hook));
        Assert.DoesNotContain("abcdefghijklmnop", NotificationChannelRules.Hint(Token), StringComparison.Ordinal);
        Assert.Equal("…", NotificationChannelRules.Hint("short"));
    }

    [Fact]
    public void Secret_and_target_checks_follow_the_kind_and_never_echo_the_secret()
    {
        Assert.Null(NotificationChannelRules.CheckSecret(NotificationChannelKinds.Telegram, Token));
        Assert.Null(NotificationChannelRules.CheckSecret(NotificationChannelKinds.Discord, Hook));
        var wrong = NotificationChannelRules.CheckSecret(NotificationChannelKinds.Telegram, Hook);
        Assert.NotNull(wrong);
        Assert.DoesNotContain(Hook, wrong, StringComparison.Ordinal);
        Assert.NotNull(NotificationChannelRules.CheckSecret(NotificationChannelKinds.Discord, Token));
        Assert.NotNull(NotificationChannelRules.CheckSecret(NotificationChannelKinds.Telegram, ""));
        Assert.NotNull(NotificationChannelRules.CheckSecret(NotificationChannelKinds.Discord, Hook + new string('a', 600)));

        Assert.Null(NotificationChannelRules.CheckTarget(NotificationChannelKinds.Telegram, "-100123"));
        Assert.NotNull(NotificationChannelRules.CheckTarget(NotificationChannelKinds.Telegram, null));
        Assert.NotNull(NotificationChannelRules.CheckTarget(NotificationChannelKinds.Telegram, "chat"));
        Assert.Null(NotificationChannelRules.CheckTarget(NotificationChannelKinds.Discord, null));
        Assert.Null(NotificationChannelRules.CheckTarget(NotificationChannelKinds.Discord, "  "));
        Assert.NotNull(NotificationChannelRules.CheckTarget(NotificationChannelKinds.Discord, "-100123"));
    }

    [Fact]
    public void Names_fit_the_100_character_column_not_the_general_200_character_admin_limit()
    {
        Assert.Equal(100, NotificationChannelRules.NameMax);
        Assert.Null(NotificationChannelRules.CheckName(new string('n', 100)));
        Assert.Null(NotificationChannelRules.CheckName("  " + new string('n', 100) + "  ")); // stored trimmed
        Assert.Equal("The name must be at most 100 characters.", NotificationChannelRules.CheckName(new string('n', 101)));
        Assert.NotNull(NotificationChannelRules.CheckName(new string('n', 150)));
        Assert.NotNull(NotificationChannelRules.CheckName(new string('n', IPAHub.Infrastructure.Admin.AdminValidation.NameMax)));
        Assert.NotNull(NotificationChannelRules.CheckName("   "));
        Assert.NotNull(NotificationChannelRules.CheckName(null));
    }

    [Theory]
    [InlineData("telegram", NotificationChannelKinds.Telegram)]
    [InlineData(" DISCORD ", NotificationChannelKinds.Discord)]
    [InlineData("slack", null)]
    [InlineData(null, null)]
    public void Kind_is_canonical(string? kind, string? expected) => Assert.Equal(expected, NotificationChannelRules.CanonicalKind(kind));

    [Fact]
    public void Events_are_canonical_distinct_and_known()
    {
        var (events, error) = NotificationChannelRules.CheckEvents(["INCIDENT.RESOLVED", "incident.opened", "incident.opened"]);
        Assert.Null(error);
        Assert.Equal([NotificationEvents.IncidentOpened, NotificationEvents.IncidentResolved], events);

        Assert.Empty(NotificationChannelRules.CheckEvents([]).Events!);
        Assert.NotNull(NotificationChannelRules.CheckEvents(null).Error);
        Assert.NotNull(NotificationChannelRules.CheckEvents(["*"]).Error);
        Assert.NotNull(NotificationChannelRules.CheckEvents(["incident.*"]).Error);
        Assert.NotNull(NotificationChannelRules.CheckEvents(["source.failing"]).Error);
    }

    [Fact]
    public void Contract_events_match_the_events_the_incident_code_emits()
    {
        Assert.Equal(IPAHub.Infrastructure.Operations.NotificationEvents.IncidentOpened, NotificationEvents.IncidentOpened);
        Assert.Equal(IPAHub.Infrastructure.Operations.NotificationEvents.IncidentResolved, NotificationEvents.IncidentResolved);
        Assert.Equal(["incident.opened", "incident.resolved"], NotificationEvents.All);
    }

    [Fact]
    public void Leaks_detects_the_secret_or_its_credential_part_in_free_text()
    {
        Assert.True(NotificationChannelRules.Leaks("new token " + Token, Token));
        Assert.True(NotificationChannelRules.Leaks("AAH-abcdefghijklmnopqrstuvwxyz0123456 rotated", Token));
        Assert.True(NotificationChannelRules.Leaks("hook abcdefghijklmnopqrstuvwxyz_ABCDEFG", Hook));
        Assert.False(NotificationChannelRules.Leaks("rotating the ops bot token", Token));
        Assert.False(NotificationChannelRules.Leaks(null, Token));
    }
}
