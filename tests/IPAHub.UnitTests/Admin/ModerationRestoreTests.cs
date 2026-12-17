using IPAHub.Contracts.Admin;
using IPAHub.Domain;
using IPAHub.Infrastructure.Admin;
using IPAHub.Infrastructure.Persistence;

namespace IPAHub.UnitTests.Admin;

/// <summary>What a restore leaves behind (finding: a restore must not re-publish listings other actions still cover).</summary>
public sealed class ModerationRestoreTests
{
    private static readonly DateTime T0 = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);

    private static (DateTime At, long Id, string Action)[] History(params string[] actions) =>
        actions.Select((a, i) => (T0.AddMinutes(i), (long)(i + 1), a)).ToArray();

    [Fact]
    public void A_listing_no_action_covers_any_more_follows_the_source_rights()
    {
        Assert.Equal(Eligibility.Eligible, ModerationRestore.Resolve([], RightsState.Permitted));
        // A restore never approves a listing that was never approved.
        Assert.Equal(Eligibility.PendingReview, ModerationRestore.Resolve([], RightsState.Unknown));
        Assert.Equal(Eligibility.PendingReview, ModerationRestore.Resolve([], RightsState.Revoked));
    }

    [Fact]
    public void An_exclusion_taken_before_the_takedown_survives_the_restore()
    {
        // Observation excluded, then its source taken down (that takedown is reversed by the restore, so not listed).
        Assert.Equal(Eligibility.Excluded, ModerationRestore.Resolve(History(ModerationActions.Exclude), RightsState.Permitted));
    }

    [Fact]
    public void Another_scope_takedown_still_in_force_keeps_the_listing_down()
    {
        Assert.Equal(Eligibility.TakenDown, ModerationRestore.Resolve(History(ModerationActions.Takedown), RightsState.Permitted));
        // A restore recorded earlier for another scope never lifts it, wherever it falls in time.
        Assert.Equal(Eligibility.TakenDown,
            ModerationRestore.Resolve(History(ModerationActions.Takedown, ModerationActions.Restore), RightsState.Permitted));
        Assert.Equal(Eligibility.TakenDown,
            ModerationRestore.Resolve(History(ModerationActions.Restore, ModerationActions.Takedown), RightsState.Permitted));
    }

    [Fact]
    public void A_narrower_include_still_lifts_a_broader_exclusion()
    {
        // Source excluded, variant included: the listing was Eligible before the takedown, and is again after the restore.
        Assert.Equal(Eligibility.Eligible,
            ModerationRestore.Resolve(History(ModerationActions.Exclude, ModerationActions.Include), RightsState.Permitted));
        // Include never lifts a takedown.
        Assert.Equal(Eligibility.TakenDown,
            ModerationRestore.Resolve(History(ModerationActions.Takedown, ModerationActions.Include), RightsState.Permitted));
    }

    [Fact]
    public void Merge_chain_lists_the_application_and_every_merge_target_it_is_published_under()
    {
        var merges = new Dictionary<long, long> { [3] = 2, [2] = 1 };
        Assert.Equal([3L, 2L, 1L], ModerationRestore.MergeChain(3, merges));
        Assert.Equal([1L], ModerationRestore.MergeChain(1, merges));
        // A cycle stops instead of looping.
        Assert.Equal([5L, 6L], ModerationRestore.MergeChain(5, new Dictionary<long, long> { [5] = 6, [6] = 5 }));
        // Chains are followed at most ApplicationMerges.MaxDepth hops, as the reader does.
        var longChain = Enumerable.Range(1, 10).ToDictionary(i => (long)i, i => (long)i + 1);
        Assert.Equal(ApplicationMerges.MaxDepth + 1, ModerationRestore.MergeChain(1, longChain).Count);
    }

    [Fact]
    public void Application_scope_covers_the_merge_group()
    {
        var where = AdminCatalogService.ScopeWhere(ModerationTargetTypes.Application);
        Assert.Contains("v.ApplicationId = @id", where, StringComparison.Ordinal);
        Assert.Contains("MergedIntoId = @id", where, StringComparison.Ordinal);
        Assert.Equal("vs.SourceId = @id", AdminCatalogService.ScopeWhere(ModerationTargetTypes.Source));
    }
}

/// <summary>The audit row written inside a transaction has the same form as the audit log's own.</summary>
public sealed class AdminTransactionalTests
{
    [Fact]
    public void Audit_json_matches_the_audit_log_form_and_truncates_large_values()
    {
        Assert.Null(AdminTransactional.ToJson(null));
        Assert.Equal("""{"mergedIntoId":7}""", AdminTransactional.ToJson(new { MergedIntoId = 7 }));
        var big = AdminTransactional.ToJson(new { Text = new string('x', 20_000) })!;
        Assert.Contains("\"truncated\":true", big, StringComparison.Ordinal);
        Assert.True(big.Length < 100);
    }
}
