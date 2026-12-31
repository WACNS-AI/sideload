using System.Text;
using System.Text.RegularExpressions;
using IPAHub.Contracts.Admin;
using IPAHub.Domain;
using IPAHub.Infrastructure.Admin;
using IPAHub.Infrastructure.Identity;
using IPAHub.Infrastructure.Operations;
using IPAHub.Infrastructure.ReadModels;

namespace IPAHub.UnitTests.AdminUi;

/// <summary>
/// The admin UI (wwwroot/admin/js/contract.js), the Contracts constants (AdminContracts.cs) and the server-side sources of
/// the same values must agree exactly: JavaScript cannot import C#, so this test is what keeps them in step.
/// </summary>
public partial class AdminContractParityTests
{
    private static readonly string Contract = AdminUiFiles.Read("js/contract.js");

    public static TheoryData<string, string[]> ContractLists() => new()
    {
        { "moderationTargetTypes", ModerationTargetTypes.All.ToArray() },
        { "moderationActions", ModerationActions.All.ToArray() },
        { "bulkActions", SourceBulkActions.All.ToArray() },
        { "bulkActionsWithValue", SourceBulkActions.WithValue.ToArray() },
        { "reportStates", ReportStates.All.ToArray() },
        { "reportClosedStates", ReportStates.Closed.ToArray() },
        { "reportKinds", ReportKinds.All.ToArray() },
        { "reportTargetTypes", ReportTargetTypes.All.ToArray() },
        { "incidentStates", IncidentStates.All.ToArray() },
        { "incidentSeverities", IncidentSeverities.All.ToArray() },
        { "backupStates", BackupStates.All.ToArray() },
        { "restoreStatuses", RestoreStatuses.All.ToArray() },
        { "apiKeyScopes", ApiKeyScopeNames.All.ToArray() },
        { "notificationKinds", NotificationChannelKinds.All.ToArray() },
        { "loginErrors", LoginErrors.All.ToArray() },
        { "authErrors", AuthErrors.All.ToArray() },
        { "listingEligibilities", ListingEligibilities.All.ToArray() },
        { "sourceSettingsKeys", SourceSettingsKeys.All.ToArray() },
    };

    public static TheoryData<string, string[]> DomainEnums() => new()
    {
        { "sourceStatuses", Enum.GetNames<SourceStatus>() },
        { "trustStates", Enum.GetNames<TrustState>() },
        { "rightsStates", Enum.GetNames<RightsState>() },
        { "sourceFormats", Enum.GetNames<SourceFormat>() },
        { "modifications", Enum.GetNames<ModificationType>() },
        { "provenanceStates", Enum.GetNames<ProvenanceState>() },
        { "categories", Enum.GetNames<AppCategory>() },
        { "linkStates", Enum.GetNames<LinkState>() },
        { "jobStates", Enum.GetNames<JobState>() },
        { "jobTypes", Enum.GetNames<JobType>() },
        { "candidateStates", Enum.GetNames<CandidateState>() },
        { "publicationStates", Enum.GetNames<PublicationState>() },
        { "listingEligibilities", Enum.GetNames<Eligibility>() },
    };

    public static TheoryData<string, string[]> ContractMaps() => new()
    {
        { "moderationActionInfo", ModerationActions.All.ToArray() },
        { "moderationTargetInfo", ModerationTargetTypes.All.ToArray() },
        { "bulkActionInfo", SourceBulkActions.All.ToArray() },
        { "reportStateHelp", ReportStates.Closed.ToArray() },
        { "reportTargetModeration", ReportTargetTypes.All.ToArray() },
        { "apiKeyScopeHelp", ApiKeyScopeNames.All.ToArray() },
        { "loginErrorMessages", LoginErrors.All.ToArray() },
        { "authErrorMessages", AuthErrors.All.ToArray() },
    };

    [Theory]
    [MemberData(nameof(ContractLists))]
    public void Ui_value_lists_equal_the_contract_constants(string name, string[] expected) => Assert.Equal(expected, JsList(name));

    [Theory]
    [MemberData(nameof(DomainEnums))]
    public void Ui_enum_lists_equal_the_domain_enums(string name, string[] expected) => Assert.Equal(expected.Order(), JsList(name).Order());

    [Theory]
    [MemberData(nameof(ContractMaps))]
    public void Ui_label_maps_cover_exactly_the_contract_values(string name, string[] expected) => Assert.Equal(expected.Order(), JsMapKeys(name).Order());

