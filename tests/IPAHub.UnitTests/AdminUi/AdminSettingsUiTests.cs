using System.Net;
using System.Text.RegularExpressions;
using IPAHub.Contracts.Admin;

namespace IPAHub.UnitTests.AdminUi;

/// <summary>Settings routes and value lists of contract.js (src/IPAHub.Contracts/SettingsContracts.cs).</summary>
public partial class AdminContractParityTests
{
    /// <summary>The settings contract: SettingDefinitionDto.Type, .Source and .Applies, all sent as strings.</summary>
    [Fact]
    public void Ui_settings_value_lists_equal_the_settings_contract()
    {
        Assert.Equal(["int", "long", "double", "bool", "string", "enum", "duration-seconds"], JsList("settingTypes"));
        Assert.Equal(["default", "config", "db"], JsList("settingSources"));
        Assert.Equal(["live", "restart"], JsList("settingApplies"));
        Assert.Equal(JsList("settingSources").Order(), JsMapKeys("settingSourceInfo").Order());
    }

    [Fact]
    public void Ui_settings_routes_equal_the_settings_contract()
    {
        var block = Contract[Contract.IndexOf("settings: Object.freeze({", StringComparison.Ordinal)..];
        block = block[..block.IndexOf("})", StringComparison.Ordinal)];
        Assert.Contains("page: '/admin/settings',", block, StringComparison.Ordinal);
        Assert.Contains("save: '/admin/settings',", block, StringComparison.Ordinal);
        Assert.Contains("reset: '/admin/settings/reset',", block, StringComparison.Ordinal);
        Assert.Contains("restart: '/admin/system/restart'", block, StringComparison.Ordinal);
        Assert.True(JsInt("restartPollFirstMs") > 0 && JsInt("restartPollMs") > 0);
        Assert.True(JsInt("restartPollMaxMs") >= 60000, "Give a restart at least a minute before saying it did not come back.");
    }
}

/// <summary>
/// The settings page (settings.html, js/pages/settings.js) built against the settings contract: grouped, searchable rows;
/// a control per type; owner-only save with a reason and 409 handling; reset; and the restart banner.
/// </summary>
public partial class AdminSettingsPageTests
{
    private static string Script => StripComments(AdminUiFiles.Read("js/pages/settings.js"));

    private static string Html => AdminUiFiles.Read("settings.html");

    /// <summary>Every field the page reads, in camelCase as the API serializes them.</summary>
    private static readonly Dictionary<string, string[]> DtoFields = new(StringComparer.Ordinal)
    {
        ["SettingDefinitionDto"] =
        [
            "key", "group", "label", "description", "type", "defaultValue", "min", "max", "allowedValues", "applies", "currentValue", "source",
            "version", "updatedAt", "updatedBy", "sensitive", "ownerOnly",
        ],
        ["SettingsPageDto"] = ["settings", "restartPending", "restartPendingKeys"],
    };

    [Fact]
    public void Page_has_a_labelled_search_box_a_restart_region_and_the_group_container()
    {
        var html = Html;
        Assert.Contains("<label for=\"settings-search\">Search settings</label>", html, StringComparison.Ordinal);
        Assert.Contains("<input id=\"settings-search\" name=\"q\" type=\"search\"", html, StringComparison.Ordinal);
        Assert.Contains("role=\"search\"", html, StringComparison.Ordinal);
        Assert.Contains("<div id=\"settings-restart\" aria-live=\"polite\"></div>", html, StringComparison.Ordinal);
        Assert.Contains("<div id=\"settings-groups\"></div>", html, StringComparison.Ordinal);
        Assert.Contains("<link rel=\"stylesheet\" href=\"/admin/css/settings.css\">", html, StringComparison.Ordinal);
        // Keys come from the server registry now: there is no "New setting" for arbitrary keys any more.
        Assert.DoesNotContain("btn-new-setting", html, StringComparison.Ordinal);
        Assert.DoesNotContain("New setting", Script, StringComparison.Ordinal);
    }

    [Fact]
    public void Uses_only_the_contract_routes_and_request_shapes()
    {
        var js = Script;
        Assert.Contains("IH.api('GET', C.settings.page)", js, StringComparison.Ordinal);
        Assert.Contains("IH.api('PUT', C.settings.save, { body: { key: def.key, value: value, expectedVersion: expected, reason: v.reason } })", js, StringComparison.Ordinal);
        Assert.Contains("IH.api('POST', C.settings.reset, { body: { key: def.key, expectedVersion: expected, reason: v.reason } })", js, StringComparison.Ordinal);
        Assert.Contains("IH.api('POST', C.settings.restart, { body: { reason: v.reason } })", js, StringComparison.Ordinal);
        // Routes live in contract.js only; the old PATCH is gone.
        Assert.DoesNotContain("'/admin/", js, StringComparison.Ordinal);
        Assert.DoesNotContain("PATCH", js, StringComparison.Ordinal);
        // ExpectedVersion is the row's Version (0 while nothing is stored), never a guess.
        Assert.Contains("var expected = def.version || 0;", js, StringComparison.Ordinal);
    }

