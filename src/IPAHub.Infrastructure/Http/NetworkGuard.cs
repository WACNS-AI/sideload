using System.Net;
using System.Net.Sockets;

namespace IPAHub.Infrastructure.Http;

/// <summary>
/// Decides whether an IP address is a public internet destination (spec §14, OWASP SSRF). Blocks loopback, private,
/// link-local (incl. cloud metadata 169.254.169.254), CGNAT, multicast, reserved, documentation and benchmarking
/// ranges, and the IPv6 equivalents including IPv4-mapped/translated forms.
/// </summary>
public static class NetworkGuard
{
    private static readonly (IPAddress Network, int Prefix)[] BlockedV4 =
    [
        (IPAddress.Parse("0.0.0.0"), 8),
        (IPAddress.Parse("10.0.0.0"), 8),
        (IPAddress.Parse("100.64.0.0"), 10),
        (IPAddress.Parse("127.0.0.0"), 8),
        (IPAddress.Parse("169.254.0.0"), 16),
        (IPAddress.Parse("172.16.0.0"), 12),
        (IPAddress.Parse("192.0.0.0"), 24),
        (IPAddress.Parse("192.0.2.0"), 24),
        (IPAddress.Parse("192.88.99.0"), 24),
        (IPAddress.Parse("192.168.0.0"), 16),
        (IPAddress.Parse("198.18.0.0"), 15),
        (IPAddress.Parse("198.51.100.0"), 24),
        (IPAddress.Parse("203.0.113.0"), 24),
        (IPAddress.Parse("224.0.0.0"), 4),
        (IPAddress.Parse("240.0.0.0"), 4),
        (IPAddress.Parse("255.255.255.255"), 32),
    ];

    private static readonly (IPAddress Network, int Prefix)[] BlockedV6 =
    [
        (IPAddress.Parse("::"), 96), // unspecified, loopback and deprecated IPv4-compatible (::a.b.c.d, e.g. ::127.0.0.1)
        (IPAddress.Parse("::ffff:0:0"), 96), // IPv4-mapped: checked via the embedded IPv4 below, blocked if not convertible
        (IPAddress.Parse("::ffff:0:0:0"), 96), // IPv4-translated (SIIT, RFC 2765): may reach private IPv4 through a translator
        (IPAddress.Parse("64:ff9b::"), 96), // NAT64: embedded IPv4 checked below
        (IPAddress.Parse("64:ff9b:1::"), 48),
        (IPAddress.Parse("100::"), 64),
        (IPAddress.Parse("2001::"), 23),
        (IPAddress.Parse("2001:db8::"), 32),
        (IPAddress.Parse("2002::"), 16), // 6to4: may embed private IPv4
        (IPAddress.Parse("fc00::"), 7),
        (IPAddress.Parse("fe80::"), 10),
        (IPAddress.Parse("fec0::"), 10),
        (IPAddress.Parse("ff00::"), 8),
    ];

    public static bool IsPublic(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (address.AddressFamily == AddressFamily.InterNetwork)
            return !BlockedV4.Any(b => InRange(address, b.Network, b.Prefix));
        if (address.AddressFamily != AddressFamily.InterNetworkV6) return false;

        // NAT64 well-known prefix: judge by the embedded IPv4.
        var bytes = address.GetAddressBytes();
        if (InRange(address, IPAddress.Parse("64:ff9b::"), 96))
            return IsPublic(new IPAddress(bytes[12..16]));
        if (address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast) return false;
        return !BlockedV6.Any(b => InRange(address, b.Network, b.Prefix));
    }

    private static bool InRange(IPAddress address, IPAddress network, int prefix)
    {
        if (address.AddressFamily != network.AddressFamily) return false;
        var a = address.GetAddressBytes();
        var n = network.GetAddressBytes();
        var full = prefix / 8;
        for (var i = 0; i < full; i++)
            if (a[i] != n[i]) return false;
        var rem = prefix % 8;
        if (rem == 0) return true;
        var mask = (byte)(0xFF << (8 - rem));
        return (a[full] & mask) == (n[full] & mask);
    }
}
