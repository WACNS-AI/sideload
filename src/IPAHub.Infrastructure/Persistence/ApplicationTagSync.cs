using Dapper;
using IPAHub.Domain;
using MySqlConnector;

namespace IPAHub.Infrastructure.Persistence;

/// <summary>
/// Application tags with their sources (spec §8, §10). <c>ApplicationTagSources</c> records which source states which tag
/// of an application; <c>ApplicationTags</c>, the set readers publish, is kept equal to the tags of the sources that count
/// for the application (<see cref="Counting"/>). Each observation replaces the observing source's own tags of every
/// application it lists, so a tag removed upstream, or stated only by a source that is no longer publishable or no longer
/// lists the application, leaves the published set. A published tag no source was ever recorded for (copied by an admin
/// split) is left alone.
/// <para>An Unlisted source (<see cref="SourceVisibility"/>) never counts for an application, not even while no publishable
/// source lists it: it states no tags in the shared tables (the writer passes an empty set for it), and tags it stated
/// while it was Listed leave the published set at the next observation or sweep.</para>
/// </summary>
public static class ApplicationTagSync
{
    /// <summary>
    /// Replaces the tags <paramref name="sourceId"/> states for <paramref name="appId"/> with <paramref name="tagIds"/>,
    /// then brings the application's published tags in line. Runs in the observation's batch transaction, which holds the
    /// application's bundle lock. Returns the number of published tags added or removed.
    /// </summary>
    /// <param name="sourcePublishable">The observing source's publishability as the batch read it.</param>
    public static async Task<int> ApplyAsync(MySqlConnection c, MySqlTransaction tx, long appId, long sourceId, bool sourcePublishable,
        IReadOnlySet<int> tagIds, CancellationToken ct)
    {
        var attributions = (await c.QueryAsync<(int TagId, long SourceId)>(new CommandDefinition(
            "SELECT TagId, SourceId FROM ApplicationTagSources WHERE ApplicationId = @appId", new { appId }, tx, cancellationToken: ct))).ToList();
        var mine = attributions.Where(a => a.SourceId == sourceId).Select(a => a.TagId).ToHashSet();
        var removed = mine.Where(t => !tagIds.Contains(t)).Order().ToArray();
        var added = tagIds.Where(t => !mine.Contains(t)).Order().ToArray();
        if (removed.Length > 0)
            await c.ExecuteAsync(new CommandDefinition(
                "DELETE FROM ApplicationTagSources WHERE ApplicationId = @appId AND SourceId = @sourceId AND TagId IN @removed",
                new { appId, sourceId, removed }, tx, cancellationToken: ct));
        foreach (var tagId in added)
            await c.ExecuteAsync(new CommandDefinition(
                "INSERT IGNORE INTO ApplicationTagSources (ApplicationId, TagId, SourceId) VALUES (@appId, @tagId, @sourceId)",
                new { appId, tagId, sourceId }, tx, cancellationToken: ct));

        // Every tag some source was recorded for, before or after this observation: only those are managed here.
        var managed = attributions.Select(a => a.TagId).Concat(added).ToHashSet();
        var after = attributions.Where(a => a.SourceId != sourceId).Concat(tagIds.Select(t => (TagId: t, SourceId: sourceId))).ToList();
        return await PublishAsync(c, tx, appId, after, managed, (sourceId, sourcePublishable), ct);
    }

    /// <summary>
    /// Brings the published tags of <paramref name="appId"/> in line with its recorded attributions and the sources'
    /// publishability as it is now, without an observation: after a source became publishable or stopped being so
    /// (<see cref="SourcePublicationSweep"/>). Runs in a transaction that holds the application's bundle lock. Returns the
    /// number of published tags added or removed.
    /// </summary>
    public static async Task<int> ReconcileAsync(MySqlConnection c, MySqlTransaction tx, long appId, CancellationToken ct)
    {
        var attributions = (await c.QueryAsync<(int TagId, long SourceId)>(new CommandDefinition(
            "SELECT TagId, SourceId FROM ApplicationTagSources WHERE ApplicationId = @appId", new { appId }, tx, cancellationToken: ct))).ToList();
        return await PublishAsync(c, tx, appId, attributions, attributions.Select(a => a.TagId).ToHashSet(), null, ct);
    }