    [Fact]
    public void Ui_limits_and_fixed_strings_equal_the_contract()
    {
        Assert.Equal(AdminLimits.ReasonMin, JsInt("reasonMinLength"));
        Assert.Equal(AdminLimits.ReasonMax, JsInt("reasonMaxLength"));
        Assert.Equal(AdminLimits.NameMax, JsInt("nameMaxLength"));
        Assert.Equal(AdminLimits.PollOverrideMin, JsInt("pollOverrideMin"));
        Assert.Equal(AdminLimits.PollOverrideMax, JsInt("pollOverrideMax"));
        Assert.Equal(AdminLimits.SettingValueMax, JsInt("settingValueMax"));
        Assert.Equal(AdminLimits.SourceSettingsMaxBytes, JsInt("sourceSettingsMaxBytes"));
        Assert.Equal(AdminLimits.SourceSettingsTextMax, JsInt("sourceSettingsTextMax"));
        Assert.Equal(AdminLimits.SourceSettingsSubtitleMax, JsInt("sourceSettingsSubtitleMax"));
        Assert.Equal(AdminLimits.PageLimitDefault, JsInt("pageLimit"));
        Assert.Equal(PasswordRules.MinLength, JsInt("passwordMinLength"));
        Assert.Equal(PasswordRules.MaxLength, JsInt("passwordMaxLength"));
        Assert.Equal(AuthErrors.PasswordChangeRequired, JsString("passwordChangeRequiredCode"));
        Assert.Equal(SettingValues.Hidden, JsString("hiddenSettingValue"));
        Assert.Equal(ReportStates.Open, JsString("reportOpenState"));
        Assert.Equal(IncidentStates.Open, JsString("incidentOpenState"));
        Assert.Equal([nameof(SourceFormat.GitHubReleases), nameof(SourceFormat.GitLabReleases)], JsList("sourceSettingsFormats"));
        Assert.Equal(Enum.GetNames<Role>().Order(), JsList("roles").Order());
    }

    [Fact]
    public void Ui_report_target_mapping_equals_the_contract_mapping()
    {
        var block = JsBlock("reportTargetModeration");
        foreach (var target in ReportTargetTypes.All)
        {
            var mapped = Regex.Match(block, "\\b" + Regex.Escape(target) + ": '([a-z]+)'");
            Assert.True(mapped.Success, target);
            Assert.Equal(ReportTargetTypes.ModerationTarget(target), mapped.Groups[1].Value);
            Assert.Contains(mapped.Groups[1].Value, ModerationTargetTypes.All);
        }

        Assert.Null(ReportTargetTypes.ModerationTarget("planet"));
    }

    [Fact]
    public void Contract_constants_equal_the_server_side_sources_of_the_same_values()
    {
        Assert.Equal(ApiKeyScopes.All, ApiKeyScopeNames.All);
        Assert.Equal(PublicSubmissions.ReportKinds, ReportKinds.All);
        Assert.Equal(PublicSubmissions.ReportTargets.Order(), ReportTargetTypes.All.Order());
        Assert.Equal(Enum.GetNames<ChannelKind>(), NotificationChannelKinds.All);
        Assert.Equal(Enum.GetNames<IncidentSeverity>(), IncidentSeverities.All);
        Assert.Equal(Enum.GetNames<Eligibility>().Order(), ListingEligibilities.All.Order());
        Assert.Equal(AdminOperationsService.HiddenValue, SettingValues.Hidden);
        Assert.Equal(AdminCursor.DefaultLimit, AdminLimits.PageLimitDefault);
        Assert.Equal(AdminValidation.PollOverrideMin, AdminLimits.PollOverrideMin);
        Assert.Equal(AdminValidation.ReasonMin, AdminLimits.ReasonMin);
        Assert.Equal(PasswordService.MinLength, PasswordRules.MinLength);
        Assert.Equal(PasswordService.MaxLength, PasswordRules.MaxLength);
        Assert.Equal(ReportStates.All, ReportStates.Closed.Prepend(ReportStates.Open));
    }

