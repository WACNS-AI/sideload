/* Admin download health: upstream link availability by state. URLs are shown as returned (already redacted), as text. */
(function (IH, $, window) {
  'use strict';
  var C = IH.C;
  var h = IH.h;

  IH.page({
    id: 'downloads',
    policy: 'read',
    init: function () {
      var form = IH.byId('dl-filters');
      var stateSel = IH.byId('f-state');
      var params = new window.URLSearchParams(window.location.search);
      IH.fillSelect(stateSel, C.linkStates, { anyLabel: 'Any state', selected: params.get('state') || '' });

      var list = IH.pagedView({
        container: IH.byId('dl-list'),
        noun: 'Download links',
        emptyText: 'No download links in this state.',
        fetch: function (cursor) { return IH.api('GET', '/admin/downloads', { query: { state: stateSel.value, cursor: cursor, limit: C.pageLimit } }); },
        render: function (items) {
          return IH.dataTable({
            caption: 'Download links',
            columns: [
              { header: 'Application', rowHeader: true, render: function (d) { return h('div', null, h('span', { 'class': 'fw-semibold', text: d.appName }), h('div', { 'class': 'small ih-muted', text: 'Version ' + d.version + ' · link #' + d.linkId })); } },
              { header: 'Source', render: function (d) { return h('a', { href: '/admin/sources.html?q=' + encodeURIComponent(d.sourceName), text: d.sourceName }); } },
              { header: 'URL', className: 'ih-cell-wrap', render: function (d) { return IH.urlText(IH.redactUrl(d.urlRedacted), true); } },
              { header: 'State', render: function (d) { return IH.badge(d.state); } },
              { header: 'Last checked', render: function (d) { return IH.fmtDate(d.lastCheckedAt); } },
              { header: 'Failures', className: 'ih-num', render: function (d) { return IH.fmtNumber(d.consecutiveFailures); } }
            ],
            rows: items
          });
        }
      });

      $(form).on('submit', function (ev) { ev.preventDefault(); list.reload(); });
      $(form).on('reset', function () { window.setTimeout(function () { list.reload(); }, 0); });
      $(stateSel).on('change', function () { list.reload(); });
      $('#btn-refresh').on('click', function () { list.refresh(); });
      list.reload();
    }
  });
})(window.IH, window.jQuery, window);