    /// <summary>Makes the published managed tags of <paramref name="appId"/> those of <paramref name="after"/> that a
    /// counting source states. <paramref name="observer"/>: the observing source, with its publishability as its batch
    /// read it (null: every source as stored).</summary>
    private static async Task<int> PublishAsync(MySqlConnection c, MySqlTransaction tx, long appId, IReadOnlyList<(int TagId, long SourceId)> after,
        HashSet<int> managed, (long Id, bool Publishable)? observer, CancellationToken ct)
    {
        if (managed.Count == 0) return 0;
        // Visibility is the last column: Dapper fills a value tuple by position. An Unlisted source is left out of the
        // listing sources altogether (a missing or unknown visibility reads as Unlisted), whatever the observer says.
        var listing = (await c.QueryAsync<(long Id, string Status, string TrustState, string RightsState, string? Visibility)>(new CommandDefinition("""
            SELECT DISTINCT s.Id, s.Status, s.TrustState, s.RightsState, s.Visibility
            FROM Variants v
            JOIN Versions ver ON ver.VariantId = v.Id
            JOIN VersionSources vs ON vs.VersionId = ver.Id
            JOIN Sources s ON s.Id = vs.SourceId
            WHERE v.ApplicationId = @appId AND vs.AbsentSince IS NULL
            """, new { appId }, tx, cancellationToken: ct)))
            .Where(s => EnumText.Parse<SourceVisibility>(s.Visibility) == SourceVisibility.Listed)
            .Select(s => (s.Id, Publishable: observer is { } o && s.Id == o.Id
                ? o.Publishable
                : PublicationPolicy.SourceIsPublishable(EnumText.Parse<SourceStatus>(s.Status), EnumText.Parse<TrustState>(s.TrustState),
                    EnumText.Parse<RightsState>(s.RightsState), EnumText.Parse<SourceVisibility>(s.Visibility))))
            .ToList();
        var wanted = Published(after, listing, managed);

        var current = (await c.QueryAsync<int>(new CommandDefinition(
            "SELECT TagId FROM ApplicationTags WHERE ApplicationId = @appId", new { appId }, tx, cancellationToken: ct))).ToHashSet();
        var drop = current.Where(t => managed.Contains(t) && !wanted.Contains(t)).Order().ToArray();
        var publish = wanted.Where(t => !current.Contains(t)).Order().ToArray();
        if (drop.Length > 0)
            await c.ExecuteAsync(new CommandDefinition(
                "DELETE FROM ApplicationTags WHERE ApplicationId = @appId AND TagId IN @drop", new { appId, drop }, tx, cancellationToken: ct));
        foreach (var tagId in publish)
            await c.ExecuteAsync(new CommandDefinition(
                "INSERT IGNORE INTO ApplicationTags (ApplicationId, TagId) VALUES (@appId, @tagId)", new { appId, tagId }, tx, cancellationToken: ct));
        return drop.Length + publish.Length;
    }

    /// <summary>The sources whose tags an application publishes, among those that list it now: the publishable ones, or,
    /// while none of them is publishable (nothing of the application is published), all of them.</summary>
    public static IReadOnlySet<long> Counting(IReadOnlyList<(long Id, bool Publishable)> listing)
    {
        var publishable = listing.Where(s => s.Publishable).Select(s => s.Id).ToHashSet();
        return publishable.Count > 0 ? publishable : listing.Select(s => s.Id).ToHashSet();
    }

    /// <summary>The managed tags the application publishes: those a counting source states. Tags outside
    /// <paramref name="managed"/> are not decided here.</summary>
    public static IReadOnlySet<int> Published(IReadOnlyList<(int TagId, long SourceId)> attributions, IReadOnlyList<(long Id, bool Publishable)> listing,
        IReadOnlySet<int> managed)
    {
        var counting = Counting(listing);
        return attributions.Where(a => counting.Contains(a.SourceId) && managed.Contains(a.TagId)).Select(a => a.TagId).ToHashSet();
    }
}
