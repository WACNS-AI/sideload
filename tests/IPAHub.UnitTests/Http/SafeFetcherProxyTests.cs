using System.Net.Sockets;
using IPAHub.Application.Ports;
using IPAHub.Domain;
using IPAHub.Infrastructure.Http;
using IPAHub.Infrastructure.Http.Proxies;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace IPAHub.UnitTests.Http;

/// <summary>SafeFetcher over the exits: loopback servers act as the upstream and as http proxies (a proxied request
/// arrives with an absolute address; an https one as CONNECT).</summary>
public sealed class SafeFetcherProxyTests
{
    private const string Password = "s3cret-pw";
    private readonly FakeProxyStore _store = new();
    private readonly ProxyOptions _options = new() { Hosts = "127.0.0.1", UseDirect = false, AttemptSeconds = 2 };

    private (SafeFetcher Fetcher, OutboundExits Exits) Build(params string[] proxies)
    {
        _store.Set(proxies);
        var monitor = new FixedOptions<ProxyOptions>(_options);
        var fetcher = Options.Create(new FetcherOptions { AllowHttp = true, AllowPrivateHosts = ["127.0.0.1"] });
        var exits = new OutboundExits(_store, monitor, fetcher, TimeProvider.System, NullLogger<OutboundExits>.Instance);
        return (new SafeFetcher(fetcher, NullLogger<SafeFetcher>.Instance, exits, monitor), exits);
    }

    private static FetchRequest Request(string url) => new(url, null, null, 1024 * 1024, 1024 * 1024, TimeSpan.FromSeconds(20));

    private static LoopbackHttpServer Answers(int status, string body = "{}", params string[] headers) =>
        new((_, _, s) => LoopbackHttpServer.WriteAsync(s, status, "X", System.Text.Encoding.UTF8.GetBytes(body), headers));

    private static string Proxy(LoopbackHttpServer s) => $"http://joe:{Password}@127.0.0.1:{s.Port}";

    private static int DeadPort()
    {
        using var l = new TcpListener(System.Net.IPAddress.Loopback, 0);
        l.Start();
        return ((System.Net.IPEndPoint)l.LocalEndpoint).Port;
    }

    [Fact]
    public async Task A_listed_host_is_fetched_through_the_proxy_and_others_and_probes_are_not()
    {
        await using var upstream = Answers(200, "direct");
        await using var proxy = Answers(200, "proxied");
        var (fetcher, exits) = Build(Proxy(proxy));
        using var _ = fetcher;
        using var __ = exits;

        var r = await fetcher.GetAsync(Request(upstream.Url("/repo.json")), CancellationToken.None);
        Assert.Equal("proxied", System.Text.Encoding.UTF8.GetString(r.Body!));
        Assert.Equal(["GET " + upstream.Url("/repo.json")], proxy.Requests);
        Assert.Empty(upstream.Requests);

        await fetcher.ProbeAsync(upstream.Url("/app.ipa"), TimeSpan.FromSeconds(5), CancellationToken.None);
        Assert.Single(proxy.Requests);

        _options.Hosts = "api.github.com";
        r = await fetcher.GetAsync(Request(upstream.Url("/repo.json")), CancellationToken.None);
        Assert.Equal("direct", System.Text.Encoding.UTF8.GetString(r.Body!));
    }

    [Fact]
    public async Task A_rate_limited_and_a_dead_proxy_rest_and_the_next_one_answers()
    {
        await using var limited = Answers(403, "{}", "x-ratelimit-remaining: 0", "Retry-After: 600");
        await using var good = Answers(200, "ok");
        var (fetcher, exits) = Build(Proxy(limited), $"127.0.0.1:{DeadPort()}", Proxy(good));
        using var _ = fetcher;
        using var __ = exits;

        for (var i = 0; i < 3; i++)
            Assert.Equal(FetchStatus.Ok, (await fetcher.GetAsync(Request("http://127.0.0.1:9/repo.json"), CancellationToken.None)).Status);

        Assert.Single(limited.Requests);
        Assert.Equal(3, good.Requests.Count);
        Assert.Equal("Rate limited (HTTP 403)", exits.Status("proxy:1").LastProblem);
        Assert.StartsWith("No connection to the proxy", exits.Status("proxy:2").LastProblem, StringComparison.Ordinal);
    }

    [Fact]
    public async Task When_every_connection_rests_the_failure_is_local_and_says_when_to_come_back()
    {
        await using var limited = Answers(403, "{}", "x-ratelimit-remaining: 0", "Retry-After: 600");
        var (fetcher, exits) = Build(Proxy(limited));
        using var _ = fetcher;
        using var __ = exits;

        var first = await fetcher.GetAsync(Request("http://127.0.0.1:9/repo.json"), CancellationToken.None);
        Assert.Equal((FetchErrorCodes.RateLimited, false), (first.ErrorCode, first.Permanent));
        var second = await fetcher.GetAsync(Request("http://127.0.0.1:9/repo.json"), CancellationToken.None);
        Assert.Equal(FetchErrorCodes.ExitsResting, second.ErrorCode);
        Assert.True(FetchErrorCodes.IsLocal(second.ErrorCode));
        Assert.InRange(second.RetryAfter!.Value.TotalSeconds, 590, 631);
        Assert.Single(limited.Requests);
    }

