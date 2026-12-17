using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Http;

namespace IPAHub.Infrastructure.Identity;

/// <summary>
/// The client network a sign-in attempt is throttled by (<see cref="LockoutPolicy"/>): IPv4 /24 or IPv6 /64, so one
/// host cannot dodge its lock by rotating addresses inside its own allocation. Only the prefix is stored, never the
/// full address (spec §14, minimise personal data).
/// </summary>
public static class LoginNetwork
{
    /// <summary>Used when the client address is not known (e.g. in-process test servers).</summary>
    public const string Unknown = "unknown";

    public static string Of(IPAddress? address)
    {
        if (address is null) return Unknown;
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        var bytes = address.GetAddressBytes();
        switch (address.AddressFamily)
        {
            case AddressFamily.InterNetwork:
                return string.Create(CultureInfo.InvariantCulture, $"{bytes[0]}.{bytes[1]}.{bytes[2]}.0/24");
            case AddressFamily.InterNetworkV6:
                Array.Clear(bytes, 8, 8);
                return new IPAddress(bytes).ToString() + "/64";
            default:
                return Unknown;
        }
    }
}

/// <summary>The address of the client making the current sign-in request.</summary>
public interface ILoginClientAddress
{
    IPAddress? RemoteAddress { get; }
}

/// <summary>Reads the current request's remote address (after the forwarded-headers middleware).</summary>
public sealed class HttpLoginClientAddress(IHttpContextAccessor http) : ILoginClientAddress
{
    public IPAddress? RemoteAddress => http.HttpContext?.Connection.RemoteIpAddress;
}
