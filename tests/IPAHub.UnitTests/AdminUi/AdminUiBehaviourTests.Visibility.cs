using System.Text.Json.Nodes;
using IPAHub.Application.Publication.PrivateFeed;
using IPAHub.Contracts;
using IPAHub.UnitTests.Web;

namespace IPAHub.UnitTests.AdminUi;

/// <summary>
/// The admin Sources and Discovery pages with unlisted sources (docs/design/unlisted-sources.md, section 9), run for real
/// under Node against a mocked admin API: the Visibility filter and badge, visibility in the Add, Edit and Approve
/// requests, and the private-feed panel whose one-time addresses live only in the open panel.
/// </summary>
public partial class AdminUiBehaviourTests
{
    private const string BaseUrl = "https://hub.test";

    private static object Source(long id, string name, string visibility, object? privateFeed = null, string status = "Active",
        string trust = "Unreviewed", string rights = "Permitted") => new
    {
        id, name, url = "https://" + name.ToLowerInvariant().Replace(' ', '-') + ".example.test/repo.json", format = "AltStore",
        status, trust, rights, activityTier = "Normal", consecutiveFailures = 0, entryCount = 3, createdAt = "2026-12-01T00:00:00Z",
        visibility, privateFeed,
    };

    private static object[] TwoSources(object? feedOfUnlisted = null) =>
        [Source(7, "Hidden Repo", "Unlisted", feedOfUnlisted), Source(8, "Public Repo", "Listed")];

    private static readonly object ExistingFeed = new { prefix = "ihf_0a1b2c3d", createdAt = "2026-12-10T08:00:00Z" };

    /// <summary>A token answer built by the real contract (PrivateFeedRoutes.Links), as the admin API returns it.</summary>
    private static (string Token, object Created) NewToken(bool rotated = false, string baseUrl = BaseUrl)
    {
        var t = PrivateFeedToken.Generate();
        var feeds = PrivateFeedRoutes.Links(baseUrl, t.Token).Select(l => new { installer = l.Installer, url = l.Url, addLink = l.AddLink }).ToArray();
        return (t.Token, new { sourceId = 7, token = t.Token, prefix = t.Prefix, createdAt = "2026-12-20T10:00:00Z", rotated, feeds });
    }

    private static void AssertNothingKept(JsonNode r, string token)
    {
        foreach (var w in r["storageWrites"]!.AsArray()) Assert.DoesNotContain(token, w!.ToJsonString(), StringComparison.OrdinalIgnoreCase);
        Assert.Empty(r["storageWrites"]!.AsArray());
        Assert.Empty(r["consoleCalls"]!.AsArray());
        Assert.Empty(r["historyCalls"]!.AsArray());
        Assert.All(AdminUiScripts.Strings(r["flashes"]), f => Assert.DoesNotContain(token, f, StringComparison.OrdinalIgnoreCase));
    }

    // ------------------------------------------------------------------ list: filter and badge

    [NodeFact]
    public void Visibility_filter_sends_visibility_and_clear_drops_it()
    {
        var r = AdminUiScripts.Run("sources-list", new { roles = new[] { "Owner" }, sources = TwoSources() });

        var filter = r["filter"]!;
        Assert.Equal("visibility", filter["name"]!.GetValue<string>());
        Assert.True(filter["inForm"]!.GetValue<bool>());
        Assert.True(filter["shown"]!.GetValue<bool>());
        Assert.True(filter["labelled"]!.GetValue<bool>());
        Assert.Equal(["", "Listed", "Unlisted"], filter["options"]!.AsArray().Select(o => o!["value"]!.GetValue<string>()));
        Assert.Equal("All", filter["options"]![0]!["text"]!.GetValue<string>());

        Assert.All(AdminUiScripts.Strings(r["initialUrls"]), u => Assert.DoesNotContain("visibility=", u, StringComparison.Ordinal));
        var filtered = Assert.Single(AdminUiScripts.Strings(r["filteredUrls"]));
        Assert.Contains("visibility=Unlisted", filtered, StringComparison.Ordinal);
        Assert.Equal(["Hidden Repo"], r["filteredRows"]!.AsArray().Select(x => x!["name"]!.GetValue<string>()));
        var cleared = Assert.Single(AdminUiScripts.Strings(r["clearedUrls"]));
        Assert.DoesNotContain("visibility=", cleared, StringComparison.Ordinal);
        Assert.Equal("", r["selectedAfterClear"]!.GetValue<string>());
    }

