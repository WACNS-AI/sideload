/* Admin backups: history and restore-test status. Restore is a manual runbook procedure; there is deliberately no button. */
(function (IH, $) {
  'use strict';
  var h = IH.h;

  IH.page({
    id: 'backups',
    policy: 'read',
    init: function () {
      var list = IH.listView({
        container: IH.byId('backup-list'),
        emptyText: 'No backups recorded yet.',
        fetch: function () { return IH.api('GET', '/admin/backups'); },
        render: function (items) {
          return IH.dataTable({
            caption: 'Backups',
            columns: [
              { header: 'Backup', rowHeader: true, render: function (b) { return h('span', { 'class': 'fw-semibold', text: '#' + b.id }); } },
              { header: 'Started', render: function (b) { return IH.fmtDate(b.startedAt); } },
              { header: 'Finished', render: function (b) { return IH.fmtDate(b.finishedAt); } },
              { header: 'State', render: function (b) { return IH.badge(b.state); } },
              { header: 'Size', className: 'ih-num', render: function (b) { return IH.fmtBytes(b.sizeBytes); } },
              { header: 'SHA-256', className: 'ih-cell-wrap', render: function (b) { return IH.hashText(b.sha256); } },
              { header: 'Restore tested', render: function (b) {
                return IH.isBlank(b.restoreTestedAt) ? IH.none('Never tested') : h('div', null, IH.fmtDate(b.restoreTestedAt), b.restoreStatus ? h('div', null, IH.badge(b.restoreStatus)) : null);
              } },
              { header: 'Note', className: 'ih-cell-wrap', render: function (b) { return b.note; } }
            ],
            rows: items
          });
        }
      });
      $('#btn-refresh').on('click', function () { list.reload(); });
      list.reload();
    }
  });
})(window.IH, window.jQuery);