    /// <summary>The variable that holds each record in settings.js: a row's SettingDefinitionDto is "def", the raw
    /// SettingsPageDto is "p" (readPage). A bare ".min" or ".type" would also match props.min or control.type.</summary>
    private static readonly Dictionary<string, string> DtoReceivers = new(StringComparer.Ordinal)
    {
        ["SettingDefinitionDto"] = "def",
        ["SettingsPageDto"] = "p",
    };

    /// <summary>The records the page reads and sends, by name in IPAHub.Contracts.Admin, with their camelCase fields.</summary>
    private static Dictionary<string, string[]> ContractRecords() => new(DtoFields, StringComparer.Ordinal)
    {
        ["SaveSettingRequest"] = ["key", "value", "expectedVersion", "reason"],
        ["ResetSettingRequest"] = ["key", "expectedVersion", "reason"],
        ["RestartRequest"] = ["reason"],
    };

    /// <summary>A contract record by its full name, so a renamed, moved or nested record is not found.</summary>
    private static Type? ContractRecord(string name) => typeof(AdminLimits).Assembly.GetType("IPAHub.Contracts.Admin." + name, throwOnError: false);

    private static string[] CamelCaseProperties(Type type) =>
        type.GetProperties().Where(p => p.Name != "EqualityContract").Select(p => char.ToLowerInvariant(p.Name[0]) + p.Name[1..]).ToArray();

    [Fact]
    public void Reads_every_field_of_the_settings_dtos()
    {
        var js = Script;
        foreach (var (dto, fields) in DtoFields)
        {
            foreach (var field in fields)
                Assert.Matches(new Regex("\\b" + DtoReceivers[dto] + "\\." + Regex.Escape(field) + "\\b"), js);
        }
    }

    [Fact]
    public void The_field_check_ignores_other_objects_with_the_same_property_names()
    {
        // Regression guard: props.min and control.type must not count as reading SettingDefinitionDto.Min and .Type.
        var definition = new Regex("\\b" + DtoReceivers["SettingDefinitionDto"] + "\\.min\\b");
        Assert.DoesNotMatch(definition, "props.min = 1; control.type = 'x';");
        Assert.Matches(definition, "bound(def.min)");
    }

    /// <summary>The settings contract records must exist under their exact names and have exactly the fields the page
    /// reads and sends. A missing or renamed record fails instead of being skipped.</summary>
    [Fact]
    public void Dto_fields_match_the_contract_records()
    {
        foreach (var (name, fields) in ContractRecords())
        {
            var type = ContractRecord(name);
            Assert.True(type is not null, "IPAHub.Contracts.Admin." + name + " is missing (src/IPAHub.Contracts/SettingsContracts.cs).");
            Assert.Equal(fields.Order(StringComparer.Ordinal), CamelCaseProperties(type).Order(StringComparer.Ordinal));
        }
    }

    [Fact]
    public void The_record_lookup_finds_only_the_exact_full_name()
    {
        // Regression guard for the check itself: a record that is not there, or one only matching by short name
        // elsewhere, is null rather than silently skipped or matched.
        Assert.Null(ContractRecord("SettingDefinition"));
        Assert.Null(ContractRecord("SettingsPageDtoRenamed"));
        Assert.Null(typeof(AdminLimits).Assembly.GetType("IPAHub.Contracts.SettingDefinitionDto", throwOnError: false));
        Assert.Equal(typeof(AdminLimits), ContractRecord(nameof(AdminLimits)));
        Assert.Equal(new[] { "expectedVersion", "key" }, CamelCaseProperties(typeof(SampleRecord)).Order(StringComparer.Ordinal));
    }

    private sealed record SampleRecord(string Key, int ExpectedVersion);