    [Fact]
    public void Admin_scripts_use_no_retired_or_guessed_names()
    {
        var all = string.Join("\n", AdminUiFiles.ScriptFiles().Select(File.ReadAllText));
        foreach (var gone in new[] { "VersionSource", "apiKeyScopeSuggestions", "codeFields", "uriFields", "secretFields", "NOT FIXED BY THE CONTRACT" })
            Assert.DoesNotContain(gone, all, StringComparison.Ordinal);
        // Auth routes come from C.auth only.
        foreach (var script in AdminUiFiles.ScriptFiles().Where(f => !f.EndsWith("contract.js", StringComparison.Ordinal)))
            Assert.DoesNotContain("'/auth/", File.ReadAllText(script), StringComparison.Ordinal);
        Assert.Contains("'/admin/catalog/unmerge'", AdminUiFiles.Read("js/pages/catalog.js"), StringComparison.Ordinal);
        Assert.Contains("'/admin/catalog/apps/' + id", AdminUiFiles.Read("js/pages/catalog.js"), StringComparison.Ordinal);
        Assert.Contains("password: v.password, code:", AdminUiFiles.Read("js/pages/mfa.js"), StringComparison.Ordinal);
        // Settings: the registry routes (PUT save, POST reset) replaced PATCH /admin/settings and its "expectedVersion: 0" create.
        Assert.Contains("IH.api('PUT', C.settings.save,", AdminUiFiles.Read("js/pages/settings.js"), StringComparison.Ordinal);
        Assert.DoesNotContain("'PATCH'", AdminUiFiles.Read("js/pages/settings.js"), StringComparison.Ordinal);
        Assert.Contains("IH.api('POST', C.auth.password, { body: body })", AdminUiFiles.Read("js/pages/account.js"), StringComparison.Ordinal);
        Assert.Contains("password: '/auth/password'", Contract, StringComparison.Ordinal);
        Assert.Contains("settingsJson", AdminUiFiles.Read("js/pages/sources.js"), StringComparison.Ordinal);
        // Server-side filters: the list pages pass their filters as query parameters instead of filtering loaded rows.
        Assert.DoesNotContain("filter:", AdminUiFiles.Read("js/pages/audit.js"), StringComparison.Ordinal);
        Assert.DoesNotContain("filter:", AdminUiFiles.Read("js/pages/reports.js"), StringComparison.Ordinal);
        Assert.DoesNotContain("filter:", AdminUiFiles.Read("js/pages/incidents.js"), StringComparison.Ordinal);
        Assert.Contains("kind: kindSel.value", AdminUiFiles.Read("js/pages/reports.js"), StringComparison.Ordinal);
    }

    private static string[] JsList(string name)
    {
        var m = new Regex("\\b" + Regex.Escape(name) + ": Object\\.freeze\\(\\[([^\\]]*)\\]\\)").Match(Contract);
        if (!m.Success) m = new Regex("var " + Regex.Escape(name) + " = Object\\.freeze\\(\\[([^\\]]*)\\]\\)").Match(Contract);
        Assert.True(m.Success, "contract.js has no list " + name);
        return QuotedString().Matches(m.Groups[1].Value).Select(x => x.Groups[1].Value).ToArray();
    }

    private static int JsInt(string name)
    {
        var m = new Regex("\\b" + Regex.Escape(name) + ": (\\d+),").Match(Contract);
        Assert.True(m.Success, "contract.js has no number " + name);
        return int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
    }

    private static string JsString(string name)
    {
        var m = new Regex("\\b" + Regex.Escape(name) + ": '([^']*)'").Match(Contract);
        Assert.True(m.Success, "contract.js has no string " + name);
        return m.Groups[1].Value;
    }

    /// <summary>The text of <c>name: freezeMap({ ... })</c> between its outer braces.</summary>
    private static string JsBlock(string name)
    {
        var marker = name + ": freezeMap({";
        var start = Contract.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(start >= 0, "contract.js has no map " + name);
        var depth = 0;
        var inString = false;
        for (var i = start + marker.Length - 1; i < Contract.Length; i++)
        {
            var ch = Contract[i];
            if (ch == '\'' && Contract[i - 1] != '\\') inString = !inString;
            if (inString) continue;
            if (ch == '{') depth++;
            else if (ch == '}' && --depth == 0) return Contract[(start + marker.Length)..i];
        }

        throw new InvalidOperationException("Unbalanced map " + name);
    }

    /// <summary>Top-level keys of a freezeMap block (nested objects are skipped).</summary>
    private static string[] JsMapKeys(string name)
    {
        var block = JsBlock(name);
        var top = new StringBuilder();
        var depth = 0;
        var inString = false;
        for (var i = 0; i < block.Length; i++)
        {
            var ch = block[i];
            if (ch == '\'' && (i == 0 || block[i - 1] != '\\')) inString = !inString;
            if (!inString && ch == '{') depth++;
            if (depth == 0) top.Append(ch);
            if (!inString && ch == '}') depth--;
        }

        return MapKey().Matches(top.ToString()).Select(m => m.Groups[1].Value).ToArray();
    }

    [GeneratedRegex("'([^']*)'")]
    private static partial Regex QuotedString();

    [GeneratedRegex("(?:^|[,\\n])\\s*'?([A-Za-z_.-]+)'?:")]
    private static partial Regex MapKey();
}
