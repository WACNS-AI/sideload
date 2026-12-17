/* Admin incidents: list with a state filter (client side; the endpoint returns an array) and resolve with a reason. */
(function (IH, $, window) {
  'use strict';
  var h = IH.h;
  var C = IH.C;

  IH.page({
    id: 'incidents',
    policy: 'read',
    init: function () {
      var canOperate = IH.can('operate');
      var form = IH.byId('inc-filters');
      var stateSel = IH.byId('f-state');
      IH.fillSelect(stateSel, [C.incidentOpenState, 'Resolved'], { anyLabel: 'Any state', selected: C.incidentOpenState });

      var list = IH.listView({
        container: IH.byId('inc-list'),
        emptyText: 'No incidents.',
        filter: function (i) { return !stateSel.value || i.state === stateSel.value; },
        fetch: function () { return IH.api('GET', '/admin/incidents'); },
        render: function (items) {
          return IH.dataTable({
            caption: 'Incidents',
            columns: [
              { header: 'Incident', rowHeader: true, className: 'ih-cell-wrap', render: function (i) { return h('div', null, h('span', { 'class': 'fw-semibold', text: i.title }), h('div', { 'class': 'small ih-muted', text: '#' + i.id + ' · ' + i.kind })); } },
              { header: 'Severity', render: function (i) { return IH.badge(i.severity); } },
              { header: 'State', render: function (i) { return IH.badge(i.state); } },
              { header: 'Opened', render: function (i) { return IH.fmtDate(i.openedAt); } },
              { header: 'Last seen', render: function (i) { return IH.fmtDate(i.lastSeenAt); } },
              { header: 'Resolved', render: function (i) { return IH.fmtDate(i.resolvedAt); } },
              { header: 'Evidence', className: 'ih-cell-wrap', render: function (i) { return IH.isBlank(i.evidence) ? null : IH.details('Show evidence', IH.preText(i.evidence)); } },
              { header: 'Actions', className: 'ih-col-actions', render: function (i) {
                if (!canOperate || i.state !== C.incidentOpenState) return h('span', { 'class': 'visually-hidden', text: 'No actions' });
                return IH.button('Resolve…', { icon: 'Check', ariaLabel: 'Resolve incident #' + i.id, onClick: function () { resolve(i); } });
              } }
            ],
            rows: items
          });
        }
      });

      function resolve(i) {
        IH.confirmAction({
          title: 'Resolve incident #' + i.id,
          what: '"' + i.title + '" is marked resolved.',
          confirmLabel: 'Resolve',
          danger: false,
          onConfirm: function (v) { return IH.api('POST', '/admin/incidents/' + i.id + '/resolve', { body: { reason: v.reason } }); }
        }).then(function (r) { if (r) { IH.flash('Incident #' + i.id + ' resolved.'); list.reload(); } });
      }

      $(form).on('submit', function (ev) { ev.preventDefault(); list.redraw(); });
      $(form).on('reset', function () { window.setTimeout(function () { stateSel.value = ''; list.redraw(); }, 0); });
      $(stateSel).on('change', function () { list.redraw(); });
      $('#btn-refresh').on('click', function () { list.reload(); });
      list.reload();
    }
  });
})(window.IH, window.jQuery, window);