    [Fact]
    public void Has_a_control_for_every_setting_type()
    {
        var js = Script;
        Assert.Contains("var integerTypes = ['int', 'long', 'duration-seconds'];", js, StringComparison.Ordinal);
        Assert.Contains("def.type === 'bool'", js, StringComparison.Ordinal);
        Assert.Contains("def.type === 'double'", js, StringComparison.Ordinal);
        Assert.Contains("def.type === 'enum'", js, StringComparison.Ordinal);
        Assert.Contains("def.type === 'string'", js, StringComparison.Ordinal);
        Assert.Contains("def.type === 'duration-seconds'", js, StringComparison.Ordinal);
        // number inputs carry min/max; enums and restricted strings are a select of the allowed values; bool is a switch.
        Assert.Contains("props.type = 'number';", js, StringComparison.Ordinal);
        Assert.Contains("props.min = IH.isBlank(def.min) ? null : def.min;", js, StringComparison.Ordinal);
        Assert.Contains("props.max = IH.isBlank(def.max) ? null : def.max;", js, StringComparison.Ordinal);
        Assert.Contains("h('select', {", js, StringComparison.Ordinal);
        Assert.Contains("type: 'checkbox', role: 'switch'", js, StringComparison.Ordinal);
        // Every row control is labelled by the setting's label and described by its description and error.
        Assert.Contains("h('label', { 'for': inputId, text: def.label })", js, StringComparison.Ordinal);
        Assert.Contains("row.ctrl = buildControl(def, inputId, describedBy);", js, StringComparison.Ordinal);
    }

    [Fact]
    public void Rows_show_default_source_restart_badge_and_last_change()
    {
        var js = Script;
        Assert.Contains("metaItem('Default', shownValue(def, def.defaultValue))", js, StringComparison.Ordinal);
        Assert.Contains("metaItem('Last changed', changed)", js, StringComparison.Ordinal);
        Assert.Contains("text: 'Source: ' + info.label", js, StringComparison.Ordinal);
        Assert.Contains("def.applies === 'restart' ? h('span', { 'class': 'badge ih-badge ih-badge-warning', text: 'Applies after restart' })", js, StringComparison.Ordinal);
        Assert.Contains("def.updatedBy ? ' by ' + def.updatedBy : null", js, StringComparison.Ordinal);
    }

    [Fact]
    public void Groups_are_collapsible_disclosure_buttons_and_the_search_filters_rows()
    {
        var js = Script;
        Assert.Contains("h('button', { type: 'button', 'class': 'ih-settings-toggle', 'aria-expanded': 'false', 'aria-controls': panelId }", js, StringComparison.Ordinal);
        Assert.Contains("group.toggle.setAttribute('aria-expanded', open ? 'true' : 'false');", js, StringComparison.Ordinal);
        Assert.Contains("group.panel.hidden = !open;", js, StringComparison.Ordinal);
        Assert.Contains("row.haystack = [def.group, def.key, def.label, def.description].join('\\n').toLowerCase();", js, StringComparison.Ordinal);
        Assert.Contains("$(search).on('input', applyFilter);", js, StringComparison.Ordinal);
    }

    [Fact]
    public void Only_owners_get_controls_and_everyone_else_sees_values_read_only()
    {
        var js = Script;
        Assert.Contains("var canEdit = IH.can('owner');", js, StringComparison.Ordinal);
        Assert.Contains("row.ctrl = null;\n        if (canEdit) {", js, StringComparison.Ordinal);
        Assert.Contains("h('span', { 'class': 'ih-setting-current-label', text: 'Current value:' }), shownValue(def, def.currentValue)", js, StringComparison.Ordinal);
        Assert.Contains("if (canEdit) box.appendChild(IH.button('Restart Sideload now'", js, StringComparison.Ordinal);
        Assert.Contains("if (canEdit) $(row.el).on('submit'", js, StringComparison.Ordinal);
    }

    [Fact]
    public void Save_and_reset_need_a_reason_and_a_conflict_reloads_the_row_with_the_newer_value()
    {
        var js = Script;
        // formDialog and confirmAction add the required reason field unless told not to.
        Assert.DoesNotContain("requireReason: false", js, StringComparison.Ordinal);
        Assert.Contains("IH.formDialog({", js, StringComparison.Ordinal);
        Assert.Equal(2, Regex.Count(js, Regex.Escape("IH.confirmAction({"))); // reset and restart
        // Both save and reset handle 409 the same way: fetch, show the newer value in the row and the dialog, keep it open.
        Assert.Equal(2, Regex.Count(js, Regex.Escape("if (err.status !== 409) throw err;")));
        Assert.Contains("var newer = findSetting(page.settings, row.def.key);", js, StringComparison.Ordinal);
        Assert.Contains("row.def = newer;\n          renderRow(row);", js, StringComparison.Ordinal);
        Assert.Contains("'It is now ', shownValue(newer, newer.currentValue)", js, StringComparison.Ordinal);
        Assert.Contains("return { keepOpen: true };", js, StringComparison.Ordinal);
        Assert.Contains("expected = newer.version || 0;", js, StringComparison.Ordinal);
        // Reset is offered only when a value is stored here.
        Assert.Contains("if (def.source === 'db') {", js, StringComparison.Ordinal);
    }

