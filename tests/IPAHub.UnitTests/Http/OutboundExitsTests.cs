using IPAHub.Infrastructure.Http;
using IPAHub.Infrastructure.Http.Proxies;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace IPAHub.UnitTests.Http;

public sealed class OutboundExitsTests
{
    private const string Host = "api.github.com";
    private static readonly HashSet<string> None = [];
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 29, 12, 0, 0, TimeSpan.Zero));
    private readonly FakeProxyStore _store = new();
    private readonly ProxyOptions _options = new();

    private async Task<OutboundExits> Exits(params string[] proxies)
    {
        _store.Set(proxies);
        var exits = new OutboundExits(_store, new FixedOptions<ProxyOptions>(_options), Options.Create(new FetcherOptions()), _clock, NullLogger<OutboundExits>.Instance);
        await exits.AppliesToAsync(Host, CancellationToken.None);
        return exits;
    }

    [Fact]
    public async Task Applies_only_to_listed_hosts_and_only_with_a_stored_proxy()
    {
        using var exits = await Exits();
        Assert.False(await exits.AppliesToAsync(Host, CancellationToken.None));
        _store.Set("a.example:1");
        Assert.True(await exits.AppliesToAsync("API.github.com", CancellationToken.None));
        Assert.False(await exits.AppliesToAsync("example.com", CancellationToken.None));
        _options.Hosts = "";
        Assert.False(await exits.AppliesToAsync(Host, CancellationToken.None));
    }

    [Fact]
    public async Task Connections_take_turns_and_direct_can_be_left_out()
    {
        using var exits = await Exits("a.example:1", "b.example:2");
        Assert.Equal(["direct", "proxy:1", "proxy:2", "direct"], Enumerable.Range(0, 4).Select(_ => exits.Next(Host, None)!.Key));
        _options.UseDirect = false;
        Assert.DoesNotContain("direct", Enumerable.Range(0, 4).Select(_ => exits.Next(Host, None)!.Key));
    }

    [Fact]
    public async Task A_refused_connection_rests_for_that_host_until_the_time_it_named()
    {
        using var exits = await Exits("a.example:1");
        exits.Refused(OutboundExit.Direct, Host, "Rate limited", TimeSpan.FromMinutes(40));

        Assert.Equal("proxy:1", exits.Next(Host, None)!.Key);
        Assert.Equal("proxy:1", exits.Next(Host, None)!.Key);
        Assert.Equal("direct", exits.Next("other.example", new HashSet<string> { "proxy:1" })!.Key);
        Assert.Null(exits.ReadyIn(Host));

        exits.Refused(exits.Next(Host, None)!, Host, "Rate limited", TimeSpan.FromMinutes(20));
        Assert.Null(exits.Next(Host, None));
        Assert.Equal(TimeSpan.FromMinutes(20.5), exits.ReadyIn(Host));
        _clock.Advance(TimeSpan.FromMinutes(21));
        Assert.Equal("proxy:1", exits.Next(Host, None)!.Key);
    }

    [Fact]
    public async Task A_failing_proxy_rests_for_every_host_and_longer_each_time()
    {
        using var exits = await Exits("a.example:1");
        _options.UseDirect = false;
        _options.Hosts = Host + ",other.example";
        var proxy = exits.Next(Host, None)!;
        foreach (var minutes in new[] { 5, 10, 20, 40, 60, 60 })
        {
            exits.Failed(proxy, "No connection");
            Assert.Null(exits.Next("other.example", None));
            Assert.Equal(TimeSpan.FromMinutes(minutes), exits.ReadyIn(Host));
            _clock.Advance(TimeSpan.FromMinutes(minutes));
            Assert.NotNull(exits.Next(Host, None));
        }

        exits.Succeeded(proxy, Host);
        exits.Failed(proxy, "No connection");
        Assert.Equal(TimeSpan.FromMinutes(5), exits.ReadyIn(Host));
        Assert.Equal((8L, 7L, "No connection"), (exits.Status(proxy.Key).Calls, exits.Status(proxy.Key).Problems, exits.Status(proxy.Key).LastProblem));
    }

    [Fact]
    public async Task An_unreadable_list_keeps_the_last_one_and_a_proxy_without_a_readable_login_is_not_used()
    {
        using var exits = await Exits("a.example:1");
        _store.Fail = true;
        _store.Touch();
        Assert.True(await exits.AppliesToAsync(Host, CancellationToken.None));

        _store.Fail = false;
        _store.SetUnreadable();
        Assert.False(await exits.AppliesToAsync(Host, CancellationToken.None));
    }
}

internal sealed class FakeProxyStore : IOutboundProxyStore
{
    private IReadOnlyList<StoredProxy> _rows = [];

    public long Version { get; private set; }
    public bool Fail { get; set; }

    public void Touch() => Version++;

    public void Set(params string[] proxies)
    {
        _rows = proxies.Select((line, i) =>
        {
            Assert.True(OutboundProxy.TryParse(line, out var p));
            return new StoredProxy(i + 1, p.Label, p.User is not null, p, null, DateTimeOffset.UnixEpoch);
        }).ToList();
        Touch();
    }

    public void SetUnreadable()
    {
        _rows = [new StoredProxy(9, "http://x.example:1", true, null, null, DateTimeOffset.UnixEpoch)];
        Touch();
    }

    public Task<IReadOnlyList<StoredProxy>> ListAsync(CancellationToken ct) =>
        Fail ? Task.FromException<IReadOnlyList<StoredProxy>>(new InvalidOperationException("database down")) : Task.FromResult(_rows);
}

internal sealed class FixedOptions<T>(T value) : IOptionsMonitor<T>
{
    public T CurrentValue => value;
    public T Get(string? name) => value;
    public IDisposable? OnChange(Action<T, string?> listener) => null;
}
