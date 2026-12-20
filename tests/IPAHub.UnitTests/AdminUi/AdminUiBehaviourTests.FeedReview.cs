using IPAHub.Application.Publication.PrivateFeed;
using IPAHub.Contracts;
using IPAHub.UnitTests.Web;

namespace IPAHub.UnitTests.AdminUi;

/// <summary>
/// The private-feed panel and the edit confirmation of an unlisted source in the cases the final review found: a
/// Generate or Rotate whose dialog is closed while the request runs (the server still commits the new token), and the
/// confirmation of a status, trust or rights change on a source that publishes nothing but has a private address.
/// </summary>
public partial class AdminUiBehaviourTests
{
    private const string FeedStopsAtOnce =
        "Its private feed address answers 404 from the next request until the source is Active, Degraded or Offline, not quarantined or blocked, and its rights are Permitted again.";

    private const string PublicationStops =
        "Listings from this source stop being published at the next publication unless the source is Active, Degraded or Offline, not quarantined or blocked, and its rights are Permitted.";

    [NodeTheory]
    [InlineData("btn-feed-generate", false)]
    [InlineData("btn-feed-rotate", true)]
    public void Cancelling_the_dialog_while_the_request_runs_still_shows_the_new_address(string button, bool rotate)
    {
        var (token, created) = NewToken(rotated: rotate);
        var r = AdminUiScripts.Run("sources-feed-token-cancel", new
        {
            roles = new[] { "Owner" }, sources = TwoSources(rotate ? ExistingFeed : null), open = 7, created, button,
        });

        Assert.Equal(1, r["posted"]!.GetValue<int>());
        Assert.True(r["dialogGone"]!.GetValue<bool>());
        Assert.True(r["panelOpen"]!.GetValue<bool>());
        var shown = r["shown"]!;
        Assert.Contains("(token " + PrivateFeedToken.PrefixOf(token) + "…)", shown["state"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal(InstallerKeys.All.Count, shown["once"]!["rows"]!.AsArray().Count);
        Assert.True(r["tokenInDocument"]!.GetValue<bool>());
        Assert.Contains(AdminUiScripts.Strings(r["flashes"]), f => f.Contains(rotate ? "rotated" : "created", StringComparison.Ordinal));
        AssertNothingKept(r, token);
    }

    [NodeFact]
    public void Cancelling_and_closing_the_panel_before_the_answer_warns_and_keeps_no_token()
    {
        var (token, created) = NewToken();
        var r = AdminUiScripts.Run("sources-feed-token-cancel", new
        {
            roles = new[] { "Owner" }, sources = TwoSources(), open = 7, created, closePanel = true,
        });

        Assert.False(r["panelOpen"]!.GetValue<bool>());
        Assert.Null(r["shown"]!["once"]);
        Assert.False(r["tokenInDocument"]!.GetValue<bool>());
        // The state line already names the new token, so a reopened panel is not the only place that tells the truth.
        Assert.StartsWith("Address created ", r["shown"]!["state"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Contains("The private feed address of Hidden Repo was created after its panel closed, so it cannot be shown.",
            Assert.Single(AdminUiScripts.Strings(r["flashes"])), StringComparison.Ordinal);
        AssertNothingKept(r, token);
    }

    [NodeTheory]
    [InlineData(7, null, "trust", "Quarantined", true)]
    [InlineData(7, null, "status", "Disabled", true)]
    [InlineData(7, null, "rights", "Revoked", true)]
    [InlineData(8, null, "trust", "Quarantined", false)]
    [InlineData(8, "Unlisted", "trust", "Blocked", true)]
    [InlineData(7, "Listed", "rights", "Restricted", false)]
    public void A_risky_change_says_what_stops_for_the_visibility_after_the_edit(int id, string? choose, string key, string value, bool unlistedAfter)
    {
        var set = new Dictionary<string, string> { [key] = value };
        var r = AdminUiScripts.Run("sources-edit", new { roles = new[] { "Owner" }, sources = TwoSources(ExistingFeed), open = id, choose, set });

        var confirmation = r["confirmation"]!.GetValue<string>();
        if (unlistedAfter)
        {
            Assert.Contains(FeedStopsAtOnce, confirmation, StringComparison.Ordinal);
            Assert.DoesNotContain("stop being published", confirmation, StringComparison.Ordinal);
        }
        else
        {
            Assert.Contains(PublicationStops, confirmation, StringComparison.Ordinal);
            Assert.DoesNotContain("private feed address answers 404", confirmation, StringComparison.Ordinal);
        }

        Assert.Equal(value, Assert.Single(r["bodies"]!.AsArray())![key]!.GetValue<string>());
    }
}
