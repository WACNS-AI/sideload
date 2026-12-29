using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace IPAHub.Infrastructure.Http.Proxies;

/// <summary>One way out to an upstream: a proxy (<see cref="Client"/>), or the server's own connection, with a GitHub token
/// (<see cref="Token"/>) or without.</summary>
public sealed record OutboundExit(string Key, string Label, HttpClient? Client, string? Token = null)
{
    public static readonly OutboundExit Direct = new("direct", "Direct connection", null);

    public bool IsProxy => Client is not null;

    /// <summary>Never prints the token.</summary>
    public override string ToString() => Label;
}

/// <summary>What the admin page shows about one exit. In memory only: a restart clears it.</summary>
public sealed record ExitStatus(DateTimeOffset? RestingUntil, long Calls, long Problems, string? LastProblem);

public interface IOutboundExits
{
    /// <summary>True when fetches of this host go through the exits (it is on the list and a
    /// usable proxy is stored, or it is GitHub's API and a usable token is stored).</summary>
    Task<bool> AppliesToAsync(string host, CancellationToken ct);

    /// <summary>The next exit for the host that is not resting and not in <paramref name="tried"/>: tokens first, then the one with the
    /// fewest problems in a row, in turn among equals. Null when there is none.</summary>
    OutboundExit? Next(string host, IReadOnlySet<string> tried);

    /// <summary>The exit got a usable answer.</summary>
    void Succeeded(OutboundExit exit, string host);

    /// <summary>The host turned this exit away (rate limit or refusal): it rests for that host only.</summary>
    void Refused(OutboundExit exit, string host, string message, TimeSpan? retryAfter);

    /// <summary>The proxy or token itself failed (no connection, refused login, timeout): it rests for every host.</summary>
    void Failed(OutboundExit exit, string message);

    /// <summary>Time until an exit is ready for the host; null when one is ready now.</summary>
    TimeSpan? ReadyIn(string host);
}

