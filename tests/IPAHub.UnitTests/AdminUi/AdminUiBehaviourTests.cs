using System.Text.RegularExpressions;

namespace IPAHub.UnitTests.AdminUi;

/// <summary>
/// Regression checks of specific admin UI behaviours (static text checks: the UI is plain JavaScript without a test
/// runner). Each test names the defect or requirement it guards.
/// </summary>
public partial class AdminUiBehaviourTests
{
    private static string Script(string relative) => StripComments(AdminUiFiles.Read(relative));

    // ------------------------------------------------------------------ branding

    [Theory]
    [MemberData(nameof(AdminHtmlPageTests.Pages), MemberType = typeof(AdminHtmlPageTests))]
    public void Pages_are_branded_Sideload_admin(string page)
    {
        var html = AdminUiFiles.Read(page);
        Assert.DoesNotContain("IPAHub", html, StringComparison.OrdinalIgnoreCase);
        Assert.Matches(SideloadTitle(), html);
        Assert.Contains(">Sideload <span class=\"ih-brand-tag\">admin</span></a>", html, StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(AdminScriptTests.Scripts), MemberType = typeof(AdminScriptTests))]
    public void Scripts_show_no_old_product_name(string script) =>
        Assert.DoesNotContain("IPAHub", Script(script), StringComparison.OrdinalIgnoreCase);

