using System.Text.RegularExpressions;
using IPAHub.IntegrationTests.Infrastructure;

namespace IPAHub.IntegrationTests.Host;

/// <summary>
/// The deploy files and the operator documents agree on the decisions taken for the shared server: MySQL without a
/// binary log (and why), images pinned by digest, the vulnerable-package gate before a deploy, what a failed deploy leaves
/// in .env, the credential rotation procedures, the disk-pressure steps, the privacy notice's operator and the ADRs for
/// the deviations from the spec. No database needed.
/// </summary>
public sealed partial class DeployDocumentationTests
{
    private static string Read(params string[] parts) => File.ReadAllText(RepoPaths.File(parts)).Replace("\r\n", "\n");

    /// <summary>Prose with every whitespace run collapsed to one space, so a re-wrapped paragraph still matches.</summary>
    private static string Prose(string text) => Whitespace().Replace(text, " ");

    /// <summary>The block of one top-level compose service, up to the next service.</summary>
    private static string ComposeService(string compose, string name)
    {
        var start = compose.IndexOf($"\n  {name}:\n", StringComparison.Ordinal);
        Assert.True(start >= 0, $"compose.yml: service {name} not found");
        var next = ServiceHeader().Match(compose, start + 1 + name.Length + 4);
        return next.Success ? compose[start..next.Index] : compose[start..];
    }

    /// <summary>The block of one workflow job, up to the next job.</summary>
    private static string WorkflowJob(string workflow, string name)
    {
        var start = workflow.IndexOf($"\n  {name}:\n", StringComparison.Ordinal);
        Assert.True(start >= 0, $"workflow job {name} not found");
        var next = ServiceHeader().Match(workflow, start + 1 + name.Length + 4);
        return next.Success ? workflow[start..next.Index] : workflow[start..];
    }

    [Fact]
    public void Database_runs_without_a_binary_log_and_the_docs_say_why()
    {
        var db = ComposeService(Read("deploy", "compose.yml"), "db");
        Assert.Contains("\n      - --skip-log-bin\n", db, StringComparison.Ordinal);
        Assert.Contains("--skip-log-bin", Read("deploy", "restore-drill.sh"), StringComparison.Ordinal);

        var deploy = Read("docs", "deploy.md");
        Assert.Contains("### Database settings", deploy, StringComparison.Ordinal);
        Assert.Contains("There is no replica", deploy, StringComparison.Ordinal);
        Assert.Contains("Point-in-time replay is not possible", Prose(deploy), StringComparison.Ordinal);
        Assert.Contains("daily `mysqldump`", deploy, StringComparison.Ordinal);

        // The leftover binlog files need a one-time manual cleanup; MySQL no longer purges them with the log off.
        var runbooks = Read("docs", "runbooks.md");
        Assert.Contains("binlog.index", runbooks, StringComparison.Ordinal);
        Assert.Contains("SELECT @@log_bin;", runbooks, StringComparison.Ordinal);
        Assert.Contains("no point-in-time recovery", Prose(runbooks), StringComparison.Ordinal);
        Assert.True(File.Exists(RepoPaths.File("docs", "adr", "0013-mysql-without-binary-log.md")));
    }

