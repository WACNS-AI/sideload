using IPAHub.Infrastructure.Operations;

namespace IPAHub.UnitTests.Operations;

/// <summary>Regression: a condition oscillating at a threshold opened a new incident (and notified) on every flip.</summary>
public sealed class IncidentHysteresisTests
{
    private const string Disk = IncidentKinds.DiskUsage;
    private static readonly IReadOnlySet<string> All = new HashSet<string> { Disk, IncidentKinds.SourceFailing };
    private static readonly IReadOnlySet<string> None = new HashSet<string>();

    private static IncidentCondition Cond(string key = Disk, IncidentSeverity s = IncidentSeverity.Warning, string kind = Disk) => new(kind, key, s, "t", null);

    /// <summary>Simulates a stored streak table and open incidents across evaluations, like HealthMonitor does.</summary>
    private sealed class Sim(int openAfter, int resolveAfter)
    {
        private readonly Dictionary<string, IncidentStreak> _streaks = new(StringComparer.Ordinal);
        private long _nextId = 1;
        public List<OpenIncident> Open { get; } = [];
        public int Opened { get; private set; }
        public int Resolved { get; private set; }
        public IReadOnlyCollection<IncidentStreak> Streaks => _streaks.Values;

        public IncidentPlan Step(IEnumerable<IncidentCondition> active, IReadOnlySet<string>? evaluated = null)
        {
            var r = IncidentPlanner.Reconcile(Open, active, evaluated ?? All, _streaks.Values.ToList(), openAfter, resolveAfter);
            foreach (var c in r.Plan.Open)
            {
                Open.Add(new OpenIncident(_nextId++, c.Kind, c.DedupKey, c.Severity));
                Opened++;
            }

            foreach (var x in r.Plan.Resolve)
            {
                Open.RemoveAll(o => o.Id == x.Id);
                Resolved++;
            }

            foreach (var k in r.DeleteStreaks) _streaks.Remove(k);
            foreach (var s in r.SaveStreaks) _streaks[s.DedupKey] = s;
            return r.Plan;
        }
    }

    [Fact]
    public void Flapping_every_evaluation_never_opens()
    {
        var sim = new Sim(openAfter: 2, resolveAfter: 3);
        for (var i = 0; i < 20; i++) sim.Step(i % 2 == 0 ? [Cond()] : []);
        Assert.Equal(0, sim.Opened);
        Assert.Empty(sim.Streaks); // the last good evaluation broke the run
    }

    [Fact]
    public void Opens_after_N_consecutive_bad_evaluations()
    {
        var sim = new Sim(openAfter: 3, resolveAfter: 1);
        Assert.Empty(sim.Step([Cond()]).Open);
        Assert.Equal(1, Assert.Single(sim.Streaks).Bad);
        Assert.Empty(sim.Step([Cond()]).Open);
        Assert.Single(sim.Step([Cond()]).Open);
        Assert.Empty(sim.Streaks);
        Assert.Equal(1, sim.Opened);
    }

    [Fact]
    public void An_open_incident_survives_oscillation_and_resolves_after_M_consecutive_good_evaluations()
    {
        var sim = new Sim(openAfter: 2, resolveAfter: 3);
        sim.Step([Cond()]);
        sim.Step([Cond()]);
        Assert.Single(sim.Open);

        // Oscillating at the threshold: never three good in a row, so no resolve and no re-open.
        for (var i = 0; i < 9; i++) sim.Step(i % 3 == 2 ? [Cond()] : []); // ends on a bad one
        Assert.Single(sim.Open);
        Assert.Equal(0, sim.Resolved);
        Assert.Equal(1, sim.Opened);

        sim.Step([]);
        sim.Step([]);
        Assert.Single(sim.Open);
        Assert.Single(sim.Step([]).Resolve);
        Assert.Empty(sim.Open);
        Assert.Empty(sim.Streaks);
    }

    [Fact]
    public void Unevaluated_kinds_neither_advance_nor_reset_a_streak()
    {
        var sim = new Sim(openAfter: 2, resolveAfter: 2);
        sim.Step([Cond()]);
        Assert.Equal(1, Assert.Single(sim.Streaks).Bad);
        sim.Step([], None); // disk could not be measured
        Assert.Equal(1, Assert.Single(sim.Streaks).Bad);
        Assert.Single(sim.Step([Cond()]).Open);

        sim.Step([]);
        Assert.Equal(1, Assert.Single(sim.Streaks).Good);
        sim.Step([], None);
        Assert.Equal(1, Assert.Single(sim.Streaks).Good);
        Assert.Empty(sim.Step([], None).Resolve);
        Assert.Single(sim.Step([]).Resolve);
    }

    [Fact]
    public void Escalation_of_an_open_incident_is_immediate()
    {
        var sim = new Sim(openAfter: 2, resolveAfter: 2);
        sim.Step([Cond()]);
        sim.Step([Cond()]);
        var u = Assert.Single(sim.Step([Cond(s: IncidentSeverity.Critical)]).Update);
        Assert.True(u.Escalated);
    }

    [Fact]
    public void Thresholds_below_one_behave_like_one_and_Plan_has_no_hysteresis()
    {
        var r = IncidentPlanner.Reconcile([], [Cond()], All, [], 0, -5);
        Assert.Single(r.Plan.Open);
        Assert.Empty(r.SaveStreaks);

        var open = new[] { new OpenIncident(1, Disk, Disk, IncidentSeverity.Warning) };
        Assert.Single(IncidentPlanner.Plan(open, [], All).Resolve);
    }

    [Fact]
    public void Stale_streaks_for_evaluated_kinds_are_deleted()
    {
        var streaks = new[] { new IncidentStreak("source_failing:9", IncidentKinds.SourceFailing, 1, 0), new IncidentStreak("backup_stale", IncidentKinds.BackupStale, 1, 0) };
        var r = IncidentPlanner.Reconcile([], [], All, streaks, 2, 2);
        Assert.Equal(["source_failing:9"], r.DeleteStreaks); // backup_stale was not evaluated: kept
    }
}
