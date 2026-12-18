using System.Text.RegularExpressions;
using IPAHub.Contracts.Admin;
using IPAHub.Infrastructure.Admin;
using IPAHub.Infrastructure.Operations;
using IPAHub.Infrastructure.ReadModels;
using IPAHub.IntegrationTests.Infrastructure;

namespace IPAHub.IntegrationTests.Host;

/// <summary>
/// The deployment files and operator documents agree with the code: the optional notification secrets reach the app
/// under keys a channel's SecretRef may name, the deploy job writes them, the API contract and runbooks describe the
/// rollback pin and MFA recovery, and the public submit page shows no review state.
/// </summary>
public sealed partial class OperatorDocumentationTests
{
    /// <summary>Container variable → .env value that compose passes through (optional, empty by default).</summary>
    public static readonly TheoryData<string, string> NotificationSecrets = new()
    {
        { "Notifications__TelegramBotToken", "TELEGRAM_BOT_TOKEN" },
        { "Notifications__DiscordWebhookUrl", "DISCORD_WEBHOOK_URL" },
    };

    private static string Read(params string[] parts) => File.ReadAllText(RepoPaths.File(parts));

    [Theory]
    [MemberData(nameof(NotificationSecrets))]
    public void Compose_passes_the_optional_notification_secret_to_the_app(string variable, string envName)
    {
        var compose = Read("deploy", "compose.yml");
        // In the shared app environment (app and migrate one-off), defaulting to empty so a deploy without it still starts.
        var anchor = compose.IndexOf("x-app-environment: &app-environment", StringComparison.Ordinal);
        var end = compose.IndexOf("\nx-app: &app", StringComparison.Ordinal);
        Assert.True(anchor >= 0 && end > anchor, "compose.yml: the x-app-environment block was not found");
        Assert.Contains($"  {variable}: ${{{envName}:-}}\n", compose[anchor..end].Replace("\r\n", "\n"), StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(NotificationSecrets))]
    public void Notification_secret_key_is_one_a_channel_may_reference(string variable, string envName)
    {
        _ = envName;
        var key = variable.Replace("__", ":", StringComparison.Ordinal);
        Assert.StartsWith(new NotificationOptions().SecretRefPrefix, key, StringComparison.OrdinalIgnoreCase);
        // The operators' table names the exact SecretRef to put on a channel.
        Assert.Contains("`" + key + "`", Read("docs", "operations.md"), StringComparison.Ordinal);
        Assert.Contains("`" + key + "`", Read("docs", "deploy.md"), StringComparison.Ordinal);
    }

    [Theory]
    [MemberData(nameof(NotificationSecrets))]
    public void Deploy_job_writes_the_optional_secret_into_env(string variable, string envName)
    {
        _ = variable;
        var workflow = Read(".github", "workflows", "deploy.yml").Replace("\r\n", "\n");
        Assert.Contains($"{envName}: ${{{{ secrets.{envName} }}}}", workflow, StringComparison.Ordinal);

        // The names in the .env writer's loops: checked for quotes/newlines, and printed into .env when set.
        var step = workflow[workflow.IndexOf("name: Write /opt/sideload/.env", StringComparison.Ordinal)..];
        step = step[..step.IndexOf("--install-env", StringComparison.Ordinal)];
        var loops = ForLoop().Matches(step)
            .Select(m => (Names: m.Groups[1].Value.Replace("\\\n", " ").Split(' ', StringSplitOptions.RemoveEmptyEntries), Body: m.Groups[2].Value.Trim()))
            .ToList();
        var required = Assert.Single(loops, l => l.Body.StartsWith("[ -n \"${!name}\" ] || fail", StringComparison.Ordinal));
        var quoteCheck = Assert.Single(loops, l => l.Body.StartsWith("case \"${!name}\"", StringComparison.Ordinal));
        var printed = Assert.Single(loops, l => l.Body.StartsWith("if [ -n \"${!name}\" ]; then printf", StringComparison.Ordinal));
        Assert.DoesNotContain(envName, required.Names); // optional: a deploy without it must not fail
        Assert.Contains(envName, quoteCheck.Names);
        Assert.Contains(envName, printed.Names);

        Assert.Contains("`" + envName + "`", Read("docs", "deploy.md"), StringComparison.Ordinal);
    }

