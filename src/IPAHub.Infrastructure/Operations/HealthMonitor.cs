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
/// Evaluates the alert conditions of spec §15 and reconciles incidents: repeated source failure, no successful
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
    ILogger<HealthMonitor> log)
{
    private readonly HealthOptions _o = options.Value;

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

        await Check(IncidentKinds.SourceFailing, async () => active.AddRange(await FailingSourcesAsync(ct)));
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

    private async Task<IReadOnlyList<IncidentCondition>> FailingSourcesAsync(CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        var rows = await c.QueryAsync<(long Id, int Failures, string Status)>(new CommandDefinition("""
            SELECT Id, ConsecutiveFailures, Status FROM Sources
            WHERE ConsecutiveFailures >= @threshold AND Status IN ('Active','Degraded','Offline','Validating')
            ORDER BY Id
            """, new { threshold = Math.Max(1, _o.SourceFailureThreshold) }, cancellationToken: ct));
        // Only ids and counts: source names come from upstream documents and stay out of incident text.
        return rows.Select(r => new IncidentCondition(
            IncidentKinds.SourceFailing,
            Key(IncidentKinds.SourceFailing, r.Id),
            IncidentSeverity.Warning,
            Inv($"Source #{r.Id} failed {r.Failures} consecutive fetches"),
            Json(new { sourceId = r.Id, consecutiveFailures = r.Failures, status = r.Status }))).ToList();
    }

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
        var paused = DiskPressure.PausesNonessentialWork(level) ? "; discovery and download checks paused" : "";
        return new IncidentCondition(IncidentKinds.DiskUsage, IncidentKinds.DiskUsage, severity,
            Inv($"Storage disk {sample.UsedPercent:0.0}% used{paused}"),
            Json(new { usedPercent = sample.UsedPercent, totalBytes = sample.TotalBytes, freeBytes = sample.FreeBytes }));
    }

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
