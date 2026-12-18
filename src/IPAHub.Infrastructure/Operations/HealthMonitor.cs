using System.Globalization;
using System.Text.Json;
using Dapper;
using IPAHub.Infrastructure.Persistence;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace IPAHub.Infrastructure.Operations;

public sealed record HealthEvaluation(IReadOnlyList<IncidentCondition> Active, IReadOnlySet<string> EvaluatedKinds, DiskUsageSample? Disk);

/// <summary>
/// Many sources failing at once (section <c>Health:SourceFailureAggregation</c>). A shared cause (DNS, egress, the server's
/// network) makes every polled source fail; one incident per source would then send one message per source and channel on
/// opening and again on resolving. When more than <see cref="MaxSeparateIncidents"/> failing sources had a fetch within
/// <see cref="WindowHours"/>, they are reported as one incident instead.
/// </summary>
public sealed class SourceFailureAggregationOptions
{
    public const string Section = "Health:SourceFailureAggregation";

    /// <summary>Failing sources reported one incident each, at most; more than this (within the window) become one
    /// aggregate incident. 0 or less turns aggregation off.</summary>
    public int MaxSeparateIncidents { get; set; } = 5;

    /// <summary>A failing source counts towards opening the aggregate when its last fetch (a failed one, since it is failing)
    /// is at most this old. The default is longer than the 24 h cap of the fetch backoff plus its 20 % jitter, so every source
    /// still being retried counts. Only opening uses the window: an open aggregate stays while more than
    /// <see cref="MaxSeparateIncidents"/> sources are failing, even when fetching has stopped.</summary>
    public double WindowHours { get; set; } = 30;
}