    [NodeFact]
    public void Unlisted_rows_carry_the_badge_and_listed_rows_do_not()
    {
        var r = AdminUiScripts.Run("sources-list", new { roles = new[] { "Auditor" }, sources = TwoSources() });
        var rows = r["initialRows"]!.AsArray();
        var hidden = rows.Single(x => x!["name"]!.GetValue<string>() == "Hidden Repo")!;
        var badge = Assert.Single(hidden["badges"]!.AsArray())!;
        Assert.Equal("Unlisted", badge["text"]!.GetValue<string>());
        Assert.Contains("ih-badge-unlisted", badge["className"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Empty(rows.Single(x => x!["name"]!.GetValue<string>() == "Public Repo")!["badges"]!.AsArray());
    }

    [NodeFact]
    public void An_older_page_without_the_filter_gets_one_from_the_script()
    {
        // Admin pages and scripts are cached for an hour without a release token: the new script with the old HTML.
        var r = AdminUiScripts.Run("sources-list", new { roles = new[] { "Owner" }, sources = TwoSources(), withoutVisibilityFilter = true });
        var filter = r["filter"]!;
        Assert.True(filter["inForm"]!.GetValue<bool>());
        Assert.True(filter["shown"]!.GetValue<bool>());
        Assert.True(filter["labelled"]!.GetValue<bool>());
        Assert.True(filter["beforeActions"]!.GetValue<bool>());
        Assert.Contains("visibility=Unlisted", Assert.Single(AdminUiScripts.Strings(r["filteredUrls"])), StringComparison.Ordinal);

        var (token, created) = NewToken();
        var feed = AdminUiScripts.Run("sources-feed-token", new
        {
            roles = new[] { "Owner" }, sources = TwoSources(), open = 7, created, withoutVisibilityFilter = true, leave = "close",
        });
        Assert.Equal(InstallerKeys.All.Count, feed["shown"]!["once"]!["rows"]!.AsArray().Count);
        Assert.True(feed["tokenShownBefore"]!.GetValue<bool>());
        Assert.False(feed["tokenInDocument"]!.GetValue<bool>());
        AssertNothingKept(feed, token);
    }

    // ------------------------------------------------------------------ add, approve, edit

    [NodeTheory]
    [InlineData(null, "Listed")]
    [InlineData("Unlisted", "Unlisted")]
    [InlineData("Listed", "Listed")]
    public void Add_source_sends_the_chosen_visibility(string? choose, string expected)
    {
        var r = AdminUiScripts.Run("sources-add", new { roles = new[] { "Operator" }, sources = TwoSources(), choose });
        Assert.Equal("Listed", r["defaultValue"]!.GetValue<string>());
        Assert.Equal(SourceVisibilitiesAll, AdminUiScripts.Strings(r["options"]));
        var body = Assert.Single(r["bodies"]!.AsArray())!;
        Assert.Equal(expected, body["visibility"]!.GetValue<string>());
        Assert.Equal("https://example.test/repo.json", body["url"]!.GetValue<string>());
        Assert.Equal("csrf-test", Assert.Single(AdminUiScripts.Strings(r["csrf"])));
    }

    [NodeTheory]
    [InlineData(null, "Listed")]
    [InlineData("Unlisted", "Unlisted")]
    public void Approve_sends_the_chosen_visibility(string? choose, string expected)
    {
        var candidate = new
        {
            id = 31, url = "https://candidate.example.test/repo.json", state = "PendingReview", detectedName = "Candidate", detectedFormat = "AltStore",
            evidence = "{}", firstSeenAt = "2026-12-01T00:00:00Z", lastSeenAt = "2026-12-02T00:00:00Z",
        };
        var r = AdminUiScripts.Run("discovery-approve", new { roles = new[] { "Operator" }, candidates = new[] { candidate }, choose });
        Assert.Equal("Listed", r["defaultValue"]!.GetValue<string>());
        Assert.Equal(SourceVisibilitiesAll, AdminUiScripts.Strings(r["options"]));
        var body = Assert.Single(r["bodies"]!.AsArray())!;
        Assert.Equal(expected, body["visibility"]!.GetValue<string>());
        Assert.Equal("Permitted", body["rights"]!.GetValue<string>());
    }

    [NodeTheory]
    [InlineData(8, "Unlisted", "Leaves the public site and feeds now; public files follow at the next publication, which is queued.")]
    [InlineData(7, "Listed", "Revokes the private feed address. Its apps appear publicly after the next successful fetch.")]
    public void An_edit_that_changes_the_visibility_confirms_what_happens_and_sends_it(int id, string choose, string consequence)
    {
        var r = AdminUiScripts.Run("sources-edit", new { roles = new[] { "Owner" }, sources = TwoSources(ExistingFeed), open = id, choose });
        Assert.Equal(choose == "Listed" ? "Unlisted" : "Listed", r["initial"]!.GetValue<string>());
        Assert.Equal(consequence, r["noteText"]!.GetValue<string>());
        Assert.Contains(consequence, r["confirmation"]!.GetValue<string>(), StringComparison.Ordinal);
        var body = Assert.Single(r["bodies"]!.AsArray())!.AsObject();
        Assert.Equal(choose, body["visibility"]!.GetValue<string>());
        // Only what changed is sent.
        Assert.All(new[] { "name", "status", "trust", "rights", "rightsEvidence", "format", "settingsJson" }, k => Assert.Null(body[k]));
        // After the save the panel shows the source as the server now has it.
        if (choose == "Unlisted") Assert.NotNull(r["feedPanel"]);
        else Assert.Null(r["feedPanel"]);
    }

    [NodeFact]
    public void An_edit_that_keeps_the_visibility_sends_nothing()
    {
        var r = AdminUiScripts.Run("sources-edit", new { roles = new[] { "Owner" }, sources = TwoSources(), open = 7, choose = "Unlisted" });
        Assert.Empty(r["bodies"]!.AsArray());
        Assert.Null(r["confirmation"]);
        Assert.Equal("", r["noteText"]!.GetValue<string>());
    }

    // ------------------------------------------------------------------ private feed panel

    [NodeFact]
    public void A_listed_source_has_no_private_feed_panel()
    {
        var r = AdminUiScripts.Run("sources-panel", new { roles = new[] { "Owner" }, sources = TwoSources(), open = 8 });
        Assert.Null(r["feedPanel"]);
        Assert.Contains("VisibilityListed", r["details"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [NodeTheory]
    [InlineData("Owner", false, new[] { "btn-feed-generate" })]
    [InlineData("Owner", true, new[] { "btn-feed-rotate", "btn-feed-revoke" })]
    [InlineData("Operator", true, new[] { "btn-feed-revoke" })]
    [InlineData("Operator", false, new string[0])]
    [InlineData("Moderator", true, new string[0])]
    [InlineData("Auditor", true, new string[0])]
    public void Feed_buttons_follow_the_roles(string role, bool hasToken, string[] buttons)
    {
        var r = AdminUiScripts.Run("sources-panel", new { roles = new[] { role }, sources = TwoSources(hasToken ? ExistingFeed : null), open = 7 });
        var panel = r["feedPanel"]!;
        Assert.Contains("ih-feed-panel", panel["className"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal(buttons, AdminUiScripts.Strings(panel["buttons"]));
        var state = panel["state"]!.GetValue<string>();
        if (hasToken)
        {
            Assert.StartsWith("Address created ", state, StringComparison.Ordinal);
            Assert.Contains("(token ihf_0a1b2c3d…). It cannot be shown again.", state, StringComparison.Ordinal);
        }
        else Assert.Equal("No private feed address yet.", state);
    }

    [NodeTheory]
    [InlineData("Active", "Unreviewed", "Permitted", null)]
    [InlineData("Offline", "PublisherVerified", "Permitted", null)]
    [InlineData("PendingApproval", "Unreviewed", "Permitted", "status Pending Approval")]
    [InlineData("Active", "Quarantined", "Permitted", "trust Quarantined")]
    [InlineData("Active", "Blocked", "Permitted", "trust Blocked")]
    [InlineData("Active", "Unreviewed", "Unknown", "rights Unknown")]
    [InlineData("Disabled", "Unreviewed", "Permitted", "status Disabled")]
    [InlineData("Retired", "Quarantined", "Revoked", "status Retired, trust Quarantined, rights Revoked")]
    public void The_panel_says_the_address_answers_404_and_names_what_fails(string status, string trust, string rights, string? failing)
    {
        var r = AdminUiScripts.Run("sources-panel", new
        {
            roles = new[] { "Owner" }, sources = new[] { Source(7, "Hidden Repo", "Unlisted", ExistingFeed, status, trust, rights) }, open = 7,
        });
        var text = r["feedPanel"]!["text"]!.GetValue<string>();
        const string rule = "The address answers 404 until the source is Active, Degraded or Offline, not quarantined or blocked, and its rights are Permitted.";
        if (failing is null)
        {
            Assert.DoesNotContain("answers 404", text, StringComparison.Ordinal);
            return;
        }

        // The whole rule, then only the part that fails: a quarantined source with rights Permitted is told about its trust.
        Assert.Contains(rule + " Not met now: " + failing + ".", text, StringComparison.Ordinal);
    }

    [NodeFact]
    public void Generate_posts_the_reason_and_shows_every_installer_address_once()
    {
        var (token, created) = NewToken();
        var r = AdminUiScripts.Run("sources-feed-token", new { roles = new[] { "Owner" }, sources = TwoSources(), open = 7, created, copy = true });

        Assert.Equal("/api/v1/admin/sources/7/feed-token", Assert.Single(AdminUiScripts.Strings(r["urls"])));
        Assert.Equal("creating the feed in a test", Assert.Single(r["bodies"]!.AsArray())!["reason"]!.GetValue<string>());
        Assert.Equal("csrf-test", Assert.Single(AdminUiScripts.Strings(r["csrf"])));
        Assert.Equal("Copied to the clipboard.", r["copyStatus"]!.GetValue<string>());

        var shown = r["shown"]!;
        Assert.Contains("(token " + PrivateFeedToken.PrefixOf(token) + "…)", shown["state"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal(["btn-feed-rotate", "btn-feed-revoke"], AdminUiScripts.Strings(shown["buttons"]).Take(2));
        var once = shown["once"]!;
        Assert.True(once["inPanel"]!.GetValue<bool>());
        Assert.Equal("ih-feed-once", once["className"]!.GetValue<string>());
        Assert.Equal("Copy these addresses now. They are shown only once.", once["heading"]!.GetValue<string>());
        Assert.Equal("private-feed-url-altstore", once["focused"]!.GetValue<string>());

        var rows = once["rows"]!.AsArray().Select(x => x!).ToArray();
        Assert.Equal(InstallerKeys.All, rows.Select(x => x["installer"]!.GetValue<string>()));
        foreach (var row in rows)
        {
            var installer = row["installer"]!.GetValue<string>();
            var url = PrivateFeedRoutes.Url(BaseUrl, token, installer);
            Assert.Equal(url, row["url"]!.GetValue<string>());
            Assert.True(row["readOnly"]!.GetValue<bool>());
            Assert.Equal(1, row["copy"]!.GetValue<int>());
            Assert.Equal(row["inputId"]!.GetValue<string>(), row["labelFor"]!.GetValue<string>());
            var add = row["add"];
            string? expected = installer switch
            {
                InstallerKeys.AltStore or InstallerKeys.SideStore or InstallerKeys.LiveContainer => installer + "://source?url=" + Uri.EscapeDataString(url),
                InstallerKeys.Feather or InstallerKeys.KSign => installer + "://source/" + url,
                _ => null,
            };
            if (expected is null)
            {
                Assert.Null(add);
                continue;
            }

            Assert.Equal(expected, add!["href"]!.GetValue<string>());
            Assert.Equal("noreferrer noopener", add["rel"]!.GetValue<string>());
            Assert.Contains("ih-feed-add", add["className"]!.GetValue<string>(), StringComparison.Ordinal);
            Assert.StartsWith("Add to ", add["text"]!.GetValue<string>(), StringComparison.Ordinal);
        }

        Assert.Equal(["AltStore", "SideStore", "LiveContainer", "Feather", "ESign", "KSign", "Scarlet"], rows.Select(x => x["label"]!.GetValue<string>()));
        Assert.True(r["tokenShownBefore"]!.GetValue<bool>());
        AssertNothingKept(r, token);
    }

    [NodeFact]
    public void An_http_base_url_keeps_the_query_add_links_and_drops_feather_and_ksign()
    {
        // Feather and KSign ignore anything after /source/ that does not start with https://, so an http address gets no
        // add link for them even when an (older) server built one; the three ?url= installers accept an http address.
        const string httpBase = "http://localhost:5080";
        var t = PrivateFeedToken.Generate();
        var feeds = InstallerKeys.All.Select(i =>
        {
            var url = PrivateFeedRoutes.Url(httpBase, t.Token, i);
            string? addLink = i switch
            {
                InstallerKeys.AltStore or InstallerKeys.SideStore or InstallerKeys.LiveContainer => i + "://source?url=" + Uri.EscapeDataString(url),
                InstallerKeys.Feather or InstallerKeys.KSign => i + "://source/" + url,
                _ => null,
            };
            return new { installer = i, url, addLink };
        }).ToArray();
        var created = new { sourceId = 7, token = t.Token, prefix = t.Prefix, createdAt = "2026-12-20T10:00:00Z", rotated = false, feeds };
        var r = AdminUiScripts.Run("sources-feed-token", new { roles = new[] { "Owner" }, sources = TwoSources(), open = 7, created });

        var rows = r["shown"]!["once"]!["rows"]!.AsArray().Select(x => x!).ToArray();
        Assert.Equal(InstallerKeys.All, rows.Select(x => x["installer"]!.GetValue<string>()));
        foreach (var row in rows)
        {
            var installer = row["installer"]!.GetValue<string>();
            var url = PrivateFeedRoutes.Url(httpBase, t.Token, installer);
            Assert.Equal(url, row["url"]!.GetValue<string>());
            if (installer is InstallerKeys.AltStore or InstallerKeys.SideStore or InstallerKeys.LiveContainer)
                Assert.Equal(installer + "://source?url=" + Uri.EscapeDataString(url), row["add"]!["href"]!.GetValue<string>());
            else Assert.Null(row["add"]);
        }

        AssertNothingKept(r, t.Token);
    }

    [NodeFact]
    public void An_older_cached_contract_still_names_the_installers_and_the_visibilities()
    {
        var (token, created) = NewToken();
        var r = AdminUiScripts.Run("sources-feed-token", new
        {
            roles = new[] { "Owner" }, sources = TwoSources(), open = 7, created,
            contractWithout = new[] { "sourceVisibilities", "rightsRuleStatuses", "rightsRuleExcludedTrust", "rightsRulePermitted", "installerKeys", "installerNames" },
        });

        Assert.Empty(r["errors"]!.AsArray());
        var rows = r["shown"]!["once"]!["rows"]!.AsArray().Select(x => x!).ToArray();
        Assert.Equal(["AltStore", "SideStore", "LiveContainer", "Feather", "ESign", "KSign", "Scarlet"], rows.Select(x => x["label"]!.GetValue<string>()));
        Assert.Equal(5, rows.Count(x => x["add"] is not null));
        AssertNothingKept(r, token);
    }

    [NodeTheory]
    [InlineData("close")]
    [InlineData("done")]
    [InlineData("other")]
    [InlineData("reload")]
    [InlineData("filter")]
    [InlineData("pagehide")]
    public void Leaving_the_addresses_removes_them_and_the_token_from_the_page(string leave)
    {
        var (token, created) = NewToken();
        var r = AdminUiScripts.Run("sources-feed-token", new { roles = new[] { "Owner" }, sources = TwoSources(), open = 7, created, leave, other = 8 });
        Assert.True(r["tokenShownBefore"]!.GetValue<bool>());
        Assert.True(r["onceGone"]!.GetValue<bool>());
        Assert.False(r["tokenInDocument"]!.GetValue<bool>());
        Assert.True(r["inputsBlanked"]!.GetValue<bool>());
        AssertNothingKept(r, token);
        if (leave == "done") Assert.Equal("btn-feed-rotate", r["focusAfter"]!.GetValue<string>());
        if (leave is "close" or "done" or "reload" or "filter")
            Assert.StartsWith("Address created ", r["after"]!["state"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [NodeFact]
    public void Rotate_warns_that_the_current_address_stops_working_for_everyone()
    {
        var (token, created) = NewToken(rotated: true);
        var r = AdminUiScripts.Run("sources-feed-token", new
        {
            roles = new[] { "Owner" }, sources = TwoSources(ExistingFeed), open = 7, created, button = "btn-feed-rotate",
        });
        Assert.Contains("The current address stops working at once for everyone who has it.", r["dialogText"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Contains("btn-danger", r["dialogDanger"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal("/api/v1/admin/sources/7/feed-token", Assert.Single(AdminUiScripts.Strings(r["urls"])));
        Assert.Equal(InstallerKeys.All.Count, r["shown"]!["once"]!["rows"]!.AsArray().Count);
        Assert.Contains(AdminUiScripts.Strings(r["flashes"]), f => f.Contains("rotated", StringComparison.Ordinal));
        AssertNothingKept(r, token);
    }

    [NodeFact]
    public void A_refused_generate_shows_the_servers_message_and_no_addresses()
    {
        var (_, created) = NewToken();
        var failures = new Dictionary<string, object>
        {
            ["POST /admin/sources/7/feed-token"] = new
            {
                status = 409, body = new { title = "Conflict", status = 409, detail = "Only an unlisted source can have a private feed." },
            },
        };
        var r = AdminUiScripts.Run("sources-feed-token", new { roles = new[] { "Owner" }, sources = TwoSources(), open = 7, created, failures });
        Assert.Contains("Only an unlisted source can have a private feed.", r["problem"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Null(r["shown"]!["once"]);
        Assert.Equal("No private feed address yet.", r["shown"]!["state"]!.GetValue<string>());
    }

    [NodeTheory]
    [InlineData("absent", "The address is selected; press Ctrl+C or Cmd+C.")]
    [InlineData("refuses", "Copy failed. The address is selected; press Ctrl+C or Cmd+C.")]
    public void Copy_falls_back_to_selecting_the_address(string clipboard, string status)
    {
        var (token, created) = NewToken();
        var r = AdminUiScripts.Run("sources-feed-token", new { roles = new[] { "Owner" }, sources = TwoSources(), open = 7, created, copy = true, clipboard });
        Assert.Equal(status, r["copyStatus"]!.GetValue<string>());
        AssertNothingKept(r, token);
    }

    [NodeFact]
    public void Revoke_posts_a_reason_to_the_revoke_route_and_the_panel_shows_no_address()
    {
        var r = AdminUiScripts.Run("sources-feed-revoke", new { roles = new[] { "Operator" }, sources = TwoSources(ExistingFeed), open = 7 });
        Assert.Contains("The address stops working at once.", r["dialogText"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal("/api/v1/admin/sources/7/feed-token/revoke", Assert.Single(AdminUiScripts.Strings(r["urls"])));
        Assert.Equal("revoking the feed in a test", Assert.Single(r["bodies"]!.AsArray())!["reason"]!.GetValue<string>());
        Assert.Equal("No private feed address yet.", r["after"]!["state"]!.GetValue<string>());
        Assert.Empty(AdminUiScripts.Strings(r["after"]!["buttons"]));
    }

    private static readonly string[] SourceVisibilitiesAll = [.. IPAHub.Contracts.Admin.SourceVisibilities.All];
}
