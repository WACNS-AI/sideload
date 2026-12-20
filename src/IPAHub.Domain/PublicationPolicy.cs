namespace IPAHub.Domain;

/// <summary>What may appear in a published catalog (spec §10, §11). One place, so every exporter and the API agree.</summary>
public static class PublicationPolicy
{
    /// <summary>The rights rule every export is held to, public or private: the source is approved, trusted enough and its
    /// rights are known. It says nothing about where the source may be shown (<see cref="SourceVisibility"/>).</summary>
    public static bool SourceMeetsRightsRule(SourceStatus status, TrustState trust, RightsState rights) =>
        SourceLifecycle.MayPublish(status)
        && trust is TrustState.Unreviewed or TrustState.PublisherVerified or TrustState.CommunityReviewed
        && rights == RightsState.Permitted;

    /// <summary>A source contributes to public output only when it meets the rights rule and is Listed. Fail closed: an
    /// Unlisted source (also the reading of a missing or unknown visibility) is never publicly publishable, so every
    /// reader that asks this question hides it.</summary>
    public static bool SourceIsPublishable(SourceStatus status, TrustState trust, RightsState rights, SourceVisibility visibility) =>
        SourceMeetsRightsRule(status, trust, rights) && visibility == SourceVisibility.Listed;

    /// <summary>A source's own listings may be exported through its secret feed URL only when it is Unlisted and meets the
    /// same rights rule a Listed source must meet to be public. Never true together with <see cref="SourceIsPublishable"/>.</summary>
    public static bool SourceMayServePrivateFeed(SourceStatus status, TrustState trust, RightsState rights, SourceVisibility visibility) =>
        SourceMeetsRightsRule(status, trust, rights) && visibility == SourceVisibility.Unlisted;

    public static bool ListingIsPublishable(Eligibility eligibility, RightsState linkRights, LinkState link) =>
        eligibility == Eligibility.Eligible
        && linkRights is RightsState.Permitted or RightsState.Unknown // per-link rights inherit the source's when unknown
        && link is not (LinkState.Blocked or LinkState.Expired);

    /// <summary>The "verified" edition: publisher-verified trust and verified provenance. Not a safety guarantee.</summary>
    public static bool IsVerified(TrustState trust, ProvenanceState provenance) =>
        trust == TrustState.PublisherVerified && provenance == ProvenanceState.Verified;
}
