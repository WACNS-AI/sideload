/* Admin reports: list (cursor-paged, client-side filters over loaded pages) and resolve with a reason. */
(function (IH, $, window) {
  'use strict';
  var h = IH.h;
  var C = IH.C;

  IH.page({
    id: 'reports',
    policy: 'read',
    init: function () {
      var canModerate = IH.can('moderate');
      var form = IH.byId('report-filters');
      var stateSel = IH.byId('f-state');
      var kindSel = IH.byId('f-kind');
      var known = { state: [C.reportOpenState].concat(C.reportResolutionStates.map(function (s) { return s.value; })), kind: ['abuse', 'correction', 'takedown', 'broken_link', 'other'] };
      IH.fillSelect(stateSel, known.state, { anyLabel: 'Any state', selected: C.reportOpenState });
      IH.fillSelect(kindSel, known.kind.map(function (k) { return { value: k, label: k.replace('_', ' ') }; }), { anyLabel: 'Any kind' });

      function target(r) {
        var text = IH.humanize(r.targetType) + (IH.isBlank(r.targetId) ? '' : ' #' + r.targetId);
        if (!canModerate || IH.isBlank(r.targetId)) return text;
        var known = C.moderationTargetTypes.some(function (t) { return t.value.toLowerCase() === String(r.targetType).toLowerCase(); });
        var match = null;
        C.moderationTargetTypes.forEach(function (t) { if (t.value.toLowerCase() === String(r.targetType).toLowerCase()) match = t.value; });
        if (!known) return text;
        return h('a', { href: '/admin/catalog.html?targetType=' + encodeURIComponent(match) + '&targetId=' + encodeURIComponent(r.targetId) + '&reportId=' + encodeURIComponent(r.id), text: text,
          title: 'Open the moderation form for this target' });
      }

      var list = IH.pagedView({
        container: IH.byId('report-list'),
        mode: 'append',
        noun: 'Reports',
        emptyText: 'No reports.',
        filter: function (r) {
          return (!stateSel.value || r.state === stateSel.value) && (!kindSel.value || r.kind === kindSel.value);
        },
        fetch: function (cursor) { return IH.api('GET', '/admin/reports', { query: { cursor: cursor, limit: C.pageLimit } }); },
        render: function (items) {
          return IH.dataTable({
            caption: 'Reports',
            columns: [
              { header: 'Received', render: function (r) { return IH.fmtDate(r.createdAt); } },
              { header: 'Kind', render: function (r) { return String(r.kind).replace('_', ' '); } },
              { header: 'Target', render: target },
              { header: 'Message', className: 'ih-cell-wrap', render: function (r) { return IH.preText(r.message); } },
              { header: 'Contact', render: function (r) { return r.contact; } },
              { header: 'State', render: function (r) { return IH.badge(r.state); } },
              { header: 'Resolution', className: 'ih-cell-wrap', render: function (r) {
                return IH.isBlank(r.resolution) ? null : h('div', null, IH.preText(r.resolution), r.resolvedAt ? h('div', { 'class': 'small ih-muted' }, 'Resolved ', IH.fmtDate(r.resolvedAt)) : null);
              } },
              { header: 'Actions', className: 'ih-col-actions', render: function (r) {
                if (!canModerate || r.state !== C.reportOpenState) return h('span', { 'class': 'visually-hidden', text: 'No actions' });
                return IH.button('Resolve…', { icon: 'Check', ariaLabel: 'Resolve report #' + r.id, onClick: function () { resolve(r); } });
              } }
            ],
            rows: items
          });
        }
      });

      function resolve(r) {
        IH.formDialog({
          title: 'Resolve report #' + r.id,
          intro: [h('p', { text: 'The report is closed with the resolution below. Moderating the target is a separate action.' }), IH.preText(r.message)],
          fields: [
            { name: 'state', label: 'Outcome', type: 'select', required: true, options: C.reportResolutionStates, value: C.reportResolutionStates[0].value },
            { name: 'resolution', label: 'Resolution', type: 'textarea', rows: 3, required: true, minLength: 3, maxLength: 2000, help: 'What was done. Kept with the report.' }
          ],
          submitLabel: 'Resolve',
          onSubmit: function (v) {
            return IH.api('POST', '/admin/reports/' + r.id + '/resolve', { body: { resolution: v.resolution, state: v.state, reason: v.reason } });
          }
        }).then(function (ok) { if (ok) { IH.flash('Report #' + r.id + ' resolved.'); list.reload(); } });
      }

      $(form).on('submit', function (ev) { ev.preventDefault(); list.redraw(); });
      $(form).on('reset', function () { window.setTimeout(function () { stateSel.value = ''; kindSel.value = ''; list.redraw(); }, 0); });
      $(form).find('select').on('change', function () { list.redraw(); });
      $('#btn-refresh').on('click', function () { list.reload(); });
      list.reload();
    }
  });
})(window.IH, window.jQuery, window);
