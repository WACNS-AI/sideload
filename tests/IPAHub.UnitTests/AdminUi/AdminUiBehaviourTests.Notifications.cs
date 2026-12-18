using System.Text.RegularExpressions;

namespace IPAHub.UnitTests.AdminUi;

/// <summary>
/// The Notifications page manages channels through the channel routes: an Owner adds, edits, enables, disables, deletes
/// and tests channels; other roles only read. The secret is write-only and never prefilled, shown or kept.
/// </summary>
public partial class AdminUiBehaviourTests
{
    private static string NotificationsScript => Script("js/pages/notifications.js");

    [Fact]
    public void Notifications_use_only_the_channel_routes_from_the_contract()
    {
        var js = NotificationsScript;
        Assert.Contains("var channelsPath = C.notificationRoutes.channels;", js, StringComparison.Ordinal);
        Assert.DoesNotContain("'/admin/", js, StringComparison.Ordinal);
        Assert.Contains("fetch: function () { return IH.api('GET', channelsPath); }", js, StringComparison.Ordinal);
        Assert.Contains("IH.api('POST', channelsPath, { body: {", js, StringComparison.Ordinal);
        Assert.Contains("IH.api('PATCH', channelPath(c), { body: body })", js, StringComparison.Ordinal);
        Assert.Contains("function channelPath(c) { return channelsPath + '/' + encodeURIComponent(String(c.id)); }", js, StringComparison.Ordinal);
    }

    [Fact]
    public void Owner_only_actions_are_hidden_from_other_roles()
    {
        var js = NotificationsScript;
        Assert.Contains("var canEdit = IH.can('owner');", js, StringComparison.Ordinal);
        Assert.Contains("IH.byId('btn-add-channel').hidden = !canEdit;", js, StringComparison.Ordinal);
        Assert.Contains("policy: 'read'", js, StringComparison.Ordinal);
        // The Actions column (test, edit, replace secret, enable/disable, delete) exists only for owners.
        var actions = js.IndexOf("columns.push({ header: 'Actions'", StringComparison.Ordinal);
        Assert.True(actions > 0);
        Assert.EndsWith("if (canEdit) {", js[..actions].TrimEnd(), StringComparison.Ordinal);
        Assert.Contains("'Only owners can add, change, test or delete notification channels. You can view them.'", js, StringComparison.Ordinal);
        var html = AdminUiFiles.Read("notifications.html");
        Assert.Matches(new Regex("<button [^>]*id=\"btn-add-channel\"[^>]* hidden>"), html);
        Assert.Contains("<div id=\"channel-note\"></div>", html, StringComparison.Ordinal);
    }

    [Fact]
    public void Channel_secret_field_is_password_type_never_prefilled_and_forgotten_on_close()
    {
        var js = NotificationsScript;
        var start = js.IndexOf("function secretField(", StringComparison.Ordinal);
        var end = js.IndexOf("function eventOptions(", StringComparison.Ordinal);
        Assert.True(start > 0 && end > start);
        var field = js[start..end];
        Assert.Contains("type: 'password'", field, StringComparison.Ordinal);
        Assert.Contains("autocomplete: 'new-password'", field, StringComparison.Ordinal);
        Assert.Contains("spellcheck: false", field, StringComparison.Ordinal);
        Assert.DoesNotMatch(new Regex(@"\bvalue:"), field);
        // Add, edit and replace-secret dialogs all wipe the field when they close.
        Assert.Equal(3, Regex.Count(js, @"onHidden: forgetSecret,"));
        Assert.Contains("if (f) f.control.value = '';", js, StringComparison.Ordinal);
        // The secret value is never put into a message, and the client refuses a reason that contains it.
        Assert.DoesNotMatch(new Regex(@"IH\.flash\([^;]*\.secret\b"), js);
        Assert.Contains("'Do not paste the secret into the reason.'", js, StringComparison.Ordinal);
        Assert.DoesNotContain("secretRef:", js, StringComparison.Ordinal); // the legacy reference is never sent
    }

