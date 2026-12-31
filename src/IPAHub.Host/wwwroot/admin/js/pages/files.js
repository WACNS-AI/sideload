/* Admin app files: every app file found in project releases, and the decision on quarantined apps. Upstream text is shown as text. */
(function (IH, $, window) {
  'use strict';
  var C = IH.C;
  var h = IH.h;

  IH.page({
    id: 'files',
    policy: 'read',
    init: function () {
      var form = IH.byId('file-filters');
      var stateSel = IH.byId('f-state');
      var signsSel = IH.byId('f-signs');
      var sourceInput = IH.byId('f-source');
      var params = new window.URLSearchParams(window.location.search);
      IH.fillSelect(stateSel, C.appFileStates, { anyLabel: 'Any state', selected: params.get('state') || '' });
      sourceInput.value = /^\d{1,18}$/.test(params.get('source') || '') ? params.get('source') : '';

      function decide(f, approve) {
        IH.confirmAction({
          title: (approve ? 'Approve ' : 'Reject ') + (f.appName || f.fileName),
          what: approve
            ? '"' + (f.appName || f.fileName) + '" (' + f.bundleId + ') is listed with every file of it in "' + f.sourceName + '".'
            : 'No file of "' + (f.appName || f.fileName) + '" (' + f.bundleId + ') in "' + f.sourceName + '" is listed. The record of the files stays.',
          confirmLabel: approve ? 'Approve' : 'Reject',
          danger: !approve,
          onConfirm: function (v) { return IH.api('POST', '/admin/app-files/' + f.id + '/decision', { body: { approve: approve, reason: v.reason } }); }
        }).then(function (r) { if (r) { IH.flash('Saved. The source is being read again.'); list.reload(); } });
      }

      function actions(f) {
        if (!f.bundleId || f.ownApp || !IH.can('operate')) return h('div');
        var box = h('div', { 'class': 'd-flex gap-2 mt-2' });
        if (f.state === 'Quarantined' || f.state === 'Rejected') {
          var yes = h('button', { type: 'button', 'class': 'btn btn-outline-primary btn-sm', text: 'Approve' });
          $(yes).on('click', function () { decide(f, true); });
          box.appendChild(yes);
        }
        if (f.state !== 'Rejected') {
          var no = h('button', { type: 'button', 'class': 'btn btn-outline-danger btn-sm', text: 'Reject' });
          $(no).on('click', function () { decide(f, false); });
          box.appendChild(no);
        }
        return box;
      }

      var list = IH.pagedView({
        container: IH.byId('file-list'),
        noun: 'App files',
        emptyText: 'No app files match.',
        fetch: function (cursor) {
          return IH.api('GET', '/admin/app-files', { query: { state: stateSel.value, source: sourceInput.value.trim(), signs: signsSel.value, cursor: cursor, limit: C.pageLimit } });
        },
        render: function (items) {
          return IH.dataTable({
            caption: 'App files',
            columns: [
              { header: 'App', rowHeader: true, className: 'ih-cell-wrap', render: function (f) { return h('div', null, h('span', { 'class': 'fw-semibold', text: f.appName || 'Unknown app' }), h('div', { 'class': 'small ih-muted', text: f.bundleId || 'No app ID read' })); } },
              { header: 'File', className: 'ih-cell-wrap', render: function (f) { return h('div', null, h('span', { text: f.fileName }), h('div', { 'class': 'small ih-muted', text: 'Release ' + f.releaseTag + (f.inList ? '' : ' · no longer offered') }), h('div', { 'class': 'small ih-muted', text: 'Found ' }, IH.fmtDate(f.firstSeenAt))); } },
              { header: 'Source', render: function (f) { return h('a', { href: '/admin/sources.html?q=' + encodeURIComponent(f.sourceName), text: f.sourceName + ' #' + f.sourceId }); } },
              { header: 'State and decision', className: 'ih-cell-wrap', render: function (f) { return h('div', null, IH.badge(f.state), h('div', { 'class': 'small ih-muted', text: f.reason || '' }), f.sign && f.sign !== f.reason ? h('div', { 'class': 'small', text: 'Look at this: ' + f.sign }) : null, actions(f)); } }
            ],
            rows: items
          });
        }
      });

      $(form).on('submit', function (ev) { ev.preventDefault(); list.reload(); });
      $(form).on('reset', function () { window.setTimeout(function () { stateSel.value = ''; signsSel.value = ''; sourceInput.value = ''; list.reload(); }, 0); });
      $(signsSel).on('change', function () { list.reload(); });
      $(stateSel).on('change', function () { list.reload(); });
      $('#btn-refresh').on('click', function () { list.refresh(); });
      list.reload();
    }
  });
})(window.IH, window.jQuery, window);
