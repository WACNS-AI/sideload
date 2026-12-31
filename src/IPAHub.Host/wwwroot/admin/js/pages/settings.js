/* Admin settings: the registry of runtime settings (GET C.settings.page -> SettingsPageDto), grouped by
   SettingDefinitionDto.Group in collapsible sections with a search box. Each row shows the label, description, current
   value in a control matching its type, default, source (default/config/db), "Applies after restart" and the last change.
   Owners save a value (PUT, ExpectedVersion = the row's Version, 0 while no value is stored) or reset it to the default
   (POST reset), each with a reason. A 409 means someone else saved first: the row is reloaded and shows the newer value
   before the owner decides to save again. Sensitive values are never shown or prefilled. While RestartPending, a banner
   lists the settings waiting for a restart and offers owners "Restart Sideload now" (POST C.settings.restart). Other
   roles see every value read-only. */
(function (IH, $) {
  'use strict';
  var h = IH.h;
  var C = IH.C;

  var integerTypes = ['int', 'long', 'duration-seconds'];
  /* Errors that mean Sideload is not answering at all (no connection, or the proxy has no app behind it). */
  var restartDownStatuses = [0, 502, 503, 504];
  var integerPattern = /^-?\d+$/;
  var decimalPattern = /^-?(\d+\.?\d*|\.\d+)([eE][-+]?\d+)?$/;
  var uid = 0;

  function isTrue(v) { return String(v).trim().toLowerCase() === 'true'; }
  function isInteger(def) { return integerTypes.indexOf(def.type) >= 0; }
  function isNumeric(def) { return isInteger(def) || def.type === 'double'; }

  /** Allowed values of an enum or a restricted string; null when any value of the type is accepted. */
  function choices(def) {
    if (def.type === 'bool') return null;
    return Array.isArray(def.allowedValues) && def.allowedValues.length ? def.allowedValues : null;
  }

  /** The value as the UI compares and sends it: booleans as "true"/"false" ('' while none is chosen), free text verbatim,
      the rest trimmed. */
  function normalize(def, value) {
    if (value === null || value === undefined) return '';
    if (def.type === 'bool') return String(value).trim() === '' ? '' : isTrue(value) ? 'true' : 'false';
    if (def.type === 'string') return String(value);
    return String(value).trim();
  }

  function bound(v) { return IH.isBlank(v) ? null : Number(v); }

  /** Client-side check before the server validates again (400 "invalid_setting"). Returns a message or null. */
  function validate(def, value) {
    var list = choices(def);
    if (def.sensitive && value === '') {
      return (def.type === 'bool' || list ? 'Choose the new value.' : 'Enter the new value.') + ' To go back to the default, use Reset to default.';
    }
    if (def.type === 'bool') return value === 'true' || value === 'false' ? null : 'Turn it on or off.';
    if (list) return list.indexOf(value) >= 0 ? null : 'Choose one of the listed values.';
    if (def.type === 'enum') return value === '' ? 'Choose a value.' : null;
    if (isNumeric(def)) {
      if (value === '') return isInteger(def) ? 'Enter a whole number.' : 'Enter a number.';
      if (!(isInteger(def) ? integerPattern : decimalPattern).test(value)) return isInteger(def) ? 'Enter a whole number.' : 'Enter a number.';
      var n = Number(value);
      if (!isFinite(n)) return 'Enter a number.';
      var min = bound(def.min);
      var max = bound(def.max);
      if (min !== null && n < min) return 'Enter ' + def.min + ' or more.';
      if (max !== null && n > max) return 'Enter ' + def.max + ' or less.';
      return null;
    }
    if (value.length > C.settingValueMax) return 'Use at most ' + C.settingValueMax + ' characters.';
    return null;
  }

  /** A value as text. Sensitive values are never shown, whatever the server sent. */
  function shownValue(def, value) {
    if (def.sensitive) return h('span', { 'class': 'ih-muted' }, IH.icon('Lock'), ' Hidden');
    if (def.type === 'bool') return h('span', { 'class': 'fw-semibold', text: isTrue(value) ? 'On' : 'Off' });
    if (IH.isBlank(value)) return h('span', { 'class': 'ih-muted', text: '(empty)' });
    var code = h('code', { 'class': 'ih-setting-value', text: String(value) });
    if (def.type === 'duration-seconds' && integerPattern.test(String(value).trim())) {
      return h('span', null, code, h('span', { 'class': 'ih-muted small', text: ' seconds (' + IH.durationText(value) + ')' }));
    }
    return code;
  }

  function rangeText(def) {
    var unit = def.type === 'duration-seconds' ? ' seconds' : '';
    if (!IH.isBlank(def.min) && !IH.isBlank(def.max)) return def.min + ' to ' + def.max + unit;
    if (!IH.isBlank(def.min)) return 'at least ' + def.min + unit;
    if (!IH.isBlank(def.max)) return 'at most ' + def.max + unit;
    return null;
  }

  function sourceBadge(def) {
    var info = C.settingSourceInfo[def.source] || { label: String(def.source), help: '', kind: 'secondary' };
    return h('span', { 'class': 'badge ih-badge ih-badge-' + info.kind, title: info.help || null, text: 'Source: ' + info.label });
  }

  function findSetting(list, key) {
    for (var i = 0; i < list.length; i++) if (list[i].key === key) return list[i];
    return null;
  }

  function readPage(p) {
    return {
      settings: p && Array.isArray(p.settings) ? p.settings : [],
      restartPending: !!(p && p.restartPending),
      restartPendingKeys: p && Array.isArray(p.restartPendingKeys) ? p.restartPendingKeys : []
    };
  }

  function fetchPage() { return IH.api('GET', C.settings.page).then(readPage); }

  /** The input for one setting, by SettingDefinitionDto.Type. read() returns the raw string to normalize and send. */
  function buildControl(def, id, describedBy) {
    var list = choices(def);
    var control;
    if (def.sensitive && (def.type === 'bool' || list)) {
      // A secret choice starts with nothing chosen: neither the stored value (the server sends "(hidden)") nor a guess
      // such as Off or the first allowed value is shown, and validate() asks for a choice before anything is sent.
      control = h('select', { 'class': 'form-select form-select-sm ih-setting-input', id: id, name: 'value', required: true, 'aria-describedby': describedBy });
      control.appendChild(h('option', { value: '', text: 'Choose a new value' }));
      (def.type === 'bool' ? ['true', 'false'] : list).forEach(function (v) {
        control.appendChild(h('option', { value: v, text: def.type === 'bool' ? (v === 'true' ? 'On' : 'Off') : v }));
      });
      control.value = '';
      return { node: control, control: control, read: function () { return String(control.value); } };
    }
    if (def.type === 'bool') {
      control = h('input', { 'class': 'form-check-input', type: 'checkbox', role: 'switch', id: id, name: 'value', 'aria-describedby': describedBy, checked: isTrue(def.currentValue) });
      var state = h('span', { 'class': 'ih-setting-switch-state', 'aria-hidden': 'true', text: control.checked ? 'On' : 'Off' });
      $(control).on('change', function () { state.textContent = control.checked ? 'On' : 'Off'; });
      return { node: h('div', { 'class': 'form-check form-switch ih-setting-switch' }, control, state), control: control, read: function () { return control.checked ? 'true' : 'false'; } };
    }
    if (list) {
      control = h('select', { 'class': 'form-select form-select-sm ih-setting-input', id: id, name: 'value', 'aria-describedby': describedBy });
      var current = normalize(def, def.currentValue);
      if (list.indexOf(current) < 0) control.appendChild(h('option', { value: current, text: (current === '' ? '(empty)' : current) + ' (current; not an allowed value)' }));
      list.forEach(function (v) { control.appendChild(h('option', { value: v, text: v })); });
      control.value = current;
      return { node: control, control: control, read: function () { return String(control.value); } };
    }
    var props = { 'class': 'form-control form-control-sm ih-setting-input', id: id, name: 'value', 'aria-describedby': describedBy, autocomplete: 'off', spellcheck: 'false' };
    if (def.sensitive) {
      props.type = 'password';
      props.autocomplete = 'new-password';
      props.placeholder = 'Enter a new value';
      props.maxlength = C.settingValueMax;
    } else if (isNumeric(def)) {
      props.type = 'number';
      props.inputmode = isInteger(def) ? 'numeric' : 'decimal';
      props.step = isInteger(def) ? '1' : 'any';
      props.min = IH.isBlank(def.min) ? null : def.min;
      props.max = IH.isBlank(def.max) ? null : def.max;
      props['class'] += ' ih-setting-number';
    } else {
      props.type = 'text';
      props.maxlength = C.settingValueMax;
    }
    control = h('input', props);
    control.value = def.sensitive ? '' : normalize(def, def.currentValue);
    if (def.type === 'duration-seconds') {
      var hint = h('span', { 'class': 'ih-setting-hint small ih-muted', 'aria-hidden': 'true' });
      var showHint = function () {
        var v = String(control.value).trim();
        hint.textContent = integerPattern.test(v) ? 'seconds = ' + IH.durationText(v) : 'seconds';
      };
      showHint();
      $(control).on('input', showHint);
      return { node: h('span', { 'class': 'ih-setting-duration' }, control, hint), control: control, read: function () { return String(control.value); } };
    }
    return { node: control, control: control, read: function () { return String(control.value); } };
  }

  IH.page({
    id: 'settings',
    policy: 'read',
    init: function () {
      var canEdit = IH.can('owner');
      var groupsHost = IH.byId('settings-groups');
      var restartHost = IH.byId('settings-restart');
      var search = IH.byId('settings-search');
      var searchStatus = IH.byId('settings-search-status');
      var groups = [];
      var rowsByKey = {};
      var openGroups = null;
      var pending = { restartPending: false, restartPendingKeys: [] };
      var restarting = false;
      var noMatch = null;
      var seq = 0;

      if (!canEdit) {
        IH.replace(IH.byId('settings-note'), h('p', { 'class': 'alert alert-info', role: 'note', text: 'Only owners can change settings or restart Sideload. You can view every value.' }));
      }

      // ------------------------------------------------------------ rows

      function setRowError(row, msg) {
        row.err.textContent = msg || '';
        row.err.classList.toggle('d-block', !!msg);
        if (!row.ctrl) return;
        if (msg) { row.ctrl.control.classList.add('is-invalid'); row.ctrl.control.setAttribute('aria-invalid', 'true'); }
        else { row.ctrl.control.classList.remove('is-invalid'); row.ctrl.control.removeAttribute('aria-invalid'); }
      }

      function metaItem(term, value) {
        return h('div', { 'class': 'ih-setting-meta-item' }, h('dt', { text: term }), h('dd', null, value));
      }

      /** (Re)builds a row from row.def. The row element itself stays, so the group and the search keep their references. */
      function renderRow(row) {
        var def = row.def;
        var base = row.base;
        var inputId = base + '-value';
        var descId = base + '-desc';
        var secretId = base + '-secret';
        var errId = base + '-err';
        var restartBadge = def.applies === 'restart' ? h('span', { 'class': 'badge ih-badge ih-badge-warning', text: 'Applies after restart' }) : null;
        var ownerBadge = def.ownerOnly ? h('span', { 'class': 'badge ih-badge ih-badge-neutral', text: 'Not by API key' }) : null;
        row.pendingBadge = h('span', { 'class': 'badge ih-badge ih-badge-danger', text: 'Restart pending', hidden: pending.restartPendingKeys.indexOf(def.key) < 0 });
        row.err = h('div', { 'class': 'invalid-feedback', id: errId });
        row.haystack = [def.group, def.key, def.label, def.description].join('\n').toLowerCase();

        var heading = h('h3', { 'class': 'ih-setting-label' }, canEdit ? h('label', { 'for': inputId, text: def.label }) : def.label);
        var head = h('div', { 'class': 'ih-setting-head' }, heading, h('code', { 'class': 'ih-setting-key', text: def.key }),
          h('span', { 'class': 'ih-setting-badges' }, sourceBadge(def), restartBadge, ownerBadge, row.pendingBadge));
        var desc = IH.isBlank(def.description) ? null : h('p', { 'class': 'ih-setting-desc', id: descId, text: def.description });
        var secretNote = def.sensitive ? h('p', { 'class': 'ih-setting-secret small ih-muted', id: secretId, text: 'This value is secret and is never shown. ' + (canEdit ? 'Whatever you enter replaces it.' : '') }) : null;

        var edit;
        row.ctrl = null;
        if (canEdit) {
          var describedBy = [desc ? descId : null, secretNote ? secretId : null, errId].filter(Boolean).join(' ');
          row.ctrl = buildControl(def, inputId, describedBy);
          $(row.ctrl.control).on('input change', function () { setRowError(row, null); });
          var actions = [IH.button('Save', { type: 'submit', variant: 'btn-primary', icon: 'Save', ariaLabel: 'Save ' + def.label })];
          if (def.source === 'db') {
            actions.push(IH.button('Reset to default', { icon: 'RotateCcw', ariaLabel: 'Reset to default ' + def.label, onClick: function () { reset(row); } }));
          }
          edit = h('div', { 'class': 'ih-setting-edit' }, row.ctrl.node, h('span', { 'class': 'ih-setting-actions' }, actions));
        } else {
          edit = h('div', { 'class': 'ih-setting-edit' }, h('span', { 'class': 'ih-setting-current-label', text: 'Current value:' }), shownValue(def, def.currentValue));
        }

        var range = rangeText(def);
        var changed = def.updatedAt
          ? h('span', null, IH.fmtDate(def.updatedAt), def.updatedBy ? ' by ' + def.updatedBy : null)
          : h('span', { 'class': 'ih-muted', text: 'Never changed here' });
        var meta = h('dl', { 'class': 'ih-setting-meta' },
          metaItem('Default', shownValue(def, def.defaultValue)),
          range ? metaItem('Allowed', range) : null,
          metaItem('Last changed', changed),
          def.version ? metaItem('Version', String(def.version)) : null);

        IH.replace(row.el, head, desc, secretNote, edit, row.err, meta);
      }

      function makeRow(def) {
        uid += 1;
        var row = { def: def, base: 'setting-' + uid, el: h(canEdit ? 'form' : 'div', { 'class': 'ih-setting', novalidate: canEdit ? true : null }) };
        if (canEdit) $(row.el).on('submit', function (ev) { ev.preventDefault(); save(row); });
        renderRow(row);
        rowsByKey[def.key] = row;
        return row;
      }

      function focusRow(row) {
        if (row.ctrl && document.body.contains(row.ctrl.control)) row.ctrl.control.focus();
      }

      // ------------------------------------------------------------ groups and search

      function setOpen(group, open) {
        group.toggle.setAttribute('aria-expanded', open ? 'true' : 'false');
        group.panel.hidden = !open;
      }

      function isOpen(group) { return group.toggle.getAttribute('aria-expanded') === 'true'; }

      function rememberOpen() {
        if (!groups.length) return;
        openGroups = groups.filter(isOpen).map(function (g) { return g.name; });
      }

      function renderGroups(settings) {
        rememberOpen();
        groups = [];
        rowsByKey = {};
        var byName = {};
        settings.forEach(function (def) {
          var name = IH.isBlank(def.group) ? 'Other' : String(def.group);
          var g = byName[name];
          if (!g) { g = { name: name, rows: [] }; byName[name] = g; groups.push(g); }
          g.rows.push(makeRow(def));
        });
        if (!groups.length) { noMatch = null; IH.replace(groupsHost, IH.emptyNode('No settings are available.')); return; }
        var nodes = groups.map(function (g, i) {
          uid += 1;
          var panelId = 'settings-group-' + uid;
          g.count = h('span', { 'class': 'ih-settings-count', text: String(g.rows.length) });
          g.toggle = h('button', { type: 'button', 'class': 'ih-settings-toggle', 'aria-expanded': 'false', 'aria-controls': panelId },
            IH.icon('ChevronRight', 'ih-settings-chevron'), h('span', { 'class': 'ih-settings-group-name', text: g.name }), g.count);
          g.panel = h('div', { 'class': 'ih-settings-panel', id: panelId, hidden: true }, g.rows.map(function (r) { return r.el; }));
          g.section = h('section', { 'class': 'ih-settings-group' }, h('h2', { 'class': 'ih-settings-group-title' }, g.toggle), g.panel);
          $(g.toggle).on('click', function () { setOpen(g, !isOpen(g)); });
          setOpen(g, openGroups ? openGroups.indexOf(g.name) >= 0 : i === 0);
          return g.section;
        });
        noMatch = h('div', { hidden: true }, IH.emptyNode('No settings match the search.'));
        IH.replace(groupsHost, nodes, noMatch);
      }

      function applyFilter() {
        var raw = String(search.value).trim();
        var q = raw.toLowerCase();
        var shown = 0;
        var total = 0;
        groups.forEach(function (g) {
          var n = 0;
          g.rows.forEach(function (r) {
            var match = !q || r.haystack.indexOf(q) >= 0;
            r.el.hidden = !match;
            if (match) n += 1;
          });
          total += g.rows.length;
          shown += n;
          g.section.hidden = n === 0;
          g.count.textContent = q ? n + ' of ' + g.rows.length : String(g.rows.length);
          if (q && n > 0) setOpen(g, true);
        });
        if (noMatch) noMatch.hidden = !(q && shown === 0 && total > 0);
        searchStatus.textContent = q ? (shown === 0 ? 'No settings match “' + raw + '”.' : shown + ' of ' + total + ' settings match.') : '';
      }

      // ------------------------------------------------------------ restart banner

      function updatePending(page) {
        pending = { restartPending: page.restartPending, restartPendingKeys: page.restartPendingKeys };
        Object.keys(rowsByKey).forEach(function (key) {
          var r = rowsByKey[key];
          if (r.pendingBadge) r.pendingBadge.hidden = pending.restartPendingKeys.indexOf(key) < 0;
        });
        renderBanner();
      }

      function renderBanner() {
        if (restarting) return;
        if (!pending.restartPending) { IH.clear(restartHost); return; }
        var labels = pending.restartPendingKeys.map(function (k) { return rowsByKey[k] ? rowsByKey[k].def.label + ' (' + k + ')' : k; });
        var box = h('div', { 'class': 'alert alert-warning ih-settings-restart' },
          h('p', { 'class': 'fw-semibold mb-1' }, IH.icon('TriangleAlert'), ' Saved changes are waiting for a restart.'),
          h('p', { 'class': 'mb-1', text: 'These settings take effect only after Sideload restarts:' }),
          labels.length ? h('ul', { 'class': 'mb-2' }, labels.map(function (l) { return h('li', { text: l }); })) : h('p', { 'class': 'mb-2', text: 'The server did not list which ones.' }));
        if (canEdit) box.appendChild(IH.button('Restart Sideload now', { icon: 'Power', variant: 'btn-outline-danger', onClick: restart }));
        else box.appendChild(h('p', { 'class': 'small mb-0', text: 'An owner can restart Sideload from this page.' }));
        IH.replace(restartHost, box);
      }

      /** Refreshes the restart state after a save or reset, without rebuilding rows (unsaved input elsewhere stays). */
      function refreshPending() {
        return fetchPage().then(updatePending, function () { return null; });
      }

      function restart() {
        IH.confirmAction({
          title: 'Restart Sideload',
          what: 'Sideload stops and starts again now.',
          consequence: 'The public site, the API and this admin are unavailable for a few seconds while the app restarts; requests made in that time fail and can be retried. ' +
            'Settings marked “Applies after restart” take effect when it is back. This page reloads by itself.',
          confirmLabel: 'Restart now',
          onConfirm: function (v) { return IH.api('POST', C.settings.restart, { body: { reason: v.reason } }); }
        }).then(function (r) { if (r) waitForRestart(); });
      }

      /** Polls until Sideload answers with no restart pending, then reloads. Only that answer proves the new process is up:
          the old one can still answer while it drains, and an error (a 429, a 500 or 503 from the old process, a network
          blip) proves nothing, so errors just keep the polling going until C.restartPollMaxMs. */
      function waitForRestart() {
        restarting = true;
        var started = Date.now();
        var answered = false;
        IH.replace(restartHost, h('div', { 'class': 'alert alert-info ih-settings-restart' },
          h('p', { 'class': 'mb-0' }, h('span', { 'class': 'spinner-border spinner-border-sm me-2', 'aria-hidden': 'true' }),
            'Sideload is restarting. This page reloads when it is back.')));

        function tick() {
          IH.api('GET', C.settings.page, { allow401: true }).then(function (p) {
            answered = true;
            if (p && p.restartPending === false) { window.location.reload(); return; }
            next();
          }, function (err) {
            if (err.status === 401) { window.location.reload(); return; }
            if (restartDownStatuses.indexOf(err.status) >= 0) answered = false;
            next();
          });
        }

        function next() {
          if (Date.now() - started < C.restartPollMaxMs) { window.setTimeout(tick, C.restartPollMs); return; }
          restarting = false;
          var minutes = Math.round(C.restartPollMaxMs / 60000);
          IH.replace(restartHost, h('div', { 'class': 'alert alert-danger ih-settings-restart', role: 'alert' },
            h('p', { 'class': 'fw-semibold mb-1', text: answered ? 'Sideload still reports a pending restart.' : 'Sideload has not come back yet.' }),
            h('p', { 'class': 'mb-0', text: answered
              ? 'It answered for ' + minutes + ' minutes without restarting. Reload this page to check again, or restart the container on the server.'
              : 'It has not answered for ' + minutes + ' minutes. Check the container on the server, then reload this page.' })));
        }

        window.setTimeout(tick, C.restartPollFirstMs);
      }

      // ------------------------------------------------------------ save, reset, conflicts

      function changeIntro(def, value) {
        var what = def.sensitive
          ? h('p', null, 'Replace the secret value of ', h('code', { text: def.key }), '. The new value is not shown anywhere.')
          : h('p', null, 'Change ', h('code', { text: def.key }), ' from ', shownValue(def, def.currentValue), ' to ', shownValue(def, value), '.');
        var when = def.applies === 'restart'
          ? h('p', { 'class': 'alert alert-warning py-2', text: 'This setting applies after a restart: the value is stored now and takes effect when Sideload restarts.' })
          : h('p', { text: 'The new value takes effect without a restart.' });
        return [what, when];
      }

      /** 409: reload the row from the server, show the newer value in the page and in the dialog, keep the dialog open. */
      function conflict(row, err, ctx, onNewer, afterNote) {
        return fetchPage().then(function (page) {
          var newer = findSetting(page.settings, row.def.key);
          if (!newer) throw err;
          onNewer(newer);
          row.def = newer;
          renderRow(row);
          applyFilter();
          updatePending(page);
          var by = newer.updatedBy ? ' by ' + newer.updatedBy : '';
          ctx.showNote(h('div', { 'class': 'alert alert-warning', role: 'alert' },
            h('p', { 'class': 'fw-semibold mb-1', text: 'Someone changed this setting while you were looking at it.' }),
            h('p', { 'class': 'mb-1' }, 'It is now ', shownValue(newer, newer.currentValue), ' (source: ',
              (C.settingSourceInfo[newer.source] || { label: newer.source }).label, newer.updatedAt ? [', changed', by, ' ', IH.fmtDate(newer.updatedAt)] : null, ').'),
            h('p', { 'class': 'mb-0', text: afterNote(newer) })));
          return { keepOpen: true };
        });
      }

      function save(row) {
        var def = row.def;
        if (!row.ctrl) return;
        var value = normalize(def, row.ctrl.read());
        var msg = validate(def, value);
        if (!msg && !def.sensitive && value === normalize(def, def.currentValue)) msg = 'This is already the current value.';
        setRowError(row, msg);
        if (msg) { focusRow(row); return; }
        var expected = def.version || 0;
        IH.formDialog({
          title: 'Save ' + def.label,
          size: 'lg',
          intro: changeIntro(def, value),
          submitLabel: 'Save',
          onSubmit: function (v, ctx) {
            return IH.api('PUT', C.settings.save, { body: { key: def.key, value: value, expectedVersion: expected, reason: v.reason } }).then(null, function (err) {
              if (err.status !== 409) throw err;
              return conflict(row, err, ctx, function (newer) {
                expected = newer.version || 0;
                ctx.setIntro(changeIntro(newer, value));
              }, function () { return 'The page now shows that newer value. Save again to replace it with yours, or cancel to keep it.'; });
            });
          }
        }).then(function (saved) { finish(row, saved, 'Saved ' + def.label + '.'); });
      }

      function reset(row) {
        var def = row.def;
        var expected = def.version || 0;
        IH.confirmAction({
          title: 'Reset ' + def.label,
          what: 'The value saved here for ' + def.key + ' is removed.',
          consequence: 'The setting goes back to the value from configuration, or to the default if configuration does not set it.' +
            (def.applies === 'restart' ? ' It applies after a restart, so the running app keeps the current value until then.' : ''),
          extra: def.sensitive ? null : h('p', null, 'Default: ', shownValue(def, def.defaultValue)),
          confirmLabel: 'Reset to default',
          onConfirm: function (v, ctx) {
            return IH.api('POST', C.settings.reset, { body: { key: def.key, expectedVersion: expected, reason: v.reason } }).then(null, function (err) {
              if (err.status !== 409) throw err;
              return conflict(row, err, ctx, function (newer) {
                expected = newer.version || 0;
                if (newer.source !== 'db') ctx.lockSubmit(true);
              }, function (newer) {
                return newer.source === 'db'
                  ? 'Reset again to remove this newer value as well, or cancel to keep it.'
                  : 'No value is saved here any more, so there is nothing left to reset. Cancel to close this dialog.';
              });
            });
          }
        }).then(function (saved) { finish(row, saved, 'Reset ' + def.label + ' to its default.'); });
      }

      /** After a dialog: show the server's SettingDefinitionDto in the row, then refresh the restart state. */
      function finish(row, saved, message) {
        if (!saved) { focusRow(row); return; }
        var done = saved && typeof saved === 'object' && saved.key === row.def.key
          ? Promise.resolve(saved)
          : fetchPage().then(function (page) { return findSetting(page.settings, row.def.key) || row.def; });
        done.then(function (def) {
          row.def = def;
          renderRow(row);
          applyFilter();
          IH.flash(message);
          focusRow(row);
          return refreshPending();
        }, function (err) { IH.flash(err.message || 'Saved, but the page could not be refreshed. Reload it.', 'warning'); });
      }

      // ------------------------------------------------------------ load

      function load() {
        var my = ++seq;
        IH.replace(groupsHost, IH.loadingNode('Loading settings…'));
        groupsHost.setAttribute('aria-busy', 'true');
        return fetchPage().then(function (page) {
          if (my !== seq) return;
          groupsHost.removeAttribute('aria-busy');
          pending = { restartPending: page.restartPending, restartPendingKeys: page.restartPendingKeys };
          renderGroups(page.settings);
          applyFilter();
          renderBanner();
        }, function (err) {
          if (my !== seq) return;
          groupsHost.removeAttribute('aria-busy');
          IH.replace(groupsHost, IH.errorNode(err, load));
        });
      }

      $('#settings-search-form').on('submit', function (ev) { ev.preventDefault(); applyFilter(); });
      $(search).on('input', applyFilter);
      $('#btn-expand-all').on('click', function () { groups.forEach(function (g) { if (!g.section.hidden) setOpen(g, true); }); });
      $('#btn-collapse-all').on('click', function () { groups.forEach(function (g) { setOpen(g, false); }); });
      $('#btn-refresh').on('click', load);
      load();
    }
  });
})(window.IH, window.jQuery);
