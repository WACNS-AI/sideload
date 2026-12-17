/* Admin notifications: channels, read only. SecretRef is the name of a secret held outside the database, not the secret. */
(function (IH, $) {
  'use strict';
  var h = IH.h;

  IH.page({
    id: 'notifications',
    policy: 'read',
    init: function () {
      var list = IH.listView({
        container: IH.byId('channel-list'),
        emptyText: 'No notification channels are configured.',
        fetch: function () { return IH.api('GET', '/admin/notifications'); },
        render: function (items) {
          return IH.dataTable({
            caption: 'Notification channels',
            columns: [
              { header: 'Channel', rowHeader: true, render: function (c) { return h('div', null, h('span', { 'class': 'fw-semibold', text: c.name }), h('div', { 'class': 'small ih-muted', text: '#' + c.id })); } },
              { header: 'Kind', render: function (c) { return c.kind; } },
              { header: 'Target', className: 'ih-cell-wrap', render: function (c) { return IH.isBlank(c.target) ? null : IH.urlText(c.target); } },
              { header: 'Secret reference', render: function (c) { return h('code', { text: c.secretRef }); } },
              { header: 'Enabled', render: function (c) { return IH.badge(c.enabled ? 'Enabled' : 'Disabled'); } }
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
