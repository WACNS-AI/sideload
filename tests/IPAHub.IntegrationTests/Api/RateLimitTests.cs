using System.Net;
using IPAHub.Host.Shared;
using IPAHub.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Http;

namespace IPAHub.IntegrationTests.Api;

public sealed class RateLimitKeyTests
{
    [Theory]
    [InlineData("2001:db8:1:2::1", "2001:db8:1:2::/64")]
    [InlineData("2001:db8:1:2:ffff:ffff:ffff:ffff", "2001:db8:1:2::/64")]
    [InlineData("2001:db8:1:3::1", "2001:db8:1:3::/64")]
    [InlineData("::ffff:203.0.113.7", "203.0.113.7")]
    [InlineData("203.0.113.7", "203.0.113.7")]
    public void Clients_are_keyed_by_ipv4_address_or_ipv6_64_prefix(string address, string expected) =>
        Assert.Equal(expected, RateLimits.ClientNetwork(IPAddress.Parse(address)));

    [Fact]
    public void Rotating_addresses_inside_one_64_share_a_key()
    {
        var keys = Enumerable.Range(1, 100)
            .Select(i => RateLimits.ClientNetwork(IPAddress.Parse($"2001:db8:aa:bb:{i:x}:{i * 7:x}:{i * 13:x}:{i * 31:x}")))
            .Distinct()
            .ToList();
        Assert.Equal(["2001:db8:aa:bb::/64"], keys);
    }

    [Fact]
    public void Unknown_address_is_one_bucket() => Assert.Equal("unknown", RateLimits.ClientNetwork(null));
}

/// <summary>The search budget is shared by /search and /apps?q=, and IPv6 clients are limited per /64.</summary>
[Collection(PublicApiCollection.Name)]
public sealed class RateLimitTests(MySqlFixture db) : IClassFixture<MySqlFixture>
{
    private static Task<HttpContext> GetAsync(HostFactory factory, string path, string query, string ip) =>
        factory.Server.SendAsync(ctx =>
        {
            ctx.Request.Method = HttpMethods.Get;
            ctx.Request.Path = path;
            ctx.Request.QueryString = new QueryString(query);
            ctx.Connection.RemoteIpAddress = IPAddress.Parse(ip);
        });

    [MySqlFact]
    public async Task Apps_with_a_query_draws_from_the_search_budget()
    {
        using var factory = new HostFactory(db);
        const string ip = "198.51.100.20";
        for (var i = 0; i < RateLimits.SearchPermits; i++)
        {
            var ctx = await GetAsync(factory, "/api/v1/search", "?q=nothingmatches", ip);
            Assert.Equal(StatusCodes.Status200OK, ctx.Response.StatusCode);
        }

        Assert.Equal(StatusCodes.Status429TooManyRequests, (await GetAsync(factory, "/api/v1/apps", "?q=nothingmatches", ip)).Response.StatusCode);
        Assert.Equal(StatusCodes.Status429TooManyRequests, (await GetAsync(factory, "/api/v1/search", "?q=nothingmatches", ip)).Response.StatusCode);
        // Browsing without a query still uses the read budget.
        Assert.Equal(StatusCodes.Status200OK, (await GetAsync(factory, "/api/v1/apps", "?limit=1", ip)).Response.StatusCode);
        Assert.Equal(StatusCodes.Status200OK, (await GetAsync(factory, "/api/v1/apps", "?q=&limit=1", ip)).Response.StatusCode);
    }

    [MySqlFact]
    public async Task Rotating_ipv6_addresses_inside_one_64_does_not_reset_the_limit()
    {
        using var factory = new HostFactory(db);
        for (var i = 1; i <= RateLimits.SearchPermits; i++)
        {
            var ctx = await GetAsync(factory, "/api/v1/search", "?q=nothingmatches", $"2001:db8:5:6::{i:x}");
            Assert.Equal(StatusCodes.Status200OK, ctx.Response.StatusCode);
        }

        Assert.Equal(StatusCodes.Status429TooManyRequests,
            (await GetAsync(factory, "/api/v1/search", "?q=nothingmatches", "2001:db8:5:6:ffff::1")).Response.StatusCode);
        Assert.Equal(StatusCodes.Status200OK, (await GetAsync(factory, "/api/v1/search", "?q=nothingmatches", "2001:db8:5:7::1")).Response.StatusCode);
    }
}
