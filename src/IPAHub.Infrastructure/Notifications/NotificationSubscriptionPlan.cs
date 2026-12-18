using OpsEvents = IPAHub.Infrastructure.Operations.NotificationEvents;

namespace IPAHub.Infrastructure.Notifications;

/// <summary>A subscription row as stored: <see cref="EventType"/> may be a concrete event or a wildcard written by hand
/// (<c>*</c>, <c>incident.*</c>); <see cref="FilterJson"/> null means unfiltered.</summary>
public sealed record SubscriptionState(long Id, string EventType, string? FilterJson, bool IsEnabled);

/// <summary>The writes that make a channel's subscriptions exactly the wanted events: rows to delete, kept rows to
/// enable and give a filter, and rows to insert. Applied in that order (deletes first, so the unique key holds).</summary>
public sealed record SubscriptionPlan(
    IReadOnlyList<long> Delete,
    IReadOnlyList<(long Id, string? FilterJson)> Update,
    IReadOnlyList<(string EventType, string? FilterJson)> Insert);

/// <summary>
/// Plans how a channel's subscriptions are replaced by a list of events (PATCH events). Pure, so it is unit-tested
/// without a database. Delivery sends an event when any enabled matching row's filter matches (the union of the
/// filters), so the filter written for each wanted event is the one that keeps every alert the channel received
/// before: the single filter shared by the enabled rows that matched the event (its own row and wildcard rows), or no
/// filter when one of them was unfiltered or they disagreed (the union of two different filters cannot always be
/// written as one filter; no filter is a superset, the same rule as migration 0140). An event nothing enabled matched
/// before keeps its own row's filter when it has one, and is otherwise unfiltered.
/// </summary>
public static class NotificationSubscriptionPlanner
{
    public static SubscriptionPlan Plan(IReadOnlyList<SubscriptionState> existing, IReadOnlyList<string> events)
    {
        var wanted = events.Distinct(StringComparer.Ordinal).ToList();
        var wantedSet = wanted.ToHashSet(StringComparer.Ordinal);
        var delete = existing.Where(r => !wantedSet.Contains(r.EventType)).Select(r => r.Id).ToList();
        var update = new List<(long, string?)>();
        var insert = new List<(string, string?)>();
        foreach (var e in wanted)
        {
            var exact = existing.Where(r => string.Equals(r.EventType, e, StringComparison.Ordinal)).OrderBy(r => r.Id).ToList();
            var keep = exact.FirstOrDefault();
            delete.AddRange(exact.Skip(1).Select(r => r.Id));
            var filter = EffectiveFilter(existing, e, keep);
            if (keep is null)
                insert.Add((e, filter));
            else if (!keep.IsEnabled || !string.Equals(Normalize(keep.FilterJson), filter, StringComparison.Ordinal))
                update.Add((keep.Id, filter));
        }

        return new SubscriptionPlan(delete, update, insert);
    }

    /// <summary>The filter the wanted event <paramref name="eventType"/> gets (see the class summary).</summary>
    public static string? EffectiveFilter(IReadOnlyList<SubscriptionState> existing, string eventType, SubscriptionState? own)
    {
        var matching = OpsEvents.MatchingSubscriptions(eventType);
        var filters = existing.Where(r => r.IsEnabled && matching.Contains(r.EventType, StringComparer.Ordinal)).Select(r => Normalize(r.FilterJson)).ToList();
        if (filters.Count == 0) return Normalize(own?.FilterJson);
        if (filters.Any(f => f is null)) return null;
        var distinct = filters.Distinct(StringComparer.Ordinal).ToList();
        return distinct.Count == 1 ? distinct[0] : null;
    }

    private static string? Normalize(string? filterJson) => string.IsNullOrWhiteSpace(filterJson) ? null : filterJson.Trim();
}
