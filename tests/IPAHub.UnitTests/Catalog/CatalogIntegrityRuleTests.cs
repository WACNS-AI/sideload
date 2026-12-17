using IPAHub.Contracts.Admin;
using IPAHub.Infrastructure.Admin;
using IPAHub.Domain;
using IPAHub.Infrastructure.Persistence;
using IPAHub.Infrastructure.ReadModels;

namespace IPAHub.UnitTests.Catalog;

public class ModerationReplayTests
{
    private static readonly DateTime T0 = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);

    private static Eligibility? Replay(params string[] actions) =>
        ModerationReplay.Replay(actions.Select((a, i) => (T0.AddMinutes(i), (long)i + 1, a)));

    [Fact]
    public void No_actions_leave_the_normal_rules() => Assert.Null(Replay());

    [Theory]
    [InlineData(new[] { "exclude" }, Eligibility.Excluded)]
    [InlineData(new[] { "takedown" }, Eligibility.TakenDown)]
    [InlineData(new[] { "exclude", "takedown" }, Eligibility.TakenDown)]
    [InlineData(new[] { "takedown", "exclude" }, Eligibility.TakenDown)]
    [InlineData(new[] { "takedown", "include" }, Eligibility.TakenDown)]
    [InlineData(new[] { "exclude", "include", "exclude" }, Eligibility.Excluded)]
    [InlineData(new[] { "exclude", "takedown", "restore", "exclude" }, Eligibility.Excluded)]
    public void Actions_replay_like_the_admin_module(string[] actions, Eligibility expected) => Assert.Equal(expected, Replay(actions));

    [Theory]
    [InlineData("exclude,include")]
    [InlineData("takedown,restore")]
    [InlineData("exclude,takedown,restore")]
    [InlineData("include")]
    [InlineData("restore")]
    public void Lifted_decisions_leave_the_normal_rules(string actions) => Assert.Null(Replay(actions.Split(',')));

    [Fact]
    public void Order_is_by_time_then_id_not_by_input_order()
    {
        var later = (T0.AddHours(1), 1L, ModerationReplay.Include);
        var earlier = (T0, 2L, ModerationReplay.Exclude);
        Assert.Null(ModerationReplay.Replay([later, earlier]));
        // Same instant: the higher id was recorded later.
        Assert.Equal(Eligibility.Excluded, ModerationReplay.Replay([(T0, 5L, ModerationReplay.Exclude), (T0, 4L, ModerationReplay.Include)]));
    }

    [Theory]
    [InlineData(Eligibility.Eligible, Eligibility.Excluded, Eligibility.Excluded)]
    [InlineData(Eligibility.PendingReview, Eligibility.Excluded, Eligibility.Excluded)]
    [InlineData(Eligibility.Absent, Eligibility.TakenDown, Eligibility.TakenDown)]
    [InlineData(Eligibility.TakenDown, Eligibility.Excluded, Eligibility.TakenDown)]
    [InlineData(Eligibility.Excluded, Eligibility.TakenDown, Eligibility.TakenDown)]
    public void Merge_never_downgrades_a_takedown(Eligibility current, Eligibility imposed, Eligibility expected) =>
        Assert.Equal(expected, ModerationReplay.Merge(current, imposed));

    [Fact]
    public void Action_names_match_the_admin_module()
    {
        Assert.Equal(ModerationActions.All.OrderBy(a => a), ModerationReplay.Actions.OrderBy(a => a));
        Assert.Equal(ModerationActions.Exclude, ModerationReplay.Exclude);
        Assert.Equal(ModerationActions.Takedown, ModerationReplay.Takedown);
    }

    [Fact]
    public void Replay_agrees_with_the_admin_eligibility_changes()
    {
        // For every action, a row the admin module would move into Excluded/TakenDown is what the replay imposes.
        foreach (var action in ModerationActions.All)
        {
            var (from, to) = IPAHub.Infrastructure.Admin.AdminCatalogService.EligibilityChange(action);
            var replayed = Replay(action) ?? Eligibility.Eligible;
            if (from.Contains(Eligibility.Eligible)) Assert.Equal(to, replayed);
        }
    }
}

public class ApplicationMergesTests
{
    [Fact]
    public void Unmerged_application_is_listed_under_itself() => Assert.Equal(7, ApplicationMerges.Resolve(7, new Dictionary<long, long>()));

    [Fact]
    public void Merge_chain_is_followed_to_its_end()
    {
        Assert.Equal(2, ApplicationMerges.Resolve(1, new Dictionary<long, long> { [1] = 2 }));
        Assert.Equal(4, ApplicationMerges.Resolve(1, new Dictionary<long, long> { [1] = 2, [2] = 3, [3] = 4 }));
    }

    [Fact]
    public void Cycles_and_overlong_chains_resolve_to_nothing()
    {
        Assert.Null(ApplicationMerges.Resolve(1, new Dictionary<long, long> { [1] = 2, [2] = 1 }));
        Assert.Null(ApplicationMerges.Resolve(1, new Dictionary<long, long> { [1] = 1 }));
        var chain = Enumerable.Range(1, ApplicationMerges.MaxDepth + 1).ToDictionary(i => (long)i, i => (long)i + 1);
        Assert.Null(ApplicationMerges.Resolve(1, chain));
        Assert.Equal(ApplicationMerges.MaxDepth + 1, ApplicationMerges.Resolve(1, chain.Where(kv => kv.Key <= ApplicationMerges.MaxDepth)
            .ToDictionary(kv => kv.Key, kv => kv.Value)));
    }

    [Fact]
    public void Published_filter_follows_merges_as_deep_as_the_reader()
    {
        var sql = PublishedFilter.AppPublished("a");
        Assert.StartsWith("a.MergedIntoId IS NULL AND (EXISTS", sql, StringComparison.Ordinal);
        Assert.Contains("pa_var.ApplicationId = a.Id", sql, StringComparison.Ordinal);
        Assert.Contains("pa_m1.MergedIntoId = a.Id", sql, StringComparison.Ordinal);
        Assert.Contains($"pa_m{ApplicationMerges.MaxDepth}.Id", sql, StringComparison.Ordinal);
        Assert.DoesNotContain($"pa_m{ApplicationMerges.MaxDepth + 1}", sql, StringComparison.Ordinal);
        Assert.Equal(ApplicationMerges.MaxDepth + 1, CountOf(sql, "EXISTS (SELECT 1 FROM"));

        var extra = PublishedFilter.AppPublished("a", "pa_", "pa_ver.MinOS IS NOT NULL");
        // The extra condition applies to the listing at every depth.
        Assert.Equal(ApplicationMerges.MaxDepth + 1, CountOf(extra, "pa_ver.MinOS IS NOT NULL"));

        var listed = PublishedFilter.VariantListedUnder("v", "@id");
        Assert.StartsWith("(v.ApplicationId = @id OR v.ApplicationId IN (SELECT vu_m1.Id", listed, StringComparison.Ordinal);
        Assert.Contains($"vu_m{ApplicationMerges.MaxDepth}.MergedIntoId = vu_m{ApplicationMerges.MaxDepth - 1}.Id", listed, StringComparison.Ordinal);
    }

    private static int CountOf(string s, string part)
    {
        var n = 0;
        for (var i = s.IndexOf(part, StringComparison.Ordinal); i >= 0; i = s.IndexOf(part, i + part.Length, StringComparison.Ordinal)) n++;
        return n;
    }
}
