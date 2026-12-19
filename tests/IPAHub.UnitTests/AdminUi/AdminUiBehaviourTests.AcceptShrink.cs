using System.Text.RegularExpressions;

namespace IPAHub.UnitTests.AdminUi;

/// <summary>
/// An Owner accepts a suspicious shrink from the source panel: when the newest fetch was rejected as
/// <c>suspicious_shrink</c>, the panel offers "Accept the smaller document…", whose dialog shows what is accepted and
/// posts the content hash of that history row with a reason to the accept-shrink route.
/// </summary>
public partial class AdminUiBehaviourTests
{
    private static string SourcesAdminScript => Script("js/pages/sources.js");

    private static string ShrinkSlice(string text, string start, string end)
    {
        var from = text.IndexOf(start, StringComparison.Ordinal);
        Assert.True(from >= 0, "missing " + start);
        var to = text.IndexOf(end, from + start.Length, StringComparison.Ordinal);
        Assert.True(to > from, "missing " + end + " after " + start);
        return text[from..to];
    }

    [Fact]
    public void Accept_shrink_button_is_offered_to_owners_only()
    {
        var js = SourcesAdminScript;
        Assert.Contains("var canAcceptShrink = IH.can('owner');", js, StringComparison.Ordinal);
        Assert.Contains("var shrinkSlot = canAcceptShrink ? h('span') : null;", js, StringComparison.Ordinal);
        Assert.Contains("if (shrinkSlot) actions.appendChild(shrinkSlot);", js, StringComparison.Ordinal);
        Assert.Contains("loadHistory(s, history, shrinkSlot);", js, StringComparison.Ordinal);
        // The button is only ever put into the owner-only slot.
        Assert.Single(Regex.Matches(js, "'Accept the smaller document…'"));
        Assert.Contains("if (shrinkSlot && shrink) {", js, StringComparison.Ordinal);
        Assert.Contains("IH.replace(shrinkSlot, IH.button('Accept the smaller document…',", js, StringComparison.Ordinal);
    }

    [Fact]
    public void Accept_shrink_is_offered_only_for_the_newest_row_when_it_is_a_suspicious_shrink_with_a_hash()
    {
        var fn = ShrinkSlice(SourcesAdminScript, "function pendingShrink(rows) {", "function loadHistory(");
        Assert.Contains("var r = rows.length ? rows[0] : null;", fn, StringComparison.Ordinal);
        Assert.Contains("r.errorCode !== C.shrinkErrorCode", fn, StringComparison.Ordinal);
        Assert.Contains("typeof r.contentHash === 'string' && r.contentHash.length === C.contentHashLength", fn, StringComparison.Ordinal);
        Assert.DoesNotContain("'suspicious_shrink'", SourcesAdminScript, StringComparison.Ordinal);
    }

    [Fact]
    public void A_late_history_answer_never_adds_the_button_to_another_sources_panel()
    {
        var fn = ShrinkSlice(SourcesAdminScript, "function loadHistory(", "function acceptShrink(");
        Assert.Contains("var my = panelSeq;", fn, StringComparison.Ordinal);
        Assert.Equal(2, Regex.Count(fn, @"if \(my !== panelSeq\) return;"));
        Assert.Contains("if (shrinkSlot) IH.clear(shrinkSlot);", fn, StringComparison.Ordinal);
    }

    [Fact]
    public void Accept_shrink_posts_the_rows_content_hash_and_a_reason_and_reloads_the_panel()
    {
        var fn = ShrinkSlice(SourcesAdminScript, "function acceptShrink(s, row) {", "function refreshSource(");
        Assert.Contains("IH.formDialog({", fn, StringComparison.Ordinal);
        Assert.DoesNotContain("requireReason: false", fn, StringComparison.Ordinal);
        Assert.Contains(
            "IH.api('POST', '/admin/sources/' + s.id + '/accept-shrink', { body: { contentHash: row.contentHash, reason: v.reason } })",
            fn, StringComparison.Ordinal);
        Assert.Contains("r.fetchQueued", fn, StringComparison.Ordinal);
        Assert.Contains("openPanel(s.id);", fn, StringComparison.Ordinal);
    }

    [Fact]
    public void Accept_shrink_dialog_shows_what_is_accepted_as_text()
    {
        var fn = ShrinkSlice(SourcesAdminScript, "function acceptShrink(s, row) {", "function refreshSource(");
        Assert.Contains("['Fetched', IH.fmtDate(row.startedAt)]", fn, StringComparison.Ordinal);
        Assert.Contains("['Entries in that document', IH.isBlank(row.entryCount) ? 'Not recorded for this fetch' : IH.fmtNumber(row.entryCount)]", fn,
            StringComparison.Ordinal);
        Assert.Contains("['Entries stored now', IH.fmtNumber(s.entryCount)]", fn, StringComparison.Ordinal);
        Assert.Contains("['Size', IH.fmtBytes(row.bytes)]", fn, StringComparison.Ordinal);
        Assert.Contains("['Content hash', h('code', { 'class': 'ih-hash', text: row.contentHash })]", fn, StringComparison.Ordinal);
        Assert.Contains("Listings missing from it are marked absent", fn, StringComparison.Ordinal);
        Assert.Contains("Days a removed listing stays", fn, StringComparison.Ordinal);
        Assert.DoesNotContain(".html(", SourcesAdminScript, StringComparison.Ordinal);
    }

    [Fact]
    public void Fetch_history_shows_a_short_content_hash_with_the_full_hash_as_title()
    {
        var fn = ShrinkSlice(SourcesAdminScript, "function loadHistory(", "function acceptShrink(");
        Assert.Contains("{ header: 'Content hash', render: function (r) {", fn, StringComparison.Ordinal);
        Assert.Contains("h('code', { 'class': 'ih-hash', title: r.contentHash, text: String(r.contentHash).slice(0, 12) + '…' })", fn, StringComparison.Ordinal);
    }
}