/// <summary>
/// The stored GitHub tokens, the stored proxies and the server's own connection, each with its own connection pool and rests. The list is
/// reloaded after a change and at least every <see cref="ReloadEvery"/>; when the database cannot be read the last list
/// stays in use.
/// </summary>
public sealed class OutboundExits(
    IOutboundProxyStore store,
    IOptionsMonitor<ProxyOptions> options,
    IOptions<FetcherOptions> fetcher,
    TimeProvider clock,
    ILogger<OutboundExits> log,
    IGitHubTokenStore? tokenStore = null) : IOutboundExits, IDisposable
{
    /// <summary>The only host a token is ever sent to.</summary>
    public const string GitHubHost = "api.github.com";
    public static readonly TimeSpan ReloadEvery = TimeSpan.FromMinutes(1);
    /// <summary>A removed proxy's connections stay open this long, so fetches in flight can finish.</summary>
    private static readonly TimeSpan DisposeAfter = TimeSpan.FromMinutes(10);

    private static readonly TimeSpan ResetMargin = TimeSpan.FromSeconds(30);

    private sealed class State
    {
        public DateTimeOffset? RestingUntil;
        public readonly Dictionary<string, DateTimeOffset> RestingForHost = new(StringComparer.OrdinalIgnoreCase);
        public long Calls;
        public long Problems;
        public int InARow;
        public string? LastProblem;
    }

    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _load = new(1);
    private readonly Dictionary<string, State> _state = new(StringComparer.Ordinal);
    private readonly List<(HttpClient Client, DateTimeOffset At)> _retired = [];
    private Dictionary<string, (string Canonical, OutboundExit Exit)> _proxies = new(StringComparer.Ordinal);
    private List<OutboundExit> _tokens = [];
    private (long Proxies, long Tokens) _loadedVersion = (-1, -1);
    private DateTimeOffset _loadedAt;
    private int _next;

    public static string KeyOf(long proxyId) => "proxy:" + proxyId.ToString(System.Globalization.CultureInfo.InvariantCulture);

    public static string TokenKeyOf(long tokenId) => "token:" + tokenId.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private (long Proxies, long Tokens) CurrentVersion => (store.Version, tokenStore?.Version ?? 0);

    private bool IsListed(string host) => options.CurrentValue.HostList().Contains(host, StringComparer.OrdinalIgnoreCase);

    private static bool IsGitHub(string host) => host.Equals(GitHubHost, StringComparison.OrdinalIgnoreCase);

    public async Task<bool> AppliesToAsync(string host, CancellationToken ct)
    {
        var listed = IsListed(host);
        if (!listed && !IsGitHub(host)) return false;
        await LoadAsync(ct);
        lock (_gate) return (listed && _proxies.Count > 0) || (IsGitHub(host) && _tokens.Count > 0);
    }

    private bool Fresh() => _loadedVersion == CurrentVersion && clock.GetUtcNow() - _loadedAt < ReloadEvery;

    private async Task LoadAsync(CancellationToken ct)
    {
        lock (_gate)
            if (Fresh()) return;
        await _load.WaitAsync(ct);
        try
        {
            lock (_gate)
                if (Fresh()) return;
            var version = CurrentVersion;
            IReadOnlyList<StoredProxy>? rows = null;
            IReadOnlyList<StoredGitHubToken> tokens = [];
            try
            {
                if (tokenStore is not null) tokens = await tokenStore.ListAsync(ct);
                rows = await store.ListAsync(ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                log.LogWarning("The outbound proxies and tokens could not be read ({Error}); the last ones stay in use", ex.GetType().Name);
            }

            lock (_gate)
            {
                _loadedVersion = version;
                _loadedAt = clock.GetUtcNow();
                if (rows is not null)
                {
                    Apply(rows);
                    ApplyTokens(tokens);
                }
            }
        }
        finally
        {
            _load.Release();
        }
    }

    /// <summary>Unchanged proxies keep their connections and rests. Callers hold the lock.</summary>
    private void Apply(IReadOnlyList<StoredProxy> rows)
    {
        var now = clock.GetUtcNow();
        var next = new Dictionary<string, (string, OutboundExit)>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            if (row.Proxy is not { } proxy) continue;
            var key = KeyOf(row.Id);
            next[key] = _proxies.TryGetValue(key, out var old) && old.Canonical == proxy.Canonical
                ? old
                : (proxy.Canonical, new OutboundExit(key, row.Label, ProxyConnections.CreateClient(proxy, fetcher.Value)));
        }

        foreach (var (key, old) in _proxies)
        {
            if (next.TryGetValue(key, out var kept) && ReferenceEquals(kept.Item2, old.Exit)) continue;
            _retired.Add((old.Exit.Client!, now));
            _state.Remove(key);
        }

        _retired.RemoveAll(r =>
        {
            if (now - r.At < DisposeAfter) return false;
            r.Client.Dispose();
            return true;
        });
        _proxies = next;
    }

    /// <summary>A token whose last check failed is not used. Callers hold the lock.</summary>
    private void ApplyTokens(IReadOnlyList<StoredGitHubToken> rows)
    {
        var next = rows.Where(t => t.Token is not null && t.Check.Ok).Select(t => new OutboundExit(TokenKeyOf(t.Id), t.Name, null, t.Token)).ToList();
        foreach (var gone in _tokens.Where(old => next.All(t => t.Key != old.Key))) _state.Remove(gone.Key);
        _tokens = next;
    }

    /// <summary>The exits for the host, tokens first. Callers hold the lock.</summary>
    private List<OutboundExit> All(string host)
    {
        var all = new List<OutboundExit>();
        if (IsGitHub(host)) all.AddRange(_tokens);
        var proxies = IsListed(host) ? _proxies.Values.Select(p => p.Exit).ToList() : [];
        if (options.CurrentValue.UseDirect || proxies.Count == 0) all.Add(OutboundExit.Direct);
        all.AddRange(proxies);
        return all;
    }

    public OutboundExit? Next(string host, IReadOnlySet<string> tried)
    {
        lock (_gate)
        {
            var all = All(host);
            var now = clock.GetUtcNow();
            var best = -1;
            for (var i = 0; i < all.Count; i++)
            {
                var index = (_next + i) % all.Count;
                if (tried.Contains(all[index].Key) || RestingUntil(all[index], host) > now) continue;
                if (best < 0 || Rank(all[index]).CompareTo(Rank(all[best])) < 0) best = index;
            }

            if (best < 0) return null;
            _next = (best + 1) % all.Count;
            return all[best];
        }
    }

    public void Succeeded(OutboundExit exit, string host)
    {
        lock (_gate)
        {
            var s = StateOf(exit);
            s.Calls++;
            s.InARow = 0;
        }
    }

    public void Refused(OutboundExit exit, string host, string message, TimeSpan? retryAfter)
    {
        lock (_gate)
        {
            var s = Problem(exit, message);
            // The host said when to come back (a little later, so a clock difference does not earn a second refusal);
            // without that, back off like any other problem.
            var rest = retryAfter is { } told && told > TimeSpan.Zero ? Min(told, TimeSpan.FromHours(24)) + ResetMargin : Backoff(s.InARow);
            s.RestingForHost[host] = clock.GetUtcNow() + rest;
        }
    }

    public void Failed(OutboundExit exit, string message)
    {
        lock (_gate)
        {
            var s = Problem(exit, message);
            s.RestingUntil = clock.GetUtcNow() + Backoff(s.InARow);
        }
    }

    public TimeSpan? ReadyIn(string host)
    {
        lock (_gate)
        {
            var now = clock.GetUtcNow();
            var first = All(host).Select(e => RestingUntil(e, host)).Min();
            return first > now ? first - now : null;
        }
    }

    /// <summary>The exit's counters and the end of its longest current rest.</summary>
    public ExitStatus Status(string key)
    {
        lock (_gate)
        {
            if (!_state.TryGetValue(key, out var s)) return new ExitStatus(null, 0, 0, null);
            var until = s.RestingForHost.Values.Append(s.RestingUntil ?? DateTimeOffset.MinValue).Max();
            return new ExitStatus(until > clock.GetUtcNow() ? until : null, s.Calls, s.Problems, s.LastProblem);
        }
    }

    private State Problem(OutboundExit exit, string message)
    {
        var s = StateOf(exit);
        s.Calls++;
        s.Problems++;
        s.InARow++;
        s.LastProblem = message;
        return s;
    }

    private TimeSpan Backoff(int inARow)
    {
        var o = options.CurrentValue;
        var minutes = Math.Max(1, o.RestMinutes) * Math.Pow(2, Math.Min(Math.Max(inARow, 1) - 1, 10));
        return TimeSpan.FromMinutes(Math.Min(minutes, Math.Max(o.RestMinutes, o.MaxRestMinutes)));
    }

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;

    private (int Kind, int InARow) Rank(OutboundExit exit) => (exit.Token is null ? 1 : 0, InARow(exit));

    private int InARow(OutboundExit exit) => _state.TryGetValue(exit.Key, out var s) ? s.InARow : 0;

    private DateTimeOffset RestingUntil(OutboundExit exit, string host)
    {
        if (!_state.TryGetValue(exit.Key, out var s)) return DateTimeOffset.MinValue;
        var all = s.RestingUntil ?? DateTimeOffset.MinValue;
        return s.RestingForHost.TryGetValue(host, out var forHost) && forHost > all ? forHost : all;
    }

    private State StateOf(OutboundExit exit)
    {
        if (!_state.TryGetValue(exit.Key, out var s)) _state[exit.Key] = s = new State();
        return s;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            foreach (var c in _retired.Select(r => r.Client).Concat(_proxies.Values.Select(p => p.Exit.Client!))) c.Dispose();
            _retired.Clear();
            _proxies = new(StringComparer.Ordinal);
        }

        _load.Dispose();
    }
}
