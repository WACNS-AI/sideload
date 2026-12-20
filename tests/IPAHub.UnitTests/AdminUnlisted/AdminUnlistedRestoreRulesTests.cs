using IPAHub.Contracts.Admin;
using IPAHub.Domain;
using IPAHub.Infrastructure.Admin;

namespace IPAHub.UnitTests.AdminUnlisted;

/// <summary>A restore never publishes a listing of a Listed source that still points at a placeholder (between an Unlisted
/// to Listed change and the source's next observation).</summary>
public sealed class AdminUnlistedRestoreRulesTests
{
    [Theory]
    [InlineData(SourceVisibility.Listed, true, true)]
    [InlineData(SourceVisibility.Listed, false, false)]
    [InlineData(SourceVisibility.Unlisted, true, false)]
    [InlineData(SourceVisibility.Unlisted, false, false)]
    public void Only_a_listed_source_on_a_placeholder_awaits_its_observation(SourceVisibility visibility, bool onPlaceholder, bool expected) =>
        Assert.Equal(expected, ModerationRestore.AwaitsObservation(visibility, onPlaceholder));

    [Fact]
    public void A_restored_listing_that_awaits_its_observation_goes_back_to_review_not_to_publication()
    {
        Assert.Equal(Eligibility.PendingReview, ModerationRestore.Resolve([], RightsState.Permitted, awaitsObservation: true));
        Assert.Equal(Eligibility.Eligible, ModerationRestore.Resolve([], RightsState.Permitted, awaitsObservation: false));
        Assert.Equal(Eligibility.PendingReview, ModerationRestore.Resolve([], RightsState.Unknown, awaitsObservation: false));
    }

    [Fact]
    public void Standing_actions_still_win_over_a_listing_that_awaits_its_observation()
    {
        var at = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        Assert.Equal(Eligibility.TakenDown,
            ModerationRestore.Resolve([(at, 1, ModerationActions.Takedown)], RightsState.Permitted, awaitsObservation: true));
        Assert.Equal(Eligibility.Excluded,
            ModerationRestore.Resolve([(at, 1, ModerationActions.Exclude)], RightsState.Permitted, awaitsObservation: true));
    }
}
