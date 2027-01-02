using System.Text.Json;
using IPAHub.Application.Ports;
using IPAHub.Contracts.Admin;
using IPAHub.Domain;
using IPAHub.Infrastructure.Admin;
using IPAHub.Infrastructure.Persistence;

namespace IPAHub.UnitTests.AdminUnlisted;

/// <summary>The pure rules of the admin side of unlisted sources: the visibility of a request, the choice of the statement
/// that promotes listings on a rights grant, and what the audit records of a token.</summary>
public sealed class AdminUnlistedRulesTests
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    private static SourceRecord Source(RightsState rights, SourceVisibility visibility) => new()
    {
        Id = 7,
        Name = "s",
        CanonicalUrl = "https://src.example.com/s.json",
        Status = SourceStatus.Active,
        TrustState = TrustState.Unreviewed,
        RightsState = rights,
        Visibility = visibility,
    };

    [Theory]
    [InlineData(null, SourceVisibility.Listed)]
    [InlineData("", SourceVisibility.Listed)]
    [InlineData("  ", SourceVisibility.Listed)]
    [InlineData("Listed", SourceVisibility.Listed)]
    [InlineData("unlisted", SourceVisibility.Unlisted)]
    [InlineData(" UNLISTED ", SourceVisibility.Unlisted)]
    public void A_create_or_approve_request_is_listed_unless_it_asks_for_unlisted(string? value, SourceVisibility expected)
    {
        Assert.True(AdminSourceService.TryParseRequestedVisibility(value, out var visibility));
        Assert.Equal(expected, visibility);
    }

    [Theory]
    [InlineData("Hidden")]
    [InlineData("0")]
    [InlineData("1")]
    [InlineData("Un-listed")]
    public void An_unknown_visibility_is_refused(string value) => Assert.False(AdminSourceService.TryParseRequestedVisibility(value, out _));

    [Fact]
    public void Visibility_names_match_the_contract()
    {
        Assert.Equal(SourceVisibilities.All, Enum.GetNames<SourceVisibility>().Order(StringComparer.Ordinal).ToList());
        Assert.Equal("Unknown visibility.", AdminSourceService.UnknownVisibility);
    }

    [Fact]
    public void No_promotion_runs_without_a_rights_grant()
    {
        foreach (var before in Enum.GetValues<RightsState>())
        foreach (var after in Enum.GetValues<RightsState>().Where(r => r != RightsState.Permitted || before == RightsState.Permitted))
        foreach (var vb in Enum.GetValues<SourceVisibility>())
        foreach (var va in Enum.GetValues<SourceVisibility>())
            Assert.Null(AdminSourceService.RightsGrantPromotionSql(Source(before, vb), Source(after, va)));
    }

    [Fact]
    public void A_grant_in_the_request_that_lists_an_unlisted_source_promotes_nothing()
    {
        Assert.Null(AdminSourceService.RightsGrantPromotionSql(Source(RightsState.Unknown, SourceVisibility.Unlisted),
            Source(RightsState.Permitted, SourceVisibility.Listed)));
    }

    [Fact]
    public void A_grant_to_a_listed_source_promotes_only_rows_without_placeholders()
    {
        var sql = AdminSourceService.RightsGrantPromotionSql(Source(RightsState.Unknown, SourceVisibility.Listed),
            Source(RightsState.Permitted, SourceVisibility.Listed));
        Assert.Equal(AdminSourceService.PromoteNonPlaceholderSql, sql);
        Assert.Contains(SourceVisibilityTransitions.NoPlaceholderSql, sql, StringComparison.Ordinal);
        Assert.Contains("JOIN Applications a ON a.Id = v.ApplicationId", sql, StringComparison.Ordinal);
        Assert.Contains("JOIN Variants v ON v.Id = ver.VariantId", sql, StringComparison.Ordinal);
        Assert.Contains("JOIN Versions ver ON ver.Id = vs.VersionId", sql, StringComparison.Ordinal);
        Assert.Contains("vs.SourceId IN @ids AND vs.Eligibility = 'PendingReview'", sql, StringComparison.Ordinal);
        // An unlisted source made listed earlier and granted its rights now: the same guarded statement.
        Assert.Equal(AdminSourceService.PromoteNonPlaceholderSql, AdminSourceService.RightsGrantPromotionSql(
            Source(RightsState.Revoked, SourceVisibility.Listed), Source(RightsState.Permitted, SourceVisibility.Listed)));
    }

    [Fact]
    public void A_grant_to_a_source_that_is_unlisted_after_the_update_promotes_every_pending_row()
    {
        Assert.Equal(AdminSourceService.PromoteAllSql, AdminSourceService.RightsGrantPromotionSql(
            Source(RightsState.Unknown, SourceVisibility.Unlisted), Source(RightsState.Permitted, SourceVisibility.Unlisted)));
        // Made unlisted and granted in one request.
        Assert.Equal(AdminSourceService.PromoteAllSql, AdminSourceService.RightsGrantPromotionSql(
            Source(RightsState.Unknown, SourceVisibility.Listed), Source(RightsState.Permitted, SourceVisibility.Unlisted)));
        Assert.Equal("UPDATE VersionSources SET Eligibility = 'Eligible' WHERE SourceId IN @ids AND Eligibility = 'PendingReview'",
            AdminSourceService.PromoteAllSql);
    }

    [Fact]
    public void The_after_view_of_a_listing_change_that_cleared_a_token_says_so_in_web_casing()
    {
        var view = new { Name = "n", Visibility = "Listed", FeedToken = (string?)null };
        var json = AdminSourceService.WithTokenRevoked(view).ToJsonString();
        using var doc = JsonDocument.Parse(json);
        Assert.True(doc.RootElement.GetProperty("tokenRevoked").GetBoolean());
        Assert.Equal("Listed", doc.RootElement.GetProperty("visibility").GetString());
        Assert.Equal("n", doc.RootElement.GetProperty("name").GetString());
        Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("feedToken").ValueKind);
    }

    [Fact]
    public void The_audit_view_of_a_token_holds_its_prefix_and_time_only()
    {
        var at = new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero);
        var json = JsonSerializer.Serialize(AdminFeedTokenService.TokenView("ihf_1a2b3c4d", at), WebJson);
        using var doc = JsonDocument.Parse(json);
        Assert.Equal(["prefix", "createdAt"], doc.RootElement.EnumerateObject().Select(p => p.Name).ToList());
        Assert.Equal("ihf_1a2b3c4d", doc.RootElement.GetProperty("prefix").GetString());
        Assert.Equal(at, doc.RootElement.GetProperty("createdAt").GetDateTimeOffset());
    }

    [Fact]
    public void The_creation_time_of_a_token_is_kept_to_the_microsecond_the_database_stores()
    {
        var t = new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero).AddTicks(1_234_567);
        var truncated = AdminFeedTokenService.TruncateToMicroseconds(t);
        Assert.Equal(t.AddTicks(-7), truncated);
        Assert.Equal(truncated, AdminFeedTokenService.TruncateToMicroseconds(truncated));
    }

    [Fact]
    public void Token_messages_match_the_contract()
    {
        Assert.Equal("Only an unlisted source can have a private feed.", AdminFeedTokenService.OnlyUnlisted);
        Assert.Equal("Source 42 has no private feed token.", AdminFeedTokenService.NoToken(42));
        Assert.Equal("Source 42 not found.", AdminFeedTokenService.NotFound(42));
        Assert.Equal(["source.feed_token.create", "source.feed_token.rotate", "source.feed_token.revoke"],
            [AdminFeedTokenService.CreateAction, AdminFeedTokenService.RotateAction, AdminFeedTokenService.RevokeAction]);
    }

    [Fact]
    public void A_visibility_change_affects_publication()
    {
        var listed = Source(RightsState.Unknown, SourceVisibility.Listed);
        Assert.True(AdminSourceService.AffectsPublication(listed, listed with { Visibility = SourceVisibility.Unlisted }));
        Assert.True(AdminSourceService.AffectsPublication(listed with { Visibility = SourceVisibility.Unlisted }, listed));
        Assert.False(AdminSourceService.AffectsPublication(listed, listed));
    }
}