    [Fact]
    public void Sensitive_values_are_never_shown_or_prefilled()
    {
        var js = Script;
        Assert.Contains("if (def.sensitive) return h('span', { 'class': 'ih-muted' }, IH.icon('Lock'), ' Hidden');", js, StringComparison.Ordinal);
        Assert.Contains("control.value = def.sensitive ? '' : normalize(def, def.currentValue);", js, StringComparison.Ordinal);
        Assert.Contains("props.type = 'password';", js, StringComparison.Ordinal);
        Assert.Contains("props.autocomplete = 'new-password';", js, StringComparison.Ordinal);
    }

    [Fact]
    public void Sensitive_bool_and_choice_settings_start_with_nothing_chosen_and_need_a_choice()
    {
        var js = Script;
        var build = js[js.IndexOf("function buildControl(", StringComparison.Ordinal)..];
        build = build[..build.IndexOf("IH.page(", StringComparison.Ordinal)];
        // The sensitive branch comes before the bool switch and the allowed-values select, so neither ever sees a secret.
        const string sensitiveChoice = "if (def.sensitive && (def.type === 'bool' || list)) {";
        var at = build.IndexOf(sensitiveChoice, StringComparison.Ordinal);
        Assert.True(at >= 0, "buildControl has no branch for sensitive bool and choice settings.");
        Assert.True(at < build.IndexOf("if (def.type === 'bool') {", StringComparison.Ordinal), "A sensitive bool would get the switch, set from the hidden value.");
        Assert.True(at < build.IndexOf("if (list) {", StringComparison.Ordinal), "A sensitive choice would get the select of allowed values.");
        var branch = build[at..build.IndexOf("if (def.type === 'bool') {", StringComparison.Ordinal)];
        Assert.Contains("control.appendChild(h('option', { value: '', text: 'Choose a new value' }));", branch, StringComparison.Ordinal);
        Assert.Contains("(def.type === 'bool' ? ['true', 'false'] : list).forEach(", branch, StringComparison.Ordinal);
        Assert.Contains("control.value = '';", branch, StringComparison.Ordinal);
        Assert.DoesNotContain("currentValue", branch, StringComparison.Ordinal);
        Assert.DoesNotContain("checked", branch, StringComparison.Ordinal);
        // No sensitive setting is preselected to the first allowed value any more.
        Assert.DoesNotContain("list[0]", js, StringComparison.Ordinal);
        // An unchosen bool stays '' (it used to become "false") so validate() rejects it instead of sending Off.
        Assert.Contains("if (def.type === 'bool') return String(value).trim() === '' ? '' : isTrue(value) ? 'true' : 'false';", js, StringComparison.Ordinal);
        Assert.Contains("return (def.type === 'bool' || list ? 'Choose the new value.' : 'Enter the new value.') + ' To go back to the default, use Reset to default.';", js, StringComparison.Ordinal);
        var validate = js[js.IndexOf("function validate(", StringComparison.Ordinal)..];
        Assert.True(validate.IndexOf("if (def.sensitive && value === '')", StringComparison.Ordinal) < validate.IndexOf("if (def.type === 'bool')", StringComparison.Ordinal),
            "The empty-secret check must run before the bool and list checks.");
    }

    [Fact]
    public void Restart_is_confirmed_explaining_the_downtime_and_waits_for_the_app_to_return()
    {
        var js = Script;
        var restart = js[js.IndexOf("function restart()", StringComparison.Ordinal)..];
        Assert.Contains("title: 'Restart Sideload'", restart, StringComparison.Ordinal);
        Assert.Contains("unavailable for a few seconds", restart, StringComparison.Ordinal);
        Assert.Contains(".then(function (r) { if (r) waitForRestart(); });", restart, StringComparison.Ordinal);
        Assert.Contains("window.setTimeout(tick, C.restartPollFirstMs);", js, StringComparison.Ordinal);
        Assert.Contains("window.setTimeout(tick, C.restartPollMs);", js, StringComparison.Ordinal);
        // Only an answer with RestartPending false proves the new process is up. Errors (429, a 500 or 503 while the old
        // process drains, a network blip) keep polling: there is no "seen down, so the next answer is the new process".
        var wait = js[js.IndexOf("function waitForRestart()", StringComparison.Ordinal)..];
        wait = wait[..wait.IndexOf("function next()", StringComparison.Ordinal)];
        Assert.Contains("if (p && p.restartPending === false) { window.location.reload(); return; }", wait, StringComparison.Ordinal);
        Assert.Contains("if (err.status === 401) { window.location.reload(); return; }", wait, StringComparison.Ordinal);
        Assert.Equal(2, Regex.Count(wait, Regex.Escape("window.location.reload()")));
        Assert.DoesNotContain("seenDown", js, StringComparison.Ordinal);
        Assert.DoesNotContain("!readPage(p).restartPending", js, StringComparison.Ordinal);
        Assert.Contains("var restartDownStatuses = [0, 502, 503, 504];", js, StringComparison.Ordinal);
        Assert.Contains("if (restartDownStatuses.indexOf(err.status) >= 0) answered = false;", wait, StringComparison.Ordinal);
        // The banner appears only while the server says a restart is pending.
        Assert.Contains("if (!pending.restartPending) { IH.clear(restartHost); return; }", js, StringComparison.Ordinal);
    }

