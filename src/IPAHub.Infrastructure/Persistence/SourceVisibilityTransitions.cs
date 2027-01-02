using Dapper;
using IPAHub.Domain;
using MySqlConnector;

namespace IPAHub.Infrastructure.Persistence;

/// <summary>
/// Reads <c>Sources.Visibility</c> text for every in-code copy of the public source rule. Listed only for the exact name
/// <c>Listed</c> (any letter case, as the column's case-insensitive collation compares it in SQL); anything else, a missing
/// value, a number such as <c>1</c> or the name with spaces around it included, is Unlisted. <see cref="EnumText.Parse{T}"/>
/// would read <c>1</c> or <c> Listed</c> as Listed while every SQL copy (<c>Visibility = 'Listed'</c>) does not, so a
/// source hidden by SQL could act as a publishable display provider in code.
/// </summary>
public static class SourceVisibilityText
{
    public static SourceVisibility Parse(string? value) =>
        string.Equals(value, nameof(SourceVisibility.Listed), StringComparison.OrdinalIgnoreCase) ? SourceVisibility.Listed : SourceVisibility.Unlisted;
}

/// <summary>The outcome of <see cref="SourceVisibilityTransitions.ApplyAsync"/>.</summary>
/// <param name="Changed">The visibility changed (false: it already had the requested value; nothing was written).</param>
/// <param name="ListingsHeld">Unlisted to Listed: the source's Eligible listing rows set back to PendingReview.</param>
/// <param name="TokenCleared">Unlisted to Listed: the source had a private feed token, which was cleared.</param>
public sealed record VisibilityTransitionResult(bool Changed, int ListingsHeld, bool TokenCleared);

/// <summary>
/// The database side of changing a source's <see cref="SourceVisibility"/> (unlisted sources). Runs inside the caller's
/// transaction, which already holds the Sources row <c>FOR UPDATE</c>.
/// <list type="bullet">
/// <item>Always: <c>Sources.Visibility</c> (with UpdatedAt and RowVersion), the source's <c>SourceParseState</c> row is
/// deleted so its next fetch applies the document again even when it did not change (Listed to Unlisted: the stated
/// metadata gets written; Unlisted to Listed: the placeholders get adopted), and the catalog revision is bumped and marked
/// dirty (<see cref="CatalogWriter.BumpRevisionAsync"/>).</item>
/// <item>Listed to Unlisted: when the source's rights are Permitted, its PendingReview listing rows become Eligible, as its
/// next observation would make them (the writer's promotion; nothing it lists is public now, the private feed shows them).
/// Otherwise rows held by an Unlisted to Listed change that no observation applied yet would leave the private feed empty
/// until one does. Every public rule hides the source from the commit on; the caller queues the publication, the fetch
/// and runs <see cref="SourcePublicationSweep"/> after the commit.</item>
/// <item>Unlisted to Listed: the private feed token is cleared, the source's stated metadata (<c>SourceListingMetadata</c>,
/// the <c>Stated*</c> columns of its <c>VersionSources</c> rows) is deleted, and its Eligible listing rows go back to
/// PendingReview: they may point at placeholders (<c>UnlistedOnly = 1</c>) that only the source's next observation, as a
/// Listed source, adopts; that observation then promotes them to Eligible in the same batch transaction. The
/// <c>FirstSeenAt</c> of its <c>VersionSources</c> and <c>DownloadLinks</c> rows becomes the time of the change: the public
/// API shows when a source first listed a version (GET /api/v1/apps/{id}/sources), and when it did so while unlisted
/// must never be published. For the same reason the <c>LastCheckedAt</c> of its links is cleared (each link is checked
/// again from now on), its fetch history before the change is deleted, its quality score is reset (GET
/// /api/v1/sources/{id}/health and the source's quality would otherwise show how and since when it was fetched while
/// unlisted) and <c>Sources.ListedSince</c> is set: the public source answers show no CreatedAt earlier than it and no
/// LastSuccessAt, LastFetchAt or LastChangedAt earlier than it.</item>
/// </list>
/// It queues no job and does not run the sweep: the caller does both.
/// </summary>
public static class SourceVisibilityTransitions
{
    /// <summary>SQL condition (aliases a = Applications, v = Variants, ver = Versions) that none of the three rows is a
    /// placeholder.</summary>
    public const string NoPlaceholderSql = "a.UnlistedOnly = 0 AND v.UnlistedOnly = 0 AND ver.UnlistedOnly = 0";

    /// <summary>
    /// Inside the caller's transaction, which already holds the Sources row FOR UPDATE. No-op (Changed false) when from == to.
    /// Always: sets Sources.Visibility (UpdatedAt, RowVersion + 1), deletes the source's SourceParseState row (the next fetch
    /// re-applies the document even when unchanged), bumps the catalog revision and dirty flag (CatalogWriter.BumpRevisionAsync).
    /// Unlisted -> Listed also: clears the feed token, deletes the source's SourceListingMetadata rows, sets the stated
    /// columns of its VersionSources rows to NULL and sets its 'Eligible' VersionSources rows to 'PendingReview' (ListingsHeld),
    /// and sets FirstSeenAt of its VersionSources and DownloadLinks rows to <paramref name="nowUtc"/>, clears LastCheckedAt of
    /// its DownloadLinks rows (due for a check now), deletes its SourceFetchHistory rows started before <paramref name="nowUtc"/>
    /// and resets its QualityScore and QualitySamples and sets its ListedSince to <paramref name="nowUtc"/>.
    /// Listed -> Unlisted also: when its RightsState is Permitted, sets its 'PendingReview' VersionSources rows to 'Eligible'.
    /// It does NOT queue jobs and does not run SourcePublicationSweep: the caller does both.
    /// </summary>
    public static async Task<VisibilityTransitionResult> ApplyAsync(MySqlConnection c, MySqlTransaction tx, long sourceId,
        SourceVisibility from, SourceVisibility to, DateTime nowUtc, CancellationToken ct)
    {
        if (from == to) return new VisibilityTransitionResult(false, 0, false);
        var (held, tokensCleared) = await ApplyAsync(c, tx, [sourceId], to, nowUtc, ct);
        return new VisibilityTransitionResult(true, held, tokensCleared > 0);
    }

