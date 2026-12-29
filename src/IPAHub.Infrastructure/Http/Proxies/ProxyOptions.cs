namespace IPAHub.Infrastructure.Http.Proxies;

/// <summary>How the stored outbound proxies are used and checked. Read per use, so a change applies without a restart.
/// Without a stored proxy none of this has any effect: every fetch uses the server's own connection.</summary>
public sealed class ProxyOptions
{
    public const string Section = "Proxies";

    /// <summary>Comma-separated host names whose fetches use the proxies. Every other host is fetched directly.</summary>
    public string Hosts { get; set; } = "api.github.com";
    /// <summary>Also use the server's own connection for those hosts, in turn with the proxies.</summary>
    public bool UseDirect { get; set; } = true;
    /// <summary>Connections tried for one request before it fails.</summary>
    public int MaxAttempts { get; set; } = 3;
    /// <summary>Longest time one proxied try may take.</summary>
    public int AttemptSeconds { get; set; } = 15;
    /// <summary>First rest of a connection that had a problem; doubles with each further problem in a row.</summary>
    public int RestMinutes { get; set; } = 5;
    public int MaxRestMinutes { get; set; } = 60;
    /// <summary>The address a check asks through a proxy; any HTTP answer means the proxy works.</summary>
    public string CheckUrl { get; set; } = "https://api.github.com/";
    public int CheckSeconds { get; set; } = 15;
    public int CheckParallel { get; set; } = 10;
    public int MaxProxies { get; set; } = 50;

    public IReadOnlyList<string> HostList() =>
        Hosts.Split([',', ' ', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(h => h.TrimEnd('.').ToLowerInvariant()).Where(h => h.Length > 0).Distinct(StringComparer.Ordinal).ToList();
}