    private static string StripComments(string js) => BlockComment().Replace(LineComment().Replace(js, string.Empty), string.Empty);

    [GeneratedRegex(@"(?m)^\s*//.*$")]
    private static partial Regex LineComment();

    [GeneratedRegex(@"/\*.*?\*/", RegexOptions.Singleline)]
    private static partial Regex BlockComment();
}

/// <summary>
/// E2E defect C (WCAG 2.5.3 Label in Name): the admin brand link's accessible name must contain its visible text. The
/// name is the aria-label when there is one, otherwise the text content, in which an inline span adds no space.
/// </summary>
public partial class AdminBrandLinkTests
{
    public static TheoryData<string> Pages() => AdminUiFiles.Pages();

    [Fact]
    public void Every_admin_page_is_checked_including_account()
    {
        // The theory below runs on every *.html in the admin folder; the account page (added on main after the brand fix
        // was first written) must be among them so its brand link is checked too.
        var pages = AdminUiFiles.HtmlPages().Select(AdminUiFiles.Relative).ToArray();
        Assert.Contains("account.html", pages);
        Assert.Contains("index.html", pages);
        Assert.Contains("settings.html", pages);
        Assert.All(pages, p => Assert.Contains("class=\"ih-brand\"", AdminUiFiles.Read(p), StringComparison.Ordinal));
    }

    [Theory]
    [MemberData(nameof(Pages))]
    public void Brand_link_accessible_name_contains_its_visible_text(string page)
    {
        var html = AdminUiFiles.Read(page);
        var links = BrandLink().Matches(html);
        Assert.Single(links);
        var tag = links[0].Groups[1].Value;
        var text = Normalize(WebUtility.HtmlDecode(AnyTag().Replace(links[0].Groups[2].Value, string.Empty)));
        Assert.Equal("Sideload admin", text);
        Assert.DoesNotContain("aria-labelledby", tag, StringComparison.Ordinal);
        var label = AriaLabel().Match(tag);
        var name = label.Success ? Normalize(WebUtility.HtmlDecode(label.Groups[1].Value)) : text;
        Assert.StartsWith(text, name, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("href=\"/admin/index.html\"", tag, StringComparison.Ordinal);
    }

    [Fact]
    public void The_previous_markup_would_fail_the_check()
    {
        // Regression guard for the check itself: "Sideload<span>admin</span>" has the text "Sideloadadmin", which the
        // old aria-label "Sideload admin, overview" does not contain.
        const string old = "<a class=\"ih-brand\" href=\"/admin/index.html\" aria-label=\"Sideload admin, overview\">Sideload<span class=\"ih-brand-tag\">admin</span></a>";
        var m = BrandLink().Match(old);
        var text = Normalize(AnyTag().Replace(m.Groups[2].Value, string.Empty));
        Assert.Equal("Sideloadadmin", text);
        Assert.DoesNotContain(text, AriaLabel().Match(m.Groups[1].Value).Groups[1].Value, StringComparison.OrdinalIgnoreCase);
    }

    private static string Normalize(string s) => Whitespace().Replace(s, " ").Trim();

    [GeneratedRegex("(<a\\s[^>]*class=\"ih-brand\"[^>]*>)(.*?)</a>", RegexOptions.Singleline)]
    private static partial Regex BrandLink();

    [GeneratedRegex("<[^>]+>")]
    private static partial Regex AnyTag();

    [GeneratedRegex("\\saria-label=\"([^\"]*)\"")]
    private static partial Regex AriaLabel();

    [GeneratedRegex("\\s+")]
    private static partial Regex Whitespace();
}
