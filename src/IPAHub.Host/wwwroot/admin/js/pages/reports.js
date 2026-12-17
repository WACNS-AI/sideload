/* Admin reports: cursor-paged list filtered on the server (GET /admin/reports?state=&kind=) and resolve with a reason. */
(function (IH, $, window) {
  'use strict';
  var h = IH.h;
  var C = IH.C;

  function kindLabel(k) { return String(k).replace(/_/g, ' '); }

  IH.page({
    id: 'reports',
    policy: 'read',
    init: function () {
      var canModerate = IH.can('moderate');
      var form = IH.byId('report-filters');
      var stateSel = IH.byId('f-state');
      var kindSel = IH.byId('f-kind');
      IH.fillSelect(stateSel, C.reportStates, { anyLabel: 'Any state', selected: C.reportOpenState });
      IH.fillSelect(kindSel, C.reportKinds.map(function (k) { return { value: k, label: kindLabel(k) }; }), { anyLabel: 'Any kind' });

      /** Report targets link to the moderation form with the matching moderation target type (download -> observation). */
      function target(r) {
        var text = IH.humanize(r.targetType) + (IH.isBlank(r.targetId) ? '' : ' #' + r.targetId);
        var moderationType = C.reportTargetModeration[r.targetType];
        if (!canModerate || IH.isBlank(r.targetId) || !moderationType) return text;
        return h('a', { href: '/admin/catalog.html?targetType=' + encodeURIComponent(moderationType) + '&targetId=' + encodeURIComponent(r.targetId) + '&reportId=' + encodeURIComponent(r.id), text: text,
          title: 'Open the moderation form for this target' });
      }

      var list = IH.pagedView({
        container: IH.byId('report-list'),
        noun: 'Reports',
        emptyText: 'No reports match these filters.',
        fetch: function (cursor) {
          return IH.api('GET', '/admin/reports', { query: { state: stateSel.value, kind: kindSel.value, cursor: cursor, limit: C.pageLimit } });
        },
        render: function (items) {
          return IH.dataTable({
            caption: 'Reports',
            columns: [
              { header: 'Received', render: function (r) { return IH.fmtDate(r.createdAt); } },
              { header: 'Kind', render: function (r) { return kindLabel(r.kind); } },
              { header: 'Target', render: target },
              { header: 'Message', className: 'ih-cell-wrap', render: function (r) { return IH.preText(r.message); } },
              { header: 'Contact', render: function (r) { return r.contact; } },
              { header: 'State', render: function (r) { return IH.badge(r.state); } },
              { header: 'Resolution', className: 'ih-cell-wrap', render: function (r) {
                return IH.isBlank(r.resolution) ? null : h('div', null, IH.preText(r.resolution), r.resolvedAt ? h('div', { 'class': 'small ih-muted' }, 'Closed ', IH.fmtDate(r.resolvedAt)) : null);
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
          intro: [h('p', { text: 'The report is closed with the outcome and resolution below. Moderating the target is a separate action.' }), IH.preText(r.message)],
          fields: [
            { name: 'state', label: 'Outcome', type: 'select', required: true, value: C.reportClosedStates[0],
              options: C.reportClosedStates.map(function (s) { return { value: s, label: C.reportStateHelp[s] }; }) },
            { name: 'resolution', label: 'Resolution', type: 'textarea', rows: 3, required: true, minLength: 3, maxLength: 2000, help: 'What was done. Kept with the report.' }
          ],
          submitLabel: 'Resolve',
          onSubmit: function (v) {
            return IH.api('POST', '/admin/reports/' + r.id + '/resolve', { body: { resolution: v.resolution, state: v.state, reason: v.reason } });
          }
        }).then(function (ok) { if (ok) { IH.flash('Report #' + r.id + ' closed.'); list.refresh(); } });
      }

      $(form).on('submit', function (ev) { ev.preventDefault(); list.reload(); });
      $(form).on('reset', function () { window.setTimeout(function () { stateSel.value = ''; kindSel.value = ''; list.reload(); }, 0); });
      $(form).find('select').on('change', function () { list.reload(); });
      $('#btn-refresh').on('click', function () { list.refresh(); });
      list.reload();
    }
  });
})(window.IH, window.jQuery, window);
