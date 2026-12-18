using IPAHub.Infrastructure.Notifications;
using IPAHub.Infrastructure.Operations;

namespace IPAHub.UnitTests.Notifications;

/// <summary>
/// Replacing a channel's events (PATCH events) never narrows an event the channel keeps: the kept event's filter is the
/// one that delivers at least every alert the enabled rows delivered before (delivery is the union of matching rows).
/// </summary>
public sealed class NotificationSubscriptionPlanTests
{
    private const string Opened = NotificationEvents.IncidentOpened;
    private const string Resolved = NotificationEvents.IncidentResolved;
    private const string DiskOnly = """{"kinds":["disk_usage"]}""";
    private const string CriticalOnly = """{"minSeverity":"Critical"}""";

    private static SubscriptionState Row(long id, string eventType, string? filter = null, bool enabled = true) => new(id, eventType, filter, enabled);

    /// <summary>Whether the channel receives an event of this kind and severity, by the delivery rule (any enabled
    /// matching row whose filter matches).</summary>
    private static bool Delivers(IEnumerable<SubscriptionState> rows, string eventType, string kind, IncidentSeverity severity) =>
        rows.Any(r => r.IsEnabled && NotificationEvents.MatchingSubscriptions(eventType).Contains(r.EventType)
                      && IncidentStore.Matches(r.FilterJson, kind, severity));

    /// <summary>The rows after applying <paramref name="plan"/> (inserts get ids from 1000).</summary>
    private static List<SubscriptionState> Apply(IReadOnlyList<SubscriptionState> rows, SubscriptionPlan plan)
    {
        var after = rows.Where(r => !plan.Delete.Contains(r.Id)).ToDictionary(r => r.Id);
        foreach (var (id, filter) in plan.Update) after[id] = after[id] with { IsEnabled = true, FilterJson = filter };
        var next = 1000L;
        foreach (var (eventType, filter) in plan.Insert) after[next] = Row(next++, eventType, filter);
        return after.Values.ToList();
    }

    [Fact]
    public void Narrowing_away_an_unfiltered_wildcard_drops_the_narrower_filter_of_the_kept_exact_row()
    {
        // The reported case: a filtered exact row and an unfiltered '*'. The channel received every incident opening.
        IReadOnlyList<SubscriptionState> rows = [Row(1, Opened, DiskOnly), Row(2, NotificationEvents.Any)];
        Assert.True(Delivers(rows, Opened, "source_failing", IncidentSeverity.Major));

        var plan = NotificationSubscriptionPlanner.Plan(rows, [Opened]);
        Assert.Equal([2L], plan.Delete);
        Assert.Equal([(1L, (string?)null)], plan.Update);
        Assert.Empty(plan.Insert);

        var after = Apply(rows, plan);
        Assert.True(Delivers(after, Opened, "source_failing", IncidentSeverity.Major)); // still every opening
        Assert.False(Delivers(after, Resolved, "source_failing", IncidentSeverity.Major)); // resolved messages stopped, as asked
    }

    [Fact]
    public void A_disabled_exact_row_is_re_enabled_without_its_stale_filter_when_an_enabled_wildcard_covered_the_event()
    {
        IReadOnlyList<SubscriptionState> rows = [Row(1, Opened, CriticalOnly, enabled: false), Row(2, NotificationEvents.AnyIncident)];
        var plan = NotificationSubscriptionPlanner.Plan(rows, [Opened]);
        Assert.Equal([2L], plan.Delete);
        Assert.Equal([(1L, (string?)null)], plan.Update);
        Assert.True(Delivers(Apply(rows, plan), Opened, "disk_usage", IncidentSeverity.Warning));
    }

    [Fact]
    public void A_kept_event_whose_matching_rows_share_one_filter_keeps_it()
    {
        IReadOnlyList<SubscriptionState> rows = [Row(1, Opened, DiskOnly), Row(2, NotificationEvents.Any, DiskOnly)];
        var plan = NotificationSubscriptionPlanner.Plan(rows, [Opened]);
        Assert.Equal([2L], plan.Delete);
        Assert.Empty(plan.Update); // already enabled with the same filter: nothing to write
        Assert.Empty(plan.Insert);
    }

    [Fact]
    public void Matching_rows_that_disagree_leave_the_event_unfiltered_so_nothing_received_before_is_lost()
    {
        IReadOnlyList<SubscriptionState> rows = [Row(1, Opened, DiskOnly), Row(2, NotificationEvents.AnyIncident, CriticalOnly)];
        var plan = NotificationSubscriptionPlanner.Plan(rows, [Opened]);
        var after = Apply(rows, plan);
        foreach (var (kind, severity) in new[] { ("disk_usage", IncidentSeverity.Warning), ("source_failing", IncidentSeverity.Critical) })
        {
            Assert.True(Delivers(rows, Opened, kind, severity));
            Assert.True(Delivers(after, Opened, kind, severity));
        }

        Assert.Equal([(1L, (string?)null)], plan.Update);
    }

    [Fact]
    public void A_new_event_takes_the_filter_of_the_wildcard_rows_that_covered_it()
    {
        IReadOnlyList<SubscriptionState> rows = [Row(1, NotificationEvents.Any, CriticalOnly)];
        var plan = NotificationSubscriptionPlanner.Plan(rows, [Opened, Resolved]);
        Assert.Equal([1L], plan.Delete);
        Assert.Equal([(Opened, (string?)CriticalOnly), (Resolved, (string?)CriticalOnly)], plan.Insert);

        // Disagreeing wildcards: the new event is unfiltered.
        IReadOnlyList<SubscriptionState> two = [Row(1, NotificationEvents.Any, CriticalOnly), Row(2, NotificationEvents.AnyIncident, DiskOnly)];
        Assert.Equal([(Opened, (string?)null)], NotificationSubscriptionPlanner.Plan(two, [Opened]).Insert);
    }

    [Fact]
    public void An_event_nothing_enabled_covered_keeps_its_own_filter_or_starts_unfiltered()
    {
        IReadOnlyList<SubscriptionState> rows = [Row(1, Opened, DiskOnly, enabled: false), Row(2, NotificationEvents.Any, CriticalOnly, enabled: false)];
        var plan = NotificationSubscriptionPlanner.Plan(rows, [Opened, Resolved]);
        Assert.Equal([2L], plan.Delete);
        Assert.Equal([(1L, (string?)DiskOnly)], plan.Update);
        Assert.Equal([(Resolved, (string?)null)], plan.Insert);
    }

    [Fact]
    public void Removing_every_event_deletes_every_row_and_unchanged_rows_are_left_alone()
    {
        IReadOnlyList<SubscriptionState> rows = [Row(1, Opened), Row(2, Resolved, CriticalOnly), Row(3, "custom.event")];
        var none = NotificationSubscriptionPlanner.Plan(rows, []);
        Assert.Equal([1L, 2L, 3L], none.Delete.Order());
        Assert.Empty(none.Update);
        Assert.Empty(none.Insert);

        var same = NotificationSubscriptionPlanner.Plan(rows, [Opened, Resolved]);
        Assert.Equal([3L], same.Delete);
        Assert.Empty(same.Update);
        Assert.Empty(same.Insert);
    }
}
