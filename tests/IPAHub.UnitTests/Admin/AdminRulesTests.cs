using IPAHub.Application.Ports;
using IPAHub.Contracts.Admin;
using IPAHub.Domain;
using IPAHub.Infrastructure.Admin;

namespace IPAHub.UnitTests.Admin;

public sealed class AdminValidationTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("ab")]
    [InlineData("  ab  ")]
    public void Reason_shorter_than_three_characters_is_rejected(string? reason) => Assert.NotNull(AdminValidation.CheckReason(reason));

    [Fact]
    public void Reason_bounds_are_inclusive()
    {
        Assert.Null(AdminValidation.CheckReason("abc"));
        Assert.Null(AdminValidation.CheckReason(new string('x', 1000)));
        Assert.NotNull(AdminValidation.CheckReason(new string('x', 1001)));
    }

    [Theory]
    [InlineData("active", SourceStatus.Active)]
    [InlineData("Quarantined", SourceStatus.Quarantined)]
    [InlineData(" PENDINGAPPROVAL ", SourceStatus.PendingApproval)]
    public void Enum_names_parse_case_insensitively(string value, SourceStatus expected)
    {
        Assert.True(AdminValidation.TryParseName<SourceStatus>(value, out var s));
        Assert.Equal(expected, s);
    }

    [Theory]
    [InlineData("3")]
    [InlineData("Active,Disabled")]
    [InlineData("Nope")]
    [InlineData("")]
    [InlineData(null)]
    public void Numbers_lists_and_unknown_names_are_rejected(string? value) => Assert.False(AdminValidation.TryParseName<SourceStatus>(value, out _));

    [Fact]
    public void Empty_filter_means_no_filter_but_bad_filter_fails()
    {
        Assert.True(AdminValidation.TryParseFilter<JobState>(null, out var none));
        Assert.Null(none);
        Assert.True(AdminValidation.TryParseFilter<JobState>("dead", out var dead));
        Assert.Equal(JobState.Dead, dead);
        Assert.False(AdminValidation.TryParseFilter<JobState>("zombie", out _));
    }

    [Theory]
    [InlineData("publication.pause", true)]
    [InlineData("a", true)]
    [InlineData("ns:key-1_x", true)]
    [InlineData("", false)]
    [InlineData(".leading", false)]
    [InlineData("has space", false)]
    [InlineData("semi;colon", false)]
    public void Setting_keys_are_restricted(string key, bool valid) => Assert.Equal(valid, AdminValidation.IsValidSettingKey(key));

    [Theory]
    [InlineData("telegram.botToken", true)]
    [InlineData("smtp.password", true)]
    [InlineData("discord.webhookUrl", true)]
    [InlineData("signing.key", true)]
    [InlineData("publication.coalesceSeconds", false)]
    public void Secret_looking_setting_keys_are_hidden(string key, bool sensitive) => Assert.Equal(sensitive, AdminValidation.IsSensitiveSettingKey(key));

    [Fact]
    public void Like_terms_escape_wildcards() => Assert.Equal("%50\\%\\_off\\\\%", AdminValidation.LikeContains("50%_off\\"));
}

public sealed class AdminCursorTests
{
    [Fact]
    public void Cursor_round_trips_and_is_opaque()
    {
        var c = AdminCursor.Encode(12345);
        Assert.DoesNotContain("12345", c, StringComparison.Ordinal);
        Assert.True(AdminCursor.TryDecode(c, out var id));
        Assert.Equal(12345, id);
    }

    [Theory]
    [InlineData("not base64 !!")]
    [InlineData("MTIz")] // "123" without the version prefix
    [InlineData("YTE6LTU")] // "a1:-5"
    [InlineData("YTE6MA")] // "a1:0"
    public void Bad_cursors_are_rejected(string cursor) => Assert.False(AdminCursor.TryDecode(cursor, out _));

    [Theory]
    [InlineData(0)]
    [InlineData(201)]
    [InlineData(-1)]
    public void Limit_outside_1_to_200_is_an_error(int limit) => Assert.NotNull(AdminCursor.TryCreate(null, limit, out _));

