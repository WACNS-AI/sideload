/* Admin jobs (spec §6, §13): filter by state and type, leases, retry and cancel with a reason. */
(function (IH, $, window) {
  'use strict';
  var h = IH.h;
  var C = IH.C;

  var retryable = ['Failed', 'Dead', 'Cancelled'];
  var cancellable = ['Pending', 'Leased', 'Failed'];

  IH.page({
    id: 'jobs',
    policy: 'read',
    init: function () {
      var canOperate = IH.can('operate');
      var form = IH.byId('job-filters');
      var stateSel = IH.byId('f-state');
      var typeSel = IH.byId('f-type');
      var params = new window.URLSearchParams(window.location.search);
      IH.fillSelect(stateSel, C.jobStates, { anyLabel: 'Any state', selected: params.get('state') || '' });
      IH.fillSelect(typeSel, C.jobTypes, { anyLabel: 'Any type', selected: params.get('type') || '' });

      var list = IH.pagedView({
        container: IH.byId('job-list'),
        noun: 'Jobs',
        emptyText: 'No jobs match these filters.',
        fetch: function (cursor) {
          return IH.api('GET', '/admin/jobs', { query: { state: stateSel.value, type: typeSel.value, cursor: cursor, limit: C.pageLimit } });
        },
        render: function (items) {
          return IH.dataTable({
            caption: 'Jobs',
            columns: [
              { header: 'Job', rowHeader: true, render: function (j) { return h('div', null, h('span', { 'class': 'fw-semibold', text: IH.humanize(j.type) }), h('div', { 'class': 'small ih-muted', text: '#' + j.id + (IH.isBlank(j.entityId) ? '' : ' · entity #' + j.entityId) })); } },
              { header: 'State', render: function (j) { return IH.badge(j.state); } },
              { header: 'Priority', className: 'ih-num', render: function (j) { return IH.fmtNumber(j.priority); } },
              { header: 'Due', render: function (j) { return IH.fmtDate(j.dueAt); } },
              { header: 'Attempts', className: 'ih-num', render: function (j) { return j.attempts + ' of ' + j.maxAttempts; } },
              { header: 'Lease', render: function (j) {
                return IH.isBlank(j.leaseOwner) ? null : h('div', null, h('code', { text: j.leaseOwner }), h('div', { 'class': 'small ih-muted' }, 'until ', IH.fmtDate(j.leaseExpiresAt)));
              } },
              { header: 'Last error', className: 'ih-cell-wrap', render: function (j) { return IH.isBlank(j.lastError) ? null : IH.details('Show error', IH.preText(j.lastError)); } },
              { header: 'Updated', render: function (j) { return IH.fmtDate(j.updatedAt); } },
              { header: 'Actions', className: 'ih-col-actions', render: function (j) {
                var box = h('div', { 'class': 'ih-row-actions' });
                if (canOperate && retryable.indexOf(j.state) >= 0) box.appendChild(IH.button('Retry…', { icon: 'RotateCcw', ariaLabel: 'Retry job #' + j.id, onClick: function () { retry(j); } }));
                if (canOperate && cancellable.indexOf(j.state) >= 0) box.appendChild(IH.button('Cancel…', { icon: 'CircleStop', variant: 'btn-outline-danger', ariaLabel: 'Cancel job #' + j.id, onClick: function () { cancel(j); } }));
                if (!box.childNodes.length) box.appendChild(h('span', { 'class': 'visually-hidden', text: 'No actions' }));
                return box;
              } }
            ],
            rows: items
          });
        }
      });

      function retry(j) {
        IH.formDialog({
          title: 'Retry job #' + j.id,
          intro: 'The ' + IH.humanize(j.type) + ' job is queued again to run as soon as a worker is free.',
          submitLabel: 'Retry',
          onSubmit: function (v) { return IH.api('POST', '/admin/jobs/' + j.id + '/retry', { body: { reason: v.reason } }); }
        }).then(function (r) { if (r) { IH.flash('Job #' + j.id + ' queued for retry.'); list.refresh(); } });
      }

      function cancel(j) {
        IH.confirmAction({
          title: 'Cancel job #' + j.id,
          what: 'The ' + IH.humanize(j.type) + ' job is cancelled and will not run again unless someone retries it.',
          consequence: j.state === 'Leased' ? 'It is currently leased by ' + j.leaseOwner + '.' : null,
          confirmLabel: 'Cancel job',
          onConfirm: function (v) { return IH.api('POST', '/admin/jobs/' + j.id + '/cancel', { body: { reason: v.reason } }); }
        }).then(function (r) { if (r) { IH.flash('Job #' + j.id + ' cancelled.'); list.refresh(); } });
      }

      $(form).on('submit', function (ev) { ev.preventDefault(); list.reload(); });
      $(form).on('reset', function () { window.setTimeout(function () { list.reload(); }, 0); });
      $(form).find('select').on('change', function () { list.reload(); });
      $('#btn-refresh').on('click', function () { list.refresh(); });
      list.reload();
    }
  });
})(window.IH, window.jQuery, window);
