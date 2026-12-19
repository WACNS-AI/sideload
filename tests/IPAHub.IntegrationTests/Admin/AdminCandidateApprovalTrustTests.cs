using System.Net;
using IPAHub.IntegrationTests.Infrastructure;
using static IPAHub.IntegrationTests.Admin.AdminTestData;

namespace IPAHub.IntegrationTests.Admin;

/// <summary>A candidate can be approved only with a trust state from ApprovalTrustStates: Quarantined and Blocked are refused
/// (reject the candidate instead), and the candidate stays awaiting review.</summary>
public sealed class AdminCandidateApprovalTrustTests(MySqlFixture db) : IClassFixture<MySqlFixture>
{
    [MySqlFact]
    public async Task Quarantined_and_blocked_trust_are_refused_and_publisher_verified_is_accepted()
    {
        using var factory = new HostFactory(db);
        using var op = factory.ClientAs("op", "Operator");
        var cand = await CandidateAsync(db.Db, $"https://cand.example.com/{Guid.NewGuid():N}.json");

        foreach (var trust in new[] { "Quarantined", "Blocked" })
        {
            var refused = await op.PostJson($"/candidates/{cand}/approve", new { reason = "keep it out", rights = "Unknown", trust });
            await refused.AssertProblemAsync(HttpStatusCode.BadRequest);
            Assert.Contains("reject the candidate instead", await refused.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }
        Assert.Equal("PendingReview", await ScalarAsync<string>(db.Db, "SELECT State FROM DiscoveryCandidates WHERE Id = @cand", new { cand }));

        var source = await (await op.PostJson($"/candidates/{cand}/approve", new { reason = "publisher confirmed", rights = "Permitted", trust = "PublisherVerified" }))
            .JsonAsync(HttpStatusCode.OK);
        Assert.Equal("PublisherVerified", source.GetProperty("trust").GetString());
        Assert.Equal("Approved", await ScalarAsync<string>(db.Db, "SELECT State FROM DiscoveryCandidates WHERE Id = @cand", new { cand }));
    }
}
