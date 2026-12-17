/* Admin catalog (spec §13): find an app (public search), merge/split, metadata correction, variant edits, moderation. */
(function (IH, $, window) {
  'use strict';
  var h = IH.h;
  var C = IH.C;

  function actionDef(value) {
    var found = null;
    C.moderationActions.forEach(function (a) { if (a.value === value) found = a; });
    return found;
  }

  function targetLabel(type) {
    var found = type;
    C.moderationTargetTypes.forEach(function (t) { if (t.value === type) found = t.label; });
    return found;
  }

  /** Moderation dialog: the dialog itself is the confirmation (what will happen + reason). */
  function moderate(targetType, targetId, targetName, presetAction, reportId) {
    var initial = presetAction || 'exclude';
    var effect = h('p', { 'class': 'fw-semibold', role: 'status', text: actionDef(initial).effect });
    return IH.formDialog({
      title: 'Moderate ' + targetLabel(targetType).toLowerCase() + ' #' + targetId,
      intro: [h('p', { text: 'Target: ' + targetLabel(targetType) + ' #' + targetId + (targetName ? ' (' + targetName + ')' : '') + '.' }), effect],
      fields: [
        { name: 'action', label: 'Action', type: 'select', required: true, value: initial, options: C.moderationActions.map(function (a) { return { value: a.value, label: a.label }; }) },
        { name: 'reportId', label: 'Related report ID', type: 'number', min: 1, value: reportId || '', inputMode: 'numeric' }
      ],
      submitLabel: 'Apply',
      danger: true,
      onShown: function (ctx) {
        $(ctx.field('action').control).on('change', function () {
          var a = actionDef(ctx.field('action').get());
          effect.textContent = a ? a.effect : '';
          ctx.setSubmitLabel(a ? a.label : 'Apply');
        });
        ctx.setSubmitLabel(actionDef(initial).label);
      },
      onSubmit: function (v) {
        return IH.api('POST', '/admin/catalog/moderate', {
          body: { targetType: targetType, targetId: targetId, action: v.action, reason: v.reason, reportId: v.reportId }
        }).then(function () { return { action: v.action }; });
      }
    });
  }

  IH.page({
    id: 'catalog',
    policy: 'moderate',
    init: function () {
      var resultsHost = IH.byId('cat-results');
      var appHost = IH.byId('cat-app');
      var currentId = null;
      var searchSeq = 0;
      var appSeq = 0;

      // ------------------------------------------------ search
      $('#cat-search').on('submit', function (ev) {
        ev.preventDefault();
        var q = String(IH.byId('f-q').value).trim();
        if (!q) { IH.replace(resultsHost, h('p', { 'class': 'ih-muted', text: 'Enter a name or bundle ID.' })); return; }
        var my = ++searchSeq;
        IH.replace(resultsHost, IH.loadingNode('Searching…'));
        IH.api('GET', '/search', { query: { q: q, limit: 25 } }).then(function (page) {
          if (my !== searchSeq) return;
          var items = page && Array.isArray(page.items) ? page.items : [];
          if (!items.length) { IH.replace(resultsHost, IH.emptyNode('No published application matches "' + q + '".')); return; }
          var ul = h('ul', { 'class': 'ih-results', 'aria-label': 'Search results' });
          items.forEach(function (a) {
            var btn = h('button', { type: 'button', 'class': 'ih-result', 'aria-pressed': a.id === currentId ? 'true' : 'false', dataset: { appId: a.id } },
              h('span', { 'class': 'ih-result-name', text: a.name }),
              h('span', { 'class': 'ih-result-meta', text: a.bundleId + ' · #' + a.id + ' · ' + IH.humanize(a.category) +
                (a.latestVersion ? ' · ' + a.latestVersion : '') + ' · ' + a.variantCount + ' variant' + (a.variantCount === 1 ? '' : 's') }));
            $(btn).on('click', function () { openApp(a.id); });
            ul.appendChild(h('li', null, btn));
          });
          IH.replace(resultsHost, h('p', { 'class': 'small ih-muted', text: items.length + ' result' + (items.length === 1 ? '' : 's') + (page.nextCursor ? ' (first page; refine the search to narrow it)' : '') }), ul);
        }, function (err) {
          if (my !== searchSeq) return;
          IH.replace(resultsHost, IH.errorNode(err));
        });
      });

      $('#cat-open').on('submit', function (ev) {
        ev.preventDefault();
        var id = Number(IH.byId('f-appid').value);
        if (!id || id < 1 || Math.floor(id) !== id) { IH.replace(resultsHost, h('div', { 'class': 'alert alert-danger', role: 'alert', text: 'Enter a positive whole number.' })); return; }
        openApp(id);
      });

      // ------------------------------------------------ application view
      function openApp(id) {
        var my = ++appSeq;
        currentId = id;
        $(resultsHost).find('.ih-result').each(function () { this.setAttribute('aria-pressed', Number(this.dataset.appId) === id ? 'true' : 'false'); });
        IH.replace(appHost, IH.loadingNode('Loading application #' + id + '…'));
        Promise.all([
          IH.api('GET', '/apps/' + id),
          IH.api('GET', '/apps/' + id + '/sources').then(null, function () { return null; })
        ]).then(function (res) {
          if (my !== appSeq) return;
          renderApp(res[0], res[1]);
          IH.byId('h-app').focus();
        }, function (err) {
          if (my !== appSeq) return;
          if (err.status === 404) {
            IH.replace(appHost, h('div', { 'class': 'alert alert-warning', role: 'alert' },
              h('p', { 'class': 'fw-semibold mb-1', text: 'Application #' + id + ' is not published.' }),
              h('p', { 'class': 'mb-0', text: 'The public API shows only published applications. To include or restore an unpublished one, use "Moderate by ID" with target type Application and ID ' + id + '.' })));
            IH.byId('m-type').value = 'Application';
            IH.byId('m-id').value = String(id);
            return;
          }
          IH.replace(appHost, IH.errorNode(err, function () { openApp(id); }));
        });
      }

      function renderApp(app, sources) {
        var title = app.name + ' (#' + app.id + ')';
        var actions = h('div', { 'class': 'ih-actions mb-3' },
          IH.button('Correct metadata…', { icon: 'Pencil', onClick: function () { correct(app); } }),
          IH.button('Merge into…', { icon: 'Merge', onClick: function () { merge(app); } }),
          IH.button('Split variants…', { icon: 'Split', onClick: function () { split(app, false); }, disabled: app.variants.length < 2 }),
          IH.button('Unmerge…', { icon: 'Undo2', onClick: function () { split(app, true); }, disabled: app.variants.length < 2 }),
          IH.button('Moderate…', { icon: 'ShieldOff', variant: 'btn-outline-danger', onClick: function () {
            moderate('Application', app.id, app.name).then(function (r) { if (r) { IH.flash('Moderation "' + r.action + '" applied to ' + app.name + '.'); openApp(app.id); } });
          } }));

        var variants = IH.dataTable({
          caption: 'Variants of ' + app.name,
          columns: [
            { header: 'Variant', rowHeader: true, render: function (v) { return h('div', null, h('span', { 'class': 'fw-semibold', text: v.label }), h('div', { 'class': 'small ih-muted', text: v.key + ' · #' + v.id })); } },
            { header: 'Modification', render: function (v) { return IH.badge(v.modification); } },
            { header: 'Provenance', render: function (v) { return IH.badge(v.provenance); } },
            { header: 'Latest', render: function (v) { return v.latestVersion ? h('span', null, v.latestVersion, ' ', h('span', { 'class': 'small ih-muted' }, v.latestReleaseDate ? IH.fmtDate(v.latestReleaseDate) : null)) : null; } },
            { header: 'Versions', className: 'ih-num', render: function (v) { return IH.fmtNumber(v.versionCount); } },
            { header: 'Actions', className: 'ih-col-actions', render: function (v) {
              return h('div', { 'class': 'ih-row-actions' },
                IH.button('Edit', { icon: 'Pencil', ariaLabel: 'Edit variant ' + v.label, onClick: function () { editVariant(app, v); } }),
                IH.button('Moderate', { icon: 'ShieldOff', variant: 'btn-outline-danger', ariaLabel: 'Moderate variant ' + v.label, onClick: function () {
                  moderate('Variant', v.id, app.name + ' / ' + v.label).then(function (r) { if (r) { IH.flash('Moderation "' + r.action + '" applied to variant ' + v.label + '.'); openApp(app.id); } });
                } }));
            } }
          ],
          rows: app.variants || []
        });

        var provenance = !sources ? h('p', { 'class': 'ih-muted', text: 'Provenance could not be loaded.' })
          : !sources.length ? IH.emptyNode('No sources list this application.')
          : IH.dataTable({
            caption: 'Sources listing ' + app.name,
            compact: true,
            columns: [
              { header: 'Source', rowHeader: true, render: function (s) { return h('div', null, h('span', { 'class': 'fw-semibold', text: s.sourceName }), h('div', null, IH.urlText(s.sourceUrl))); } },
              { header: 'Trust', render: function (s) { return IH.badge(s.trust); } },
              { header: 'Versions', className: 'ih-num', render: function (s) { return IH.fmtNumber(s.versionCount); } },
              { header: 'First seen', render: function (s) { return IH.fmtDate(s.firstSeenAt); } },
              { header: 'Last seen', render: function (s) { return IH.fmtDate(s.lastSeenAt); } },
              { header: 'Listed now', render: function (s) { return s.absent ? IH.badge('Absent') : 'Yes'; } },
              { header: 'Actions', className: 'ih-col-actions', render: function (s) {
                return IH.button('Moderate', { icon: 'ShieldOff', variant: 'btn-outline-danger', ariaLabel: 'Moderate source ' + s.sourceName, onClick: function () {
                  moderate('Source', s.sourceId, s.sourceName).then(function (r) { if (r) IH.flash('Moderation "' + r.action + '" applied to source ' + s.sourceName + '.'); });
                } });
              } }
            ],
            rows: sources
          });

        IH.replace(appHost,
          h('div', { 'class': 'ih-card mb-3' },
            h('h3', { 'class': 'h5', text: title }),
            actions,
            IH.definitionList([
              ['Bundle ID', h('code', { text: app.bundleId })],
              ['Developer', app.developer],
              ['Subtitle', app.subtitle],
              ['Category', IH.humanize(app.category)],
              ['Tags', app.tags && app.tags.length ? app.tags.join(', ') : null],
              ['Icon URL', IH.isBlank(app.iconUrl) ? null : IH.urlText(app.iconUrl)],
              ['Created', IH.fmtDate(app.createdAt)],
              ['Updated', IH.fmtDate(app.updatedAt)]
            ]),
            IH.details('Description', IH.preText(app.description))),
          h('h3', { 'class': 'h6 mt-3', text: 'Variants' }), variants,
          h('h3', { 'class': 'h6 mt-4', text: 'Provenance' }), provenance);
      }

      // ------------------------------------------------ dialogs
      function correct(app) {
        IH.formDialog({
          title: 'Correct metadata of ' + app.name,
          size: 'lg',
          intro: 'Only fields you change are sent. A category change locks the category against upstream updates.',
          fields: [
            { name: 'name', label: 'Name', value: app.name, maxLength: 300, required: true },
            { name: 'description', label: 'Description', type: 'textarea', rows: 6, value: app.description || '', maxLength: 20000 },
            { name: 'iconUrl', label: 'Icon URL', type: 'url', value: app.iconUrl || '', spellcheck: false,
              validate: function (v) { return v && !/^https:\/\/\S+$/i.test(v) ? 'Enter an https:// URL or leave it empty.' : null; } },
            { name: 'category', label: 'Category', type: 'select', options: C.categories, value: app.category },
            { name: 'unlockCategory', label: 'Unlock the category so upstream sources can set it again', type: 'checkbox' }
          ],
          submitLabel: 'Save corrections',
          onSubmit: function (v, ctx) {
            var body = { name: null, description: null, iconUrl: null, category: null, unlockCategory: null, reason: v.reason };
            var changed = false;
            if (v.name !== app.name) { body.name = v.name; changed = true; }
            if (v.description !== (app.description || '')) { body.description = v.description; changed = true; }
            if (v.iconUrl !== (app.iconUrl || '')) { body.iconUrl = v.iconUrl; changed = true; }
            if (v.category !== app.category) { body.category = v.category; changed = true; }
            if (v.unlockCategory) { body.unlockCategory = true; changed = true; }
            if (!changed) { ctx.showNote(h('div', { 'class': 'alert alert-info', role: 'status', text: 'Nothing has changed.' })); return { keepOpen: true }; }
            return IH.api('PATCH', '/admin/catalog/apps/' + app.id, { body: body });
          }
        }).then(function (r) { if (r) { IH.flash('Metadata of ' + app.name + ' saved.'); openApp(app.id); } });
      }

      function merge(app) {
        IH.formDialog({
          title: 'Merge ' + app.name + ' into another application',
          intro: [
            h('p', { 'class': 'fw-semibold', text: 'Application #' + app.id + ' (' + app.name + ') will be merged into the target. Its variants and versions are then listed under the target application.' }),
            h('p', { text: 'The merge is recorded and can be reversed by splitting the variants out again.' })
          ],
          fields: [
            { name: 'targetId', label: 'Target application ID', type: 'number', min: 1, required: true, inputMode: 'numeric',
              validate: function (v) { return v === app.id ? 'Choose a different application.' : null; } }
          ],
          submitLabel: 'Merge',
          danger: true,
          onSubmit: function (v) {
            return IH.api('POST', '/admin/catalog/merge', { body: { sourceId: app.id, targetId: v.targetId, reason: v.reason } }).then(function () { return { targetId: v.targetId }; });
          }
        }).then(function (r) { if (r) { IH.flash(app.name + ' merged into application #' + r.targetId + '.'); openApp(r.targetId); } });
      }

      function split(app, unmerge) {
        var variants = app.variants || [];
        IH.formDialog({
          title: (unmerge ? 'Unmerge variants of ' : 'Split ') + app.name,
          size: 'lg',
          intro: unmerge
            ? [h('p', { 'class': 'fw-semibold', text: 'IPAHub has no separate unmerge operation: undoing a merge is a split.' }),
              h('p', { text: 'Choose the variants that came from the merged application. They move into a new application with the name you give, and #' + app.id + ' keeps the rest.' })]
            : [h('p', { 'class': 'fw-semibold', text: 'The chosen variants move out of application #' + app.id + ' into a new application.' }),
              h('p', { text: 'Their versions and download links move with them. At least one variant must stay.' })],
          fields: [
            { name: 'variantIds', label: 'Variants to move', type: 'checkboxes', required: true,
              options: variants.map(function (v) { return { value: String(v.id), label: v.label + ' (#' + v.id + ', ' + v.versionCount + ' versions)', help: IH.humanize(v.modification) + ' · ' + v.key }; }),
              validate: function (v) { return v.length >= variants.length ? 'Leave at least one variant in ' + app.name + '.' : null; } },
            { name: 'newName', label: 'Name of the new application', required: true, maxLength: 300, value: app.name }
          ],
          submitLabel: unmerge ? 'Unmerge' : 'Split',
          danger: true,
          onSubmit: function (v) {
            return IH.api('POST', '/admin/catalog/split', {
              body: { applicationId: app.id, variantIds: v.variantIds.map(Number), newName: v.newName, reason: v.reason }
            }).then(function () { return { newName: v.newName, moved: v.variantIds.length }; });
          }
        }).then(function (r) {
          if (r) { IH.flash(r.moved + ' variant' + (r.moved === 1 ? '' : 's') + ' moved to the new application "' + r.newName + '".'); openApp(app.id); }
        });
      }

      function editVariant(app, v) {
        IH.formDialog({
          title: 'Edit variant ' + v.label,
          intro: 'Only fields you change are sent. Set provenance to Verified only with publisher evidence; it is not a safety claim.',
          fields: [
            { name: 'label', label: 'Label', value: v.label, required: true, maxLength: 200 },
            { name: 'modification', label: 'Modification', type: 'select', options: C.modifications, value: v.modification },
            { name: 'provenance', label: 'Provenance', type: 'select', options: C.provenanceStates, value: v.provenance }
          ],
          submitLabel: 'Save variant',
          onSubmit: function (vals, ctx) {
            var body = { label: null, modification: null, provenance: null, reason: vals.reason };
            var changed = false;
            if (vals.label !== v.label) { body.label = vals.label; changed = true; }
            if (vals.modification !== v.modification) { body.modification = vals.modification; changed = true; }
            if (vals.provenance !== v.provenance) { body.provenance = vals.provenance; changed = true; }
            if (!changed) { ctx.showNote(h('div', { 'class': 'alert alert-info', role: 'status', text: 'Nothing has changed.' })); return { keepOpen: true }; }
            return IH.api('PATCH', '/admin/catalog/variants/' + v.id, { body: body });
          }
        }).then(function (r) { if (r) { IH.flash('Variant ' + v.label + ' saved.'); openApp(app.id); } });
      }

      // ------------------------------------------------ moderate by ID
      var modForm = IH.byId('mod-by-id');
      IH.fillSelect(IH.byId('m-type'), C.moderationTargetTypes);
      IH.fillSelect(IH.byId('m-action'), C.moderationActions.map(function (a) { return { value: a.value, label: a.label }; }));
      var params = new window.URLSearchParams(window.location.search);
      if (params.get('reportId')) IH.byId('m-report').value = params.get('reportId');
      if (params.get('targetType')) IH.byId('m-type').value = params.get('targetType');
      if (params.get('targetId')) IH.byId('m-id').value = params.get('targetId');

      $(modForm).on('submit', function (ev) {
        ev.preventDefault();
        var problem = IH.byId('mod-by-id-problem');
        IH.clear(problem);
        var type = IH.byId('m-type').value;
        var id = Number(IH.byId('m-id').value);
        var reportRaw = String(IH.byId('m-report').value).trim();
        var reportId = reportRaw ? Number(reportRaw) : null;
        if (!id || id < 1 || Math.floor(id) !== id) { IH.replace(problem, h('div', { 'class': 'alert alert-danger', role: 'alert', text: 'Enter the target ID as a positive whole number.' })); IH.byId('m-id').focus(); return; }
        if (reportRaw && (!reportId || reportId < 1 || Math.floor(reportId) !== reportId)) { IH.replace(problem, h('div', { 'class': 'alert alert-danger', role: 'alert', text: 'The report ID must be a positive whole number.' })); IH.byId('m-report').focus(); return; }
        moderate(type, id, null, IH.byId('m-action').value, reportId).then(function (r) {
          if (r) IH.flash('Moderation "' + r.action + '" applied to ' + targetLabel(type).toLowerCase() + ' #' + id + '.');
        });
      });

      if (params.get('app')) openApp(Number(params.get('app')));
    }
  });
})(window.IH, window.jQuery, window);
