using System.Text.RegularExpressions;

namespace IPAHub.UnitTests.AdminUi;

/// <summary>
/// Sign-in form and two-factor sign-in from a restricted network: while an account is restricted, a network with recent
/// failures gets "sign-in failed" (never "code needed") unless password and code arrive in one request, so the form must
/// offer the code field from the start, as an optional field.
/// </summary>
public partial class AdminUiBehaviourTests
{
    private static string ShowLogin()
    {
        var core = Script("js/admin.js");
        var start = core.IndexOf("function showLogin(", StringComparison.Ordinal);
        var end = core.IndexOf("function loginMessage(", StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start, "showLogin and loginMessage must exist in admin.js");
        return core[start..end];
    }

    [Fact]
    public void Sign_in_code_field_is_always_shown_and_labelled_optional()
    {
        var login = ShowLogin();
        Assert.Matches(TotpWrapNotHidden(), login);
        Assert.DoesNotContain("hidden: true", login, StringComparison.Ordinal);
        Assert.DoesNotContain("totpWrap.hidden", login, StringComparison.Ordinal);
        Assert.Contains("'Authentication code (only if two-factor sign-in is on)'", login, StringComparison.Ordinal);
        Assert.Contains("Leave it empty if two-factor sign-in is off", login, StringComparison.Ordinal);
        Assert.Contains("enter the code together with your password", login, StringComparison.Ordinal);
    }

    [Fact]
    public void Sign_in_sends_the_code_only_when_one_was_typed()
    {
        var login = ShowLogin();
        Assert.Contains("var code = String(totp.value).replace(/\\s+/g, '') || null;", login, StringComparison.Ordinal);
        Assert.Contains("body: { userName: userName, password: password, totpCode: code }", login, StringComparison.Ordinal);
    }

    [Fact]
    public void Sign_in_refuses_an_empty_code_only_after_the_server_asked_for_one()
    {
        var login = ShowLogin();
        Assert.Contains("var mfaAsked = false;", login, StringComparison.Ordinal);
        Assert.Contains("if (mfaAsked && !code) {", login, StringComparison.Ordinal);
        Assert.Matches(MfaAskedOnlyOnMfaRequired(), login);
        Assert.Single(MfaAskedTrue().Matches(login));
        // The "code needed" answer still shows the info message and moves to an empty code field.
        Assert.Contains("loginMessage('mfa_required')", login, StringComparison.Ordinal);
    }

    [Fact]
    public void Failed_sign_in_clears_password_and_code()
    {
        var login = ShowLogin();
        Assert.Matches(FailedSignInClearsBoth(), login);
        Assert.Matches(ErrorClearsBoth(), login);
    }

    [Fact]
    public void Invalid_credentials_message_mentions_the_code()
    {
        var contract = Script("js/contract.js");
        var m = InvalidCredentialsMessage().Match(contract);
        Assert.True(m.Success, "loginErrorMessages.invalid_credentials not found");
        Assert.StartsWith("Sign-in failed.", m.Groups[1].Value, StringComparison.Ordinal);
        Assert.Contains("two-factor sign-in is on", m.Groups[1].Value, StringComparison.Ordinal);
        Assert.Contains("code", m.Groups[1].Value, StringComparison.Ordinal);
        Assert.Contains("together with your password", m.Groups[1].Value, StringComparison.Ordinal);
    }

    [GeneratedRegex(@"var totpWrap = h\('div', \{ 'class': 'mb-3' \},")]
    private static partial Regex TotpWrapNotHidden();

    [GeneratedRegex(@"if \(res\.mfaRequired\) \{\s*mfaAsked = true;")]
    private static partial Regex MfaAskedOnlyOnMfaRequired();

    [GeneratedRegex(@"mfaAsked = true")]
    private static partial Regex MfaAskedTrue();

    [GeneratedRegex(@"pass\.value = '';\s*totp\.value = '';\s*fail\(h\('div', \{ 'class': 'alert alert-danger', role: 'alert', text: loginMessage\(res\.error\) \}\)\);")]
    private static partial Regex FailedSignInClearsBoth();

    [GeneratedRegex(@"\.then\(null, function \(err\) \{\s*pass\.value = '';\s*totp\.value = '';\s*fail\(problemNode\(err\)\);")]
    private static partial Regex ErrorClearsBoth();

    [GeneratedRegex(@"invalid_credentials:\s*'([^']*)'")]
    private static partial Regex InvalidCredentialsMessage();
}
