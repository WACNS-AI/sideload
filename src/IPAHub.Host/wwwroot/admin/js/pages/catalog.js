/* Admin catalog (spec §13): find an app, open any application (published or not) through the admin read
   GET /admin/catalog/apps/{id} (AdminCatalogAppDto), correct metadata, merge, unmerge, split, edit variants, moderate. */
(function (IH, $, window) {
  'use strict';
  var h = IH.h;
  var C = IH.C;

  function actionInfo(value) { return C.moderationActionInfo[value] || null; }
  function targetInfo(type) { return C.moderationTargetInfo[type] || { label: type, noun: type }; }
  function actionOptions() { return C.moderationActions.map(function (a) { return { value: a, label: C.moderationActionInfo[a].label }; }); }

  /** Moderation dialog: the dialog itself is the confirmation (what will happen + reason). targetType is a ModerationTargetTypes value. */
  function moderate(targetType, targetId, targetName, presetAction, reportId) {
    var initial = presetAction || C.moderationActions[0];
    var effect = h('p', { 'class': 'fw-semibold', role: 'status', text: actionInfo(initial).effect });
    var info = targetInfo(targetType);
    return IH.formDialog({
      title: 'Moderate ' + info.noun + ' #' + targetId,
      intro: [h('p', { text: 'Target: ' + info.label + ' #' + targetId + (targetName ? ' (' + targetName + ')' : '') + '.' }), effect],
      fields: [
        { name: 'action', label: 'Action', type: 'select', required: true, value: initial, options: actionOptions() },
        { name: 'reportId', label: 'Related report ID', type: 'number', min: 1, value: reportId || '', inputMode: 'numeric' }
      ],
      submitLabel: 'Apply',
      danger: true,
      onShown: function (ctx) {
        $(ctx.field('action').control).on('change', function () {
          var a = actionInfo(ctx.field('action').get());
          effect.textContent = a ? a.effect : '';
          ctx.setSubmitLabel(a ? a.label : 'Apply');
        });
        ctx.setSubmitLabel(actionInfo(initial).label);
      },
      onSubmit: function (v) {
        return IH.api('POST', '/admin/catalog/moderate', {
          body: { targetType: targetType, targetId: targetId, action: v.action, reason: v.reason, reportId: v.reportId }
        }).then(function (r) { return { action: v.action, affected: r && typeof r.affected === 'number' ? r.affected : null, publishQueued: !!(r && r.publishQueued) }; });
      }
    });
  }

  function moderationFlash(r, what) {
    var text = 'Moderation "' + actionInfo(r.action).label + '" applied to ' + what + '.';
    if (r.affected !== null) text += ' ' + r.affected + ' observation' + (r.affected === 1 ? '' : 's') + ' changed.';
    if (r.publishQueued) text += ' A publication was queued.';
    IH.flash(text);
  }

  /** Non-zero eligibility counts, one line each ("Eligible 3"). Keys are C.listingEligibilities. */
  function eligibilityNode(counts) {
    var shown = C.listingEligibilities.filter(function (e) { return counts && counts[e] > 0; });
    if (!shown.length) return IH.none('No observations');
    return h('ul', { 'class': 'list-unstyled mb-0' }, shown.map(function (e) {
      return h('li', null, IH.badge(e), ' ', h('span', { 'class': 'ih-num', text: String(counts[e]) }));
    }));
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

      // ------------------------------------------------ search (public search: published applications only)
      $('#cat-search').on('submit', function (ev) {
        ev.preventDefault();
        var q = String(IH.byId('f-q').value).trim();
        if (!q) { IH.replace(resultsHost, h('p', { 'class': 'ih-muted', text: 'Enter a name or bundle ID.' })); return; }
        var my = ++searchSeq;
        IH.replace(resultsHost, IH.loadingNode('Searching…'));
        IH.api('GET', '/search', { query: { q: q, limit: 25 } }).then(function (page) {
          if (my !== searchSeq) return;
          var items = page && Array.isArray(page.items) ? page.items : [];
          if (!items.length) { IH.replace(resultsHost, IH.emptyNode('No published application matches "' + q + '". Unpublished applications can be opened by ID.')); return; }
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

      // ------------------------------------------------ application view (admin read: published or not)
      function openApp(id) {
        var my = ++appSeq;
        currentId = id;
        $(resultsHost).find('.ih-result').each(function () { this.setAttribute('aria-pressed', Number(this.dataset.appId) === id ? 'true' : 'false'); });
        IH.replace(appHost, IH.loadingNode('Loading application #' + id + '…'));
        IH.api('GET', '/admin/catalog/apps/' + id).then(function (app) {
          if (my !== appSeq) return;
          renderApp(app);
          IH.byId('h-app').focus();
        }, function (err) {
          if (my !== appSeq) return;
          IH.replace(appHost, IH.errorNode(err, function () { openApp(id); }));
        });
      }

      function appLink(id, label) {
        var b = h('button', { type: 'button', 'class': 'btn btn-link p-0 align-baseline', text: label || ('application #' + id) });
        $(b).on('click', function () { openApp(id); });
        return b;
      }

      function renderApp(app) {
        var merged = app.mergedIntoId !== null && app.mergedIntoId !== undefined;
        var title = app.name + ' (#' + app.id + ')';
        var actions = h('div', { 'class': 'ih-actions mb-3' },
          IH.button('Correct metadata…', { icon: 'Pencil', onClick: function () { correct(app); } }),
          IH.button('Merge into…', { icon: 'Merge', disabled: merged || app.mergedFromIds.length > 0, onClick: function () { merge(app); } }),
          merged ? IH.button('Unmerge…', { icon: 'Undo2', variant: 'btn-outline-primary', onClick: function () { unmerge(app.id, app.name, app.mergedIntoId); } }) : null,
          IH.button('Split variants…', { icon: 'Split', onClick: function () { split(app); }, disabled: merged || app.variants.length < 2 }),
          IH.button('Moderate…', { icon: 'ShieldOff', variant: 'btn-outline-danger', onClick: function () {
            moderate('application', app.id, app.name).then(function (r) { if (r) { moderationFlash(r, app.name); openApp(app.id); } });
          } }));

        var status = [IH.badge(app.publishable ? 'Publishable' : 'NotPublishable')];
        if (merged) status.push(' ', IH.badge('Merged'), ' into ', appLink(app.mergedIntoId), '. It is not listed on its own until it is unmerged.');

        var mergedFrom = !app.mergedFromIds.length ? null : h('div', { 'class': 'mb-3' },
          h('h4', { 'class': 'h6', text: 'Applications merged into this one' }),
          h('ul', { 'class': 'list-unstyled mb-0' }, app.mergedFromIds.map(function (mid) {
            return h('li', { 'class': 'mb-1' }, appLink(mid), ' ',
              IH.button('Unmerge…', { icon: 'Undo2', ariaLabel: 'Unmerge application #' + mid, onClick: function () { unmerge(mid, 'application #' + mid, app.id); } }));
          })));

        var variants = !app.variants.length ? IH.emptyNode('This application has no variants.') : IH.dataTable({
          caption: 'Variants of ' + app.name,
          columns: [
            { header: 'Variant', rowHeader: true, render: function (v) { return h('div', null, h('span', { 'class': 'fw-semibold', text: v.label }), h('div', { 'class': 'small ih-muted', text: v.key + ' · #' + v.id })); } },
            { header: 'Modification', render: function (v) { return IH.badge(v.modification); } },
            { header: 'Provenance', render: function (v) { return IH.badge(v.provenance); } },
            { header: 'Latest', render: function (v) { return v.latestVersion ? h('span', null, v.latestVersion, ' ', h('span', { 'class': 'small ih-muted' }, v.latestReleaseDate ? IH.fmtDate(v.latestReleaseDate) : null)) : null; } },
            { header: 'Versions', className: 'ih-num', render: function (v) { return IH.fmtNumber(v.versionCount); } },
            { header: 'Observations', className: 'ih-cell-wrap', render: function (v) { return eligibilityNode(v.eligibility); } },
            { header: 'Publishable', className: 'ih-num', render: function (v) { return IH.fmtNumber(v.publishableObservations); } },
            { header: 'Actions', className: 'ih-col-actions', render: function (v) {
              return h('div', { 'class': 'ih-row-actions' },
                IH.button('Edit', { icon: 'Pencil', ariaLabel: 'Edit variant ' + v.label, onClick: function () { editVariant(app, v); } }),
                IH.button('Moderate', { icon: 'ShieldOff', variant: 'btn-outline-danger', ariaLabel: 'Moderate variant ' + v.label, onClick: function () {
                  moderate('variant', v.id, app.name + ' / ' + v.label).then(function (r) { if (r) { moderationFlash(r, 'variant ' + v.label); openApp(app.id); } });
                } }));
            } }
          ],
          rows: app.variants
        });

        var provenance = !app.sources.length ? IH.emptyNode('No source lists this application.') : IH.dataTable({
          caption: 'Sources listing ' + app.name,
          compact: true,
          columns: [
            { header: 'Source', rowHeader: true, render: function (s) { return h('div', null, h('span', { 'class': 'fw-semibold', text: s.sourceName + ' (#' + s.sourceId + ')' }), h('div', null, IH.urlText(s.sourceUrl, true))); } },
            { header: 'Status', render: function (s) { return h('div', null, IH.badge(s.status), ' ', IH.badge(s.trust), ' ', IH.badge(s.rights)); } },
            { header: 'Source publishable', render: function (s) { return s.sourcePublishable ? 'Yes' : 'No'; } },
            { header: 'Versions', className: 'ih-num', render: function (s) { return IH.fmtNumber(s.versionCount); } },
            { header: 'Observations', className: 'ih-cell-wrap', render: function (s) { return eligibilityNode(s.eligibility); } },
            { header: 'Seen', render: function (s) { return h('div', null, IH.fmtDate(s.firstSeenAt), h('div', { 'class': 'small ih-muted' }, 'to ', IH.fmtDate(s.lastSeenAt))); } },
            { header: 'Listed now', render: function (s) { return s.absent ? IH.badge('Absent') : 'Yes'; } },
            { header: 'Actions', className: 'ih-col-actions', render: function (s) {
              return IH.button('Moderate source', { icon: 'ShieldOff', variant: 'btn-outline-danger', ariaLabel: 'Moderate every listing of source ' + s.sourceName, onClick: function () {
                moderate('source', s.sourceId, s.sourceName).then(function (r) { if (r) { moderationFlash(r, 'source ' + s.sourceName); openApp(app.id); } });
              } });
            } }
          ],
          rows: app.sources
        });

        IH.replace(appHost,
          h('div', { 'class': 'ih-card mb-3' },
            h('h3', { 'class': 'h5', text: title }),
            h('p', null, status),
            actions,
            mergedFrom,
            IH.definitionList([
              ['Bundle ID', h('code', { text: app.bundleId })],
              ['Developer', app.developer],
              ['Subtitle', app.subtitle],
              ['Category', IH.humanize(app.category) + (app.categoryLocked ? ' (locked)' : '')],
              ['Icon URL', IH.isBlank(app.iconUrl) ? null : IH.urlText(app.iconUrl)],
              ['Created', IH.fmtDate(app.createdAt)],
              ['Updated', IH.fmtDate(app.updatedAt)]
            ]),
            IH.details('Description', IH.preText(app.description))),
          h('h3', { 'class': 'h6 mt-3', text: 'Variants' }), variants,
          h('h3', { 'class': 'h6 mt-4', text: 'Sources (provenance)' }),
          h('p', { 'class': 'small ih-muted', text: 'Moderating a source changes every listing it provides, not only this application.' }),
          provenance);
      }

      // ------------------------------------------------ dialogs
      /**
       * Metadata correction (PATCH /admin/catalog/apps/{id}, CorrectApplicationRequest). Only changed fields are sent.
       * The category baseline is the value the select actually shows: AdminCatalogAppDto.Category is an AppCategory name,
       * but a value the select does not offer must never turn into a silent "Unknown" (which would also lock it).
       * The server refuses category together with unlockCategory, so ticking unlock disables the category select.
       */
      function correct(app) {
        var knownCategory = C.categories.indexOf(app.category) >= 0;
        // What the select shows when it opens: the stored name, or the "keep" placeholder ('') for a value it does not offer.
        var categoryBaseline = knownCategory ? app.category : '';
        IH.formDialog({
          title: 'Correct metadata of ' + app.name,
          size: 'lg',
          intro: [h('p', { text: 'Only fields you change are sent. A category change locks the category against upstream updates.' }),
            knownCategory ? null : h('p', { 'class': 'alert alert-warning', role: 'status', text: 'The stored category "' + app.category + '" is not one this page knows. Choose a category only if you want to replace it.' })],
          fields: [
            { name: 'name', label: 'Name', value: app.name, maxLength: C.nameMaxLength, required: true },
            { name: 'description', label: 'Description', type: 'textarea', rows: 6, value: app.description || '', maxLength: 20000 },
            { name: 'iconUrl', label: 'Icon URL', type: 'url', value: app.iconUrl || '', spellcheck: false,
              validate: function (v) { return v && !/^https:\/\/\S+$/i.test(v) ? 'Enter an https:// URL or leave it empty.' : null; } },
            { name: 'category', label: 'Category', type: 'select', options: C.categories, value: categoryBaseline,
              placeholderOption: knownCategory ? undefined : 'Keep the stored category',
              help: app.categoryLocked ? 'The category is locked: upstream sources cannot change it.' : 'Upstream sources may change the category until it is set here.' },
            { name: 'unlockCategory', label: 'Unlock the category so upstream sources can set it again', type: 'checkbox',
              help: app.categoryLocked ? 'The category itself is kept; only the lock is removed.' : 'The category is not locked now.' }
          ],
          submitLabel: 'Save corrections',
          onShown: function (ctx) {
            var cat = ctx.field('category');
            var unlock = ctx.field('unlockCategory');
            $(unlock.control).on('change', function () {
              if (unlock.get()) { cat.control.value = categoryBaseline; cat.control.disabled = true; } else { cat.control.disabled = false; }
            });
          },
          onSubmit: function (v, ctx) {
            var body = { name: null, description: null, iconUrl: null, category: null, unlockCategory: null, reason: v.reason };
            var changed = false;
            if (v.name !== app.name) { body.name = v.name; changed = true; }
            if (v.description !== (app.description || '')) { body.description = v.description; changed = true; }
            if (v.iconUrl !== (app.iconUrl || '')) { body.iconUrl = v.iconUrl; changed = true; }
            if (v.unlockCategory) { body.unlockCategory = true; changed = true; }
            else if (v.category !== '' && v.category !== categoryBaseline) { body.category = v.category; changed = true; }
            if (!changed) { ctx.showNote(h('div', { 'class': 'alert alert-info', role: 'status', text: 'Nothing has changed.' })); return { keepOpen: true }; }
            return IH.api('PATCH', '/admin/catalog/apps/' + app.id, { body: body });
          }
        }).then(function (r) { if (r) { IH.flash('Metadata of ' + app.name + ' saved.'); openApp(app.id); } });
      }

      function merge(app) {
        IH.formDialog({
          title: 'Merge ' + app.name + ' into another application',
          intro: [
            h('p', { 'class': 'fw-semibold', text: 'Application #' + app.id + ' (' + app.name + ') will be recorded as merged into the target and stops being listed on its own.' }),
            h('p', { text: 'Nothing is moved or deleted. Use Unmerge on #' + app.id + ' to reverse it.' })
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
        }).then(function (r) { if (r) { IH.flash(app.name + ' merged into application #' + r.targetId + '.'); openApp(app.id); } });
      }

      /** POST /admin/catalog/unmerge (UnmergeApplicationRequest): applicationId is the application that was merged away. */
      function unmerge(mergedId, mergedName, targetId) {
        IH.confirmAction({
          title: 'Unmerge ' + mergedName,
          what: 'Application #' + mergedId + ' is no longer merged into application #' + targetId + '.',
          consequence: 'It is listed on its own again at the next publication, if its listings are eligible.',
          confirmLabel: 'Unmerge',
          danger: false,
          onConfirm: function (v) { return IH.api('POST', '/admin/catalog/unmerge', { body: { applicationId: mergedId, reason: v.reason } }); }
        }).then(function (r) { if (r) { IH.flash('Application #' + mergedId + ' unmerged.'); openApp(mergedId); } });
      }

      function split(app) {
        var variants = app.variants;
        IH.formDialog({
          title: 'Split ' + app.name,
          size: 'lg',
          intro: [h('p', { 'class': 'fw-semibold', text: 'The chosen variants move out of application #' + app.id + ' into a new application with the same bundle ID.' }),
            h('p', { text: 'Their versions and download links move with them. At least one variant must stay.' })],
          fields: [
            { name: 'variantIds', label: 'Variants to move', type: 'checkboxes', required: true,
              options: variants.map(function (v) { return { value: String(v.id), label: v.label + ' (#' + v.id + ', ' + v.versionCount + ' versions)', help: IH.humanize(v.modification) + ' · ' + v.key }; }),
              validate: function (v) { return v.length >= variants.length ? 'Leave at least one variant in ' + app.name + '.' : null; } },
            { name: 'newName', label: 'Name of the new application', required: true, maxLength: C.nameMaxLength, value: app.name }
          ],
          submitLabel: 'Split',
          danger: true,
          onSubmit: function (v) {
            return IH.api('POST', '/admin/catalog/split', {
              body: { applicationId: app.id, variantIds: v.variantIds.map(Number), newName: v.newName, reason: v.reason }
            });
          }
        }).then(function (created) {
          if (!created) return;
          IH.flash('Variants moved to the new application "' + created.name + '" (#' + created.id + ').');
          openApp(app.id);
        });
      }

      function editVariant(app, v) {
        IH.formDialog({
          title: 'Edit variant ' + v.label,
          intro: 'Only fields you change are sent. Set provenance to Verified only with publisher evidence; it is not a safety claim.',
          fields: [
            { name: 'label', label: 'Label', value: v.label, required: true, maxLength: C.nameMaxLength },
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
      IH.fillSelect(IH.byId('m-type'), C.moderationTargetTypes.map(function (t) { return { value: t, label: targetInfo(t).label }; }));
      IH.fillSelect(IH.byId('m-action'), actionOptions());
      var params = new window.URLSearchParams(window.location.search);
      if (params.get('reportId')) IH.byId('m-report').value = params.get('reportId');
      if (params.get('targetType') && C.moderationTargetTypes.indexOf(params.get('targetType')) >= 0) IH.byId('m-type').value = params.get('targetType');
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
          if (r) moderationFlash(r, targetInfo(type).noun + ' #' + id);
        });
      });

      if (params.get('app')) openApp(Number(params.get('app')));
    }
  });
})(window.IH, window.jQuery, window);
