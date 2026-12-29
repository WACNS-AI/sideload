using IPAHub.Infrastructure.Http.Proxies;

namespace IPAHub.UnitTests.Http;

public sealed class OutboundProxyTests
{
    [Theory]
    [InlineData("proxy.example:8080", "http://proxy.example:8080", null, null)]
    [InlineData("203.0.113.5:8080:joe:pw", "http://203.0.113.5:8080", "joe", "pw")]
    [InlineData("joe:pw:203.0.113.5:8080", "http://203.0.113.5:8080", "joe", "pw")]
    [InlineData("joe:pw@203.0.113.5:8080", "http://203.0.113.5:8080", "joe", "pw")]
    [InlineData("203.0.113.5:8080@joe:pw", "http://203.0.113.5:8080", "joe", "pw")]
    [InlineData("socks5h://joe:pw@proxy.example:1080", "socks5://proxy.example:1080", "joe", "pw")]
    [InlineData("https://proxy.example:443/", "https://proxy.example:443", null, null)]
    public void Reads_every_accepted_form(string line, string label, string? user, string? password)
    {
        Assert.True(OutboundProxy.TryParse(line, out var p));
        Assert.Equal((label, user, password), (p.Label, p.User, p.Password));
        // The stored form reads back to the same proxy, and the printed form never holds the login.
        Assert.True(OutboundProxy.TryParse(p.Canonical, out var again));
        Assert.Equal(p, again);
        Assert.Equal(label, p.ToString());
    }

    [Theory]
    [InlineData("")]
    [InlineData("nonsense")]
    [InlineData("ftp://proxy.example:21")]
    [InlineData("proxy.example:0")]
    [InlineData("proxy.example:99999")]
    public void Refuses_what_is_not_a_proxy(string line) => Assert.False(OutboundProxy.TryParse(line, out _));

    [Fact]
    public void Credentials_with_special_characters_survive_storage()
    {
        Assert.True(OutboundProxy.TryParse("http://joe:p%40ss%3Aw%2Frd@proxy.example:8080", out var p));
        Assert.Equal("p@ss:w/rd", p.Password);
        Assert.True(OutboundProxy.TryParse(p.Canonical, out var again));
        Assert.Equal(p, again);
    }

    [Fact]
    public void Reads_a_list_and_a_csv_table_without_duplicates_and_never_echoes_an_unreadable_line()
    {
        var (list, bad) = OutboundProxy.ParseLists(["# comment\na.example:1\na.example:1\nbroken secret line\nb.example:2", "host,port,username,password\nc.example,3,joe,pw"], "socks5");

        Assert.Equal(["socks5://a.example:1", "socks5://b.example:2", "socks5://c.example:3"], list.Select(p => p.Label));
        Assert.Equal("joe", list[2].User);
        Assert.Equal(["Line 4"], bad);
    }
}
