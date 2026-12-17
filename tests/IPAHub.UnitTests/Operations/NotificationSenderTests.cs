using System.Net;
using System.Text.Json;
using IPAHub.Infrastructure.Operations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace IPAHub.UnitTests.Operations;

public sealed class NotificationSenderTests
{
    private const string Token = "123456789:AAH-abcdefghijklmnopqrstuvwxyz0123456";
    private const string Hook = "https://discord.com/api/webhooks/1234567890/abcdefghijklmnopqrstuvwxyz_ABCDEFG";

    internal sealed class RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<(Uri Uri, string Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request.RequestUri!, request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken)));
            return respond(request);
        }
    }

    internal sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private static NotificationSender Sender(RecordingHandler handler, Dictionary<string, string?> settings) =>
        new(new Factory(handler), new ConfigurationBuilder().AddInMemoryCollection(settings).Build(), Options.Create(new NotificationOptions()));

    private static readonly Dictionary<string, string?> Secrets = new()
    {
        ["Notifications:Telegram:Main"] = Token,
        ["Notifications:Discord:Ops"] = Hook,
        ["Notifications:Discord:Evil"] = "https://evil.example.com/api/webhooks/1234567890/abcdefghijklmnopqrstuvwxyz_ABCDEFG",
        ["Notifications:Discord:Http"] = "http://discord.com/api/webhooks/1234567890/abcdefghijklmnopqrstuvwxyz_ABCDEFG",
        ["Database:ConnectionString"] = "Server=db;Password=hunter2",
    };

    [Fact]
    public async Task Telegram_posts_plain_text_to_the_bot_api()
    {
        var h = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        var r = await Sender(h, Secrets).SendAsync("Telegram", "Notifications:Telegram:Main", "-100123", "hello https://a.example/x?t=1", CancellationToken.None);
        Assert.True(r.Success);
        var (uri, body) = Assert.Single(h.Requests);
        Assert.Equal("api.telegram.org", uri.Host);
        Assert.Equal("/bot" + Token + "/sendMessage", uri.AbsolutePath);
        using var doc = JsonDocument.Parse(body);
        Assert.Equal("-100123", doc.RootElement.GetProperty("chat_id").GetString());
        Assert.Equal("hello https://a.example/x", doc.RootElement.GetProperty("text").GetString());
        Assert.False(doc.RootElement.TryGetProperty("parse_mode", out _));
    }

    [Fact]
    public async Task Discord_posts_with_mentions_disabled()
    {
        var h = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.NoContent));
        var r = await Sender(h, Secrets).SendAsync("discord", "Notifications:Discord:Ops", null, "@everyone disk", CancellationToken.None);
        Assert.True(r.Success);
        var (uri, body) = Assert.Single(h.Requests);
        Assert.Equal(new Uri(Hook), uri);
        using var doc = JsonDocument.Parse(body);
        Assert.Equal(0, doc.RootElement.GetProperty("allowed_mentions").GetProperty("parse").GetArrayLength());
    }

    [Theory]
    [InlineData("Discord", "Notifications:Discord:Evil", null, "secret_invalid")]
    [InlineData("Discord", "Notifications:Discord:Http", null, "secret_invalid")]
    [InlineData("Discord", "Database:ConnectionString", null, "secret_ref_not_allowed")]
    [InlineData("Discord", "Notifications:Missing", null, "secret_missing")]
    [InlineData("Telegram", "Notifications:Telegram:Main", "not a chat; DROP", "target_invalid")]
    [InlineData("Telegram", "Notifications:Discord:Ops", "-100", "secret_invalid")]
    [InlineData("Slack", "Notifications:Discord:Ops", null, "unsupported_channel_kind")]
    public async Task Misconfigured_channels_send_nothing(string kind, string secretRef, string? target, string error)
    {
        var h = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        var r = await Sender(h, Secrets).SendAsync(kind, secretRef, target, "x", CancellationToken.None);
        Assert.False(r.Success);
        Assert.Equal(error, r.Error);
        Assert.Empty(h.Requests);
    }

    [Fact]
    public async Task Errors_are_categories_without_secrets()
    {
        var h = new RecordingHandler(_ =>
        {
            var resp = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            resp.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(30));
            return resp;
        });
        var r = await Sender(h, Secrets).SendAsync("Telegram", "Notifications:Telegram:Main", "-1", "x", CancellationToken.None);
        Assert.Equal("rate_limited", r.Error);
        Assert.Equal(TimeSpan.FromSeconds(30), r.RetryAfter);

        var failing = new RecordingHandler(_ => throw new HttpRequestException(HttpRequestError.ConnectionError, "connect to " + Hook));
        var r2 = await Sender(failing, Secrets).SendAsync("Discord", "Notifications:Discord:Ops", null, "x", CancellationToken.None);
        Assert.Equal("network_connectionerror", r2.Error);
        Assert.DoesNotContain("webhooks", r2.Error!, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("https://api.telegram.org/botX/sendMessage", true)]
    [InlineData("https://discordapp.com/api/webhooks/1/x", true)]
    [InlineData("https://discord.com:8443/api/webhooks/1/x", false)]
    [InlineData("https://user:pw@discord.com/api/webhooks/1/x", false)]
    [InlineData("https://discord.com.evil.example/api", false)]
    [InlineData("http://api.telegram.org/bot", false)]
    public void Destination_allowlist(string url, bool expected) => Assert.Equal(expected, NotificationSender.IsAllowedDestination(new Uri(url)));
}
