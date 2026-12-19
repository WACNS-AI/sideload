using IPAHub.Contracts.Admin;
using IPAHub.Domain;

namespace IPAHub.UnitTests.AdminUi;

/// <summary>
/// The trust states the Approve dialog offers (contract.js approvalTrustStates) are exactly the ones the server accepts
/// when a candidate is approved (ApprovalTrustStates.All).
/// </summary>
public partial class AdminContractParityTests
{
    [Fact]
    public void Ui_approval_trust_states_equal_the_contract_constant() =>
        Assert.Equal(ApprovalTrustStates.All.ToArray(), JsList("approvalTrustStates"));

    [Fact]
    public void Approval_trust_states_are_trust_state_names_without_quarantined_or_blocked()
    {
        Assert.All(ApprovalTrustStates.All, t => Assert.Contains(t, Enum.GetNames<TrustState>()));
        Assert.DoesNotContain(nameof(TrustState.Quarantined), ApprovalTrustStates.All);
        Assert.DoesNotContain(nameof(TrustState.Blocked), ApprovalTrustStates.All);
        Assert.Contains(nameof(TrustState.Unreviewed), ApprovalTrustStates.All);
    }
}