    [Fact]
    public void Leftover_binlog_cleanup_is_a_post_deploy_step_and_comes_before_deleting_backups()
    {
        // The leftover files are useless, often the largest item, and MySQL no longer purges them: removing them is
        // a one-time step after the deploy that switched the log off, and the first disk-pressure step, before any
        // restore point (backups) or other still-useful data is deleted.
        var deploy = Prose(Read("docs", "deploy.md"));
        Assert.Contains("**One-time step after the first deploy with `--skip-log-bin`:**", deploy, StringComparison.Ordinal);
        Assert.Contains("step 1 of [runbooks.md, Disk pressure](runbooks.md#disk-pressure)", deploy, StringComparison.Ordinal);

        var section = Section(Read("docs", "runbooks.md"), "## Disk pressure", "## VM loss");
        var binlog = section.IndexOf("\n1. MySQL binary log files left from before", StringComparison.Ordinal);
        Assert.True(binlog > 0, "Disk pressure: the binlog cleanup must be step 1");
        Assert.True(binlog < section.IndexOf("binlog.index", StringComparison.Ordinal));
        var backups = section.IndexOf(". Backups: keep at least the newest two", StringComparison.Ordinal);
        Assert.True(backups > section.IndexOf("binlog.index", StringComparison.Ordinal), "the binlog cleanup must come before deleting backups");
        // Still guarded: only with the log off and the database stopped.
        Assert.True(section.IndexOf("SELECT @@log_bin;", StringComparison.Ordinal) < section.IndexOf("dc stop sideload-app db", StringComparison.Ordinal));
        Assert.True(section.IndexOf("dc stop sideload-app db", StringComparison.Ordinal) < section.IndexOf("rm -f /var/lib/sideload-mysql/binlog", StringComparison.Ordinal));
        // The steps are numbered 1..7 without a gap, and the cross-reference below the list follows the renumbering.
        var steps = Regex.Matches(section, @"(?m)^(\d)\. ").Select(m => int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        Assert.Equal(Enumerable.Range(1, 7), steps);
        Assert.Contains("by hand as in steps 4 and 5.", section, StringComparison.Ordinal);
        Assert.Contains("4. Publication generations beyond", section, StringComparison.Ordinal);
        Assert.Contains("5. Source snapshots under", section, StringComparison.Ordinal);
    }

    [Fact]
    public void Restore_block_proves_the_dump_decrypts_and_is_complete_before_it_drops_the_database()
    {
        // A mistyped old passphrase, a wrong file or a truncated dump must stop the block with the database untouched.
        var backup = Read("deploy", "backup.sh");
        Assert.Contains("\ndump_complete() { [[ \"$(plain_dump \"$1\" | tail -c 512)\" == *\"-- Dump completed\"* ]]; }\n", backup,
            StringComparison.Ordinal);
        Assert.Contains("dump_complete \"$tmp\" || fail", backup, StringComparison.Ordinal);

        var section = Section(Read("docs", "runbooks.md"), "## Database failure / restore", "## Disk pressure");
        var open = section.IndexOf("sudo bash -c '\n", StringComparison.Ordinal);
        Assert.True(open > 0, "restore block not found");
        var body = section[(open + "sudo bash -c '\n".Length)..section.IndexOf("\n'\n```", open, StringComparison.Ordinal)];
        // The block is one single-quoted bash -c argument: no quote of its own may end it early.
        Assert.DoesNotContain("'", body, StringComparison.Ordinal);
        var sha = body.IndexOf("sha256sum -c", StringComparison.Ordinal);
        var check = body.IndexOf("dump_complete \"$f\" || {", StringComparison.Ordinal);
        var drop = body.IndexOf("DROP DATABASE ipahub;", StringComparison.Ordinal);
        var load = body.IndexOf("plain_dump \"$f\" | db_root mysql ipahub", StringComparison.Ordinal);
        Assert.True(sha > 0 && check > sha, "the dump check follows the checksum");
        Assert.True(drop > check, "DROP DATABASE must come after the dump check");
        Assert.True(load > drop);
        Assert.Contains("exit 1; }", body[check..drop], StringComparison.Ordinal);
        Assert.Contains("`dump_complete` does", Prose(section), StringComparison.Ordinal);
    }

    [Fact]
    public void A_restore_says_post_dump_admin_changes_and_their_audit_rows_are_lost_and_takedowns_come_first()
    {
        // The audit log is a table of the same database: a restore loses it with the changes it recorded.
        var auditLog = Read("src", "IPAHub.Infrastructure", "Persistence", "AuditLog.cs");
        Assert.Contains("INSERT INTO AuditLogs", auditLog, StringComparison.Ordinal);
        var adr = Prose(Read("docs", "adr", "0013-mysql-without-binary-log.md"));
        Assert.DoesNotContain("from the audit trail", adr, StringComparison.Ordinal);
        Assert.Contains("so are their audit rows", adr, StringComparison.Ordinal);
        Assert.Contains("Takedowns come first", adr, StringComparison.Ordinal);

        Assert.Contains("lost together with their audit rows", Prose(Read("docs", "deploy.md")), StringComparison.Ordinal);

        var section = Prose(Section(Read("docs", "runbooks.md"), "## Database failure / restore", "## Disk pressure"));
        // Unlisted sources: a visibility change or a private feed address rotation or revocation since the dump is lost too.
        var reapply = section.IndexOf("4. After the restore, first re-apply every takedown, exclusion, source revocation, **visibility change and "
            + "private feed address rotation or revocation** made since the backup", StringComparison.Ordinal);
        Assert.True(reapply > 0, "restore step 4 must start with re-applying takedowns");
        Assert.True(reapply < section.IndexOf("Trigger a publication", StringComparison.Ordinal));
        Assert.Contains("neither are their audit rows", section, StringComparison.Ordinal);
        // The generations are evidence only if copied before the app starts: each publication prunes them by name.
        var raw = Section(Read("docs", "runbooks.md"), "## Database failure / restore", "## Disk pressure");
        var copy = raw.IndexOf("sudo cp -a /opt/sideload/data/publications/generations", StringComparison.Ordinal);
        Assert.True(copy > raw.IndexOf("dc stop sideload-app", StringComparison.Ordinal), "copy the generations once the app is stopped");
        Assert.True(copy < raw.IndexOf("dc up -d sideload-app", StringComparison.Ordinal), "copy the generations before the app starts again");
        Assert.Contains("is a candidate to check", section, StringComparison.Ordinal);
    }

    [Fact]
    public void Mysql_and_cloudflared_are_pinned_by_digest_with_the_version_tag_kept()
    {
        var compose = Read("deploy", "compose.yml");
        var mysql = MysqlImage().Match(compose);
        Assert.True(mysql.Success, "compose.yml: the db image default must be mysql:X.Y.Z@sha256:<64 hex>");
        Assert.Matches(CloudflaredImage(), compose);

        // setup.sh compares against, and the restore drill starts, the very same image.
        var setup = Read("deploy", "setup.sh");
        Assert.Contains("\nDEFAULT_MYSQL_IMAGE=" + mysql.Groups[1].Value + "\n", setup, StringComparison.Ordinal);

        // The workflows' MySQL service is the same image, and the deploy job accepts a pinned CLOUDFLARED_TAG.
        foreach (var wf in new[] { "ci.yml", "deploy.yml" })
            Assert.Contains("image: " + mysql.Groups[1].Value, Read(".github", "workflows", wf), StringComparison.Ordinal);
        Assert.Contains("(@sha256:[0-9a-f]{64})?$ ]] || fail \"CLOUDFLARED_TAG", Read(".github", "workflows", "deploy.yml"),
            StringComparison.Ordinal);
    }

    [Fact]
    public void Deploy_workflow_test_job_runs_the_vulnerable_package_gate_like_ci()
    {
        const string gate = "run: bash scripts/ci/vulnerable-packages.sh IPAHub.slnx";
        Assert.Contains(gate, WorkflowJob(Read(".github", "workflows", "ci.yml"), "build-test"), StringComparison.Ordinal);
        var test = WorkflowJob(Read(".github", "workflows", "deploy.yml"), "test");
        Assert.Contains(gate, test, StringComparison.Ordinal);
        // After the tests (it needs a restored solution), before the build and deploy jobs that depend on this one.
        Assert.True(test.IndexOf(gate, StringComparison.Ordinal) > test.IndexOf("dotnet restore", StringComparison.Ordinal));
        Assert.Contains("vulnerable-package gate", Read("docs", "deploy.md"), StringComparison.Ordinal);
    }

    [Fact]
    public void Deploy_doc_says_what_a_failed_deploy_leaves_in_env()
    {
        var deploy = Read("docs", "deploy.md");
        Assert.DoesNotContain("leaves the running app and `.env` exactly as they were", deploy, StringComparison.Ordinal);
        Assert.Contains("**Every other value in `.env` is already the new one.**", deploy, StringComparison.Ordinal);
        Assert.Contains("**Except a refused MySQL image change**", deploy, StringComparison.Ordinal);

        var setup = Read("deploy", "setup.sh");
        Assert.DoesNotContain("The running app and .env are unchanged.", setup, StringComparison.Ordinal);
        // Both refusal paths put the running image back before dying.
        Assert.Equal(2, RestoreThenDie().Matches(setup).Count);
    }

    [Fact]
    public void Root_password_rotation_keeps_redeploys_and_backups_working()
    {
        // backup.sh signs in with .env's value, passed on stdin, not the db container's creation-time environment.
        var backup = Read("deploy", "backup.sh");
        Assert.DoesNotContain("MYSQL_PWD=\"$MYSQL_ROOT_PASSWORD\"", backup, StringComparison.Ordinal);
        Assert.Contains("IFS= read -r MYSQL_PWD", backup, StringComparison.Ordinal);

        var runbooks = Read("docs", "runbooks.md");
        Assert.DoesNotContain("MYSQL_PWD=\"$MYSQL_ROOT_PASSWORD\"", runbooks, StringComparison.Ordinal);
        var row = RunbookRow(runbooks, "`MYSQL_ROOT_PASSWORD`");
        Assert.Contains("ALTER USER 'root'@'%'", row, StringComparison.Ordinal);
        Assert.Contains("dc up -d --no-deps db", row, StringComparison.Ordinal);
        Assert.Contains("recreates the db container", row, StringComparison.Ordinal);
    }

    [Fact]
    public void Backup_passphrase_rotation_keeps_older_backups_restorable()
    {
        var workflow = Read(".github", "workflows", "deploy.yml");
        Assert.Contains("BACKUP_PASSPHRASE_PREVIOUS: ${{ secrets.BACKUP_PASSPHRASE_PREVIOUS }}", workflow, StringComparison.Ordinal);
        // Written into .env when set: it is in the names of the loop that prints KEY='value' lines.
        var printBody = workflow.IndexOf("if [ -n \"${!name}\" ]; then printf", StringComparison.Ordinal);
        Assert.True(printBody > 0, "deploy.yml: the .env printing loop was not found");
        var printLoop = workflow[workflow.LastIndexOf("for name in", printBody, StringComparison.Ordinal)..printBody];
        Assert.Contains("BACKUP_PASSPHRASE_PREVIOUS", printLoop, StringComparison.Ordinal);
        // Optional: never in the required-secrets loop.
        var required = workflow.IndexOf("[ -n \"${!name}\" ] || fail", StringComparison.Ordinal);
        Assert.True(required > 0, "deploy.yml: the required-secrets loop was not found");
        Assert.DoesNotContain("BACKUP_PASSPHRASE",
            workflow[workflow.LastIndexOf("for name in", required, StringComparison.Ordinal)..required], StringComparison.Ordinal);

        Assert.Contains("BACKUP_PASSPHRASE_PREVIOUS", Read("deploy", "backup.sh"), StringComparison.Ordinal);
        Assert.Contains("--passphrase-stdin", Read("deploy", "restore-drill.sh"), StringComparison.Ordinal);
        Assert.Contains("| `BACKUP_PASSPHRASE_PREVIOUS` | secret | no |", Read("docs", "deploy.md"), StringComparison.Ordinal);
        var row = RunbookRow(Read("docs", "runbooks.md"), "`BACKUP_PASSPHRASE`");
        Assert.Contains("BACKUP_PASSPHRASE_PREVIOUS", row, StringComparison.Ordinal);
        Assert.Contains("Keep every old passphrase", row, StringComparison.Ordinal);
    }

    [Fact]
    public void Deploy_accepts_the_previous_backup_passphrase_without_a_current_one()
    {
        // Encryption turned off with older encrypted backups still around: backup.sh passphrase_for uses PREVIOUS as the
        // only candidate, so the deploy must not refuse it (scripts/test-deploy.sh restores such a backup).
        var workflow = Read(".github", "workflows", "deploy.yml");
        Assert.DoesNotContain("fail \"BACKUP_PASSPHRASE_PREVIOUS is set but BACKUP_PASSPHRASE is not\"", workflow, StringComparison.Ordinal);
        Assert.DoesNotMatch(@"BACKUP_PASSPHRASE_PREVIOUS[^\n]*\|\| fail", workflow);
        Assert.Contains("echo \"::notice::BACKUP_PASSPHRASE is not set", workflow, StringComparison.Ordinal);
        Assert.Contains("previous passphrase alone restores an old backup", Read("scripts", "test-deploy.sh"), StringComparison.Ordinal);
        Assert.Contains("Also valid without `BACKUP_PASSPHRASE`", Read("docs", "deploy.md"), StringComparison.Ordinal);
    }

    [Fact]
    public void Disk_pressure_steps_stay_inside_sideload_and_describe_both_settings_paths()
    {
        var runbooks = Read("docs", "runbooks.md");
        var start = runbooks.IndexOf("## Disk pressure", StringComparison.Ordinal);
        var section = runbooks[start..runbooks.IndexOf("## VM loss", start, StringComparison.Ordinal)];
        Assert.DoesNotContain("--vacuum", section, StringComparison.Ordinal);
        Assert.Contains("Do not vacuum the systemd journal", section, StringComparison.Ordinal);
        Assert.Contains("**Today** both are configuration values", section, StringComparison.Ordinal);
        Assert.Contains("is stored but nothing reads it", section, StringComparison.Ordinal);
        Assert.Contains("**Once a release lists them in admin UI -> Settings**", section, StringComparison.Ordinal);
        Assert.DoesNotContain("lower `Publication:KeepGenerations`.", section, StringComparison.Ordinal);
    }

    [Fact]
    public void Privacy_notice_names_the_operator_and_the_report_form_without_placeholders_or_email()
    {
        var privacy = Read("docs", "privacy-and-rights.md");
        Assert.DoesNotContain("[operator]", privacy, StringComparison.Ordinal);
        Assert.Contains("**Operator:** WACNS.", privacy, StringComparison.Ordinal);
        Assert.Contains("https://sideload.wacns.com/transparency", privacy, StringComparison.Ordinal);
        Assert.DoesNotMatch(EmailAddress(), privacy);
    }

    public static readonly TheoryData<string, string> DeviationAdrs = new()
    {
        { "0008-minimal-apis-instead-of-controllers.md", "ASP.NET Core controllers" },
        { "0009-safefetcher-own-httpclient.md", "IHttpClientFactory" },
        { "0010-no-polly-retries-in-jobs.md", "Polly" },
        { "0011-no-bounded-channels.md", "bounded Channels" },
        { "0012-in-process-monitoring.md", "Monitoring" },
    };

    [Theory]
    [MemberData(nameof(DeviationAdrs))]
    public void Each_deviation_from_the_spec_stack_has_an_adr(string file, string specTerm)
    {
        var adr = Read("docs", "adr", file);
        Assert.Matches(@"^# ADR \d{4}: ", adr);
        Assert.Contains("- Status: accepted", adr, StringComparison.Ordinal);
        Assert.Contains("## Decision", adr, StringComparison.Ordinal);
        Assert.Contains("## Consequences", adr, StringComparison.Ordinal);
        // It names what the spec asked for (spec §3/§4), so the deviation is traceable.
        Assert.Contains(specTerm, adr, StringComparison.Ordinal);
        Assert.Contains(specTerm, Read("docs", "spec.md"), StringComparison.Ordinal);
    }

    /// <summary>The text from <paramref name="heading"/> up to <paramref name="next"/>.</summary>
    private static string Section(string text, string heading, string next)
    {
        var start = text.IndexOf(heading, StringComparison.Ordinal);
        Assert.True(start >= 0, $"{heading} not found");
        var end = text.IndexOf(next, start + heading.Length, StringComparison.Ordinal);
        Assert.True(end > start, $"{next} not found after {heading}");
        return text[start..end];
    }

    private static string RunbookRow(string runbooks, string firstCell)
    {
        var line = runbooks.Split('\n').SingleOrDefault(l => l.StartsWith("| " + firstCell + " |", StringComparison.Ordinal));
        Assert.NotNull(line);
        return line;
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    [GeneratedRegex(@"\n  [a-z][a-z0-9-]*:\n")]
    private static partial Regex ServiceHeader();

    [GeneratedRegex(@"image: \$\{MYSQL_IMAGE:-(mysql:\d+\.\d+\.\d+@sha256:[0-9a-f]{64})\}\n")]
    private static partial Regex MysqlImage();

    [GeneratedRegex(@"image: cloudflare/cloudflared:\$\{CLOUDFLARED_TAG:-\d{4}\.\d{1,2}\.\d{1,3}@sha256:[0-9a-f]{64}\}\n")]
    private static partial Regex CloudflaredImage();

    [GeneratedRegex(@"restore_mysql_image ""\$db_image""\n\s+die ")]
    private static partial Regex RestoreThenDie();

    [GeneratedRegex(@"[A-Za-z0-9._%+-]+@[A-Za-z0-9-]+\.[A-Za-z]{2,}")]
    private static partial Regex EmailAddress();
}
