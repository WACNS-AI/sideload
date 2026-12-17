using IPAHub.Domain;

namespace IPAHub.Infrastructure.Operations;

/// <summary>Fetch outcomes of one source in the scoring window.</summary>
public sealed record FetchStats(int Total, int Successful, int ContentOk, int ContentRejected);

/// <summary>Checked download links of one source by state (unchecked links are not counted).</summary>
public sealed record LinkStats(int Available, int Unavailable, int Expired);

/// <summary>Current listings of one source and how many carry developer, icon, release date and size.</summary>
public sealed record ProvenanceStats(int Listings, int Complete);

/// <summary>
/// Turns observations into <see cref="QualityInputs"/> (spec §10). A component with no observations is null (unknown),
/// never 0 or 100. Pure.
/// </summary>
public static class QualityInputsCalculator
{
    public static readonly TimeSpan Window = TimeSpan.FromDays(7);

    public static QualityInputs From(FetchStats fetches, LinkStats links, ProvenanceStats provenance, DateTimeOffset? lastSuccessAt, DateTimeOffset now) =>
        new(
            Availability: Share(fetches.Successful, fetches.Total),
            Freshness: QualityScore.Freshness(lastSuccessAt is { } ls ? now - ls : null),
            MetadataValidity: Share(fetches.ContentOk, fetches.ContentOk + fetches.ContentRejected),
            LinkAvailability: Share(links.Available, links.Available + links.Unavailable + links.Expired),
            ProvenanceCompleteness: Share(provenance.Complete, provenance.Listings),
            SampleCount: fetches.Total);

    public static double? Share(int part, int total) => total <= 0 ? null : Math.Round(100.0 * Math.Clamp(part, 0, total) / total, 1);

    /// <summary>Whether a new score is worth republishing for: the band changed (including known ⇄ unknown). Small drift
    /// inside a band is picked up by the next publication anyway.</summary>
    public static bool BandChanged(double? before, double? after) => QualityScore.BandOf(before) != QualityScore.BandOf(after);
}
