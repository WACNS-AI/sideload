/* Admin audit log: cursor-paged ("Load more"), filtered on the client over everything loaded (the contract defines no
   server-side audit filters). Before/after JSON is shown as text. */
(function (IH, $, window) {
  'use strict';
  var h = IH.h;
  var C = IH.C;

  function contains(haystack, needle) {
    return !needle || (haystack !== null && haystack !== undefined && String(haystack).toLowerCase().indexOf(needle.toLowerCase()) >= 0);
  }

  IH.page({
    id: 'audit',
    policy: 'read',
    init: function () {
      var form = IH.byId('audit-filters');
      var params = new window.URLSearchParams(window.location.search);
      ['actor', 'action', 'target', 'targetId'].forEach(function (k) { if (params.get(k)) $(form).find('[name=' + k + ']').val(params.get(k)); });

      function filters() { return IH.formValues(form); }

      var list = IH.pagedView({
        container: IH.byId('audit-list'),
        mode: 'append',
        noun: 'Audit entries',
        emptyText: 'The audit log is empty.',
        filter: function (a) {
          var f = filters();
          return contains(a.actor, f.actor) && contains(a.action, f.action) && contains(a.targetType, f.target) &&
            (!f.targetId || String(a.targetId) === f.targetId) && contains(a.reason, f.text);
        },
        fetch: function (cursor) { return IH.api('GET', '/admin/audit', { query: { cursor: cursor, limit: C.pageLimit } }); },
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

      var timer = null;
      $(form).on('submit', function (ev) { ev.preventDefault(); list.redraw(); });
      $(form).on('input', 'input', function () { window.clearTimeout(timer); timer = window.setTimeout(function () { list.redraw(); }, 250); });
      $(form).on('reset', function () { window.setTimeout(function () { list.redraw(); }, 0); });
      $('#btn-refresh').on('click', function () { list.reload(); });
      list.reload();
    }
  });
})(window.IH, window.jQuery, window);