    [Fact]
    public async Task A_refusal_through_a_proxy_is_not_permanent_but_a_missing_document_is()
    {
        await using var refuses = Answers(403);
        await using var missing = Answers(404);
        var (fetcher, exits) = Build(Proxy(refuses));
        using (fetcher)
        using (exits)
            Assert.False((await fetcher.GetAsync(Request("http://127.0.0.1:9/a"), CancellationToken.None)).Permanent);

        (fetcher, exits) = Build(Proxy(missing));
        using (fetcher)
        using (exits)
            Assert.True((await fetcher.GetAsync(Request("http://127.0.0.1:9/a"), CancellationToken.None)).Permanent);
    }

    [Fact]
    public async Task A_proxy_that_refuses_the_tunnel_or_hangs_is_a_proxy_error_without_the_login()
    {
        await using var refuses = Answers(407);
        await using var hangs = new LoopbackHttpServer((_, _, _) => Task.Delay(TimeSpan.FromSeconds(6)));
        var (fetcher, exits) = Build(Proxy(refuses), Proxy(hangs));
        using var _ = fetcher;
        using var __ = exits;

        var r = await fetcher.GetAsync(Request("https://127.0.0.1:9/repo.json"), CancellationToken.None);

        Assert.Equal(FetchErrorCodes.ProxyError, r.ErrorCode);
        Assert.False(r.Permanent);
        Assert.StartsWith("CONNECT 127.0.0.1:9", refuses.Requests.First(), StringComparison.Ordinal);
        Assert.All([r.ErrorMessage, exits.Status("proxy:1").LastProblem, exits.Status("proxy:2").LastProblem], m =>
        {
            Assert.NotNull(m);
            Assert.DoesNotContain(Password, m, StringComparison.Ordinal);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_proxy_that_uses_up_the_fetch_deadline_is_to_blame_not_the_source(bool thenDirect)
    {
        await using var hangs = new LoopbackHttpServer((_, _, _) => Task.Delay(TimeSpan.FromSeconds(6)));
        await using var upstream = new LoopbackHttpServer((_, _, _) => Task.Delay(TimeSpan.FromSeconds(6)));
        _options.AttemptSeconds = thenDirect ? 1 : 15;
        _options.UseDirect = thenDirect;
        var (fetcher, exits) = Build(Proxy(hangs));
        using var _ = fetcher;
        using var __ = exits;
        await exits.AppliesToAsync("127.0.0.1", CancellationToken.None);
        if (thenDirect) exits.Next("127.0.0.1", new HashSet<string>()); // direct had its turn: the proxy is next

        var r = await fetcher.GetAsync(Request(upstream.Url("/repo.json")) with { Deadline = TimeSpan.FromSeconds(2) }, CancellationToken.None);

        Assert.Equal(FetchErrorCodes.ProxyError, r.ErrorCode);
        Assert.NotNull(exits.Status("proxy:1").RestingUntil);
        Assert.Null(exits.Status("direct").RestingUntil);
    }

    [Fact]
    public async Task A_caller_that_cancels_gets_a_cancellation_and_the_proxy_is_not_blamed()
    {
        await using var hangs = new LoopbackHttpServer((_, _, _) => Task.Delay(TimeSpan.FromSeconds(6)));
        var (fetcher, exits) = Build(Proxy(hangs));
        using var _ = fetcher;
        using var __ = exits;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fetcher.GetAsync(Request("http://127.0.0.1:9/a"), cts.Token));
        Assert.Null(exits.Status("proxy:1").RestingUntil);
    }

    [Theory]
    [InlineData("http://10.0.0.1:8080")]
    [InlineData("socks5://169.254.169.254:1080")]
    public async Task A_proxy_on_a_private_address_is_never_contacted(string proxy)
    {
        var checker = new ProxyChecker(Options.Create(new FetcherOptions()), TimeProvider.System);
        Assert.True(OutboundProxy.TryParse(proxy, out var p));
        var check = await checker.CheckAsync(p, "https://api.github.com/", TimeSpan.FromSeconds(5), CancellationToken.None);
        Assert.Equal((false, "The proxy's address is not public"), (check.Ok, check.Message));
    }

    [Fact]
    public async Task A_destination_on_a_private_address_is_blocked_before_any_proxy_is_asked()
    {
        await using var proxy = Answers(200);
        _options.Hosts = "10.0.0.1";
        var (fetcher, exits) = Build(Proxy(proxy));
        using var _ = fetcher;
        using var __ = exits;

        var r = await fetcher.GetAsync(Request("https://10.0.0.1/repo.json"), CancellationToken.None);

        Assert.Equal(FetchStatus.Failed, r.Status);
        Assert.Empty(proxy.Requests);
    }
}
