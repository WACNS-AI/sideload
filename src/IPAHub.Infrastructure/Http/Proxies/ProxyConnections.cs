using System.Net;
using System.Net.Sockets;

namespace IPAHub.Infrastructure.Http.Proxies;

/// <summary>
/// The only place that opens connections to a proxy, and to GitHub for a token check. Like the direct connection of <see cref="SafeFetcher"/>, DNS is
/// resolved here and the socket connects only to a public address that was checked (<see cref="NetworkGuard"/>), so a
/// proxy entry cannot be used to reach the server's own network. The proxy resolves the destination itself; TLS to an
/// https destination runs end to end through the tunnel, so the proxy sees the host name but not the request.
/// </summary>
internal static class ProxyConnections
{
    /// <summary>Connections are renewed this often, so a rotating proxy hands out fresh addresses.</summary>
    private static readonly TimeSpan ConnectionLifetime = TimeSpan.FromMinutes(2);

    /// <param name="proxy">Null for a direct connection.</param>
    public static HttpClient CreateClient(OutboundProxy? proxy, FetcherOptions options, TimeSpan? connectTimeout = null)
    {
        var client = new HttpClient(new SocketsHttpHandler
        {
            Proxy = proxy?.ToWebProxy(),
            UseProxy = proxy is not null,
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            UseCookies = false,
            Credentials = null,
            PooledConnectionLifetime = ConnectionLifetime,
            ConnectTimeout = connectTimeout ?? TimeSpan.FromSeconds(15),
            MaxResponseHeadersLength = 64,
            ConnectCallback = (ctx, ct) => ConnectAsync(ctx.DnsEndPoint, options.AllowPrivateHosts, ct),
        }, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(options.UserAgent);
        return client;
    }

    /// <summary>Resolves the host, keeps the public addresses and connects to the first that answers.</summary>
    /// <exception cref="BlockedDestinationException">None of the addresses is public.</exception>
    public static async ValueTask<Stream> ConnectAsync(DnsEndPoint endpoint, string[] allowPrivateHosts, CancellationToken ct)
    {
        var addresses = await PublicAddressesAsync(endpoint.Host, allowPrivateHosts, ct);
        return await SafeFetcher.ConnectFirstAsync(addresses, endpoint.Port,
            a => new Socket(a.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true }, ct);
    }

    public static async Task<IPAddress[]> PublicAddressesAsync(string host, string[] allowPrivateHosts, CancellationToken ct)
    {
        IPAddress[] addresses = IPAddress.TryParse(host, out var literal) ? [literal] : await Dns.GetHostAddressesAsync(host, ct);
        var allowPrivate = allowPrivateHosts.Contains(host, StringComparer.OrdinalIgnoreCase);
        var permitted = addresses.Where(a => allowPrivate || NetworkGuard.IsPublic(a)).ToArray();
        return permitted.Length > 0 ? permitted : throw new BlockedDestinationException(host);
    }
}
