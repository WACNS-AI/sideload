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
            "version", "updatedAt", "updatedBy", "sensitive",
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

    [Fact]
    public void Reads_every_field_of_the_settings_dtos()
    {
        var js = Script;
        foreach (var field in DtoFields.Values.SelectMany(f => f))
            Assert.Matches(new Regex("\\." + Regex.Escape(field) + "\\b"), js);
    }

    /// <summary>Once SettingsContracts.cs is present, its records must have exactly the fields the page reads and sends.</summary>
    [Fact]
    public void Dto_fields_match_the_contract_records_when_they_exist()
    {
        var types = typeof(AdminLimits).Assembly.GetTypes();
        var expected = new Dictionary<string, string[]>(DtoFields, StringComparer.Ordinal)
        {
            ["SaveSettingRequest"] = ["key", "value", "expectedVersion", "reason"],
            ["ResetSettingRequest"] = ["key", "expectedVersion", "reason"],
            ["RestartRequest"] = ["reason"],
        };
        foreach (var (name, fields) in expected)
        {
            var type = types.FirstOrDefault(t => t.Name == name);
            if (type is null) continue;
            var actual = type.GetProperties().Where(p => p.Name != "EqualityContract").Select(p => char.ToLowerInvariant(p.Name[0]) + p.Name[1..]);
            Assert.Equal(fields.Order(StringComparer.Ordinal), actual.Order(StringComparer.Ordinal));
        }
    }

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
    public void Restart_is_confirmed_explaining_the_downtime_and_waits_for_the_app_to_return()
    {
        var js = Script;
        var restart = js[js.IndexOf("function restart()", StringComparison.Ordinal)..];
        Assert.Contains("title: 'Restart Sideload'", restart, StringComparison.Ordinal);
        Assert.Contains("unavailable for a few seconds", restart, StringComparison.Ordinal);
        Assert.Contains(".then(function (r) { if (r) waitForRestart(); });", restart, StringComparison.Ordinal);
        Assert.Contains("window.setTimeout(tick, C.restartPollFirstMs);", js, StringComparison.Ordinal);
        Assert.Contains("window.setTimeout(tick, C.restartPollMs);", js, StringComparison.Ordinal);
        Assert.Contains("if (seenDown || !readPage(p).restartPending) { window.location.reload(); return; }", js, StringComparison.Ordinal);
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
