using System.Text;
using IPAHub.Application.Ports;
using IPAHub.Domain;
using IPAHub.Infrastructure.Http;
using IPAHub.Infrastructure.Http.Proxies;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace IPAHub.UnitTests.Http;

/// <summary>GitHub tokens: which exit is chosen, where the token is sent, and which tokens are accepted.</summary>
public sealed class GitHubTokenTests
{
    private const string Token = "github_pat_abcdefghijklmnopqrstuvwxyz";
    private static readonly HashSet<string> None = [];

    private sealed class TokenStore(params StoredGitHubToken[] rows) : IGitHubTokenStore
    {
        public long Version => 1;
        public Task<IReadOnlyList<StoredGitHubToken>> ListAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<StoredGitHubToken>>(rows);
    }

    private static StoredGitHubToken Row(long id, string? token = Token, bool ok = true) =>
        new(id, "t" + id, "…wxyz", token, new TokenCheck(ok, "x", DateTimeOffset.UnixEpoch), DateTimeOffset.UnixEpoch);

    private static async Task<OutboundExits> Exits(ProxyOptions options, FakeProxyStore proxies, params StoredGitHubToken[] rows)
    {
        var exits = new OutboundExits(proxies, new FixedOptions<ProxyOptions>(options), Options.Create(new FetcherOptions()), new FakeTimeProvider(),
            NullLogger<OutboundExits>.Instance, new TokenStore(rows));
        await exits.AppliesToAsync(OutboundExits.GitHubHost, CancellationToken.None);
        return exits;
    }

