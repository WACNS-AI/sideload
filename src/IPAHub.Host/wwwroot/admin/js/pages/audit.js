/* Admin audit log: cursor-paged, filtered on the server (GET /admin/audit?actor=&action=&targetType=&targetId=&from=&to=;
   actor, target type and target ID match exactly, action by prefix, from/to are inclusive UTC instants). The date inputs
   are whole local days, sent as the UTC instants of the start of "from" and the end of "to". Before/after JSON is text. */
(function (IH, $, window) {
  'use strict';
  var h = IH.h;
  var C = IH.C;

  var filterNames = ['actor', 'action', 'targetType', 'targetId'];
  var dateNames = ['from', 'to'];

  /** "2026-12-17" -> the UTC ISO instant of local midnight that day (endOfDay: of the last millisecond), or null. */
  function dayBound(value, endOfDay) {
    var m = /^(\d{4})-(\d{2})-(\d{2})$/.exec(value || '');
    if (!m) return null;
    var d = endOfDay ? new Date(Number(m[1]), Number(m[2]) - 1, Number(m[3]) + 1, 0, 0, 0, -1) : new Date(Number(m[1]), Number(m[2]) - 1, Number(m[3]));
    return isNaN(d.getTime()) ? null : d.toISOString();
  }

  IH.page({
    id: 'audit',
    policy: 'read',
    init: function () {
      var form = IH.byId('audit-filters');
      var params = new window.URLSearchParams(window.location.search);
      filterNames.forEach(function (k) { if (params.get(k)) $(form).find('[name=' + k + ']').val(params.get(k)); });
      dateNames.forEach(function (k) { if (dayBound(params.get(k), false)) $(form).find('[name=' + k + ']').val(params.get(k)); });

      function filters() {
        var v = IH.formValues(form);
        var q = {};
        filterNames.forEach(function (k) { q[k] = v[k] || null; });
        q.from = dayBound(v.from, false);
        q.to = dayBound(v.to, true);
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
