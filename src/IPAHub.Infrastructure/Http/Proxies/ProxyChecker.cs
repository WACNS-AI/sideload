using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Options;

namespace IPAHub.Infrastructure.Http.Proxies;

public interface IProxyChecker
{
    Task<ProxyCheck> CheckAsync(OutboundProxy proxy, string url, TimeSpan timeout, CancellationToken ct);
}

/// <summary>Asks the owner's check address through a proxy. Any HTTP answer means the proxy works (407 aside), also a
/// rate-limited one: the message says which.</summary>
public sealed class ProxyChecker(IOptions<FetcherOptions> fetcher, TimeProvider clock) : IProxyChecker
{
    public async Task<ProxyCheck> CheckAsync(OutboundProxy proxy, string url, TimeSpan timeout, CancellationToken ct)
    {
        using var client = ProxyConnections.CreateClient(proxy, fetcher.Value, timeout);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        var watch = Stopwatch.StartNew();
        try
        {
            using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            return response.StatusCode == HttpStatusCode.ProxyAuthenticationRequired
                ? Done(false, "The proxy refused the login (HTTP 407)", null)
                : Done(true, $"HTTP {(int)response.StatusCode}", (int)watch.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Done(false, $"No answer within {timeout.TotalSeconds:0} s", null);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or SocketException or BlockedDestinationException)
        {
            return Done(false, Describe(ex), null);
        }

        ProxyCheck Done(bool ok, string message, int? ms) => new(ok, message, ms, clock.GetUtcNow());
    }

    /// <summary>A short reason for a proxy that failed: fixed texts, so nothing a proxy sends is stored or shown.</summary>
    internal static string Describe(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            if (e is BlockedDestinationException) return "The proxy's address is not public";
            if (e is SocketException s) return $"No connection to the proxy ({s.SocketErrorCode})";
        }

        return ex is HttpRequestException http
            ? http.HttpRequestError switch
            {
                HttpRequestError.ProxyTunnelError => http.StatusCode is { } code ? $"The proxy refused the connection (HTTP {(int)code})" : "The proxy refused the connection",
                HttpRequestError.SecureConnectionError => "The secure connection through the proxy failed",
                HttpRequestError.NameResolutionError => "The proxy's host name does not resolve",
                _ => http.StatusCode is { } code ? $"The proxy answered HTTP {(int)code}" : $"The proxy failed ({http.HttpRequestError})",
            }
            : "The connection through the proxy broke off";
    }
}
