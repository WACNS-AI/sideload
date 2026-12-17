using IPAHub.Infrastructure.ReadModels;

namespace IPAHub.UnitTests.ReadModels;

public class PublicAppProjectionTests
{
    private static readonly DateTime Now = new(2026, 12, 17, 12, 0, 0, DateTimeKind.Utc);
    private static readonly ReadModelOptions Options = new() { ProjectionMaxAgeSeconds = 600 };

    private static PublicAppProjection.StateRow State(long current, long projected, DateTime? refreshedAt) =>
        new() { CurrentRevision = current, CatalogRevision = projected, MaxApplicationId = 10, RefreshedAt = refreshedAt };

    [Fact]
    public void Current_and_recent_projection_needs_no_refresh() =>
        Assert.False(PublicAppProjection.NeedsRefresh(State(5, 5, Now.AddMinutes(-1)), Now, Options));

    [Fact]
    public void A_revision_change_needs_a_refresh() =>
        Assert.True(PublicAppProjection.NeedsRefresh(State(6, 5, Now.AddSeconds(-1)), Now, Options));

    [Fact]
    public void A_never_refreshed_projection_needs_a_refresh() =>
        Assert.True(PublicAppProjection.NeedsRefresh(State(-1, -1, null), Now, Options));

    [Fact]
    public void An_old_projection_is_refreshed_without_a_revision_change() =>
        // Absent listings pass their grace period without a revision bump.
        Assert.True(PublicAppProjection.NeedsRefresh(State(5, 5, Now.AddMinutes(-11)), Now, Options));

    [Fact]
    public void The_projection_is_computed_from_published_listings_only()
    {
        var sql = PublicAppProjection.ComputeSql;
        Assert.Contains(PublishedFilter.Listing(""), sql);
        Assert.Contains("MAX(ver.UpdateKey)", sql);
        Assert.Contains("a.MergedIntoId IS NULL", sql);
        Assert.DoesNotContain("a.UpdatedAt", sql);
    }

    [Fact]
    public void The_projection_counts_the_listings_of_merged_applications_for_their_target()
    {
        var sql = PublicAppProjection.ComputeSql;
        for (var depth = 1; depth <= IPAHub.Infrastructure.Persistence.ApplicationMerges.MaxDepth; depth++)
            Assert.Contains(PublishedFilter.MergedListingJoins("mg_", depth), sql);
        Assert.Contains("WHERE mg_m1.MergedIntoId > @lo AND mg_m1.MergedIntoId <= @hi", sql);
        Assert.Contains("GROUP BY u.ApplicationId", sql);
    }
}
