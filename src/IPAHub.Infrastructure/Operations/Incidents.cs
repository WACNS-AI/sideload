namespace IPAHub.Infrastructure.Operations;

/// <summary>Stored as the name, like every enum. Order matters: a higher value is more severe.</summary>
public enum IncidentSeverity
{
    Warning,
    Major,
    Critical,
}

public static class IncidentKinds
{
    public const string SourceFailing = "source_failing";
    public const string PublicationStale = "publication_stale";
    public const string DiskUsage = "disk_usage";
    public const string DeadJobs = "dead_jobs";
    public const string BackupStale = "backup_stale";
    /// <summary>Telegram asked for several waits in a short time, so reading and copying rests (TelegramPace).</summary>
    public const string TelegramRest = "telegram_rest";
    /// <summary>MySQL unreachable. Detected and notified outside the database (<see cref="DatabaseOutageTracker"/>); recorded
    /// as an already resolved incident once the database is back.</summary>
    public const string DatabaseUnavailable = "database_unavailable";
}

/// <summary>A condition that currently holds. <see cref="DedupKey"/> identifies "the same problem" across evaluations.</summary>
public sealed record IncidentCondition(string Kind, string DedupKey, IncidentSeverity Severity, string Title, string? Evidence);

public sealed record OpenIncident(long Id, string Kind, string DedupKey, IncidentSeverity Severity);

public sealed record IncidentUpdate(long Id, IncidentCondition Condition, bool Escalated);

public sealed record IncidentPlan(
    IReadOnlyList<IncidentCondition> Open,
    IReadOnlyList<IncidentUpdate> Update,
    IReadOnlyList<OpenIncident> Resolve);

/// <summary>An in-progress streak for one dedup key: consecutive evaluations that saw the condition while no incident was
/// open (<see cref="Bad"/>), or consecutive evaluations that did not see it while an incident was open (<see cref="Good"/>).</summary>
public sealed record IncidentStreak(string DedupKey, string Kind, int Bad, int Good);

/// <summary>An incident plan plus the streak rows to write and the streak keys to delete.</summary>
public sealed record IncidentReconciliation(IncidentPlan Plan, IReadOnlyList<IncidentStreak> SaveStreaks, IReadOnlyList<string> DeleteStreaks);

/// <summary>
/// Reconciles open incidents with the conditions observed now (spec §15), with hysteresis: a condition opens an incident
/// only after it was seen in <c>openAfter</c> consecutive evaluations, and an open incident resolves only after its
/// condition was absent from <c>resolveAfter</c> consecutive evaluations of its kind, so a condition oscillating at a
/// threshold neither opens nor resolves on every flip. One open incident per dedup key; a condition that still holds only
/// refreshes LastSeenAt (and severity, escalating at once). Kinds that could not be evaluated this time (e.g. the disk could
/// not be measured) neither advance nor reset a streak, so a failed check never resolves anything. Pure.
/// </summary>
public static class IncidentPlanner
{
    /// <summary>No hysteresis: open on the first sighting, resolve on the first evaluation without the condition.</summary>
    public static IncidentPlan Plan(IReadOnlyCollection<OpenIncident> open, IEnumerable<IncidentCondition> active, IReadOnlySet<string> evaluatedKinds) =>
        Reconcile(open, active, evaluatedKinds, [], 1, 1).Plan;

    public static IncidentReconciliation Reconcile(
        IReadOnlyCollection<OpenIncident> open,
        IEnumerable<IncidentCondition> active,
        IReadOnlySet<string> evaluatedKinds,
        IReadOnlyCollection<IncidentStreak> streaks,
        int openAfter,
        int resolveAfter)
    {
        openAfter = Math.Max(1, openAfter);
        resolveAfter = Math.Max(1, resolveAfter);

        // Duplicate conditions for one key collapse to the most severe.
        var byKey = active
            .GroupBy(c => c.DedupKey, StringComparer.Ordinal)
            .Select(g => g.OrderByDescending(c => c.Severity).First())
            .ToDictionary(c => c.DedupKey, StringComparer.Ordinal);
        var openByKey = open
            .GroupBy(o => o.DedupKey, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.OrderBy(o => o.Id).ToList(), StringComparer.Ordinal);
        var streakByKey = streaks
            .GroupBy(s => s.DedupKey, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        var toOpen = new List<IncidentCondition>();
        var toUpdate = new List<IncidentUpdate>();
        var toResolve = new List<OpenIncident>();
        var save = new List<IncidentStreak>();
        var delete = new List<string>();

        foreach (var (key, condition) in byKey)
        {
            var streak = streakByKey.GetValueOrDefault(key);
            if (openByKey.TryGetValue(key, out var existing))
            {
                var keep = existing[0];
                toUpdate.Add(new IncidentUpdate(keep.Id, condition, condition.Severity > keep.Severity));
                // Legacy duplicates (should not exist thanks to the unique index) are folded into the oldest.
                toResolve.AddRange(existing.Skip(1));
                // Seen again: any run of good evaluations is broken.
                if (streak is not null) delete.Add(key);
                continue;
            }

            var bad = Math.Min((streak?.Bad ?? 0) + 1, openAfter);
            if (bad >= openAfter)
            {
                toOpen.Add(condition);
                if (streak is not null) delete.Add(key);
            }
            else
            {
                save.Add(new IncidentStreak(key, condition.Kind, bad, 0));
            }
        }

        foreach (var (key, incidents) in openByKey)
        {
            if (byKey.ContainsKey(key)) continue;
            var kind = incidents[0].Kind;
            if (!evaluatedKinds.Contains(kind)) continue;
            var streak = streakByKey.GetValueOrDefault(key);
            var good = Math.Min((streak?.Good ?? 0) + 1, resolveAfter);
            if (good >= resolveAfter)
            {
                toResolve.AddRange(incidents);
                if (streak is not null) delete.Add(key);
            }
            else
            {
                save.Add(new IncidentStreak(key, kind, 0, good));
            }
        }

        // A pending (not yet opened) condition that was evaluated and not seen: the bad run is broken.
        foreach (var (key, streak) in streakByKey)
        {
            if (byKey.ContainsKey(key) || openByKey.ContainsKey(key)) continue;
            if (evaluatedKinds.Contains(streak.Kind)) delete.Add(key);
        }

        return new IncidentReconciliation(new IncidentPlan(toOpen, toUpdate, toResolve), save, delete);
    }
}