    [Fact]
    public void Deploy_job_validates_notification_secrets_like_the_sender()
    {
        var workflow = Read(".github", "workflows", "deploy.yml");
        var telegram = Regex.Match(workflow, @"\[\[ ""\$TELEGRAM_BOT_TOKEN"" =~ (\S+) \]\]").Groups[1].Value;
        var discord = Regex.Match(workflow, @"\[\[ ""\$DISCORD_WEBHOOK_URL"" =~ (\S+) \]\]").Groups[1].Value;
        Assert.NotEmpty(telegram);
        Assert.NotEmpty(discord);

        Assert.Matches(telegram, "123456789:" + new string('A', 35));
        Assert.DoesNotMatch(telegram, "not-a-token");
        Assert.Matches(discord, "https://discord.com/api/webhooks/123456789012345678/" + new string('a', 68));
        Assert.DoesNotMatch(discord, "https://example.com/api/webhooks/1/" + new string('a', 68));
        Assert.DoesNotMatch(discord, "http://discord.com/api/webhooks/1/" + new string('a', 68));
    }

    [Fact]
    public void Api_contract_documents_unpin_rollback_conflicts_and_neutral_submissions()
    {
        var contract = Read("docs", "api-contract.md");
        Assert.Contains("| POST | /admin/publications/unpin | admin.publish | ReasonRequest → 202 QueuedView", contract, StringComparison.Ordinal);
        Assert.Contains("`republishQueued` is always false", contract, StringComparison.Ordinal);
        Assert.Contains("| GET | /admin/publications/pin | admin.read | PublicationPinDto", contract, StringComparison.Ordinal);
        Assert.Contains("RollbackView `{ publication, republishQueued, pin }`", contract, StringComparison.Ordinal);
        Assert.Contains("MeDto `{ id, userName, roles, mfaEnabled, csrfToken, scopes, mustChangePassword }`", contract, StringComparison.Ordinal);
        Assert.Contains("| POST | /auth/password | ChangePasswordRequest `{ currentPassword, newPassword, totpCode? }`", contract, StringComparison.Ordinal);
        Assert.Contains("### Must change password at next sign-in", contract, StringComparison.Ordinal);
        foreach (var code in AuthErrors.All) Assert.Contains("`" + code + "`", contract, StringComparison.Ordinal);
        Assert.Contains("**ends a rollback pin**", contract, StringComparison.Ordinal);
        Assert.Contains("`" + MySqlPublicationControl.PinKey + "`", contract, StringComparison.Ordinal);
        Assert.Contains("### Publication rollback and pin", contract, StringComparison.Ordinal);
        Assert.Contains("| POST | /sources/submit | 202 SubmitSourceResponse |", contract, StringComparison.Ordinal);
        Assert.Contains("`state` is always `" + PublicSubmissions.ReceivedState + "`", contract, StringComparison.Ordinal);
        Assert.Contains("/admin/users/{id}/mfa/reset", contract, StringComparison.Ordinal);
        Assert.Contains("`Security:MaxSessionHours`", contract, StringComparison.Ordinal);
    }

    [Fact]
    public void Runbooks_cover_the_rollback_pin_and_mfa_recovery()
    {
        var runbooks = Read("docs", "runbooks.md");
        Assert.Contains("POST /admin/publications/unpin", runbooks, StringComparison.Ordinal);
        Assert.Contains("rollback **past a takedown is refused**", runbooks, StringComparison.Ordinal);
        Assert.Contains("while a generation is pinned releases the pin", runbooks, StringComparison.Ordinal);
        Assert.Contains("## Lost authenticator or lost key ring", runbooks, StringComparison.Ordinal);
        Assert.Contains("POST /api/v1/admin/users/{id}/mfa/reset", runbooks, StringComparison.Ordinal);
        Assert.Contains("DELETE FROM UserRoles WHERE Role = 'Owner';", runbooks, StringComparison.Ordinal);
        Assert.Contains("--unlock-user", runbooks, StringComparison.Ordinal);
        Assert.Contains("## User lost their password", runbooks, StringComparison.Ordinal);
        Assert.Contains("password_change_required", runbooks, StringComparison.Ordinal);
    }

    [Fact]
    public void Submit_page_shows_no_review_state()
    {
        var js = Read("src", "IPAHub.Host", "wwwroot", "js", "pages", "submit.js");
        Assert.DoesNotContain("review state", js, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("res.state", js, StringComparison.Ordinal);
        Assert.Contains("Received — a person reviews every submission", js, StringComparison.Ordinal);
    }

    [GeneratedRegex(@"for name in ((?:[A-Z0-9_ ]|\\\n)+); do\n([^\n]*)")]
    private static partial Regex ForLoop();
}