    [Fact]
    public void Editing_keeps_the_secret_when_the_field_is_empty_and_sends_null_for_unchanged_fields()
    {
        var js = NotificationsScript;
        Assert.Contains("var body = { name: null, target: null, secret: null, enabled: null, events: null, reason: reason };", js, StringComparison.Ordinal);
        Assert.Contains("if (v.secret !== '') changes.secret = v.secret;", js, StringComparison.Ordinal);
        Assert.Contains("'Leave empty to keep the current secret.", js, StringComparison.Ordinal);
        Assert.Contains("label: 'Replace secret',", js, StringComparison.Ordinal);
        Assert.Contains("onSubmit: function (v) { return patch(c, { secret: v.secret }, v.reason); }", js, StringComparison.Ordinal);
        Assert.Contains("onConfirm: function (v) { return patch(c, { enabled: enabled }, v.reason); }", js, StringComparison.Ordinal);
        // Events that this version does not know are kept as options so an edit never drops them silently.
        Assert.Contains("options: eventOptions(c.events), value: c.events || []", js, StringComparison.Ordinal);
        // Wildcard subscriptions ("*", "incident.*") still work on the server and are labelled as such, not as unknown.
        Assert.Contains("if (e === '*') return 'Wildcard: every event", js, StringComparison.Ordinal);
        Assert.Contains("help: wildcardHelp(e) || 'Not an event type this version sends.", js, StringComparison.Ordinal);
    }

    [Fact]
    public void Adding_a_channel_sends_the_create_request_with_a_target_only_for_Telegram()
    {
        var js = NotificationsScript;
        Assert.Contains("kind: v.kind, name: v.name, target: v.kind === 'Telegram' ? v.target : null, secret: v.secret, events: v.events, reason: v.reason", js,
            StringComparison.Ordinal);
        Assert.Contains("{ name: 'kind', label: 'Kind', type: 'select', required: true, options: C.notificationKinds.map(", js, StringComparison.Ordinal);
        Assert.Contains("{ name: 'events', label: 'Events', type: 'checkboxes', required: true, options: eventOptions(), value: C.notificationEvents.slice() }", js,
            StringComparison.Ordinal);
        // The kind select switches the target field and the secret label and hint.
        Assert.Contains("$(kind).on('change', function () { applyKind(ctx, kind.value); });", js, StringComparison.Ordinal);
        Assert.Contains("target.wrap.hidden = kind !== 'Telegram';", js, StringComparison.Ordinal);
        Assert.Contains("new RegExp(C.notificationTelegramTokenPattern)", js, StringComparison.Ordinal);
        Assert.Contains("new RegExp(C.notificationTelegramChatPattern)", js, StringComparison.Ordinal);
        Assert.Contains("new RegExp(C.notificationDiscordWebhookPattern)", js, StringComparison.Ordinal);
    }