    [Fact]
    public void Defaults_to_50_and_slices_one_extra_row_into_a_cursor()
    {
        Assert.Null(AdminCursor.TryCreate(null, null, out var page));
        Assert.Equal(50, page.Limit);
        Assert.Null(page.BeforeId);

        Assert.Null(AdminCursor.TryCreate(null, 2, out var two));
        var (items, next) = AdminCursor.Slice(new long[] { 9, 8, 7 }, two, x => x);
        Assert.Equal(new long[] { 9, 8 }, items);
        Assert.NotNull(next);
        Assert.Null(AdminCursor.TryCreate(next, 2, out var after));
        Assert.Equal(8, after.BeforeId);

        var (last, end) = AdminCursor.Slice(new long[] { 7 }, after, x => x);
        Assert.Single(last);
        Assert.Null(end);
    }
}

public sealed class AdminModerationRuleTests
{
    [Fact]
    public void Takedown_overrides_exclusion_and_include_never_lifts_a_takedown()
    {
        var (takeFrom, takeTo) = AdminCatalogService.EligibilityChange(ModerationActions.Takedown);
        Assert.Equal(Eligibility.TakenDown, takeTo);
        Assert.Contains(Eligibility.Excluded, takeFrom);

        var (exFrom, _) = AdminCatalogService.EligibilityChange(ModerationActions.Exclude);
        Assert.DoesNotContain(Eligibility.TakenDown, exFrom);

        var (inFrom, inTo) = AdminCatalogService.EligibilityChange(ModerationActions.Include);
        Assert.Equal(Eligibility.Eligible, inTo);
        Assert.DoesNotContain(Eligibility.TakenDown, inFrom);

        var (restoreFrom, restoreTo) = AdminCatalogService.EligibilityChange(ModerationActions.Restore);
        Assert.Equal([Eligibility.TakenDown], restoreFrom);
        Assert.Equal(Eligibility.Eligible, restoreTo);
    }

    [Fact]
    public void Unknown_moderation_action_throws() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => AdminCatalogService.EligibilityChange("purge"));

    private static SourceRecord Source(SourceStatus status, TrustState trust, RightsState rights) => new()
    {
        Name = "s",
        CanonicalUrl = "https://example.com/s.json",
        Status = status,
        TrustState = trust,
        RightsState = rights,
    };

    [Fact]
    public void Publication_is_affected_by_eligibility_flips_quarantine_and_rights_changes()
    {
        var live = Source(SourceStatus.Active, TrustState.Unreviewed, RightsState.Permitted);
        Assert.True(AdminSourceService.AffectsPublication(live, live with { Status = SourceStatus.Disabled }));
        Assert.True(AdminSourceService.AffectsPublication(live, live with { RightsState = RightsState.Revoked }));
        Assert.True(AdminSourceService.AffectsPublication(live, live with { TrustState = TrustState.Quarantined }));

        var pending = Source(SourceStatus.PendingApproval, TrustState.Unreviewed, RightsState.Unknown);
        // Blocking a source that publishes nothing still marks dirty (cheap, and keeps exports provably clean).
        Assert.True(AdminSourceService.AffectsPublication(pending, pending with { TrustState = TrustState.Blocked }));
        Assert.False(AdminSourceService.AffectsPublication(pending, pending with { Name = "renamed", PollOverrideMinutes = 60 }));
        Assert.False(AdminSourceService.AffectsPublication(live, live with { TrustState = TrustState.CommunityReviewed }));
    }

    [Theory]
    [InlineData(CandidateState.Discovered, true)]
    [InlineData(CandidateState.Validating, true)]
    [InlineData(CandidateState.PendingReview, true)]
    [InlineData(CandidateState.Approved, false)]
    [InlineData(CandidateState.Rejected, false)]
    [InlineData(CandidateState.Duplicate, false)]
    public void Only_candidates_awaiting_review_can_be_decided(CandidateState state, bool reviewable) =>
        Assert.Equal(reviewable, AdminSourceService.IsReviewable(state));

    [Fact]
    public void Fetch_job_key_matches_the_scheduler() => Assert.Equal("fetch:42", AdminSourceService.FetchKey(42));
}
