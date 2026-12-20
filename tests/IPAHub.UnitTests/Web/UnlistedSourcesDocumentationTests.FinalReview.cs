namespace IPAHub.UnitTests.Web;

/// <summary>
/// What the final review of the unlisted-sources release corrected in the operator documents: the restore runbook redoes
/// visibility changes and token rotations made after the dump, the stated reason for hex tokens, the add-link forms read in
/// the installers' code, and the admin guide's account of a later rights grant, a cancelled Generate or Rotate, the
/// private feed's 404 note and the confirmation on an unlisted source (the last two quoted as the admin page builds them).
/// </summary>
public sealed partial class UnlistedSourcesDocumentationTests
{
    [Fact]
    public void The_restore_runbook_redoes_visibility_changes_and_token_rotations_made_after_the_dump()
    {
        var runbooks = Read("docs/runbooks.md");
        var restore = Section(runbooks, "## Database failure / restore");
        Assert.Contains("**Before the app starts**", restore, StringComparison.Ordinal);
        Assert.Contains("UPDATE Sources SET Status = 'Disabled' WHERE Id IN (<ids>);", restore, StringComparison.Ordinal);
        Assert.Contains("**visibility change and private feed", restore, StringComparison.Ordinal);
        // The check comes before the command that starts the app again.
        Assert.True(restore.IndexOf("**Before the app starts**", StringComparison.Ordinal) < restore.IndexOf("\n4. After the restore", StringComparison.Ordinal));

        var leaked = Section(runbooks, "## A private feed address leaked");
        Assert.Contains("A database restore brings back the token", leaked, StringComparison.Ordinal);
        Assert.Contains("\"Database failure / restore\"", leaked, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("docs/security.md")]
    [InlineData("docs/design/unlisted-sources.md")]
    public void Hex_tokens_are_explained_by_the_case_insensitive_source_identity(string document)
    {
        var text = Read(document).Replace("\n  ", " ", StringComparison.Ordinal);
        Assert.DoesNotContain("installers lower-case URL paths", text, StringComparison.Ordinal);
        Assert.DoesNotContain("installers\n  lower-case URL paths", Read(document), StringComparison.Ordinal);
        Assert.Contains("identify a source by its lower-cased host and path", text, StringComparison.Ordinal);
    }

    [Fact]
    public void The_add_link_notes_agree_with_what_was_read_in_the_installers_code()
    {
        var addLinks = Section(Read("docs/compatibility.md"), "## Add links (deep links)");
        Assert.DoesNotContain("unconfirmed", addLinks, StringComparison.Ordinal);
        Assert.DoesNotContain("follows the comment in `ui.js`", addLinks, StringComparison.Ordinal);
        Assert.Contains("with the host `source` (singular", addLinks, StringComparison.Ordinal);
        Assert.Contains("`ksign://source?url=` does not work.", addLinks, StringComparison.Ordinal);
        Assert.Contains("only an https URL works", addLinks, StringComparison.Ordinal);
    }

    [Fact]
    public void The_admin_guide_states_the_later_rights_grant_and_the_cancelled_generate_correctly()
    {
        var guide = Read("docs/admin-guide/02-sources.md");
        Assert.DoesNotContain("Setting rights to Permitted in the same or a later save does not publish them earlier.", guide, StringComparison.Ordinal);
        Assert.Contains("does not publish a listing whose app, variant or version so far only Unlisted sources have seen", guide, StringComparison.Ordinal);
        Assert.Contains("A later save that sets Permitted does publish", guide, StringComparison.Ordinal);

        Assert.Contains("does not stop the request: the server still creates or rotates the address", guide, StringComparison.Ordinal);
        Assert.Contains("leaving it (also when the browser keeps it for its Back button) removes the block", guide, StringComparison.Ordinal);
        Assert.Contains("ignore an `http://` address in a link", guide, StringComparison.Ordinal);
    }

    [Fact]
    public void The_admin_guide_quotes_the_feed_notes_as_the_admin_page_builds_them()
    {
        var guide = Read("docs/admin-guide/02-sources.md");
        var js = Read("src/IPAHub.Host/wwwroot/admin/js/pages/sources.js");
        const string rule = "the source is Active, Degraded or Offline, not quarantined or blocked, and its rights are Permitted";
        Assert.Contains("var rightsRuleText = '" + rule + "';", js, StringComparison.Ordinal);

        // The panel note and the confirmation on a source that is Unlisted after the save.
        Assert.Contains("'The address answers 404 until ' + rightsRuleText + '. Not met now: '", js, StringComparison.Ordinal);
        Assert.Contains("\"The address answers 404 until " + rule + ". Not met now: …\"", guide, StringComparison.Ordinal);
        Assert.Contains("'Its private feed address answers 404 from the next request until ' + rightsRuleText + ' again.'", js, StringComparison.Ordinal);
        Assert.Contains("\"Its private feed address answers 404 from the next request until " + rule + " again.\"", guide, StringComparison.Ordinal);
        Assert.DoesNotContain("approved with rights Permitted.\"", guide, StringComparison.Ordinal);
    }
}
