/* Admin audit log: cursor-paged, filtered on the server (GET /admin/audit?actor=&action=&targetType=&targetId=; actor,
   target type and target ID match exactly, action by prefix). Before/after JSON is shown as text. */
(function (IH, $, window) {
  'use strict';
  var h = IH.h;
  var C = IH.C;

  var filterNames = ['actor', 'action', 'targetType', 'targetId'];

  IH.page({
    id: 'audit',
    policy: 'read',
    init: function () {
      var form = IH.byId('audit-filters');
      var params = new window.URLSearchParams(window.location.search);
      filterNames.forEach(function (k) { if (params.get(k)) $(form).find('[name=' + k + ']').val(params.get(k)); });

      function filters() {
        var v = IH.formValues(form);
        var q = {};
        filterNames.forEach(function (k) { q[k] = v[k] || null; });
        return q;
      }

      var list = IH.pagedView({
        container: IH.byId('audit-list'),
        noun: 'Audit entries',
        emptyText: 'No audit entries match these filters.',
        fetch: function (cursor) {
          var q = filters();
          q.cursor = cursor;
          q.limit = C.pageLimit;
          return IH.api('GET', '/admin/audit', { query: q });
        },
        render: function (items) {
          return IH.dataTable({
            caption: 'Audit entries',
            columns: [
              { header: 'When', render: function (a) { return IH.fmtDate(a.at); } },
              { header: 'Actor', render: function (a) { return a.actor; } },
              { header: 'Action', render: function (a) { return h('code', { text: a.action }); } },
              { header: 'Target', render: function (a) { return IH.humanize(a.targetType) + (IH.isBlank(a.targetId) ? '' : ' #' + a.targetId); } },
              { header: 'Reason', className: 'ih-cell-wrap', render: function (a) { return a.reason; } },
              { header: 'Change', className: 'ih-cell-wrap', render: function (a) {
                if (IH.isBlank(a.beforeJson) && IH.isBlank(a.afterJson)) return null;
                return IH.details('Before and after', h('div', null,
                  h('p', { 'class': 'small fw-semibold mb-0 mt-2', text: 'Before' }), IH.prettyJson(a.beforeJson),
                  h('p', { 'class': 'small fw-semibold mb-0 mt-2', text: 'After' }), IH.prettyJson(a.afterJson)));
              } }
            ],
            rows: items
          });
        }
      });

      $(form).on('submit', function (ev) { ev.preventDefault(); list.reload(); });
      $(form).on('reset', function () { window.setTimeout(function () { list.reload(); }, 0); });
      $('#btn-refresh').on('click', function () { list.refresh(); });
      list.reload();
    }
  });
})(window.IH, window.jQuery, window);