    /// <summary>The same change for several sources in one set of statements. Every id must be a source whose visibility is
    /// not <paramref name="to"/> yet and whose Sources row the transaction holds FOR UPDATE. Returns the listings held and
    /// the number of private feed tokens cleared.</summary>
    public static async Task<(int ListingsHeld, int TokensCleared)> ApplyAsync(MySqlConnection c, MySqlTransaction tx, IReadOnlyCollection<long> sourceIds,
        SourceVisibility to, DateTime nowUtc, CancellationToken ct)
    {
        if (sourceIds.Count == 0) return (0, 0);

        await c.ExecuteAsync(new CommandDefinition(
            "UPDATE Sources SET Visibility = @visibility, UpdatedAt = @nowUtc, RowVersion = RowVersion + 1 WHERE Id IN @sourceIds",
            new { visibility = to.ToString(), nowUtc, sourceIds }, tx, cancellationToken: ct));
        await c.ExecuteAsync(new CommandDefinition(
            "DELETE FROM SourceParseState WHERE SourceId IN @sourceIds", new { sourceIds }, tx, cancellationToken: ct));

        var held = 0;
        var tokensCleared = 0;
        if (to == SourceVisibility.Listed)
        {
            tokensCleared = await SourceRepository.ClearFeedTokensAsync(c, tx, sourceIds, nowUtc, ct);
            await c.ExecuteAsync(new CommandDefinition(
                "DELETE FROM SourceListingMetadata WHERE SourceId IN @sourceIds", new { sourceIds }, tx, cancellationToken: ct));
            await c.ExecuteAsync(new CommandDefinition("""
                UPDATE VersionSources SET StatedReleaseDate = NULL, StatedMinOS = NULL, StatedChangelog = NULL
                WHERE SourceId IN @sourceIds AND (StatedReleaseDate IS NOT NULL OR StatedMinOS IS NOT NULL OR StatedChangelog IS NOT NULL)
                """, new { sourceIds }, tx, cancellationToken: ct));
            held = await c.ExecuteAsync(new CommandDefinition(
                "UPDATE VersionSources SET Eligibility = 'PendingReview' WHERE SourceId IN @sourceIds AND Eligibility = 'Eligible'",
                new { sourceIds }, tx, cancellationToken: ct));
            // When it first listed something while unlisted is not public: from now on it is the time it became Listed.
            await c.ExecuteAsync(new CommandDefinition(
                "UPDATE VersionSources SET FirstSeenAt = @nowUtc WHERE SourceId IN @sourceIds AND FirstSeenAt < @nowUtc",
                new { sourceIds, nowUtc }, tx, cancellationToken: ct));
            await c.ExecuteAsync(new CommandDefinition(
                "UPDATE DownloadLinks SET FirstSeenAt = @nowUtc WHERE SourceId IN @sourceIds AND FirstSeenAt < @nowUtc",
                new { sourceIds, nowUtc }, tx, cancellationToken: ct));
            // Nor when its links were checked, how it was fetched or how it scored meanwhile: the public link, health and
            // source answers show those. The link checker checks its links again; the quality job scores it from what follows.
            await c.ExecuteAsync(new CommandDefinition(
                "UPDATE DownloadLinks SET LastCheckedAt = NULL, NextCheckAt = @nowUtc WHERE SourceId IN @sourceIds AND LastCheckedAt IS NOT NULL",
                new { sourceIds, nowUtc }, tx, cancellationToken: ct));
            await c.ExecuteAsync(new CommandDefinition(
                "DELETE FROM SourceFetchHistory WHERE SourceId IN @sourceIds AND StartedAt < @nowUtc",
                new { sourceIds, nowUtc }, tx, cancellationToken: ct));
            // ListedSince: the public source answers show its creation as this time when it is earlier, and its last
            // success, fetch and change as unknown until one happens from now on.
            await c.ExecuteAsync(new CommandDefinition(
                "UPDATE Sources SET QualityScore = NULL, QualitySamples = 0, ListedSince = @nowUtc WHERE Id IN @sourceIds",
                new { sourceIds, nowUtc }, tx, cancellationToken: ct));
        }
        else
        {
            // Rows an Unlisted to Listed change held for an observation that has not applied yet: Eligible again, as that
            // observation would make them (the source is Unlisted from now on, so none of them is public).
            await c.ExecuteAsync(new CommandDefinition("""
                UPDATE VersionSources vs JOIN Sources s ON s.Id = vs.SourceId
                SET vs.Eligibility = 'Eligible'
                WHERE vs.SourceId IN @sourceIds AND vs.Eligibility = 'PendingReview' AND s.RightsState = @permitted
                """, new { sourceIds, permitted = nameof(RightsState.Permitted) }, tx, cancellationToken: ct));
        }

        await CatalogWriter.BumpRevisionAsync(c, tx, nowUtc, ct);
        return (held, tokensCleared);
    }
}
