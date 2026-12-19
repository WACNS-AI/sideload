/* Admin notifications: the Telegram and Discord channels that receive incident alerts (routes in C.notificationRoutes).
   Every admin role sees the list; adding, editing, enabling, disabling, deleting and test messages are Owner only and are
   not offered to other roles (the server enforces it regardless). A channel's secret (bot token or webhook URL) is
   write-only: the server returns only hasSecret, secretHint and secretUpdatedAt. The password-type secret field is never
   prefilled, is emptied when its dialog closes, and its value goes only into the request body. On edit an empty secret
   field keeps the stored secret (secret: null). A legacy secretRef (a server configuration key) is shown read-only. */
(function (IH, $) {
  'use strict';
  var h = IH.h;
  var C = IH.C;
  var channelsPath = C.notificationRoutes.channels;
  var telegramToken = new RegExp(C.notificationTelegramTokenPattern);
  var telegramChat = new RegExp(C.notificationTelegramChatPattern);
  var discordWebhook = new RegExp(C.notificationDiscordWebhookPattern);

  var kindInfo = {
    Telegram: {
      secretLabel: 'Bot token',
      secretHelp: 'From @BotFather, for example 123456789:AAH… (see "Where to get the details" below). It is stored encrypted and never shown again.',
      secretPlaceholder: '123456789:AAH…',
      targetHelp: 'A numeric chat id such as -1001234567890, or the @name of a public channel or group. The bot must be a member of that chat.',
      targetPlaceholder: '-1001234567890 or @channel_name'
    },
    Discord: {
      secretLabel: 'Webhook URL',
      secretHelp: 'The URL from "Copy Webhook URL" in the Discord channel\'s Integrations settings, starting with https://discord.com/api/webhooks/. It is stored encrypted and never shown again.',
      secretPlaceholder: 'https://discord.com/api/webhooks/…',
      targetHelp: 'Discord channels need no chat id: the webhook URL already names the channel.',
      targetPlaceholder: ''
    }
  };

  function infoFor(kind) { return kindInfo[kind] || null; }

  function channelPath(c) { return channelsPath + '/' + encodeURIComponent(String(c.id)); }

  /** Client-side shape check of a secret for the kind; the server validates again. Empty values are checked elsewhere. */
  function secretProblem(kind, value) {
    if (value === '') return null;
    if (value.length > C.notificationSecretMaxLength) return 'The secret is longer than ' + C.notificationSecretMaxLength + ' characters.';
    if (kind === 'Telegram' && !telegramToken.test(value)) return 'This does not look like a bot token: digits, a colon, then 30 to 64 letters, digits, - or _.';
    if (kind === 'Discord' && !discordWebhook.test(value)) return 'Use a webhook URL that starts with https://discord.com/api/webhooks/ (or discordapp.com), without anything after the token.';
    return null;
  }

  function reasonProblem(secret, all) {
    return secret !== '' && all && typeof all.reason === 'string' && all.reason.indexOf(secret) >= 0 ? 'Do not paste the secret into the reason.' : null;
  }

  function targetProblem(kind, value) {
    if (kind !== 'Telegram') return null;
    if (value === '') return 'Enter the chat id that should receive the alerts.';
    return telegramChat.test(value) ? null : 'Use a numeric chat id (for example -1001234567890) or @name of a public channel or group.';
  }

  /** The password-type secret field. Never given a value: it starts empty every time. */
  function secretField(kind, opts) {
    var info = infoFor(kind);
    return {
      name: 'secret', label: opts.label || (info ? info.secretLabel : 'Secret'), type: 'password', required: !!opts.required, optionalHint: false,
      autocomplete: 'new-password', spellcheck: false, mono: true, maxLength: C.notificationSecretMaxLength,
      placeholder: info ? info.secretPlaceholder : null,
      help: opts.help || (info ? info.secretHelp : 'Stored encrypted and never shown again.'),
      validate: function (v, all) { return secretProblem(opts.kindOf ? opts.kindOf(all) : kind, v) || reasonProblem(v, all); }
    };
  }

  /** Subscriptions from an earlier setup may use wildcards: "*" (every event) or "incident.*" (every incident event). */
  function wildcardHelp(e) {
    if (e === '*') return 'Wildcard: every event, including event types added in later versions.';
    if (/^[a-z]+\.\*$/.test(e)) return 'Wildcard: every ' + e.slice(0, -2) + ' event.';
    return null;
  }

  function eventOptions(current) {
    var opts = C.notificationEvents.map(function (e) { return { value: e, label: e, help: C.notificationEventHelp[e] }; });
    (current || []).forEach(function (e) {
      if (C.notificationEvents.indexOf(e) >= 0) return;
      opts.push({ value: e, label: e, help: wildcardHelp(e) || 'Not an event type this version sends. Untick it to remove it.' });
    });
    return opts;
  }

  function sameSet(a, b) {
    var x = (a || []).slice().sort();
    var y = (b || []).slice().sort();
    if (x.length !== y.length) return false;
    for (var i = 0; i < x.length; i++) if (x[i] !== y[i]) return false;
    return true;
  }

  function forgetSecret(ctx) {
    var f = ctx.field('secret');
    if (f) f.control.value = '';
  }

  function statusBadge(kind, text) { return h('span', { 'class': 'badge ih-badge ih-badge-' + kind, text: text }); }

  function secretCell(c) {
    var lines = [];
    if (c.hasSecret) {
      lines.push(h('div', null, statusBadge('success', 'Set'),
        IH.isBlank(c.secretHint) ? null : h('span', null, ' ', h('code', { text: c.secretHint })),
        IH.isBlank(c.secretUpdatedAt) ? null : h('span', { 'class': 'small ih-muted' }, ' updated ', IH.fmtDate(c.secretUpdatedAt))));
    } else if (IH.isBlank(c.secretRef)) {
      lines.push(h('div', null, statusBadge('warning', 'Not set'), h('span', { 'class': 'small ih-muted', text: ' Replace the secret before this channel can deliver.' })));
    }
    if (!IH.isBlank(c.secretRef)) {
      lines.push(h('div', { 'class': 'small' }, h('span', { 'class': 'ih-muted', text: 'From server configuration (read-only): ' }), h('code', { text: c.secretRef })));
    }
    return h('div', null, lines);
  }

  function eventsCell(c) {
    var events = c.events || [];
    if (!events.length) return IH.none('No events: this channel receives nothing');
    return h('ul', { 'class': 'list-unstyled mb-0' }, events.map(function (e) { return h('li', null, h('code', { text: e })); }));
  }

  function targetCell(c) {
    if (c.kind === 'Discord' && IH.isBlank(c.target)) return h('span', { 'class': 'small ih-muted', text: 'Set by the webhook' });
    return IH.isBlank(c.target) ? IH.none('No chat id') : h('code', { text: c.target });
  }

  /** Text for ChannelTestResultDto.error (a short category such as secret_invalid, http_403 or network_connectionerror). */
  function deliveryErrorText(code) {
    if (IH.isBlank(code)) return 'The message was not delivered.';
    var known = C.notificationDeliveryErrorMessages[code];
    if (known) return known;
    var http = /^http_(\d{3})$/.exec(code);
    if (http) {
      return 'Telegram or Discord answered with HTTP ' + http[1] + '.' +
        (/^(400|401|403|404)$/.test(http[1]) ? ' The token, chat id or webhook is usually wrong, revoked, or the bot is not in the chat.' : ' Try again later.');
    }
    if (/^network_/.test(code)) return 'A network error stopped the message. Check that the server can reach Telegram or Discord.';
    return 'The message was not delivered.';
  }

  function testResultNode(r) {
    if (r && r.delivered) {
      return h('div', { 'class': 'alert alert-success', role: 'status' },
        h('p', { 'class': 'fw-semibold mb-1', text: 'Delivered.' }),
        h('p', { 'class': 'mb-0', text: 'Check the Telegram chat or Discord channel for the test message.' }));
    }
    var code = r && !IH.isBlank(r.error) ? String(r.error) : null;
    return h('div', { 'class': 'alert alert-danger', role: 'alert' },
      h('p', { 'class': 'fw-semibold mb-1', text: 'Not delivered.' }),
      h('p', { 'class': 'mb-1', text: deliveryErrorText(code) }),
      code ? h('p', { 'class': 'small mb-0' }, 'Error: ', h('code', { text: code })) : null);
  }

  IH.page({
    id: 'notifications',
    policy: 'read',
    init: function () {
      var canEdit = IH.can('owner');
      if (!canEdit) {
        IH.replace(IH.byId('channel-note'), h('p', { 'class': 'alert alert-info', role: 'note', text: 'Only owners can add, change, test or delete notification channels. You can view them.' }));
      }
      IH.byId('btn-add-channel').hidden = !canEdit;

      var list = IH.listView({
        container: IH.byId('channel-list'),
        emptyText: 'No notification channels yet.' + (canEdit ? ' Use "Add channel" to send incident alerts to Telegram or Discord.' : ''),
        fetch: function () { return IH.api('GET', channelsPath); },
        render: function (items) {
          var columns = [
            { header: 'Channel', rowHeader: true, render: function (c) {
              return h('div', null, h('span', { 'class': 'fw-semibold', text: c.name }),
                h('div', { 'class': 'small ih-muted', text: '#' + c.id }),
                IH.isBlank(c.createdAt) ? null : h('div', { 'class': 'small ih-muted' }, 'Added ', IH.fmtDate(c.createdAt)));
            } },
            { header: 'Kind', render: function (c) { return c.kind; } },
            { header: 'Chat id', className: 'ih-cell-wrap', render: targetCell },
            { header: 'Secret', className: 'ih-cell-wrap', render: secretCell },
            { header: 'Events', render: eventsCell },
            { header: 'Status', render: function (c) { return IH.badge(c.enabled ? 'Enabled' : 'Disabled'); } }
          ];
          if (canEdit) {
            columns.push({ header: 'Actions', className: 'ih-col-actions', render: function (c) {
              return h('div', { 'class': 'ih-row-actions' },
                IH.button('Send test message…', { icon: 'Send', ariaLabel: 'Send a test message to ' + c.name, onClick: function () { sendTest(c); } }),
                IH.button('Edit…', { icon: 'Pencil', ariaLabel: 'Edit ' + c.name, onClick: function () { edit(c); } }),
                IH.button('Replace secret…', { icon: 'KeyRound', ariaLabel: 'Replace the secret of ' + c.name, onClick: function () { replaceSecret(c); } }),
                c.enabled
                  ? IH.button('Disable…', { icon: 'PowerOff', ariaLabel: 'Disable ' + c.name, onClick: function () { setEnabled(c, false); } })
                  : IH.button('Enable…', { icon: 'Power', ariaLabel: 'Enable ' + c.name, onClick: function () { setEnabled(c, true); } }),
                IH.button('Delete…', { icon: 'Trash2', variant: 'btn-outline-danger', ariaLabel: 'Delete ' + c.name, onClick: function () { remove(c); } }));
            } });
          }
          return IH.dataTable({ caption: 'Notification channels', columns: columns, rows: items });
        }
      });

      /** PATCH /admin/notifications/channels/{id} with UpdateChannelRequest: null leaves a field unchanged. */
      function patch(c, changes, reason) {
        var body = { name: null, target: null, secret: null, enabled: null, events: null, reason: reason };
        Object.keys(changes).forEach(function (k) { body[k] = changes[k]; });
        return IH.api('PATCH', channelPath(c), { body: body });
      }

      // ------------------------------------------------ add

      function applyKind(ctx, kind) {
        var info = infoFor(kind) || kindInfo.Telegram;
        var target = ctx.field('target');
        target.wrap.hidden = kind !== 'Telegram';
        target.setError(null);
        var secret = ctx.field('secret');
        secret.wrap.querySelector('label').textContent = info.secretLabel;
        secret.wrap.querySelector('.form-text').textContent = info.secretHelp;
        secret.control.setAttribute('placeholder', info.secretPlaceholder);
        secret.setError(null);
      }

      function add() {
        var first = C.notificationKinds[0];
        IH.formDialog({
          title: 'Add a notification channel',
          size: 'lg',
          intro: 'The channel receives the events you choose as soon as it is saved. Send a test message afterwards to check it.',
          fields: [
            { name: 'kind', label: 'Kind', type: 'select', required: true, options: C.notificationKinds.map(function (k) { return { value: k, label: k }; }), value: first },
            { name: 'name', label: 'Name', required: true, maxLength: C.notificationNameMaxLength, help: 'Shown only in this admin, for example "Ops Telegram group".' },
            { name: 'target', label: 'Chat id', optionalHint: false, maxLength: C.notificationTargetMaxLength, spellcheck: false, mono: true, placeholder: kindInfo.Telegram.targetPlaceholder,
              help: kindInfo.Telegram.targetHelp, validate: function (v, all) { return targetProblem(all.kind, v); } },
            secretField(first, { required: true, kindOf: function (all) { return all.kind; } }),
            { name: 'events', label: 'Events', type: 'checkboxes', required: true, options: eventOptions(), value: C.notificationEvents.slice() }
          ],
          submitLabel: 'Add channel',
          onShown: function (ctx) {
            var kind = ctx.field('kind').control;
            $(kind).on('change', function () { applyKind(ctx, kind.value); });
            applyKind(ctx, kind.value);
          },
          onHidden: forgetSecret,
          onSubmit: function (v) {
            return IH.api('POST', channelsPath, { body: {
              kind: v.kind, name: v.name, target: v.kind === 'Telegram' ? v.target : null, secret: v.secret, events: v.events, reason: v.reason
            } });
          }
        }).then(function (r) {
          if (!r) return;
          IH.flash('Channel ' + (r.name || '') + ' added. The secret is stored encrypted and will not be shown again.');
          list.reload();
        });
      }

      // ------------------------------------------------ edit, replace secret

      function edit(c) {
        var telegram = c.kind === 'Telegram';
        var fields = [
          { name: 'name', label: 'Name', required: true, maxLength: C.notificationNameMaxLength, value: c.name }
        ];
        if (telegram) {
          fields.push({ name: 'target', label: 'Chat id', optionalHint: false, maxLength: C.notificationTargetMaxLength, spellcheck: false, mono: true, value: c.target,
            placeholder: kindInfo.Telegram.targetPlaceholder, help: kindInfo.Telegram.targetHelp, validate: function (v) { return targetProblem('Telegram', v); } });
        }
        // A channel set up earlier may have no subscriptions. Its events stay optional so it can be renamed or corrected
        // without ticking an event (which would start real alerts); left empty, they are unchanged and sent as null.
        var subscribed = (c.events || []).length > 0;
        fields.push({ name: 'events', label: 'Events', type: 'checkboxes', required: subscribed, optionalHint: false, options: eventOptions(c.events), value: c.events || [],
          help: subscribed ? null : 'This channel has no events and receives nothing. Leave them all unticked to keep it that way; ticking an event starts sending those alerts to it.' });
        fields.push(secretField(c.kind, {
          label: 'Replace secret',
          help: c.hasSecret
            ? 'Leave empty to keep the current secret. Whatever you enter replaces it; the old one cannot be recovered.'
            : 'Leave empty to keep the current setting. Enter a ' + ((infoFor(c.kind) || {}).secretLabel || 'secret').toLowerCase() + ' to store one for this channel.'
        }));
        IH.formDialog({
          title: 'Edit ' + c.name,
          size: 'lg',
          intro: h('p', null, 'Kind: ', h('strong', { text: c.kind }), '. The kind cannot be changed; delete the channel and add a new one instead.'),
          fields: fields,
          submitLabel: 'Save',
          onHidden: forgetSecret,
          onSubmit: function (v) {
            var changes = {};
            if (v.name !== c.name) changes.name = v.name;
            if (telegram && v.target !== (c.target || '')) changes.target = v.target;
            if (!sameSet(v.events, c.events)) changes.events = v.events;
            if (v.secret !== '') changes.secret = v.secret;
            if (!Object.keys(changes).length) {
              throw new IH.ApiError(400, { title: 'Nothing changed', detail: 'Change a field or enter a new secret, or cancel.' });
            }
            return patch(c, changes, v.reason);
          }
        }).then(function (r) {
          if (!r) return;
          IH.flash('Saved ' + c.name + '.');
          list.reload();
        });
      }

      function replaceSecret(c) {
        var info = infoFor(c.kind);
        IH.formDialog({
          title: 'Replace the secret of ' + c.name,
          intro: c.hasSecret
            ? 'The new ' + (info ? info.secretLabel.toLowerCase() : 'secret') + ' replaces the stored one at once. The old one cannot be recovered.'
            : 'The channel has no stored secret yet. The value you enter is stored encrypted and used from now on.',
          fields: [secretField(c.kind, { required: true, label: info ? 'New ' + info.secretLabel.toLowerCase() : 'New secret' })],
          submitLabel: 'Replace secret',
          onHidden: forgetSecret,
          onSubmit: function (v) { return patch(c, { secret: v.secret }, v.reason); }
        }).then(function (r) {
          if (!r) return;
          IH.flash('The secret of ' + c.name + ' was replaced. It is stored encrypted and will not be shown again.');
          list.reload();
        });
      }

      // ------------------------------------------------ enable, disable, delete

      function setEnabled(c, enabled) {
        IH.confirmAction({
          title: (enabled ? 'Enable ' : 'Disable ') + c.name,
          what: enabled ? c.name + ' receives its events again from now on.' : c.name + ' stops receiving alerts until it is enabled again.',
          consequence: enabled ? null : 'Its secret and events are kept.',
          confirmLabel: enabled ? 'Enable channel' : 'Disable channel',
          danger: !enabled,
          onConfirm: function (v) { return patch(c, { enabled: enabled }, v.reason); }
        }).then(function (r) { if (r) { IH.flash(c.name + (enabled ? ' enabled.' : ' disabled.')); list.reload(); } });
      }

      function remove(c) {
        IH.confirmAction({
          title: 'Delete ' + c.name,
          what: 'The ' + c.kind + ' channel ' + c.name + ' is deleted together with its stored secret, and it receives no more alerts.',
          consequence: 'Notifications still waiting to be sent to it are dropped. This cannot be undone; to pause alerts, disable the channel instead.',
          confirmLabel: 'Delete channel',
          onConfirm: function (v) { return IH.api('DELETE', channelPath(c), { query: { reason: v.reason } }); }
        }).then(function (r) { if (r) { IH.flash(c.name + ' deleted.'); list.reload(); } });
      }

      // ------------------------------------------------ test message

      function sendTest(c) {
        IH.formDialog({
          title: 'Send a test message to ' + c.name,
          intro: 'Sends a short fixed test message to this channel now. The result is shown here.',
          submitLabel: 'Send test message',
          cancelLabel: 'Close',
          onSubmit: function (v, ctx) {
            return IH.api('POST', channelPath(c) + '/test', { body: { reason: v.reason } }).then(function (r) {
              ctx.showNote(testResultNode(r));
              ctx.setSubmitLabel('Send again');
              return { keepOpen: true };
            });
          }
        });
      }

      $('#btn-add-channel').on('click', add);
      $('#btn-refresh').on('click', function () { list.reload(); });
      list.reload();
    }
  });
})(window.IH, window.jQuery);
