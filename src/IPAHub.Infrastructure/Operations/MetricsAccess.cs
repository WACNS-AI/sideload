using System.Net;

namespace IPAHub.Infrastructure.Operations;

/// <summary>
/// Who may scrape /metrics (spec §15, §14): only loopback or an explicitly allowed network. A request that still carries
/// forwarding headers came through a proxy (e.g. the public tunnel) and is refused even if the proxy itself is local.
/// An unknown remote address is refused.
/// </summary>
public static class MetricsAccess
{
    public static IReadOnlyList<IPNetwork> ParseNetworks(IEnumerable<string>? cidrs)
    {
        var list = new List<IPNetwork>();
        foreach (var cidr in cidrs ?? [])
            if (IPNetwork.TryParse(cidr?.Trim() ?? "", out var net)) list.Add(net);
        return list;
    }

    public static bool IsAllowed(IPAddress? remote, bool forwardedHeadersPresent, IReadOnlyList<IPNetwork> allowed)
    {
        if (remote is null || forwardedHeadersPresent) return false;
        if (remote.IsIPv4MappedToIPv6) remote = remote.MapToIPv4();
        if (IPAddress.IsLoopback(remote)) return true;
        foreach (var net in allowed)
            if (net.Contains(remote)) return true;
        return false;
    }
}