    [Fact]
    public void Sign_in_heading_and_secret_notice_name_Sideload()
    {
        var core = Script("js/admin.js");
        Assert.Contains("'Sign in to Sideload admin'", core, StringComparison.Ordinal);
        Assert.Contains("'Sideload stores only a hash of it.", core, StringComparison.Ordinal);
        Assert.Contains("'1. Add Sideload to your authenticator app'", Script("js/pages/mfa.js"), StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ sign-in errors

    [Fact]
    public void Sign_in_never_shows_raw_LoginResponse_error_codes()
    {
        var core = Script("js/admin.js");
        Assert.DoesNotMatch(RawLoginError(), core);
        Assert.Contains("loginMessage(res.error)", core, StringComparison.Ordinal);
        Assert.Contains("return C.loginErrorMessages[code] || C.loginErrorMessages.invalid_credentials;", core, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ catalog: correct metadata

    [Fact]
    public void Correct_metadata_sends_category_only_when_changed_and_never_with_unlock()
    {
        var catalog = Script("js/pages/catalog.js");
        // The baseline is what the select shows, so an untouched select never sends a category (no silent "Unknown" + lock).
        Assert.DoesNotContain("v.category !== app.category", catalog, StringComparison.Ordinal);
        Assert.Contains("var categoryBaseline = knownCategory ? app.category : '';", catalog, StringComparison.Ordinal);
        Assert.Contains("placeholderOption: knownCategory ? undefined : 'Keep the stored category'", catalog, StringComparison.Ordinal);
        // The server refuses category together with unlockCategory: unlock wins and the select is disabled.
        Assert.Matches(UnlockThenCategory(), catalog);
        Assert.Contains("cat.control.value = categoryBaseline; cat.control.disabled = true;", catalog, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ server-side filters

    [Fact]
    public void Reports_filter_state_and_kind_on_the_server()
    {
        var reports = Script("js/pages/reports.js");
        Assert.Contains("IH.api('GET', '/admin/reports', { query: { state: stateSel.value, kind: kindSel.value, cursor: cursor, limit: C.pageLimit } })", reports,
            StringComparison.Ordinal);
        Assert.Contains("$(form).find('select').on('change', function () { list.reload(); });", reports, StringComparison.Ordinal);
    }

    [Fact]
    public void Audit_sends_every_server_filter_including_the_date_range()
    {
        var audit = Script("js/pages/audit.js");
        Assert.Contains("var filterNames = ['actor', 'action', 'targetType', 'targetId'];", audit, StringComparison.Ordinal);
        Assert.Contains("q.from = dayBound(v.from, false);", audit, StringComparison.Ordinal);
        Assert.Contains("q.to = dayBound(v.to, true);", audit, StringComparison.Ordinal);
        Assert.Contains("d.toISOString()", audit, StringComparison.Ordinal);
        var html = AdminUiFiles.Read("audit.html");
        Assert.Contains("<input id=\"f-from\" name=\"from\" type=\"date\"", html, StringComparison.Ordinal);
        Assert.Contains("<input id=\"f-to\" name=\"to\" type=\"date\"", html, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ users: reset another user's MFA

    [Fact]
    public void Owner_can_reset_another_users_two_factor_with_a_reason()
    {
        var users = Script("js/pages/users.js");
        Assert.Contains("u.mfaEnabled && !self", users, StringComparison.Ordinal);
        Assert.Contains("IH.api('POST', '/admin/users/' + u.id + '/mfa/reset', { body: { reason: v.reason } })", users, StringComparison.Ordinal);
        Assert.Contains("IH.confirmAction({", users[users.IndexOf("function resetMfa", StringComparison.Ordinal)..], StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ account page: change password, must change

    [Fact]
    public void Account_page_changes_the_password_with_labelled_fields_and_inline_errors()
    {
        var account = Script("js/pages/account.js");
        Assert.Contains("field('account-current', 'Current password', { type: 'password', autocomplete: 'current-password', required: true })", account, StringComparison.Ordinal);
        Assert.Contains("field('account-new', 'New password', { type: 'password', autocomplete: 'new-password'", account, StringComparison.Ordinal);
        Assert.Contains("field('account-confirm', 'Repeat the new password'", account, StringComparison.Ordinal);
        Assert.Contains("h('label', { 'class': 'form-label', 'for': id, text: label })", account, StringComparison.Ordinal);
        // The code field appears only when two-factor sign-in is on.
        Assert.Contains("var totp = me.mfaEnabled", account, StringComparison.Ordinal);
        Assert.Contains("autocomplete: 'one-time-code'", account, StringComparison.Ordinal);
        // Client-side checks mirror the server policy.
        Assert.Contains("password.length < C.passwordMinLength", account, StringComparison.Ordinal);
        Assert.Contains("password.length > C.passwordMaxLength", account, StringComparison.Ordinal);
        Assert.Contains("'The password must not be your user name.'", account, StringComparison.Ordinal);
        Assert.Contains("'The new password must be different from your current password.'", account, StringComparison.Ordinal);
        Assert.Contains("'The passwords do not match.'", account, StringComparison.Ordinal);
        // Server errors land on the field they concern; the success message names the effect on other sessions.
        Assert.Contains("code === 'invalid_current_password'", account, StringComparison.Ordinal);
        Assert.Contains("code === 'invalid_code' && totp", account, StringComparison.Ordinal);
        Assert.Contains("code === 'weak_password'", account, StringComparison.Ordinal);
        Assert.Contains("IH.flash('Password changed. Other sessions are signed out.');", account, StringComparison.Ordinal);
        // A 401 goes through the normal session-ended path (sign-in form), not an inline message.
        Assert.DoesNotContain("allow401", account, StringComparison.Ordinal);
        // After a successful change the rebuilt form does not drop keyboard focus on <body>.
        Assert.Matches(new Regex(@"render\(\);\s*IH\.flash\('Password changed\. Other sessions are signed out\.'\);\s*(//[^\n]*\n\s*)*focusMain\(\);"), account);
        Assert.Contains("var main = IH.byId('main');", account, StringComparison.Ordinal);
        Assert.Contains("IH.setMe(updated)", account, StringComparison.Ordinal);
        Assert.Contains("clearPasswords();", account, StringComparison.Ordinal);
        Assert.Contains("h('a', { href: '/admin/mfa.html' }", account, StringComparison.Ordinal);
    }

    [Fact]
    public void A_session_that_must_change_its_password_is_sent_to_the_account_page_without_navigation()
    {
        var core = Script("js/admin.js");
        var account = Script("js/pages/account.js");
        Assert.Contains("'Choose a new password to continue'", account, StringComparison.Ordinal);
        Assert.Contains("if (mustChangePassword() && toAccountPage()) return;", core, StringComparison.Ordinal);
        Assert.Contains("if (state.page && state.page.id === 'account') return false;", core, StringComparison.Ordinal);
        Assert.Contains("window.location.replace(C.accountPage);", core, StringComparison.Ordinal);
        Assert.Contains("if (res.mustChangePassword && state.page && state.page.id !== 'account')", core, StringComparison.Ordinal);
        Assert.Contains("if (resp.status === 403 && data && data.code === C.passwordChangeRequiredCode) toAccountPage();", core, StringComparison.Ordinal);
        Assert.Contains("var shown = !!state.me && !mustChangePassword();", core, StringComparison.Ordinal);
        Assert.Contains("limited ? null : h('li'", core, StringComparison.Ordinal);
        Assert.Contains("h('li', null, signOut)", core, StringComparison.Ordinal);
    }

    [Fact]
    public void Users_page_explains_the_forced_change_and_marks_pending_users()
    {
        var users = Script("js/pages/users.js");
        Assert.Contains("must choose a new password at their next sign-in", users, StringComparison.Ordinal);
        Assert.Contains("u.mustChangePassword ?", users, StringComparison.Ordinal);
        Assert.Contains("text: 'Must change password'", users, StringComparison.Ordinal);
        Assert.Contains("passwordFields('New password', u.userName)", users, StringComparison.Ordinal);
        var reset = users[users.IndexOf("function resetPassword", StringComparison.Ordinal)..users.IndexOf("function resetMfa", StringComparison.Ordinal)];
        Assert.Contains("users.reload();", reset, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ MFA page: password re-authentication

    [Fact]
    public void Mfa_setup_and_enable_send_the_current_password()
    {
        var mfa = Script("js/pages/mfa.js");
        Assert.Contains("IH.api('POST', C.auth.mfaSetup, { body: { password: v.password }, allow401: true })", mfa, StringComparison.Ordinal);
        Assert.Contains("IH.api('POST', C.auth.mfaEnable, { body: { password: pw, code: v }, allow401: true })", mfa, StringComparison.Ordinal);
        Assert.Contains("autocomplete: 'current-password'", mfa, StringComparison.Ordinal);
        // The password is dropped after enable succeeds or the setup is cancelled.
        Assert.Contains("IH.button('Cancel', { onClick: function () { forgetPassword(); render(); } })", mfa, StringComparison.Ordinal);
        Assert.Matches(new Regex(@"allow401: true \}\)\.then\(function \(\) \{\s*forgetPassword\(\);\s*return IH\.refreshMe\(\);"), mfa);
        Assert.DoesNotContain("{ body: {} }", mfa, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ publications: pinned generation

    [Fact]
    public void Publications_show_the_pin_and_offer_to_resume_automatic_publishing()
    {
        var pubs = Script("js/pages/publications.js");
        Assert.Contains("IH.api('POST', '/admin/publications/unpin', { body: { reason: v.reason } })", pubs, StringComparison.Ordinal);
        Assert.Contains("'Resume automatic publishing…'", pubs, StringComparison.Ordinal);
        Assert.Contains("if (canPublish) box.appendChild(", pubs, StringComparison.Ordinal);
        // The pin comes from the server, not from a guess over the history, and the resume button needs a set pin.
        Assert.Contains("IH.api('GET', '/admin/publications/pin')", pubs, StringComparison.Ordinal);
        Assert.Contains("if (!pin || !pin.pinned) {", pubs, StringComparison.Ordinal);
        Assert.DoesNotContain("p.id > current.id", pubs, StringComparison.Ordinal);
        Assert.DoesNotContain("republishQueued", pubs, StringComparison.Ordinal);
        // A rollback no longer lasts only "until the next publication".
        Assert.DoesNotContain("until the next publication", pubs, StringComparison.Ordinal);
        Assert.Contains("<div id=\"pub-pin\" aria-live=\"polite\"></div>", AdminUiFiles.Read("publications.html"), StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ sources: GitHub releases settings

    [Fact]
    public void Source_settings_form_has_one_field_per_settings_key_in_contract_order()
    {
        var sources = Script("js/pages/sources.js");
        var keys = Regex.Matches(sources, @"\{ key: '([A-Za-z]+)', label:").Select(m => m.Groups[1].Value).ToArray();
        Assert.Equal(IPAHub.Contracts.Admin.SourceSettingsKeys.All, keys);
        // The description is multi-line in both the add dialog and the edit form; subtitle has its own limit.
        Assert.Contains("{ key: 'description', label: 'Description', type: 'textarea'", sources, StringComparison.Ordinal);
        Assert.Contains("} else if (f.type === 'textarea') {", sources, StringComparison.Ordinal);
        Assert.Contains("if (key === 'subtitle') return C.sourceSettingsSubtitleMax;", sources, StringComparison.Ordinal);
        Assert.Contains("C.sourceSettingsSubtitleMax", sources, StringComparison.Ordinal);
    }

    private static string StripComments(string js) => BlockComment().Replace(LineComment().Replace(js, string.Empty), string.Empty);

    [GeneratedRegex(@"<title>[^<]+ &middot; Sideload admin</title>")]
    private static partial Regex SideloadTitle();

    [GeneratedRegex(@"text:\s*res\.error\b")]
    private static partial Regex RawLoginError();

    [GeneratedRegex(@"if \(v\.unlockCategory\) \{ body\.unlockCategory = true; changed = true; \}\s*else if \(v\.category !== '' && v\.category !== categoryBaseline\) \{ body\.category = v\.category;")]
    private static partial Regex UnlockThenCategory();

    [GeneratedRegex(@"(?m)^\s*//.*$")]
    private static partial Regex LineComment();

    [GeneratedRegex(@"/\*.*?\*/", RegexOptions.Singleline)]
    private static partial Regex BlockComment();
}
