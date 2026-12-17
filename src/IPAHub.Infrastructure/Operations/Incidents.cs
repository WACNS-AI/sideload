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
}

/// <summary>A condition that currently holds. <see cref="DedupKey"/> identifies "the same problem" across evaluations.</summary>
public sealed record IncidentCondition(string Kind, string DedupKey, IncidentSeverity Severity, string Title, string? Evidence);

public sealed record OpenIncident(long Id, string Kind, string DedupKey, IncidentSeverity Severity);

public sealed record IncidentUpdate(long Id, IncidentCondition Condition, bool Escalated);

public sealed record IncidentPlan(
    IReadOnlyList<IncidentCondition> Open,
    IReadOnlyList<IncidentUpdate> Update,
    IReadOnlyList<OpenIncident> Resolve);

/// <summary>
/// Reconciles open incidents with the conditions observed now (spec §15): one open incident per dedup key; a condition
/// that still holds only refreshes LastSeenAt (and severity); an incident whose kind was evaluated and whose condition
/// no longer holds is resolved. Kinds that could not be evaluated this time (e.g. the disk could not be measured) are
/// left alone, so a failed check never resolves anything. Pure.
/// </summary>
public static class IncidentPlanner
{
    public static IncidentPlan Plan(IReadOnlyCollection<OpenIncident> open, IEnumerable<IncidentCondition> active, IReadOnlySet<string> evaluatedKinds)
    {
        // Duplicate conditions for one key collapse to the most severe.
        var byKey = active
            .GroupBy(c => c.DedupKey, StringComparer.Ordinal)
            .Select(g => g.OrderByDescending(c => c.Severity).First())
            .ToDictionary(c => c.DedupKey, StringComparer.Ordinal);
        var openByKey = open
            .GroupBy(o => o.DedupKey, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.OrderBy(o => o.Id).ToList(), StringComparer.Ordinal);

        var toOpen = new List<IncidentCondition>();
        var toUpdate = new List<IncidentUpdate>();
        var toResolve = new List<OpenIncident>();

        foreach (var (key, condition) in byKey)
        {
            if (openByKey.TryGetValue(key, out var existing))
            {
                var keep = existing[0];
                toUpdate.Add(new IncidentUpdate(keep.Id, condition, condition.Severity > keep.Severity));
                // Legacy duplicates (should not exist thanks to the unique index) are folded into the oldest.
                toResolve.AddRange(existing.Skip(1));
            }
            else
            {
                toOpen.Add(condition);
            }
        }

        foreach (var (key, incidents) in openByKey)
        {
            if (byKey.ContainsKey(key)) continue;
            toResolve.AddRange(incidents.Where(i => evaluatedKinds.Contains(i.Kind)));
        }

        return new IncidentPlan(toOpen, toUpdate, toResolve);
    }
}
