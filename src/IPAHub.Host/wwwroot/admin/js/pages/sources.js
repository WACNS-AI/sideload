/* Admin sources (spec §13): search, filters, badges, bulk actions with a previewed count, per-source panel, the
   adapter settings (SettingsJson, keys C.sourceSettingsKeys) that GitHub releases sources need, and the visibility of a
   source with the private feed address of an unlisted one (docs/design/unlisted-sources.md, section 9).
   Admin scripts and pages are cached for up to an hour without a release token, so this script may run with an older
   contract.js or sources.html: every new list has a fallback and every new element is created here when it is missing. */
(function (IH, $, window) {
  'use strict';
  var h = IH.h;
  var C = IH.C;
  var bundlePattern = /^[A-Za-z0-9][A-Za-z0-9_-]*(\.[A-Za-z0-9_-]+)+$/;

  /** One input per SettingsJson key (same order as C.sourceSettingsKeys). bundleId and name are required for GitHub and GitLab releases. */
  var textLimitedKeys = ['name', 'developer', 'assetPattern'];

  /** The longest value the server accepts for a text setting (a description is bounded by the whole settings size). */
  function settingMaxLength(key) {
    if (textLimitedKeys.indexOf(key) >= 0) return C.sourceSettingsTextMax;
    if (key === 'subtitle') return C.sourceSettingsSubtitleMax;
    if (key === 'description') return C.sourceSettingsMaxBytes;
    return null;
  }
  var settingsFields = [
    { key: 'bundleId', label: 'Bundle ID', placeholder: 'com.example.app', requiredForReleases: true,
      help: 'GitHub and GitLab release lists carry no bundle ID, so it must be stated here.' },
    { key: 'name', label: 'App name', requiredForReleases: true },
    { key: 'developer', label: 'Developer', help: 'Only if the publisher says so; a build is never labelled with a guessed developer.' },
    { key: 'subtitle', label: 'Subtitle', help: 'One line shown under the app name, at most ' + C.sourceSettingsSubtitleMax + ' characters.' },
    { key: 'description', label: 'Description', type: 'textarea', rows: 4, help: 'Several lines are fine. GitHub and GitLab release lists carry no app description.' },
    { key: 'iconUrl', label: 'Icon URL', type: 'url', placeholder: 'https://' },
    { key: 'category', label: 'Category', type: 'select', options: C.categories },
    { key: 'modification', label: 'Modification', type: 'select', options: C.modifications, help: 'An explicit statement about the builds this source publishes.' },
    { key: 'includePrereleases', label: 'Prereleases', type: 'select', options: [{ value: 'true', label: 'Listed as a beta variant' }, { value: 'false', label: 'Not listed' }],
      unsetLabel: 'Default (listed as a beta variant)' },
    { key: 'assetPattern', label: 'Asset name pattern', placeholder: 'Example-*.ipa', help: 'The file to prefer when a release has several of the same app. * and ? are wildcards.' }
  ];

  function parseSettings(json) {
    if (IH.isBlank(json)) return {};
    try {
      var o = JSON.parse(json);
      return o && typeof o === 'object' && !Array.isArray(o) ? o : {};
    } catch (e) { return {}; }
  }

  /** Settings object from raw input strings: blanks are omitted, includePrereleases becomes a boolean. */
  function settingsObject(raw) {
    var out = {};
    C.sourceSettingsKeys.forEach(function (k) {
      var v = raw[k];
      if (IH.isBlank(v)) return;
      out[k] = k === 'includePrereleases' ? v === 'true' : String(v).trim();
    });
    return out;
  }

  /** Key-ordered JSON so two settings objects compare equal regardless of the order the server stored them in. */
  function canonicalSettings(obj) {
    var ordered = {};
    C.sourceSettingsKeys.forEach(function (k) { if (obj[k] !== undefined && obj[k] !== null) ordered[k] = obj[k]; });
    return JSON.stringify(ordered);
  }

  function needsSettings(format) { return C.sourceSettingsFormats.indexOf(format) !== -1; }

  /** Client-side mirror of the server rules (the server re-validates everything). */
  function settingsProblem(obj, format) {
    if (needsSettings(format)) {
      if (!obj.bundleId) return 'A GitHub or GitLab releases source needs a bundle ID.';
      if (!obj.name) return 'A GitHub or GitLab releases source needs an app name.';
    }
    if (obj.bundleId && !bundlePattern.test(obj.bundleId)) return 'The bundle ID must look like com.example.app.';
    if (obj.iconUrl && !/^https:\/\/\S+$/i.test(obj.iconUrl)) return 'The icon URL must start with https://.';
    var tooLong = ['name', 'developer', 'assetPattern'].filter(function (k) { return obj[k] && obj[k].length > C.sourceSettingsTextMax; });
    if (tooLong.length) return tooLong[0] + ' must be at most ' + C.sourceSettingsTextMax + ' characters.';
    if (obj.subtitle && obj.subtitle.length > C.sourceSettingsSubtitleMax) return 'subtitle must be at most ' + C.sourceSettingsSubtitleMax + ' characters.';
    if (obj.subtitle && /[\u0000-\u001f\u007f]/.test(obj.subtitle)) return 'subtitle must be a single line.';
    if (new window.TextEncoder().encode(JSON.stringify(obj)).length > C.sourceSettingsMaxBytes) {
      return 'The adapter settings must be at most ' + C.sourceSettingsMaxBytes + ' bytes in total; shorten the description.';
    }
    return null;
  }

  function settingsSummary(json) {
    var obj = parseSettings(json);
    var keys = C.sourceSettingsKeys.filter(function (k) { return obj[k] !== undefined; });
    if (!keys.length) return null;
    return IH.definitionList(keys.map(function (k) { return [k, k === 'iconUrl' ? IH.urlText(String(obj[k])) : String(obj[k])]; }));
  }

  // ------------------------------------------------ visibility (SourceVisibilities)

  var LISTED = 'Listed';
  var UNLISTED = 'Unlisted';
  var visibilities = C.sourceVisibilities || [LISTED, UNLISTED];
  var visibilityLabels = {
    Listed: 'Listed: shown on the public site and feeds when its rights allow it',
    Unlisted: 'Unlisted: never shown publicly; exported only through its private feed address'
  };
  var visibilityChoices = visibilities.map(function (v) { return { value: v, label: visibilityLabels[v] || v }; });
  /** What an edit that changes the visibility does (shown in the confirmation and under the select). */
  var visibilityConsequence = {
    Unlisted: 'Leaves the public site and feeds now; public files follow at the next publication, which is queued.',
    Listed: 'Revokes the private feed address. Its apps appear publicly after the next successful fetch.'
  };

  /** A missing visibility (an older server) is Listed, the column default. */
  function visibilityOf(s) { return s && s.visibility === UNLISTED ? UNLISTED : LISTED; }

  function unlistedBadge() {
    // ih-badge-secondary styles it with an admin.css cached from before ih-badge-unlisted existed.
    return h('span', { 'class': 'badge ih-badge ih-badge-secondary ih-badge-unlisted', title: 'Never shown publicly', text: 'Unlisted' });
  }

  /** PublicationPolicy.SourceMeetsRightsRule: until it holds, the private feed address answers 404. */
  var ruleStatuses = C.rightsRuleStatuses || ['Active', 'Degraded', 'Offline'];
  var ruleExcludedTrust = C.rightsRuleExcludedTrust || ['Quarantined', 'Blocked'];
  var rulePermitted = C.rightsRulePermitted || 'Permitted';
  function meetsRightsRule(s) {
    return ruleStatuses.indexOf(s.status) >= 0 && ruleExcludedTrust.indexOf(s.trust) < 0 && s.rights === rulePermitted;
  }
  var rightsRuleText = 'the source is Active, Degraded or Offline, not quarantined or blocked, and its rights are Permitted';

  /** The parts of the rights rule the source fails now, e.g. "trust Quarantined" (empty when it meets the rule). */
  function rightsRuleFailures(s) {
    var out = [];
    if (ruleStatuses.indexOf(s.status) < 0) out.push('status ' + IH.humanize(s.status));
    if (ruleExcludedTrust.indexOf(s.trust) >= 0) out.push('trust ' + IH.humanize(s.trust));
    if (s.rights !== rulePermitted) out.push('rights ' + IH.humanize(s.rights));
    return out;
  }

  // ------------------------------------------------ private feed addresses (PrivateFeedRoutes)

  /* The same names as contract.js; used while a browser still holds an older cached contract.js without them. */
  var installerNames = C.installerNames || {
    altstore: 'AltStore', sidestore: 'SideStore', livecontainer: 'LiveContainer', feather: 'Feather', esign: 'ESign',
    ksign: 'KSign', scarlet: 'Scarlet'
  };
  function installerName(key) { return installerNames[key] || String(key); }

  /** The start every add link of an installer has (PrivateFeedRoutes.AddLink): AltStore, SideStore and LiveContainer take
      the percent-encoded feed URL, which may be http or https (it is built from Publication:BaseUrl). Feather and KSign
      take the raw URL and ignore anything after /source/ that does not start with https://, so an http link for them is
      dropped here (the address can still be copied). ESign and Scarlet have none (copy only). */
  var addLinkStarts = {
    altstore: 'altstore://source?url=http',
    sidestore: 'sidestore://source?url=http',
    livecontainer: 'livecontainer://source?url=http',
    feather: 'feather://source/https://',
    ksign: 'ksign://source/https://'
  };

  /** The server's add link as it is, or null when it is not one of the known installer schemes (IH.h would turn these
      schemes into "#", so the href is set directly, and only after this check). */
  function safeAddLink(installer, link) {
    var start = Object.prototype.hasOwnProperty.call(addLinkStarts, installer) ? addLinkStarts[installer] : null;
    if (!start || typeof link !== 'string' || link.indexOf(start) !== 0 || /[\s"'<>\\]/.test(link)) return null;
    return link;
  }

  /** Copies an input's value (the same clipboard path and fallback as IH.showSecretOnce). */
  function copyValue(input, status) {
    var manual = 'The address is selected; press Ctrl+C or Cmd+C.';
    var clip = window.navigator ? window.navigator.clipboard : null;
    if (clip && clip.writeText) {
      clip.writeText(input.value).then(function () { status.textContent = 'Copied to the clipboard.'; },
        function () { input.select(); status.textContent = 'Copy failed. ' + manual; });
    } else { input.select(); status.textContent = manual; }
  }

  /** The Visibility filter: shown when the page has it, created when an older sources.html does not. */
  function visibilityFilter(form) {
    if (!form) return null;
    var sel = IH.byId('f-visibility');
    if (!sel) {
      sel = h('select', { id: 'f-visibility', name: 'visibility', 'class': 'form-select' });
      var wrap = h('div', { 'class': 'ih-filter', id: 'f-visibility-wrap' }, h('label', { 'for': 'f-visibility', text: 'Visibility' }), sel);
      var actions = form.querySelector('.ih-filter-actions');
      if (actions && actions.parentNode) actions.parentNode.insertBefore(wrap, actions); else form.appendChild(wrap);
    }
    var shown = IH.byId('f-visibility-wrap');
    if (shown) shown.hidden = false;
    return sel;
  }

  IH.page({
    id: 'sources',
    policy: 'read',
    init: function () {
      var canOperate = IH.can('operate');
      var canAcceptShrink = IH.can('owner');
      var form = IH.byId('source-filters');
      var listHost = IH.byId('source-list');
      var selected = {};
      var current = [];
      var params = new window.URLSearchParams(window.location.search);

      IH.fillSelect(IH.byId('f-status'), C.sourceStatuses, { anyLabel: 'Any status', selected: params.get('status') || '' });
      IH.fillSelect(IH.byId('f-trust'), C.trustStates, { anyLabel: 'Any trust', selected: params.get('trust') || '' });
      IH.fillSelect(IH.byId('f-rights'), C.rightsStates, { anyLabel: 'Any rights', selected: params.get('rights') || '' });
      IH.byId('f-q').value = params.get('q') || '';
      var visibilitySel = visibilityFilter(form);
      if (visibilitySel) IH.fillSelect(visibilitySel, visibilities, { anyLabel: 'All', selected: params.get('visibility') || '' });
      var canManageFeed = IH.can('owner');
      /** The one-time block of new feed addresses: { node, inputs } while it is shown, else null. In memory only. */
      var feedOnce = null;

      var bulkBar = IH.byId('bulk-bar');
      var bulkAction = IH.byId('bulk-action');
      var bulkBtn = IH.byId('btn-bulk');
      var bulkClear = IH.byId('btn-bulk-clear');
      IH.fillSelect(bulkAction, C.bulkActions.map(function (a) { return { value: a, label: C.bulkActionInfo[a].label }; }));
      bulkBar.hidden = !canOperate;
      IH.byId('btn-add-source').hidden = !canOperate;

      function selectedIds() { return Object.keys(selected).map(Number); }

      function updateBulk() {
        var n = selectedIds().length;
        IH.byId('bulk-count').textContent = n + ' selected';
        bulkBtn.disabled = n === 0;
        bulkClear.disabled = n === 0;
      }

      function filters() {
        var v = IH.formValues(form);
        return { q: v.q, status: v.status, trust: v.trust, rights: v.rights, visibility: v.visibility };
      }

      function renderTable(items) {
        current = items;
        var allBox = canOperate ? h('input', { type: 'checkbox', 'class': 'form-check-input', 'aria-label': 'Select every source on this page' }) : null;
        if (allBox) {
          allBox.checked = items.length > 0 && items.every(function (s) { return selected[s.id]; });
          $(allBox).on('change', function () {
            items.forEach(function (s) { if (allBox.checked) selected[s.id] = true; else delete selected[s.id]; });
            $(listHost).find('input[data-source-id]').prop('checked', allBox.checked);
            updateBulk();
          });
        }
        var columns = [];
        if (canOperate) {
          columns.push({ header: 'Select', headerNode: allBox, className: 'ih-col-check', render: function (s) {
            var cb = h('input', { type: 'checkbox', 'class': 'form-check-input', 'aria-label': 'Select ' + s.name, dataset: { sourceId: s.id } });
            cb.checked = !!selected[s.id];
            $(cb).on('change', function () { if (cb.checked) selected[s.id] = true; else delete selected[s.id]; updateBulk(); });
            return cb;
          } });
        }
        columns.push(
          { header: 'Source', rowHeader: true, className: 'ih-cell-wrap', render: function (s) {
            var open = h('button', { type: 'button', 'class': 'btn btn-link p-0 text-start fw-semibold', text: s.name || ('Source #' + s.id), 'aria-haspopup': 'dialog' });
            $(open).on('click', function () { openPanel(s.id); });
            return h('div', null, open, visibilityOf(s) === UNLISTED ? [' ', unlistedBadge()] : null, h('div', null, IH.urlText(s.url)));
          } },
          { header: 'Status', render: function (s) { return IH.badge(s.status); } },
          { header: 'Trust', render: function (s) { return IH.badge(s.trust); } },
          { header: 'Rights', render: function (s) { return IH.badge(s.rights); } },
          { header: 'Format', render: function (s) { return s.format; } },
          { header: 'Entries', className: 'ih-num', render: function (s) { return IH.fmtNumber(s.entryCount); } },
          { header: 'Score', className: 'ih-num', render: function (s) { return IH.fmtScore(s.qualityScore); } },
          { header: 'Last success', render: function (s) { return IH.fmtDate(s.lastSuccessAt); } },
          { header: 'Failures', className: 'ih-num', render: function (s) { return IH.fmtNumber(s.consecutiveFailures); } }
        );
        return IH.dataTable({ caption: 'Sources', columns: columns, rows: items });
      }

      var list = IH.pagedView({
        container: listHost,
        noun: 'Sources',
        emptyText: 'No sources match these filters.',
        fetch: function (cursor) {
          dropFeedOnce();
          var q = filters();
          q.cursor = cursor;
          q.limit = C.pageLimit;
          q.order = 'desc';
          return IH.api('GET', '/admin/sources', { query: q });
        },
        render: renderTable
      });

      function resetSelection() { selected = {}; updateBulk(); }

      $(form).on('submit', function (ev) { ev.preventDefault(); resetSelection(); list.reload(); });
      $(form).on('reset', function () { window.setTimeout(function () { resetSelection(); list.reload(); }, 0); });
      $(form).find('select').on('change', function () { resetSelection(); list.reload(); });
      $('#btn-refresh').on('click', function () { list.refresh(); });
      $(bulkClear).on('click', function () { resetSelection(); $(listHost).find('input[type=checkbox]').prop('checked', false); });

      // ------------------------------------------------ bulk with preview (spec §13: bulk changes preview affected count)
      $(bulkBtn).on('click', function () {
        var ids = selectedIds();
        if (!ids.length) return;
        var info = C.bulkActionInfo[bulkAction.value];
        if (!info) return;
        var action = { value: bulkAction.value, label: info.label, effect: info.effect, destructive: !!info.destructive };
        var previewed = null;
        var applyLabel = function (n) { return action.label + ' ' + n + ' source' + (n === 1 ? '' : 's'); };
        // set-rights, set-trust and set-visibility take a target value; set-rights also takes the rights evidence,
        // which the server requires for Permitted.
        var valueOptions = { 'set-rights': C.rightsStates, 'set-trust': C.trustStates, 'set-visibility': visibilityChoices }[action.value];
        var bulkFields = [];
        if (valueOptions) {
          bulkFields.push({ name: 'value', label: { 'set-rights': 'Rights', 'set-trust': 'Trust', 'set-visibility': 'Visibility' }[action.value],
            type: 'select', required: true, options: valueOptions, placeholderOption: 'Choose…' });
        }
        if (action.value === 'set-rights') {
          bulkFields.push({ name: 'rightsEvidence', label: 'Rights evidence', type: 'textarea', rows: 3, maxLength: 2000, optionalHint: true,
            help: 'Written to every affected source. Required for Permitted: where permission to list these sources comes from (a link, a message, a license). Leave empty to keep each source\'s own evidence.',
            validate: function (v, all) { return all.value === 'Permitted' && IH.isBlank(v) ? 'Rights evidence is required for Permitted.' : null; } });
        }
        function bulkBody(vals, preview) {
          var body = { ids: ids, action: action.value, reason: vals.reason, preview: preview };
          if (valueOptions) body.value = vals.value;
          if (action.value === 'set-rights' && !IH.isBlank(vals.rightsEvidence)) body.rightsEvidence = String(vals.rightsEvidence).trim();
          return body;
        }
        IH.formDialog({
          title: action.label + ': ' + ids.length + ' selected source' + (ids.length === 1 ? '' : 's'),
          intro: [h('p', { 'class': 'fw-semibold', text: action.effect }),
            h('p', { text: 'First preview how many of the ' + ids.length + ' selected sources this would change. Nothing changes until you apply.' })],
          fields: bulkFields,
          submitLabel: 'Preview',
          danger: !!action.destructive,
          onShown: function (ctx) {
            ['reason', 'value', 'rightsEvidence'].forEach(function (name) {
              var f = ctx.field(name);
              if (!f) return;
              $(f.control).on('input change', function () {
                if (previewed !== null) { previewed = null; ctx.lockSubmit(false); ctx.setSubmitLabel('Preview'); ctx.clearProblem(); }
              });
            });
          },
          onSubmit: function (vals, ctx) {
            if (previewed === null) {
              return IH.api('POST', '/admin/sources/bulk', { body: bulkBody(vals, true) }).then(function (r) {
                if (!r || typeof r.affected !== 'number') throw new IH.ApiError(-1, { title: 'Unexpected response', detail: 'The preview did not return an affected count, so nothing was applied.' });
                previewed = r.affected;
                ctx.showNote(h('div', { 'class': 'alert ' + (r.affected > 0 ? 'alert-warning' : 'alert-info') + ' ih-preview', role: 'status' },
                  h('strong', { text: r.affected + ' of ' + ids.length + ' selected sources will change. ' }),
                  r.affected > 0 ? 'Select "' + applyLabel(r.affected) + '" to make the change.' : 'Nothing would change, so there is nothing to apply.'));
                if (r.affected > 0) ctx.setSubmitLabel(applyLabel(r.affected));
                else ctx.lockSubmit(true);
                return { keepOpen: true };
              });
            }
            return IH.api('POST', '/admin/sources/bulk', { body: bulkBody(vals, false) });
          }
        }).then(function (r) {
          if (!r) return;
          var n = typeof r === 'object' && typeof r.affected === 'number' ? r.affected : null;
          var failed = typeof r === 'object' && typeof r.failed === 'number' ? r.failed : 0;
          IH.flash((n === null ? action.label + ' applied.' : action.label + ': ' + n + ' source' + (n === 1 ? '' : 's') + ' changed.')
            + (failed > 0 ? ' ' + failed + ' could not be changed; see the audit log.' : ''), failed > 0 ? 'warning' : undefined);
          resetSelection();
          list.refresh();
        });
      });

      // ------------------------------------------------ add source
      $('#btn-add-source').on('click', function () {
        var fields = [
          { name: 'url', label: 'Repository URL', type: 'url', required: true, placeholder: 'https://', autocomplete: 'off', spellcheck: false,
            validate: function (v) { return /^https:\/\/[^\s]+$/i.test(v) ? null : 'Enter an https:// URL.'; } },
          { name: 'name', label: 'Source name', maxLength: C.nameMaxLength },
          { name: 'format', label: 'Format', type: 'select', options: C.sourceFormats, placeholderOption: 'Detect automatically' },
          { name: 'visibility', label: 'Visibility', type: 'select', required: true, options: visibilityChoices, value: LISTED,
            help: 'An unlisted source is held to the same rights rule but never appears on a public surface. An owner creates its private feed address in the source panel.' }
        ];
        settingsFields.forEach(function (f) {
          fields.push({
            name: 'settings_' + f.key, label: f.label + (f.requiredForReleases ? ' (required for GitHub and GitLab releases)' : ''), optionalHint: !f.requiredForReleases,
            type: f.type || 'text', options: f.options, placeholderOption: f.type === 'select' ? (f.unsetLabel || 'Not set') : undefined,
            placeholder: f.placeholder, help: f.help, rows: f.rows, maxLength: settingMaxLength(f.key), spellcheck: f.type === 'textarea' ? undefined : false,
            validate: function (v, all) {
              if (!needsSettings(all.format)) return null;
              if (f.requiredForReleases && IH.isBlank(v)) return 'Required for GitHub and GitLab releases sources.';
              if (f.key === 'bundleId' && !bundlePattern.test(v)) return 'Enter a bundle ID such as com.example.app.';
              if (f.key === 'iconUrl' && v && !/^https:\/\/\S+$/i.test(v)) return 'Enter an https:// URL or leave it empty.';
              if (f.key === 'subtitle' && v && /[\u0000-\u001f\u007f]/.test(v)) return 'Keep the subtitle to a single line.';
              return null;
            }
          });
        });
        IH.formDialog({
          title: 'Add a source',
          size: 'lg',
          intro: 'The source enters review (Pending approval) and is not published until its rights are set to Permitted and it is approved. A GitHub or GitLab releases source also needs adapter settings.',
          fields: fields,
          submitLabel: 'Add source',
          onShown: function (ctx) {
            function toggle() {
              var show = needsSettings(ctx.field('format').get());
              settingsFields.forEach(function (f) { ctx.field('settings_' + f.key).wrap.hidden = !show; });
            }
            $(ctx.field('format').control).on('change', toggle);
            toggle();
          },
          onSubmit: function (v) {
            var settingsJson = null;
            if (needsSettings(v.format)) {
              var raw = {};
              settingsFields.forEach(function (f) { raw[f.key] = v['settings_' + f.key]; });
              var obj = settingsObject(raw);
              settingsJson = Object.keys(obj).length ? JSON.stringify(obj) : null;
            }
            return IH.api('POST', '/admin/sources', { body: { url: v.url, name: v.name || null, format: v.format || null, reason: v.reason, settingsJson: settingsJson, visibility: v.visibility || LISTED } });
          }
        }).then(function (s) {
          if (!s) return;
          IH.flash(s.id ? 'Source "' + (s.name || IH.redactUrl(s.url)) + '" added.' : 'Source added.');
          list.reload();
          if (s.id) openPanel(s.id);
        });
      });

      // ------------------------------------------------ per-source panel
      var panelEl = IH.byId('source-panel');
      var panelBody = IH.byId('source-panel-body');
      var panelTitle = IH.byId('source-panel-title');
      var panel = new window.bootstrap.Offcanvas(panelEl);
      var panelSeq = 0;
      // Closing the panel discards the one-time feed addresses, and so does leaving the page: the admin pages may be kept
      // in the back/forward cache, which would otherwise show the block again on Back.
      $(panelEl).on('hidden.bs.offcanvas', function () { dropFeedOnce(); });
      window.addEventListener('pagehide', function () { dropFeedOnce(); });

      function openPanel(id) {
        dropFeedOnce();
        var my = ++panelSeq;
        panelTitle.textContent = 'Source #' + id;
        IH.replace(panelBody, IH.loadingNode('Loading source…'));
        panel.show();
        IH.api('GET', '/admin/sources/' + id).then(function (s) {
          if (my !== panelSeq) return;
          renderPanel(s);
        }, function (err) {
          if (my !== panelSeq) return;
          IH.replace(panelBody, IH.errorNode(err, function () { openPanel(id); }));
        });
      }

      function renderPanel(s) {
        dropFeedOnce();
        panelTitle.textContent = s.name || ('Source #' + s.id);
        var actions = h('div', { 'class': 'ih-actions mb-3' });
        if (canOperate) {
          actions.appendChild(IH.button('Refresh now', { icon: 'RefreshCw', variant: 'btn-outline-primary', onClick: function () { refreshSource(s); } }));
        }
        // Filled by loadHistory once the history shows a rejected shrink (Owner only); replaced, never appended, on reload.
        var shrinkSlot = canAcceptShrink ? h('span') : null;
        if (shrinkSlot) actions.appendChild(shrinkSlot);
        var history = h('div');
        IH.replace(panelBody,
          actions,
          IH.definitionList([
            ['ID', String(s.id)],
            ['URL', IH.urlText(s.url)],
            ['Status', IH.badge(s.status)],
            ['Trust', IH.badge(s.trust)],
            ['Rights', IH.badge(s.rights)],
            ['Rights evidence', IH.isBlank(s.rightsEvidence) ? null : IH.preText(s.rightsEvidence)],
            ['Visibility', visibilityOf(s) === UNLISTED ? unlistedBadge() : LISTED],
            ['Format', s.format],
            ['Activity tier', IH.humanize(s.activityTier)],
            ['Poll override', IH.isBlank(s.pollOverrideMinutes) ? 'None (adaptive polling)' : s.pollOverrideMinutes + ' minutes'],
            ['Next run', IH.fmtDate(s.nextRunAt)],
            ['Last fetch', IH.fmtDate(s.lastFetchAt)],
            ['Last success', IH.fmtDate(s.lastSuccessAt)],
            ['Last changed', IH.fmtDate(s.lastChangedAt)],
            ['Consecutive failures', IH.fmtNumber(s.consecutiveFailures)],
            ['Entries', IH.fmtNumber(s.entryCount)],
            ['Quality score', IH.fmtScore(s.qualityScore)],
            ['Added', IH.fmtDate(s.createdAt)],
            ['Adapter settings', settingsSummary(s.settingsJson)]
          ]),
          visibilityOf(s) === UNLISTED ? feedPanel(s) : null,
          canOperate ? editForm(s) : null,
          h('h3', { text: 'Fetch history' }),
          history);
        loadHistory(s, history, shrinkSlot);
      }

      /** The newest history row when it is a suspicious shrink with a known content hash, else null. Only the latest fetch
          counts: an older rejection was followed by another fetch, so its document is not what the source serves now. */
      function pendingShrink(rows) {
        var r = rows.length ? rows[0] : null;
        if (!r || r.errorCode !== C.shrinkErrorCode) return null;
        return typeof r.contentHash === 'string' && r.contentHash.length === C.contentHashLength ? r : null;
      }

      function loadHistory(s, host, shrinkSlot) {
        var my = panelSeq;
        IH.replace(host, IH.loadingNode('Loading fetch history…'));
        if (shrinkSlot) IH.clear(shrinkSlot);
        IH.api('GET', '/admin/sources/' + s.id + '/history').then(function (rows) {
          if (my !== panelSeq) return;
          rows = Array.isArray(rows) ? rows : [];
          var shrink = pendingShrink(rows);
          if (shrinkSlot && shrink) {
            IH.replace(shrinkSlot, IH.button('Accept the smaller document…', { icon: 'Check', variant: 'btn-outline-warning',
              onClick: function () { acceptShrink(s, shrink); } }));
          }
          if (!rows.length) { IH.replace(host, IH.emptyNode('No fetches recorded yet.')); return; }
          IH.replace(host, IH.dataTable({
            caption: 'Fetch history',
            compact: true,
            columns: [
              { header: 'Started', render: function (r) { return IH.fmtDate(r.startedAt); } },
              { header: 'Result', render: function (r) { return IH.badge(r.result); } },
              { header: 'HTTP', className: 'ih-num', render: function (r) { return IH.isBlank(r.httpStatus) ? null : String(r.httpStatus); } },
              { header: 'Duration', className: 'ih-num', render: function (r) { return IH.isBlank(r.durationMs) ? null : Number(r.durationMs).toLocaleString() + ' ms'; } },
              { header: 'Size', className: 'ih-num', render: function (r) { return IH.fmtBytes(r.bytes); } },
              { header: 'Entries', className: 'ih-num', render: function (r) { return IH.fmtNumber(r.entryCount); } },
              { header: 'Error', render: function (r) { return IH.isBlank(r.errorCode) ? null : h('code', { text: r.errorCode }); } },
              { header: 'Content hash', render: function (r) {
                return IH.isBlank(r.contentHash) ? null : h('code', { 'class': 'ih-hash', title: r.contentHash, text: String(r.contentHash).slice(0, 12) + '…' });
              } }
            ],
            rows: rows
          }));
        }, function (err) {
          if (my !== panelSeq) return;
          IH.replace(host, IH.errorNode(err, function () { loadHistory(s, host, shrinkSlot); }));
        });
      }

      /** Owner only: POST accept-shrink with the content hash of the rejected document from the newest history row. */
      function acceptShrink(s, row) {
        var name = s.name || 'source #' + s.id;
        IH.formDialog({
          title: 'Accept the smaller document of ' + name,
          size: 'lg',
          danger: true,
          intro: [
            h('p', { 'class': 'fw-semibold', text: 'The newest fetch was not applied because the document lists far fewer apps than the data stored now.' }),
            IH.definitionList([
              ['Fetched', IH.fmtDate(row.startedAt)],
              ['Entries in that document', IH.isBlank(row.entryCount) ? 'Not recorded for this fetch' : IH.fmtNumber(row.entryCount)],
              ['Entries stored now', IH.fmtNumber(s.entryCount)],
              ['Size', IH.fmtBytes(row.bytes)],
              ['Content hash', h('code', { 'class': 'ih-hash', text: row.contentHash })]
            ]),
            h('p', { text: 'Accepting applies the next fetch of exactly this document (same content hash). Listings missing from it are marked absent: ' +
              'they stay published for the "Days a removed listing stays" setting (7 days by default), then leave the catalog and the public files. ' +
              'If the upstream serves a different document, it is checked again as usual.' })
          ],
          submitLabel: 'Accept this document',
          onSubmit: function (v) {
            return IH.api('POST', '/admin/sources/' + s.id + '/accept-shrink', { body: { contentHash: row.contentHash, reason: v.reason } });
          }
        }).then(function (r) {
          if (!r) return;
          IH.flash(r.fetchQueued
            ? 'Accepted. A fetch of ' + name + ' is queued; it applies the smaller document if the upstream still serves it.'
            : 'Accepted. ' + name + ' is not read on a schedule, so the smaller document is applied at its next fetch.');
          openPanel(s.id);
        });
      }

      function refreshSource(s) {
        IH.formDialog({
          title: 'Refresh ' + (s.name || 'source #' + s.id),
          intro: 'A fetch job is queued now instead of waiting for the next scheduled poll.',
          submitLabel: 'Queue refresh',
          onSubmit: function (v) { return IH.api('POST', '/admin/sources/' + s.id + '/refresh', { body: { reason: v.reason } }); }
        }).then(function (r) { if (r) IH.flash('Refresh queued for ' + (s.name || 'source #' + s.id) + '.'); });
      }

      function editForm(s) {
        var base = 'src-edit-' + s.id;
        function field(name, label, control, help) {
          control.id = base + '-' + name;
          control.name = name;
          if (help) control.setAttribute('aria-describedby', control.id + '-help');
          return h('div', { 'class': 'mb-3' }, h('label', { 'class': 'form-label', 'for': control.id, text: label }), control,
            help ? h('div', { 'class': 'form-text', id: control.id + '-help', text: help }) : null);
        }
        var name = h('input', { 'class': 'form-control', maxlength: '200', value: s.name || '' });
        var status = IH.fillSelect(h('select', { 'class': 'form-select' }), C.sourceStatuses, { selected: s.status });
        var trust = IH.fillSelect(h('select', { 'class': 'form-select' }), C.trustStates, { selected: s.trust });
        var rights = IH.fillSelect(h('select', { 'class': 'form-select' }), C.rightsStates, { selected: s.rights });
        var evidence = h('textarea', { 'class': 'form-control', rows: '3', maxlength: '2000' });
        evidence.value = s.rightsEvidence || '';
        var format = IH.fillSelect(h('select', { 'class': 'form-select' }), C.sourceFormats, { selected: s.format });
        var visibility = IH.fillSelect(h('select', { 'class': 'form-select' }), visibilityChoices, { selected: visibilityOf(s) });
        var visibilityNote = h('div', { 'class': 'form-text fw-semibold', role: 'status', 'aria-live': 'polite' });
        $(visibility).on('change', function () {
          visibilityNote.textContent = visibility.value !== visibilityOf(s) ? (visibilityConsequence[visibility.value] || '') : '';
        });
        var poll = h('input', { 'class': 'form-control', type: 'number', min: String(C.pollOverrideMin), max: String(C.pollOverrideMax), step: '1', inputmode: 'numeric', value: IH.isBlank(s.pollOverrideMinutes) ? '' : String(s.pollOverrideMinutes) });
        var currentSettings = parseSettings(s.settingsJson);
        var settingInputs = {};
        var settingsBox = h('fieldset', { 'class': 'ih-card mb-3' }, h('legend', { 'class': 'h6', text: 'Adapter settings' }),
          h('p', { 'class': 'small ih-muted', text: 'Values the upstream feed does not carry. GitHub and GitLab releases sources need at least a bundle ID and an app name. Leave a field empty to unset it.' }));
        settingsFields.forEach(function (f) {
          var control;
          var current = currentSettings[f.key];
          if (f.type === 'select') {
            control = IH.fillSelect(h('select', { 'class': 'form-select' }), f.options, { anyLabel: f.unsetLabel || 'Not set' });
            control.value = current === undefined || current === null ? '' : String(current);
          } else if (f.type === 'textarea') {
            // Multi-line: a textarea keeps the line breaks an input would flatten.
            control = h('textarea', { 'class': 'form-control', rows: String(f.rows || 3), maxlength: String(settingMaxLength(f.key)), autocomplete: 'off' });
            control.value = current === undefined || current === null ? '' : String(current);
          } else {
            var max = settingMaxLength(f.key);
            control = h('input', { 'class': 'form-control', type: f.type || 'text', maxlength: max === null ? null : String(max),
              placeholder: f.placeholder || null, spellcheck: 'false', autocomplete: 'off' });
            control.value = current === undefined || current === null ? '' : String(current);
          }
          settingInputs[f.key] = control;
          settingsBox.appendChild(field('settings-' + f.key, f.label, control, f.help));
        });
        function settingsShown() { return needsSettings(format.value) || Object.keys(currentSettings).length > 0; }
        settingsBox.hidden = !settingsShown();
        $(format).on('change', function () { settingsBox.hidden = !settingsShown(); });
        var clearPoll = h('input', { 'class': 'form-check-input', type: 'checkbox', id: base + '-clearpoll', name: 'clearPollOverride' });
        var reason = h('textarea', { 'class': 'form-control', rows: '2', maxlength: '1000', required: true });
        var problem = h('div');
        var save = h('button', { type: 'submit', 'class': 'btn btn-primary' }, 'Save changes');
        $(clearPoll).on('change', function () { poll.disabled = clearPoll.checked; });

        var formEl = h('form', { 'class': 'ih-card mb-3', novalidate: true, 'aria-labelledby': base + '-title' },
          h('h3', { id: base + '-title', 'class': 'mt-0', text: 'Edit source' }),
          problem,
          field('name', 'Name', name),
          h('div', { 'class': 'row g-2' },
            h('div', { 'class': 'col-sm-4' }, field('status', 'Status', status)),
            h('div', { 'class': 'col-sm-4' }, field('trust', 'Trust', trust)),
            h('div', { 'class': 'col-sm-4' }, field('rights', 'Rights', rights))),
          field('rightsEvidence', 'Rights evidence', evidence, 'Where permission to list this source comes from (a link, a message, a license). Required in practice for Permitted.'),
          field('visibility', 'Visibility', visibility, 'Unlisted sources are held to the same rights rule, are never shown publicly, and export only through their private feed address.'),
          visibilityNote,
          field('format', 'Format', format),
          settingsBox,
          field('pollOverrideMinutes', 'Poll interval override (minutes)', poll, 'Leave empty to keep the current setting. ' + C.pollOverrideMin + ' to ' + C.pollOverrideMax + ' minutes.'),
          h('div', { 'class': 'form-check mb-3' }, clearPoll, h('label', { 'class': 'form-check-label', 'for': clearPoll.id, text: 'Remove the override and use adaptive polling' })),
          field('reason', 'Reason', reason, 'Recorded in the audit log. At least ' + C.reasonMinLength + ' characters.'),
          // Sticks to the bottom of the panel while the form is in view, so Save stays reachable on a phone.
          h('div', { 'class': 'ih-form-actions-sticky' }, save));

        $(formEl).on('submit', function (ev) {
          ev.preventDefault();
          IH.clear(problem);
          var body = {
            name: null, status: null, trust: null, rights: null, rightsEvidence: null, format: null,
            pollOverrideMinutes: null, clearPollOverride: null, reason: String(reason.value).trim(), settingsJson: null, visibility: null
          };
          var changes = [];
          var nameV = String(name.value).trim();
          if (nameV && nameV !== (s.name || '')) { body.name = nameV; changes.push('name'); }
          if (status.value !== s.status) { body.status = status.value; changes.push('status ' + s.status + ' → ' + status.value); }
          if (trust.value !== s.trust) { body.trust = trust.value; changes.push('trust ' + s.trust + ' → ' + trust.value); }
          if (rights.value !== s.rights) { body.rights = rights.value; changes.push('rights ' + s.rights + ' → ' + rights.value); }
          var ev2 = String(evidence.value).trim();
          if (ev2 !== (s.rightsEvidence || '')) { body.rightsEvidence = ev2; changes.push('rights evidence'); }
          if (format.value !== s.format) { body.format = format.value; changes.push('format'); }
          if (visibility.value !== visibilityOf(s)) { body.visibility = visibility.value; changes.push('visibility ' + visibilityOf(s) + ' → ' + visibility.value); }
          if (clearPoll.checked) {
            if (!IH.isBlank(s.pollOverrideMinutes)) { body.clearPollOverride = true; changes.push('poll override removed'); }
          } else if (String(poll.value).trim() !== '') {
            var minutes = Number(poll.value);
            if (!isFinite(minutes) || Math.floor(minutes) !== minutes || minutes < C.pollOverrideMin || minutes > C.pollOverrideMax) {
              IH.replace(problem, h('div', { 'class': 'alert alert-danger', role: 'alert', text: 'Poll interval override must be a whole number from ' + C.pollOverrideMin + ' to ' + C.pollOverrideMax + '.' }));
              poll.focus();
              return;
            }
            if (minutes !== s.pollOverrideMinutes) { body.pollOverrideMinutes = minutes; changes.push('poll override ' + minutes + ' min'); }
          }
          if (!settingsBox.hidden) {
            var raw = {};
            settingsFields.forEach(function (f) { raw[f.key] = settingInputs[f.key].value; });
            var wanted = settingsObject(raw);
            var settingsChanged = canonicalSettings(wanted) !== canonicalSettings(currentSettings);
            // Checked only when the settings or the format change, so a source with incomplete settings can still be
            // disabled, quarantined or renamed.
            var settingsError = settingsChanged || format.value !== s.format ? settingsProblem(wanted, format.value) : null;
            if (settingsError) {
              IH.replace(problem, h('div', { 'class': 'alert alert-danger', role: 'alert', text: settingsError }));
              settingInputs.bundleId.focus();
              return;
            }
            if (settingsChanged) {
              body.settingsJson = Object.keys(wanted).length ? JSON.stringify(wanted) : '';
              changes.push(Object.keys(wanted).length ? 'adapter settings' : 'adapter settings removed');
            }
          }
          if (!changes.length) {
            IH.replace(problem, h('div', { 'class': 'alert alert-info', role: 'status', text: 'Nothing has changed.' }));
            return;
          }
          if (body.reason.length < C.reasonMinLength) {
            IH.replace(problem, h('div', { 'class': 'alert alert-danger', role: 'alert', text: 'Enter a reason of at least ' + C.reasonMinLength + ' characters.' }));
            reason.focus();
            return;
          }
          var destructive = (body.status && C.destructiveSourceStatuses.indexOf(body.status) >= 0) ||
            body.rights === 'Revoked' || body.rights === 'Restricted' || body.trust === 'Blocked' || body.trust === 'Quarantined';

          function send() {
            return IH.api('PATCH', '/admin/sources/' + s.id, { body: body });
          }
          function done(updated) {
            IH.flash('Saved ' + (s.name || 'source #' + s.id) + ': ' + changes.join(', ') + '.');
            if (updated && typeof updated === 'object' && updated.id) renderPanel(updated); else openPanel(s.id);
            list.refresh();
          }
          var visibilityEffect = body.visibility ? visibilityConsequence[body.visibility] || null : null;
          // An Unlisted source (after this edit) publishes nothing: what stops is its private feed address, at once.
          var unlistedAfter = (body.visibility || visibilityOf(s)) === UNLISTED;
          var destructiveEffect = !destructive ? null : unlistedAfter
            ? 'Its private feed address answers 404 from the next request until ' + rightsRuleText + ' again.'
            : 'Listings from this source stop being published at the next publication unless ' + rightsRuleText + '.';
          if (destructive || visibilityEffect) {
            IH.confirmAction({
              title: 'Confirm changes to ' + (s.name || 'source #' + s.id),
              what: 'You are changing: ' + changes.join('; ') + '.',
              consequence: [visibilityEffect, destructiveEffect].filter(Boolean).join(' '),
              confirmLabel: 'Save changes',
              reasonValue: body.reason,
              onConfirm: function (v) { body.reason = v.reason; return send(); }
            }).then(function (updated) { if (updated) done(updated); });
            return;
          }
          save.disabled = true;
          send().then(done, function (err) { IH.replace(problem, IH.problemNode(err)); }).then(function () { save.disabled = false; });
        });
        return formEl;
      }

      // ------------------------------------------------ private feed panel (unlisted sources only)

      /** Removes the one-time block of feed addresses and blanks its fields. Runs when the panel closes, another source is
          opened, the panel is redrawn, the list loads, or Done is pressed. */
      function dropFeedOnce() {
        if (!feedOnce) return;
        feedOnce.inputs.forEach(function (input) { input.value = ''; });
        if (feedOnce.node.parentNode) feedOnce.node.parentNode.removeChild(feedOnce.node);
        feedOnce = null;
      }

      function feedPanel(s) {
        var box = h('section', { id: 'private-feed-panel', 'class': 'ih-card ih-feed-panel mb-3', 'aria-labelledby': 'private-feed-title' });
        renderFeedPanel(box, s);
        return box;
      }

      function renderFeedPanel(box, s) {
        var feed = s.privateFeed && s.privateFeed.prefix ? s.privateFeed : null;
        var actions = h('div', { 'class': 'ih-actions' });
        if (canManageFeed) {
          var make = feed
            ? IH.button('Rotate address…', { icon: 'RotateCw', variant: 'btn-outline-danger', onClick: function () { createFeedToken(s, box, true); } })
            : IH.button('Generate address…', { icon: 'KeyRound', variant: 'btn-primary', onClick: function () { createFeedToken(s, box, false); } });
          make.id = feed ? 'btn-feed-rotate' : 'btn-feed-generate';
          actions.appendChild(make);
        }
        if (feed && canOperate) {
          var revoke = IH.button('Revoke address…', { icon: 'Ban', variant: 'btn-outline-danger', onClick: function () { revokeFeedToken(s); } });
          revoke.id = 'btn-feed-revoke';
          actions.appendChild(revoke);
        }
        IH.replace(box,
          h('h3', { id: 'private-feed-title', 'class': 'mt-0', text: 'Private feed' }),
          feed
            ? h('p', { 'class': 'ih-feed-state' }, 'Address created ', IH.fmtDate(feed.createdAt), ' (token ', h('code', { text: feed.prefix + '…' }),
              '). It cannot be shown again.')
            : h('p', { 'class': 'ih-feed-state', text: 'No private feed address yet.' }),
          meetsRightsRule(s) ? null : h('p', { 'class': 'alert alert-warning ih-feed-rule',
            text: 'The address answers 404 until ' + rightsRuleText + '. Not met now: ' + rightsRuleFailures(s).join(', ') + '.' }),
          actions.firstChild ? actions : null);
      }

      /** Owner only: POST feed-token creates the address, or replaces it when one exists (rotate). The server commits the
          new token even when the dialog is closed while the request runs, so the answer is handled then too: normally once
          the dialog has closed with it, otherwise as soon as it arrives. */
      function createFeedToken(s, box, rotate) {
        var name = s.name || 'source #' + s.id;
        var my = panelSeq;
        var dialogOpen = true;
        var handled = false;
        function handle(r) {
          if (handled || !r || typeof r !== 'object') return;
          handled = true;
          feedTokenCreated(s, box, rotate, my, r);
        }
        IH.confirmAction({
          title: (rotate ? 'Rotate the private feed address of ' : 'Create a private feed address for ') + name,
          what: rotate ? 'The current address stops working at once for everyone who has it.'
            : 'Creates a secret address through which installer apps read this source\'s apps.',
          consequence: 'The new address is shown once, here in the panel. Anyone who has it can use it and pass it on; if it is lost, rotate it.',
          confirmLabel: rotate ? 'Rotate address' : 'Create address',
          danger: !!rotate,
          onConfirm: function (v) {
            return IH.api('POST', '/admin/sources/' + s.id + '/feed-token', { body: { reason: v.reason } }).then(function (r) {
              if (!dialogOpen) handle(r);
              return r;
            });
          }
        }).then(function (r) {
          dialogOpen = false;
          handle(r);
        });
      }

      /** Shows a new token's addresses in the panel they were made in, if it is still open; otherwise warns. */
      function feedTokenCreated(s, box, rotate, my, r) {
        var name = s.name || 'source #' + s.id;
        var samePanel = my === panelSeq && window.document.body.contains(box);
        s.privateFeed = { prefix: r.prefix, createdAt: r.createdAt };
        if (samePanel) renderFeedPanel(box, s);
        // Bootstrap keeps "show" while the panel slides out, with "hiding" added.
        var panelOpen = panelEl.classList.contains('show') && !panelEl.classList.contains('hiding');
        if (!samePanel || !panelOpen) {
          IH.flash('The private feed address of ' + name + ' was ' + (rotate ? 'rotated' : 'created') + ' after its panel closed, so it cannot be shown. Rotate it to get an address you can copy.', 'warning');
          return;
        }
        showFeedOnce(box, Array.isArray(r.feeds) ? r.feeds : []);
        IH.flash(rotate ? 'Private feed address of ' + name + ' rotated. The previous address no longer works.' : 'Private feed address of ' + name + ' created.');
      }

      /** Operator: POST feed-token/revoke. The answer is the updated source. */
      function revokeFeedToken(s) {
        var name = s.name || 'source #' + s.id;
        IH.confirmAction({
          title: 'Revoke the private feed address of ' + name,
          what: 'The address stops working at once.',
          consequence: 'The source keeps its listings. An owner can create a new address later.',
          confirmLabel: 'Revoke address',
          onConfirm: function (v) { return IH.api('POST', '/admin/sources/' + s.id + '/feed-token/revoke', { body: { reason: v.reason } }); }
        }).then(function (updated) {
          if (!updated) return;
          IH.flash('Private feed address of ' + name + ' revoked.');
          if (typeof updated === 'object' && updated.id) renderPanel(updated); else openPanel(s.id);
        });
      }

      /** The addresses of a new token, one row per installer, shown once: kept only in these fields until dropFeedOnce. */
      function showFeedOnce(box, feeds) {
        dropFeedOnce();
        var inputs = [];
        var block = h('div', { id: 'private-feed-once', 'class': 'ih-feed-once', role: 'region', 'aria-labelledby': 'private-feed-once-title' },
          h('p', { id: 'private-feed-once-title', 'class': 'fw-semibold', text: 'Copy these addresses now. They are shown only once.' }));
        feeds.forEach(function (f) {
          var key = String(f.installer);
          var label = installerName(key);
          var inputId = 'private-feed-url-' + key.replace(/[^a-z0-9-]/gi, '');
          var input = h('input', { 'class': 'form-control font-monospace', id: inputId, readonly: true, autocomplete: 'off', spellcheck: 'false' });
          input.value = String(f.url);
          inputs.push(input);
          var status = h('div', { 'class': 'form-text', role: 'status', 'aria-live': 'polite' });
          var copy = IH.button('Copy', { icon: 'Copy', variant: 'btn-outline-primary', className: 'ih-feed-copy', ariaLabel: 'Copy the ' + label + ' address' });
          $(copy).on('click', function () { copyValue(input, status); });
          var link = safeAddLink(key, f.addLink);
          var add = null;
          if (link) {
            add = h('a', { 'class': 'btn btn-sm btn-outline-secondary ih-feed-add', rel: 'noreferrer noopener', text: 'Add to ' + label });
            add.setAttribute('href', link);
          }
          block.appendChild(h('div', { 'class': 'ih-feed-row', 'data-installer': key },
            h('label', { 'class': 'form-label', 'for': inputId, text: label }),
            h('div', { 'class': 'input-group' }, input, copy),
            add,
            status));
        });
        var done = IH.button('Done', { variant: 'btn-primary' });
        $(done).on('click', function () {
          dropFeedOnce();
          // The focused button is gone: keep keyboard focus in the panel.
          var next = box.querySelector('button');
          if (next) next.focus();
        });
        block.appendChild(h('div', { 'class': 'ih-actions' }, done));
        box.appendChild(block);
        feedOnce = { node: block, inputs: inputs };
        if (inputs.length) inputs[0].focus();
      }

      updateBulk();
      list.reload();
    }
  });
})(window.IH, window.jQuery, window);
