using System.Net;
using IPAHub.Infrastructure.Http;

namespace IPAHub.UnitTests.Http;

/// <summary>IPv6 forms that embed an IPv4 address outside the IPv4-mapped range (review finding).</summary>
public class NetworkGuardIpv6Tests
{
    [Theory]
    [InlineData("::7f00:1")] // IPv4-compatible ::127.0.0.1
    [InlineData("::127.0.0.1")]
    [InlineData("::a9fe:a9fe")] // ::169.254.169.254 (cloud metadata)
    [InlineData("::a00:1")] // ::10.0.0.1
    [InlineData("::808:808")] // deprecated form, blocked even when the embedded IPv4 is public
    [InlineData("::ffff:0:a00:1")] // IPv4-translated (SIIT) 10.0.0.1
    [InlineData("0:0:0:0:ffff:0:7f00:1")] // IPv4-translated 127.0.0.1
    [InlineData("::ffff:0:a9fe:a9fe")]
    public void Blocks_ipv4_compatible_and_translated_forms(string ip) => Assert.False(NetworkGuard.IsPublic(IPAddress.Parse(ip)));

    [Theory]
    [InlineData("2606:4700:4700::1111")]
    [InlineData("2a00:1450:4001:80b::200e")]
    [InlineData("::ffff:8.8.8.8")] // IPv4-mapped public stays allowed
    public void Still_allows_public_ipv6(string ip) => Assert.True(NetworkGuard.IsPublic(IPAddress.Parse(ip)));
}
