using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using IPAHub.Application.Ports;
using IPAHub.Contracts.Admin;
using IPAHub.Domain;
using IPAHub.Infrastructure.Http.Proxies;
using IPAHub.Infrastructure.Persistence;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace IPAHub.Infrastructure.Admin;

/// <summary>
/// The outbound proxy list managed from the admin API. Import, check all and remove not working can take minutes, so they
/// run in the background, one at a time, and the page polls <see cref="PageAsync"/>. A proxy is added only after a check
/// through it got an answer. Every change is audited in its own transaction, without logins. Singleton: it holds the run.
/// </summary>
public sealed class AdminProxyService(
    Db db,
    OutboundProxyStore store,
    OutboundExits exits,
    IProxyChecker checker,
    ISafeFetcher fetcher,
    IAuditLog audit,
    IOptionsMonitor<ProxyOptions> options,
    TimeProvider clock,
    ILogger<AdminProxyService> log,
    IHostApplicationLifetime? lifetime = null)
{
    public const string TargetType = "OutboundProxy";
    private const string Busy = "A proxy run is already going. Wait for it to end, or stop it.";
    private static readonly TimeSpan ListDeadline = TimeSpan.FromSeconds(30);

    private sealed class Run(ProxyRunDto status, CancellationTokenSource stop)
    {
        public ProxyRunDto Status = status;
        public readonly CancellationTokenSource Stop = stop;
        public int Done;
        public int Total;
    }

    private readonly Lock _gate = new();
    private Run? _run;

    /// <summary>Ends when the current run ends (for tests).</summary>
    public Task Completion { get; private set; } = Task.CompletedTask;

    // ------------------------------------------------------------------ read

    public async Task<ProxyPageDto> PageAsync(CancellationToken ct)
    {
        var o = options.CurrentValue;
        var rows = await store.ListAsync(ct);
        return new ProxyPageDto(
            rows.Select(p => new ProxyDto(p.Id, p.Label, p.HasLogin, p.Proxy is not null, p.Check?.Ok, p.Check?.Message, p.Check?.LatencyMs, p.Check?.At,
                p.CreatedAt, Usage(OutboundExits.KeyOf(p.Id)))).ToList(),
            Usage(OutboundExit.Direct.Key), o.UseDirect, o.HostList(), o.MaxProxies, CurrentRun());
    }

    private ProxyUsageDto Usage(string key)
    {
        var s = exits.Status(key);
        return new ProxyUsageDto(s.RestingUntil, s.Calls, s.Problems, s.LastProblem);
    }

    private ProxyRunDto? CurrentRun()
    {
        lock (_gate)
            return _run is { Status.Running: true } r ? r.Status with { Done = Volatile.Read(ref r.Done), Total = Volatile.Read(ref r.Total) } : _run?.Status;
    }

    // ------------------------------------------------------------------ runs

    public AdminResult<ProxyRunDto> StartImport(ImportProxiesRequest req, AdminActor actor)
    {
        if (req is null) return AdminResult<ProxyRunDto>.Invalid("A request body is required.");
        if (AdminValidation.CheckReason(req.Reason) is { } reasonError) return AdminResult<ProxyRunDto>.Invalid(reasonError);
        if (!AdminValidation.TryOneOf(req.DefaultScheme, ProxySchemes.All, out var scheme))
            return AdminResult<ProxyRunDto>.Invalid($"defaultScheme must be one of: {string.Join(", ", ProxySchemes.All)}.");
        if (req.Text?.Length > ProxyLimits.ImportTextMax) return AdminResult<ProxyRunDto>.Invalid($"text must be at most {ProxyLimits.ImportTextMax} characters.");
        var urls = new List<string>();
        foreach (var url in req.Urls ?? [])
        {
            if (string.IsNullOrWhiteSpace(url)) continue;
            if (!UrlCanonicalizer.TryCanonicalize(url.Trim(), out var canonical)) return AdminResult<ProxyRunDto>.Invalid("Each list address must be a full https address.");
            if (!urls.Contains(canonical, StringComparer.Ordinal)) urls.Add(canonical);
        }

        if (urls.Count > ProxyLimits.ImportUrlsMax) return AdminResult<ProxyRunDto>.Invalid($"At most {ProxyLimits.ImportUrlsMax} list addresses.");
        if (urls.Count == 0 && string.IsNullOrWhiteSpace(req.Text)) return AdminResult<ProxyRunDto>.Invalid("Give at least one proxy or one list address.");
        return Start(ProxyRunKinds.Import, (run, stop) => ImportAsync(run, req.Text, scheme ?? "http", urls, req.Reason, actor, stop));
    }

    public AdminResult<ProxyRunDto> StartCheck(string? reason, AdminActor actor) =>
        AdminValidation.CheckReason(reason) is { } error
            ? AdminResult<ProxyRunDto>.Invalid(error)
            : Start(ProxyRunKinds.Check, (run, stop) => CheckStoredAsync(run, prune: false, reason!, actor, stop));

    public AdminResult<ProxyRunDto> StartPrune(string? reason, AdminActor actor) =>
        AdminValidation.CheckReason(reason) is { } error
            ? AdminResult<ProxyRunDto>.Invalid(error)
            : Start(ProxyRunKinds.Prune, (run, stop) => CheckStoredAsync(run, prune: true, reason!, actor, stop));

    /// <summary>Asks the current run to stop. An import keeps the working proxies it found.</summary>
    public bool Stop()
    {
        lock (_gate)
        {
            if (_run is not { Status.Running: true } run) return false;
            run.Stop.Cancel();
            return true;
        }
    }

    private AdminResult<ProxyRunDto> Start(string kind, Func<Run, CancellationToken, Task<ProxyRunDto>> work)
    {
        lock (_gate)
        {
            if (_run is { Status.Running: true }) return AdminResult<ProxyRunDto>.Conflict(Busy);
            var stop = CancellationTokenSource.CreateLinkedTokenSource(lifetime?.ApplicationStopping ?? CancellationToken.None);
            var run = _run = new Run(new ProxyRunDto(kind, true, 0, 0, clock.GetUtcNow(), null, false, null, 0, 0, 0, 0, 0, 0, 0, []), stop);
            Completion = Task.Run(() => RunAsync(run, work));
            return AdminResult<ProxyRunDto>.Ok(run.Status);
        }
    }

    private async Task RunAsync(Run run, Func<Run, CancellationToken, Task<ProxyRunDto>> work)
    {
        var result = run.Status;
        try
        {
            result = await work(run, run.Stop.Token);
        }
        catch (Exception ex)
        {
            // The type only: a database or parser message could quote what was imported.
            log.LogError("Outbound proxy run {Kind} failed ({Error})", run.Status.Kind, ex.GetType().Name);
            result = result with { Error = $"The run failed ({ex.GetType().Name}). See the log." };
        }

        lock (_gate)
        {
            run.Status = result with
            {
                Running = false, Done = run.Done, Total = run.Total, FinishedAt = clock.GetUtcNow(), Stopped = run.Stop.IsCancellationRequested,
                Lines = result.Lines.Take(ProxyLimits.ReportLines).ToList(),
            };
            run.Stop.Dispose();
        }
    }

    private async Task<ProxyRunDto> ImportAsync(Run run, string? text, string scheme, List<string> urls, string reason, AdminActor actor, CancellationToken stop)
    {
        var lines = new List<ProxyReportLineDto>();
        var texts = new List<string>();
        foreach (var url in urls)
        {
            if (stop.IsCancellationRequested) break;
            var response = await fetcher.GetAsync(new FetchRequest(url, null, null, ProxyLimits.ImportTextMax, ProxyLimits.ImportTextMax, ListDeadline), CancellationToken.None);
            if (response.Status == FetchStatus.Ok && response.Body is { } body) texts.Add(Encoding.UTF8.GetString(body));
            else lines.Add(new ProxyReportLineDto(UrlCanonicalizer.Redact(url), "list-failed", response.ErrorCode));
        }

        if (!string.IsNullOrWhiteSpace(text)) texts.Add(text);
        var (parsed, unreadable) = OutboundProxy.ParseLists(texts, scheme);

        var o = options.CurrentValue;
        var stored = await store.ListAsync(CancellationToken.None);
        var storedKeys = Keys(stored);
        var known = parsed.Where(p => storedKeys.Contains(p.Canonical)).ToList();
        var fresh = parsed.Where(p => !storedKeys.Contains(p.Canonical)).ToList();
        var room = Math.Max(0, o.MaxProxies - stored.Count);
        run.Total = room == 0 ? 0 : fresh.Count;
        var checks = await CheckManyAsync(run, fresh, room, stop);
        var working = fresh.Where(p => checks.TryGetValue(p.Canonical, out var c) && c.Ok).ToList();
        var failed = fresh.Where(p => checks.TryGetValue(p.Canonical, out var c) && !c.Ok).ToList();
        var skipped = fresh.Count - checks.Count;

        var added = new List<OutboundProxy>();
        if (working.Count > 0)
        {
            var now = clock.GetUtcNow();
            await db.InTransactionAsync(async (c, tx) =>
            {
                // The checks took a while: build on the list as it is now.
                var current = await store.ListAsync(c, tx, CancellationToken.None);
                var keys = Keys(current);
                added = working.Where(p => !keys.Contains(p.Canonical)).Take(Math.Max(0, o.MaxProxies - current.Count)).ToList();
                foreach (var p in added)
                    await OutboundProxyStore.InsertAsync(c, tx, p, store.ProtectLogin(p), checks[p.Canonical], now, CancellationToken.None);
                await audit.AuditAsync(c, tx, actor, "proxy.import", TargetType, null, reason, null,
                    new { Added = added.Select(p => p.Label).ToList(), NotWorking = failed.Count, Lists = urls.Select(UrlCanonicalizer.Redact).ToList() }, now);
                return 0;
            }, CancellationToken.None);
            store.Changed();
        }

        lines.AddRange(added.Select(p => new ProxyReportLineDto(p.Label, "added", Message(checks[p.Canonical]))));
        lines.AddRange(failed.Select(p => new ProxyReportLineDto(p.Label, "failed", checks[p.Canonical].Message)));
        lines.AddRange(working.Except(added).Select(p => new ProxyReportLineDto(p.Label, "too-many", null)));
        lines.AddRange(known.Select(p => new ProxyReportLineDto(p.Label, "known", null)));
        lines.AddRange(unreadable.Select(l => new ProxyReportLineDto(l, "unreadable", null)));
        lines.AddRange(fresh.Where(p => !checks.ContainsKey(p.Canonical)).Select(p => new ProxyReportLineDto(p.Label, "skipped", null)));
        log.LogInformation("Outbound proxy import by {Actor}: {Added} added, {Failed} not working", actor.Name, added.Count, failed.Count);
        return run.Status with
        {
            Added = added.Count, Known = known.Count, Working = working.Count, NotWorking = failed.Count, Unreadable = unreadable.Count,
            Skipped = skipped + working.Count - added.Count, Lines = lines,
        };
    }

    /// <summary>Checks every stored proxy and keeps the results; with <paramref name="prune"/> it then removes the ones
    /// that do not work. Stopped part way it removes nothing.</summary>
    private async Task<ProxyRunDto> CheckStoredAsync(Run run, bool prune, string reason, AdminActor actor, CancellationToken stop)
    {
        var usable = (await store.ListAsync(CancellationToken.None)).Where(p => p.Proxy is not null).ToList();
        run.Total = usable.Count;
        var checks = await CheckManyAsync(run, usable.Select(p => p.Proxy!).DistinctBy(p => p.Canonical).ToList(), null, stop);
        var remove = prune && !stop.IsCancellationRequested
            ? usable.Where(p => checks.TryGetValue(p.Proxy!.Canonical, out var c) && !c.Ok).ToList()
            : [];
        var now = clock.GetUtcNow();
        await db.InTransactionAsync(async (c, tx) =>
        {
            foreach (var p in usable)
                if (checks.TryGetValue(p.Proxy!.Canonical, out var check))
                    await OutboundProxyStore.SaveCheckAsync(c, tx, p.Id, check, CancellationToken.None);
            foreach (var p in remove) await OutboundProxyStore.DeleteAsync(c, tx, p.Id, CancellationToken.None);
            await audit.AuditAsync(c, tx, actor, prune ? "proxy.prune" : "proxy.check", TargetType, null, reason, null,
                new { Checked = checks.Count, Removed = remove.Select(p => p.Label).ToList() }, now);
            return 0;
        }, CancellationToken.None);
        store.Changed();
        return run.Status with { Working = checks.Values.Count(c => c.Ok), NotWorking = checks.Values.Count(c => !c.Ok), Removed = remove.Count };
    }

    /// <summary>Checks the proxies in order, some at a time. Ends early once <paramref name="enough"/> work or the run is
    /// stopped; a proxy whose check did not finish is left out.</summary>
    private async Task<IReadOnlyDictionary<string, ProxyCheck>> CheckManyAsync(Run run, List<OutboundProxy> proxies, int? enough, CancellationToken stop)
    {
        var results = new ConcurrentDictionary<string, ProxyCheck>(StringComparer.Ordinal);
        if (enough is 0) return results;
        var o = options.CurrentValue;
        using var done = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var working = 0;
        try
        {
            await Parallel.ForEachAsync(proxies, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, o.CheckParallel), CancellationToken = done.Token },
                async (p, token) =>
                {
                    var check = await checker.CheckAsync(p, o.CheckUrl, TimeSpan.FromSeconds(Math.Max(1, o.CheckSeconds)), token);
                    results[p.Canonical] = check;
                    Interlocked.Increment(ref run.Done);
                    if (check.Ok && Interlocked.Increment(ref working) >= enough) await done.CancelAsync();
                });
        }
        catch (OperationCanceledException) when (done.IsCancellationRequested)
        {
            // Full or stopped: keep what was found.
        }

        return results;
    }

    // ------------------------------------------------------------------ remove

    public Task<AdminResult<int>> RemoveAsync(long id, string? reason, AdminActor actor, CancellationToken ct) => RemoveRowsAsync(id, reason, actor, ct);

    public Task<AdminResult<int>> RemoveAllAsync(string? reason, AdminActor actor, CancellationToken ct) => RemoveRowsAsync(null, reason, actor, ct);

    private async Task<AdminResult<int>> RemoveRowsAsync(long? id, string? reason, AdminActor actor, CancellationToken ct)
    {
        if (AdminValidation.CheckReason(reason) is { } error) return AdminResult<int>.Invalid(error);
        lock (_gate)
            if (_run is { Status.Running: true }) return AdminResult<int>.Conflict(Busy);
        var removed = await db.InTransactionAsync(async (c, tx) =>
        {
            var rows = (await store.ListAsync(c, tx, ct)).Where(p => id is null || p.Id == id).ToList();
            if (rows.Count == 0) return 0;
            foreach (var p in rows) await OutboundProxyStore.DeleteAsync(c, tx, p.Id, ct);
            await audit.AuditAsync(c, tx, actor, id is null ? "proxy.clear" : "proxy.remove", TargetType, id?.ToString(CultureInfo.InvariantCulture), reason!,
                new { Proxies = rows.Select(p => p.Label).ToList() }, null, clock.GetUtcNow());
            return rows.Count;
        }, ct);
        if (removed == 0 && id is not null) return AdminResult<int>.NotFound($"Proxy {id} does not exist.");
        store.Changed();
        return AdminResult<int>.Ok(removed);
    }

    private static HashSet<string> Keys(IEnumerable<StoredProxy> rows) =>
        rows.Where(p => p.Proxy is not null).Select(p => p.Proxy!.Canonical).ToHashSet(StringComparer.Ordinal);

    private static string Message(ProxyCheck c) => c.LatencyMs is { } ms ? $"{c.Message}, {ms} ms" : c.Message;
}