    [Fact]
    public async Task Tokens_go_first_take_turns_and_leave_the_rest_to_direct_and_proxies()
    {
        var proxies = new FakeProxyStore();
        proxies.Set("a.example:1");
        using var exits = await Exits(new ProxyOptions(), proxies, Row(1), Row(2));
        var first = exits.Next(OutboundExits.GitHubHost, None)!;
        var second = exits.Next(OutboundExits.GitHubHost, None)!;
        Assert.Equal(["token:1", "token:2", "token:1"], [first.Key, second.Key, exits.Next(OutboundExits.GitHubHost, None)!.Key]);

        exits.Refused(first, OutboundExits.GitHubHost, "Rate limited", TimeSpan.FromMinutes(30));
        exits.Failed(second, "refused");
        Assert.Equal(["direct", "proxy:1"], new[] { exits.Next(OutboundExits.GitHubHost, None)!.Key, exits.Next(OutboundExits.GitHubHost, None)!.Key }.Order());
        Assert.DoesNotContain(Token, first.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(Token, Row(1).ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_token_is_only_for_github_and_works_without_a_proxy_or_a_listed_host()
    {
        using var exits = await Exits(new ProxyOptions { Hosts = "other.example" }, new FakeProxyStore(), Row(1));
        Assert.True(await exits.AppliesToAsync("api.github.com", CancellationToken.None));
        Assert.False(await exits.AppliesToAsync("other.example", CancellationToken.None));
        Assert.False(await exits.AppliesToAsync("raw.githubusercontent.com", CancellationToken.None));
        Assert.Equal("direct", exits.Next("other.example", None)!.Key);
    }

    [Fact]
    public async Task A_token_that_failed_its_check_or_cannot_be_read_is_not_used()
    {
        using var exits = await Exits(new ProxyOptions(), new FakeProxyStore(), Row(1, ok: false), Row(2, token: null));
        Assert.False(await exits.AppliesToAsync("api.github.com", CancellationToken.None));
    }

    // ------------------------------------------------------------------ SafeFetcher

    /// <summary>Hands out a token and then the direct connection, for 127.0.0.1 only.</summary>
    private sealed class TokenThenDirect : IOutboundExits
    {
        public List<string> Log { get; } = [];
        public string Host { get; init; } = "127.0.0.1";
        public Task<bool> AppliesToAsync(string host, CancellationToken ct) => Task.FromResult(host == Host);
        public OutboundExit? Next(string host, IReadOnlySet<string> tried) =>
            !tried.Contains("token:1") ? new OutboundExit("token:1", "t", null, Token) : !tried.Contains("direct") ? OutboundExit.Direct : null;
        public void Succeeded(OutboundExit exit, string host) => Log.Add("ok " + exit.Key);
        public void Refused(OutboundExit exit, string host, string message, TimeSpan? retryAfter) => Log.Add("refused " + exit.Key);
        public void Failed(OutboundExit exit, string message) => Log.Add("failed " + exit.Key);
        public TimeSpan? ReadyIn(string host) => null;
    }

    private static (SafeFetcher Fetcher, TokenThenDirect Exits) Fetcher()
    {
        var exits = new TokenThenDirect();
        return (new SafeFetcher(Options.Create(new FetcherOptions { AllowHttp = true, AllowPrivateHosts = ["127.0.0.1", "localhost"] }), NullLogger<SafeFetcher>.Instance, exits), exits);
    }

    private static FetchRequest Request(string url) => new(url, null, null, 1024 * 1024, 1024 * 1024, TimeSpan.FromSeconds(20));

    [Fact]
    public async Task The_token_is_sent_to_the_host_and_not_along_a_redirect_to_another()
    {
        LoopbackHttpServer server = null!;
        server = new LoopbackHttpServer((_, path, s) => path == "/a"
            ? LoopbackHttpServer.WriteAsync(s, 302, "Found", [], $"Location: http://localhost:{server.Port}/b")
            : LoopbackHttpServer.WriteAsync(s, 200, "OK", "{}"u8.ToArray()));
        await using var _ = server;
        var (fetcher, exits) = Fetcher();
        using (fetcher)
            Assert.Equal(FetchStatus.Ok, (await fetcher.GetAsync(Request(server.Url("/a")), CancellationToken.None)).Status);

        Assert.Equal(["ok token:1"], exits.Log);
        Assert.Contains("Authorization: Bearer " + Token, server.Heads.First(), StringComparison.Ordinal);
        Assert.DoesNotContain("Authorization", server.Heads.Last(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(401, null, "failed token:1")]
    [InlineData(403, "x-ratelimit-remaining: 0", "refused token:1")]
    [InlineData(403, null, "ok token:1")]
    public async Task A_refused_token_falls_back_to_the_direct_connection(int status, string? header, string logged)
    {
        LoopbackHttpServer server = null!;
        server = new LoopbackHttpServer((_, _, s) => server.Heads.Last().Contains("Authorization", StringComparison.Ordinal)
            ? LoopbackHttpServer.WriteAsync(s, status, "No", [], header is null ? [] : [header])
            : LoopbackHttpServer.WriteAsync(s, 200, "OK", "{}"u8.ToArray()));
        await using var _ = server;
        var (fetcher, exits) = Fetcher();
        using (fetcher)
            Assert.Equal(FetchStatus.Ok, (await fetcher.GetAsync(Request(server.Url("/a")), CancellationToken.None)).Status);
        Assert.Equal([logged, "ok direct"], exits.Log);
    }

    // ------------------------------------------------------------------ checker

    [Theory]
    [InlineData(200, "", 200, "[]", true, "4999 of 5000 requests left this hour")]
    [InlineData(200, null, 403, "{}", true, "4999 of 5000 requests left this hour")]
    [InlineData(401, null, 200, "[]", false, "GitHub refused the token (HTTP 401): it is wrong, expired or revoked")]
    [InlineData(200, "repo, gist", 200, "[]", false, "The token has scopes. Use one without any scope")]
    [InlineData(200, null, 200, "[{\"private\":true}]", false, "The token can read private repositories. Limit it to public ones")]
    [InlineData(200, null, 500, "{}", false, "GitHub answered HTTP 500")]
    public async Task Only_a_valid_token_without_scopes_or_private_access_is_accepted(int limitStatus, string? scopes, int repoStatus, string repos, bool ok, string message)
    {
        await using var server = new LoopbackHttpServer((_, path, s) => path == "/rate_limit"
            ? LoopbackHttpServer.WriteAsync(s, limitStatus, "X", "{\"resources\":{\"core\":{\"limit\":5000,\"remaining\":4999}}}"u8.ToArray(),
                scopes is null ? [] : ["X-OAuth-Scopes: " + scopes])
            : LoopbackHttpServer.WriteAsync(s, repoStatus, "X", Encoding.UTF8.GetBytes(repos)));
        var checker = new GitHubTokenChecker(Options.Create(new FetcherOptions { AllowPrivateHosts = ["127.0.0.1"] }), TimeProvider.System)
        {
            BaseAddress = new Uri(server.Url("/")),
        };

        var check = await checker.CheckAsync(Token, CancellationToken.None);

        Assert.Equal((ok, message), (check.Ok, check.Message));
    }
}
