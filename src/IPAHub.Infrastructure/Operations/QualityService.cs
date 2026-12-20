using Dapper;
using IPAHub.Application.Ports;
using IPAHub.Domain;
using IPAHub.Infrastructure.Persistence;
using Microsoft.Extensions.Logging;

namespace IPAHub.Infrastructure.Operations;

public sealed record QualityRunResult(int Sources, int Scored, int Unknown, bool CatalogMarkedDirty);

/// <summary>
/// Hourly operational quality score per approved source (spec §10), from the last 7 days of observations:
/// availability (successful fetch share), freshness (age of the last success), metadata validity (content fetches not
/// rejected), link availability (checked links that are available) and provenance completeness (current listings with
/// developer, icon, release date and size). Unknown components stay unknown; too few samples gives no score at all.
/// </summary>
public sealed class QualityService(Db db, ICatalogState catalog, TimeProvider clock, ILogger<QualityService> log)
{
    public async Task<QualityRunResult> RunAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var since = (now - QualityInputsCalculator.Window).UtcDateTime;
        await using var c = await db.OpenAsync(ct);

        // Visibility is the last column: Dapper fills a value tuple by position.
        var sources = (await c.QueryAsync<(long Id, DateTime? LastSuccessAt, decimal? QualityScore, string Status, string TrustState, string RightsState,
            string? Visibility)>(new CommandDefinition(
            "SELECT Id, LastSuccessAt, QualityScore, Status, TrustState, RightsState, Visibility FROM Sources WHERE Status IN ('Active','Degraded','Offline') ORDER BY Id",
            cancellationToken: ct))).ToList();
        if (sources.Count == 0) return new QualityRunResult(0, 0, 0, false);

        var fetches = (await c.QueryAsync<(long SourceId, int Total, int Successful, int ContentOk, int Rejected)>(new CommandDefinition($"""
            SELECT h.SourceId, COUNT(*),
                   CAST(SUM(h.Result IN ('Changed','NotModified','Unchanged')) AS SIGNED),
                   CAST(SUM(h.Result IN ('Changed','Unchanged')) AS SIGNED),
                   CAST(SUM(h.Result = 'Rejected') AS SIGNED)
            FROM SourceFetchHistory h JOIN Sources s ON s.Id = h.SourceId
            WHERE h.StartedAt >= @since AND h.StartedAt <= @now AND {IPAHub.Infrastructure.ReadModels.SourceQueries.ListedSinceCutoff}
            GROUP BY h.SourceId
            """, new { since, now = now.UtcDateTime }, cancellationToken: ct)))
            .ToDictionary(r => r.SourceId, r => new FetchStats(r.Total, r.Successful, r.ContentOk, r.Rejected));

        var links = (await c.QueryAsync<(long SourceId, int Available, int Unavailable, int Expired)>(new CommandDefinition("""
            SELECT SourceId,
                   CAST(SUM(State = 'Available') AS SIGNED), CAST(SUM(State = 'Unavailable') AS SIGNED), CAST(SUM(State = 'Expired') AS SIGNED)
            FROM DownloadLinks WHERE LastCheckedAt IS NOT NULL
            GROUP BY SourceId
            """, cancellationToken: ct)))
            .ToDictionary(r => r.SourceId, r => new LinkStats(r.Available, r.Unavailable, r.Expired));

        var provenance = (await c.QueryAsync<(long SourceId, int Listings, int Complete)>(new CommandDefinition("""
            SELECT vs.SourceId, COUNT(*),
                   CAST(SUM(a.DeveloperId IS NOT NULL AND a.IconUrl IS NOT NULL AND ver.ReleaseDate IS NOT NULL
                       AND EXISTS (SELECT 1 FROM DownloadLinks l WHERE l.VersionId = vs.VersionId AND l.SourceId = vs.SourceId AND l.SizeBytes IS NOT NULL)) AS SIGNED)
            FROM VersionSources vs
            JOIN Versions ver ON ver.Id = vs.VersionId
            JOIN Variants v ON v.Id = ver.VariantId
            JOIN Applications a ON a.Id = v.ApplicationId
            WHERE vs.AbsentSince IS NULL
            GROUP BY vs.SourceId
            """, commandTimeout: 600, cancellationToken: ct)))
            .ToDictionary(r => r.SourceId, r => new ProvenanceStats(r.Listings, r.Complete));

        int scored = 0, unknown = 0, bandChanges = 0;
        foreach (var s in sources)
        {
            var inputs = QualityInputsCalculator.From(
                fetches.GetValueOrDefault(s.Id) ?? new FetchStats(0, 0, 0, 0),
                links.GetValueOrDefault(s.Id) ?? new LinkStats(0, 0, 0),
                provenance.GetValueOrDefault(s.Id) ?? new ProvenanceStats(0, 0),
                SourceRepository.Utc(s.LastSuccessAt), now);
            var result = QualityScore.Compute(inputs);
            if (result.Score is null) unknown++;
            else scored++;

            var before = s.QualityScore is { } q ? (double?)q : null;
            // An Unlisted source is scored like any other (the admin pages show it), but its score is in no public output:
            // a band change of it never marks the catalog dirty.
            var publishable = PublicationPolicy.SourceIsPublishable(EnumText.Parse<SourceStatus>(s.Status), EnumText.Parse<TrustState>(s.TrustState),
                EnumText.Parse<RightsState>(s.RightsState), SourceVisibilityText.Parse(s.Visibility));
            if (publishable && QualityInputsCalculator.BandChanged(before, result.Score)) bandChanges++;
            await c.ExecuteAsync(new CommandDefinition(
                "UPDATE Sources SET QualityScore = @score, QualitySamples = @samples WHERE Id = @id",
                new { id = s.Id, score = result.Score is { } sc ? (decimal?)Math.Round((decimal)sc, 1) : null, samples = result.SampleCount },
                cancellationToken: ct));
        }

        // Exports carry the score (custom repo minScore filter, sources.json); republish only when a band moved.
        var dirty = false;
        if (bandChanges > 0)
        {
            await catalog.MarkDirtyAsync(now, ct);
            dirty = true;
        }

        log.LogInformation("Quality: {Scored} sources scored, {Unknown} unknown, {BandChanges} band changes", scored, unknown, bandChanges);
        return new QualityRunResult(sources.Count, scored, unknown, dirty);
    }
}