/// <summary>
/// Evaluates the alert conditions of spec §15 and reconciles incidents: repeated source failure (one incident per source,
/// or one aggregate incident when many fail at once, see <see cref="SourceFailureAggregationOptions"/>), no successful
/// publication while the catalog is dirty, disk high-water marks (spec §3), dead jobs and a stale backup. Each check
/// is independent: one that fails to run leaves its incidents untouched instead of resolving them. Database failure
/// cannot be reported from here (every check and the outbox need MySQL); <see cref="DatabaseOutageTracker"/> covers it.
/// </summary>
public sealed class HealthMonitor(
    Db db,
    IDiskUsageProbe disk,
    IncidentStore incidents,
    IHostEnvironment env,
    IOptions<HealthOptions> options,
    TimeProvider clock,
    ILogger<HealthMonitor> log,
    IOptions<SourceFailureAggregationOptions>? aggregation = null)
{
    /// <summary>Dedup key of the aggregate incident for many failing sources (kind <see cref="IncidentKinds.SourceFailing"/>).</summary>
    public const string ManySourcesFailingKey = IncidentKinds.SourceFailing + ":many";

    /// <summary>Source ids listed in the aggregate incident's evidence, at most (the evidence column holds 4000 characters).</summary>
    public const int MaxListedSourceIds = 200;

    private readonly HealthOptions _o = options.Value;
    private readonly SourceFailureAggregationOptions _aggregation = aggregation?.Value ?? new SourceFailureAggregationOptions();

    /// <summary>One evaluation and reconciliation, with hysteresis (<see cref="HealthOptions.OpenAfterEvaluations"/>,
    /// <see cref="HealthOptions.ResolveAfterEvaluations"/>); streaks are stored, so restarts and several evaluators share them.</summary>
    public async Task<IncidentApplyResult> RunAsync(CancellationToken ct)
    {
        var evaluation = await EvaluateAsync(clock.GetUtcNow(), ct);
        var reconciliation = IncidentPlanner.Reconcile(await incidents.ListOpenAsync(ct), evaluation.Active, evaluation.EvaluatedKinds,
            await incidents.ListStreaksAsync(ct), _o.OpenAfterEvaluations, _o.ResolveAfterEvaluations);
        var now = clock.GetUtcNow();
        var result = await incidents.ApplyAsync(reconciliation.Plan, now, ct);
        await incidents.SaveStreaksAsync(reconciliation.SaveStreaks, reconciliation.DeleteStreaks, now, ct);
        return result;
    }

    public async Task<HealthEvaluation> EvaluateAsync(DateTimeOffset now, CancellationToken ct)
    {
        var active = new List<IncidentCondition>();
        var evaluated = new HashSet<string>(StringComparer.Ordinal);
        DiskUsageSample? diskSample = null;

        await Check(IncidentKinds.SourceFailing, async () => active.AddRange(await FailingSourcesAsync(now, ct)));
        await Check(IncidentKinds.PublicationStale, async () =>
        {
            if (await PublicationStaleAsync(now, ct) is { } c) active.Add(c);
        });
        await Check(IncidentKinds.DiskUsage, () =>
        {
            diskSample = disk.Sample();
            if (diskSample is null) throw new InvalidOperationException("disk usage unknown");
            if (DiskCondition(diskSample) is { } c) active.Add(c);
            return Task.CompletedTask;
        });
        await Check(IncidentKinds.DeadJobs, async () =>
        {
            if (await DeadJobsAsync(ct) is { } c) active.Add(c);
        });
        await Check(IncidentKinds.BackupStale, async () =>
        {
            if (await BackupAsync(now, ct) is { } c) active.Add(c);
        });

        return new HealthEvaluation(active, evaluated, diskSample);

        async Task Check(string kind, Func<Task> run)
        {
            try
            {
                await run();
                evaluated.Add(kind);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                log.LogWarning("Health check {Kind} could not be evaluated: {Error}", kind, ex.Message);
            }
        }
    }

    private sealed record FailingSource(long Id, int Failures, string Status, DateTime? LastFetchAt);

    /// <summary>
    /// One condition per failing source, unless more than <see cref="SourceFailureAggregationOptions.MaxSeparateIncidents"/>
    /// of them had a fetch within the window: then those become one aggregate condition (<see cref="ManySourcesFailingKey"/>).
    /// The window only gates entry: while the aggregate incident is open it stays as long as more than that many sources are
    /// failing at all, and every failing source without an incident of its own is part of it. Fetching may have stopped
    /// (the critical disk mark, a stopped worker), freezing LastFetchAt; the aggregate must not then resolve and fan out into
    /// one incident per source. A source whose own incident is already open keeps it (it would otherwise "resolve" while
    /// still failing), so an outage sends at most MaxSeparateIncidents + 1 messages per channel when it starts and about as
    /// many when it ends, whatever the number of sources. Before the aggregate opens, failing sources outside the window
    /// (not fetched for a long time) keep separate incidents.
    /// </summary>
    private async Task<IReadOnlyList<IncidentCondition>> FailingSourcesAsync(DateTimeOffset now, CancellationToken ct)
    {
        List<FailingSource> rows;
        await using (var c = await db.OpenAsync(ct))
        {
            rows = (await c.QueryAsync<FailingSource>(new CommandDefinition("""
                SELECT Id, ConsecutiveFailures AS Failures, Status, LastFetchAt FROM Sources
                WHERE ConsecutiveFailures >= @threshold AND Status IN ('Active','Degraded','Offline','Validating')
                ORDER BY Id
                """, new { threshold = Math.Max(1, _o.SourceFailureThreshold) }, cancellationToken: ct))).ToList();
        }

        var max = _aggregation.MaxSeparateIncidents;
        if (max <= 0 || rows.Count <= max) return rows.Select(SourceCondition).ToList();

        var openKeys = (await incidents.ListOpenAsync(ct))
            .Where(i => i.Kind == IncidentKinds.SourceFailing)
            .Select(i => i.DedupKey)
            .ToHashSet(StringComparer.Ordinal);
        var aggregateOpen = openKeys.Contains(ManySourcesFailingKey);
        var windowStart = now - TimeSpan.FromHours(Math.Clamp(_aggregation.WindowHours, 0.1, 24 * 30));
        var members = aggregateOpen
            ? rows
            : rows.Where(r => r.LastFetchAt is { } at && SourceRepository.Utc(at)!.Value >= windowStart).ToList();
        if (members.Count <= max) return rows.Select(SourceCondition).ToList();

        var memberIds = members.Select(r => r.Id).ToHashSet();
        var conditions = rows
            .Where(r => !memberIds.Contains(r.Id) || openKeys.Contains(Key(IncidentKinds.SourceFailing, r.Id)))
            .Select(SourceCondition)
            .ToList();
        // Only ids and counts: source names come from upstream documents and stay out of incident text.
        conditions.Add(new IncidentCondition(
            IncidentKinds.SourceFailing,
            ManySourcesFailingKey,
            IncidentSeverity.Major,
            Inv($"{members.Count} sources failing at once (likely a shared cause such as DNS or the network)"),
            Json(new
            {
                failingSources = members.Count,
                windowHours = _aggregation.WindowHours,
                failureThreshold = Math.Max(1, _o.SourceFailureThreshold),
                sourceIds = members.Select(r => r.Id).Take(MaxListedSourceIds).ToArray(),
                moreSourceIds = Math.Max(0, members.Count - MaxListedSourceIds),
                separateIncidents = members.Count(r => openKeys.Contains(Key(IncidentKinds.SourceFailing, r.Id))),
            })));
        if (!aggregateOpen)
            log.LogWarning("{Count} sources failed within {Hours} h; reported as one incident", members.Count,
                string.Create(CultureInfo.InvariantCulture, $"{_aggregation.WindowHours:0.#}"));
        return conditions;
    }

    private static IncidentCondition SourceCondition(FailingSource r) => new(
        IncidentKinds.SourceFailing,
        Key(IncidentKinds.SourceFailing, r.Id),
        IncidentSeverity.Warning,
        Inv($"Source #{r.Id} failed {r.Failures} consecutive fetches"),
        Json(new { sourceId = r.Id, consecutiveFailures = r.Failures, status = r.Status }));

    private async Task<IncidentCondition?> PublicationStaleAsync(DateTimeOffset now, CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        var dirtySince = await c.ExecuteScalarAsync<DateTime?>(new CommandDefinition("SELECT DirtySince FROM CatalogState WHERE Id = 1", cancellationToken: ct));
        if (dirtySince is null) return null;
        var lastSuccess = await c.ExecuteScalarAsync<DateTime?>(new CommandDefinition(
            "SELECT MAX(CompletedAt) FROM Publications WHERE State IN ('Current','Superseded','RolledBack')", cancellationToken: ct));
        var limit = TimeSpan.FromHours(Math.Max(0.1, _o.PublicationStaleHours));
        var dirtyFor = now - SourceRepository.Utc(dirtySince)!.Value;
        var since = lastSuccess is { } ls ? now - SourceRepository.Utc(ls)!.Value : (TimeSpan?)null;
        if (dirtyFor <= limit || since is { } s && s <= limit) return null;
        return new IncidentCondition(IncidentKinds.PublicationStale, IncidentKinds.PublicationStale, IncidentSeverity.Major,
            Inv($"No successful publication for {Hours(since ?? dirtyFor)} while catalog changes are waiting"),
            Json(new { dirtySince = dirtySince.Value.ToString("O", CultureInfo.InvariantCulture), lastSuccessAt = lastSuccess?.ToString("O", CultureInfo.InvariantCulture) }));
    }

    internal static IncidentCondition? DiskCondition(DiskUsageSample sample)
    {
        var level = DiskPressure.LevelOf(sample.UsedPercent);
        if (level == DiskLevel.Normal) return null;
        var severity = level switch
        {
            DiskLevel.Critical => IncidentSeverity.Critical,
            DiskLevel.Major => IncidentSeverity.Major,
            _ => IncidentSeverity.Warning,
        };
        var paused = level switch
        {
            DiskLevel.Critical => "; source fetching, publication, discovery and download checks paused",
            _ when DiskPressure.PausesNonessentialWork(level) => "; discovery and download checks paused",
            _ => "",
        };
        return new IncidentCondition(IncidentKinds.DiskUsage, IncidentKinds.DiskUsage, severity,
            Inv($"Storage disk {sample.UsedPercent:0.0}% used{paused}"),
            Json(new
            {
                usedPercent = sample.UsedPercent,
                totalBytes = sample.TotalBytes,
                freeBytes = sample.FreeBytes,
                fetchAndPublicationPaused = StopsWrites(sample),
                nonessentialWorkPaused = DiskPressure.PausesNonessentialWork(level),
            }));
    }

    /// <summary>At the critical high-water mark (95 %, spec §3) source fetching and publication stop as well: both write to
    /// the storage disk (snapshots, generations). Unknown usage stops nothing. Applied by the job worker's queue in the host.</summary>
    public static bool StopsWrites(DiskUsageSample? sample) =>
        sample is not null && DiskPressure.LevelOf(sample.UsedPercent) == DiskLevel.Critical;

    private async Task<IncidentCondition?> DeadJobsAsync(CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        var rows = (await c.QueryAsync<(string Type, int Count)>(new CommandDefinition(
            "SELECT JobType, COUNT(*) FROM ScheduledJobs WHERE State = 'Dead' GROUP BY JobType ORDER BY JobType", cancellationToken: ct))).ToList();
        var total = rows.Sum(r => r.Count);
        if (total == 0) return null;
        return new IncidentCondition(IncidentKinds.DeadJobs, IncidentKinds.DeadJobs, IncidentSeverity.Warning,
            Inv($"{total} background job(s) failed permanently"),
            Json(rows.ToDictionary(r => r.Type, r => r.Count)));
    }

    /// <summary>Last successful backup older than the limit. A table that never had a row is an incident in production
    /// (no backups are being taken) but not in Development/Testing.</summary>
    private async Task<IncidentCondition?> BackupAsync(DateTimeOffset now, CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        var (total, last) = await c.QuerySingleAsync<(long, DateTime?)>(new CommandDefinition("""
            SELECT COUNT(*), MAX(CASE WHEN State IN ('Succeeded','Verified') THEN COALESCE(FinishedAt, StartedAt) END) FROM BackupHistory
            """, cancellationToken: ct));
        if (total == 0 && (env.IsDevelopment() || env.IsEnvironment("Testing"))) return null;
        var limit = TimeSpan.FromHours(Math.Max(1, _o.BackupMaxAgeHours));
        var age = last is { } l ? now - SourceRepository.Utc(l)!.Value : (TimeSpan?)null;
        if (age is { } a && a <= limit) return null;
        return new IncidentCondition(IncidentKinds.BackupStale, IncidentKinds.BackupStale, IncidentSeverity.Major,
            age is { } known ? Inv($"Last successful backup is {Hours(known)} old") : "No successful backup recorded",
            Json(new { lastSuccessAt = last?.ToString("O", CultureInfo.InvariantCulture), backupsRecorded = total }));
    }

    private static string Key(string kind, long id) => string.Create(CultureInfo.InvariantCulture, $"{kind}:{id}");

    private static string Hours(TimeSpan t) => t.TotalHours >= 48
        ? string.Create(CultureInfo.InvariantCulture, $"{t.TotalDays:0.#} days")
        : string.Create(CultureInfo.InvariantCulture, $"{t.TotalHours:0.#} h");

    private static string Inv(FormattableString s) => s.ToString(CultureInfo.InvariantCulture);

    private static string Json(object o) => JsonSerializer.Serialize(o);
}