    [Fact]
    public void Deleting_a_channel_is_confirmed_and_sends_the_reason_as_a_query_parameter()
    {
        var js = NotificationsScript;
        var remove = js[js.IndexOf("function remove(c)", StringComparison.Ordinal)..];
        Assert.StartsWith("function remove(c) {\n        IH.confirmAction({", remove.Replace("\r\n", "\n", StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.Contains("IH.api('DELETE', channelPath(c), { query: { reason: v.reason } })", remove, StringComparison.Ordinal);
        Assert.Contains("This cannot be undone", remove, StringComparison.Ordinal);
    }

    [Fact]
    public void Test_message_shows_delivered_or_the_error_as_text()
    {
        var js = NotificationsScript;
        Assert.Contains("IH.api('POST', channelPath(c) + '/test', { body: { reason: v.reason } })", js, StringComparison.Ordinal);
        Assert.Contains("ctx.showNote(testResultNode(r));", js, StringComparison.Ordinal);
        Assert.Contains("return { keepOpen: true };", js, StringComparison.Ordinal);
        Assert.Contains("if (r && r.delivered) {", js, StringComparison.Ordinal);
        Assert.Contains("h('code', { text: code })", js, StringComparison.Ordinal);
        Assert.Contains("var known = C.notificationDeliveryErrorMessages[code];", js, StringComparison.Ordinal);
        Assert.Contains("'Send test message…'", js, StringComparison.Ordinal);
    }

    [Fact]
    public void Channel_list_shows_secret_state_hint_and_the_legacy_reference_read_only()
    {
        var js = NotificationsScript;
        Assert.Contains("if (c.hasSecret) {", js, StringComparison.Ordinal);
        Assert.Contains("h('code', { text: c.secretHint })", js, StringComparison.Ordinal);
        Assert.Contains("IH.fmtDate(c.secretUpdatedAt)", js, StringComparison.Ordinal);
        Assert.Contains("'From server configuration (read-only): '", js, StringComparison.Ordinal);
        Assert.Contains("h('code', { text: c.secretRef })", js, StringComparison.Ordinal);
        foreach (var header in new[] { "'Channel'", "'Kind'", "'Chat id'", "'Secret'", "'Events'", "'Status'" })
            Assert.Contains("header: " + header, js, StringComparison.Ordinal);
    }

    [Fact]
    public void Notifications_page_explains_where_to_get_a_bot_token_chat_id_and_webhook_url_in_plain_text()
    {
        var html = AdminUiFiles.Read("notifications.html");
        Assert.Contains("@BotFather", html, StringComparison.Ordinal);
        Assert.Contains("<code>/newbot</code>", html, StringComparison.Ordinal);
        Assert.Contains("getUpdates", html, StringComparison.Ordinal);
        Assert.Contains("Copy Webhook URL", html, StringComparison.Ordinal);
        Assert.Contains("Manage Webhooks", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<img", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotMatch(new Regex("href=\"https?:", RegexOptions.IgnoreCase), html);
        // The old page claimed secrets live outside the database; they are now stored encrypted.
        Assert.DoesNotContain("stored outside the database", html, StringComparison.Ordinal);
        Assert.Contains("stored encrypted", html, StringComparison.Ordinal);
    }

    [Fact]
    public void Editing_a_channel_without_events_does_not_force_a_subscription()
    {
        // A channel with no subscriptions (possible from an earlier setup) must be editable without ticking an event:
        // the built-in "Choose at least one." check would otherwise block a rename and force real alerts on.
        var js = NotificationsScript;
        var start = js.IndexOf("function edit(c)", StringComparison.Ordinal);
        var end = js.IndexOf("function replaceSecret(c)", StringComparison.Ordinal);
        Assert.True(start > 0 && end > start);
        var edit = js[start..end];
        Assert.Contains("var subscribed = (c.events || []).length > 0;", edit, StringComparison.Ordinal);
        Assert.Contains("type: 'checkboxes', required: subscribed, optionalHint: false,", edit, StringComparison.Ordinal);
        Assert.DoesNotMatch(new Regex(@"name: 'events'[^\n]*required: true"), edit);
        Assert.Contains("ticking an event starts sending those alerts to it.", edit, StringComparison.Ordinal);
        // An unchanged empty set compares equal and is sent as events: null, so the subscriptions stay as they are.
        Assert.Contains("if (!sameSet(v.events, c.events)) changes.events = v.events;", edit, StringComparison.Ordinal);
        Assert.Contains("var x = (a || []).slice().sort();", js, StringComparison.Ordinal);
        // Adding a channel still requires at least one event.
        Assert.Contains("{ name: 'events', label: 'Events', type: 'checkboxes', required: true, options: eventOptions(), value: C.notificationEvents.slice() }", js,
            StringComparison.Ordinal);
    }

    [Fact]
    public void Telegram_chat_id_help_works_with_bot_privacy_mode()
    {
        // A new bot has privacy mode on: in a group it sees only commands addressed to it, so "send any message" never
        // reaches getUpdates. The help asks for an addressed command and names the fallbacks.
        var html = AdminUiFiles.Read("notifications.html");
        Assert.DoesNotContain("send any message in the group", html, StringComparison.Ordinal);
        Assert.Contains("send a command addressed to the bot in the group, for example <code>/start@your_bot_name</code>", html, StringComparison.Ordinal);
        Assert.Contains("privacy mode", html, StringComparison.Ordinal);
        Assert.Contains("<code>my_chat_member</code>", html, StringComparison.Ordinal);
        Assert.Contains("remove the bot from the group, add it again", html, StringComparison.Ordinal);
        Assert.Contains("getUpdates answers with an error while a webhook is set on the bot.", html, StringComparison.Ordinal);
    }
}
