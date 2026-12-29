namespace IPAHub.Contracts.Admin;

// Outbound proxies (/api/v1/admin/proxies). A proxy's login is write-only: accepted by the import, stored encrypted, and
// never returned, logged or audited. Reading needs admin.read; every change is Owner only.

/// <summary>Limits of a proxy import, shared by the server rules and the admin UI contract.</summary>
public static class ProxyLimits
{
    /// <summary>Longest text one import may carry (pasted and uploaded together), and longest downloaded list.</summary>
    public const int ImportTextMax = 1024 * 1024;
    public const int ImportUrlsMax = 10;
    /// <summary>Report lines returned for a run; the counts cover everything.</summary>
    public const int ReportLines = 200;
}

/// <summary>The type assumed for a proxy written without one.</summary>
public static class ProxySchemes
{
    public static readonly IReadOnlyList<string> All = ["http", "https", "socks4", "socks4a", "socks5"];
}

public static class ProxyRunKinds
{
    public const string Import = "import";
    public const string Check = "check";
    public const string Prune = "prune";
    public static readonly IReadOnlyList<string> All = [Import, Check, Prune];
}

/// <summary>How a connection is doing since the last restart.</summary>
public sealed record ProxyUsageDto(DateTimeOffset? RestingUntil, long Calls, long Problems, string? LastProblem);

/// <summary>A stored proxy. <c>Label</c> is scheme, host and port. <c>LoginReadable</c> is false when its stored login can
/// no longer be decrypted: it is then not used and has to be added again. The Check fields are null before the first check.</summary>
public sealed record ProxyDto(long Id, string Label, bool HasLogin, bool LoginReadable, bool? CheckOk, string? CheckMessage, int? CheckLatencyMs,
    DateTimeOffset? CheckedAt, DateTimeOffset CreatedAt, ProxyUsageDto Usage);

/// <summary><c>Outcome</c>: added, failed, known, too-many, skipped, unreadable or list-failed. The label never holds a login.</summary>
public sealed record ProxyReportLineDto(string Label, string Outcome, string? Message);

/// <summary>The run going now, or the last one. <c>Done</c> and <c>Total</c> count proxy checks. In memory: a restart ends
/// and forgets it.</summary>
public sealed record ProxyRunDto(string Kind, bool Running, int Done, int Total, DateTimeOffset StartedAt, DateTimeOffset? FinishedAt, bool Stopped,
    string? Error, int Added, int Known, int Working, int NotWorking, int Unreadable, int Skipped, int Removed, IReadOnlyList<ProxyReportLineDto> Lines);

/// <summary>GET /proxies.</summary>
public sealed record ProxyPageDto(IReadOnlyList<ProxyDto> Proxies, ProxyUsageDto Direct, bool UseDirect, IReadOnlyList<string> Hosts, int MaxProxies,
    ProxyRunDto? Run);

/// <summary>POST /proxies/import (Owner) → 202. <c>Text</c> is a list or CSV table; <c>Urls</c> are https addresses of lists to
/// download. Only proxies that pass a check are added.</summary>
public sealed record ImportProxiesRequest(string? Text, string? DefaultScheme, IReadOnlyList<string>? Urls, string Reason)
{
    /// <summary>Never prints the text or the addresses (either may hold a password or key).</summary>
    public override string ToString() => $"ImportProxiesRequest {{ DefaultScheme = {DefaultScheme}, Reason = {Reason} }}";
}
