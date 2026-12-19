namespace IPAHub.UnitTests.AdminUi;

/// <summary>
/// The Approve dialog on the Discovery queue offers only the trust states the server accepts for an approval; Quarantined
/// and Blocked are not offered (the server refuses them: reject the candidate instead).
/// </summary>
public partial class AdminUiBehaviourTests
{
    [Fact]
    public void Approve_dialog_offers_only_the_approval_trust_states()
    {
        var js = Script("js/pages/discovery.js");
        Assert.Contains(
            "{ name: 'trust', label: 'Trust', type: 'select', options: C.approvalTrustStates.filter(function (t) { return t !== 'Unreviewed'; }), placeholderOption: 'Leave unreviewed',",
            js, StringComparison.Ordinal);
        Assert.Contains("help: 'To keep a candidate out, reject it instead.'", js, StringComparison.Ordinal);
        Assert.DoesNotContain("C.trustStates", js, StringComparison.Ordinal);
    }
}
