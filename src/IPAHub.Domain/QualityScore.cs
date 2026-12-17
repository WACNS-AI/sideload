namespace IPAHub.Domain;

public enum QualityBand
{
    Unknown,
    Unreliable,
    Poor,
    Moderate,
    Good,
    Excellent,
}

/// <summary>Each component is 0–100 or null when there are no observations (spec §10: show unknowns, don't invent).</summary>
public sealed record QualityInputs(
    double? Availability,
    double? Freshness,
    double? MetadataValidity,
    double? LinkAvailability,
    double? ProvenanceCompleteness,
    int SampleCount);

public sealed record QualityResult(double? Score, QualityBand Band, int SampleCount, int UnknownComponents);

/// <summary>Operational score (spec §10). Proposed weights; unknown components are left out and the remaining weights
/// re-normalized. Fewer than <see cref="MinimumSamples"/> fetch samples, or more than two unknown components, gives
/// Unknown rather than misleading precision.</summary>
public static class QualityScore
{
    public const int MinimumSamples = 5;
    public const double WAvailability = 0.25, WFreshness = 0.25, WMetadata = 0.20, WLinks = 0.20, WProvenance = 0.10;

    public static QualityResult Compute(QualityInputs i)
    {
        (double? v, double w)[] parts =
        [
            (i.Availability, WAvailability), (i.Freshness, WFreshness), (i.MetadataValidity, WMetadata),
            (i.LinkAvailability, WLinks), (i.ProvenanceCompleteness, WProvenance),
        ];
        var unknown = parts.Count(p => p.v is null);
        if (i.SampleCount < MinimumSamples || unknown > 2) return new QualityResult(null, QualityBand.Unknown, i.SampleCount, unknown);

        double sum = 0, weight = 0;
        foreach (var (v, w) in parts)
        {
            if (v is null) continue;
            sum += Math.Clamp(v.Value, 0, 100) * w;
            weight += w;
        }

        var score = Math.Round(sum / weight, 1);
        return new QualityResult(score, BandOf(score), i.SampleCount, unknown);
    }

    public static QualityBand BandOf(double? score) => score switch
    {
        null => QualityBand.Unknown,
        >= 90 => QualityBand.Excellent,
        >= 80 => QualityBand.Good,
        >= 60 => QualityBand.Moderate,
        >= 40 => QualityBand.Poor,
        _ => QualityBand.Unreliable,
    };

    /// <summary>Freshness from age of last successful content observation: 100 within 1 day, linear to 0 at 30 days.</summary>
    public static double? Freshness(TimeSpan? sinceLastSuccess)
    {
        if (sinceLastSuccess is not { } age) return null;
        if (age <= TimeSpan.FromDays(1)) return 100;
        if (age >= TimeSpan.FromDays(30)) return 0;
        return Math.Round(100 * (1 - (age.TotalDays - 1) / 29), 1);
    }
}
