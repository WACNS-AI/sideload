namespace IPAHub.Domain;

/// <summary>What may appear in a published catalog (spec §10, §11). One place, so every exporter and the API agree.</summary>
public static class PublicationPolicy
{
    /// <summary>A source contributes to public output only when it is approved, trusted enough and rights are known.</summary>
    public static bool SourceIsPublishable(SourceStatus status, TrustState trust, RightsState rights) =>
        SourceLifecycle.MayPublish(status)
        && trust is TrustState.Unreviewed or TrustState.PublisherVerified or TrustState.CommunityReviewed
        && rights == RightsState.Permitted;

    public static bool ListingIsPublishable(Eligibility eligibility, RightsState linkRights, LinkState link) =>
        eligibility == Eligibility.Eligible
        && linkRights is RightsState.Permitted or RightsState.Unknown // per-link rights inherit the source's when unknown
        && link is not (LinkState.Blocked or LinkState.Expired);

    /// <summary>The "verified" edition: publisher-verified trust and verified provenance. Not a safety guarantee.</summary>
    public static bool IsVerified(TrustState trust, ProvenanceState provenance) =>
        trust == TrustState.PublisherVerified && provenance == ProvenanceState.Verified;
}
