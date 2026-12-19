using IPAHub.Contracts.Admin;
using IPAHub.Domain;
using IPAHub.Infrastructure.Admin;

namespace IPAHub.UnitTests.Admin;

/// <summary>ApproveCandidateRequest.Trust accepts only <see cref="ApprovalTrustStates.All"/>; empty means Unreviewed.</summary>
public sealed class ApprovalTrustTests
{
    [Theory]
    [InlineData(null, TrustState.Unreviewed)]
    [InlineData("", TrustState.Unreviewed)]
    [InlineData("  ", TrustState.Unreviewed)]
    [InlineData("Unreviewed", TrustState.Unreviewed)]
    [InlineData("PublisherVerified", TrustState.PublisherVerified)]
    [InlineData("communityreviewed", TrustState.CommunityReviewed)]
    public void Approval_trust_states_are_accepted(string? value, TrustState expected)
    {
        Assert.Null(AdminSourceService.CheckApprovalTrust(value, out var trust));
        Assert.Equal(expected, trust);
    }

    [Theory]
    [InlineData("Quarantined")]
    [InlineData("Blocked")]
    [InlineData("blocked")]
    public void Quarantined_and_blocked_are_refused_with_the_reject_instead_message(string value) =>
        Assert.Equal("A quarantined or blocked source cannot be approved; reject the candidate instead.",
            AdminSourceService.CheckApprovalTrust(value, out _));

    [Theory]
    [InlineData("Trusted")]
    [InlineData("1")]
    public void Unknown_trust_is_refused(string value) =>
        Assert.Equal("Unknown trust state.", AdminSourceService.CheckApprovalTrust(value, out _));

    [Fact]
    public void Every_trust_state_is_accepted_exactly_when_it_is_an_approval_trust_state()
    {
        foreach (var t in Enum.GetValues<TrustState>())
            Assert.Equal(ApprovalTrustStates.All.Contains(t.ToString()), AdminSourceService.CheckApprovalTrust(t.ToString(), out _) is null);
    }
}
