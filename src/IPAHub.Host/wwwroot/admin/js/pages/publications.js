/* Admin publications (spec §11, §13): history, files with sizes and hashes, generate, rollback with confirmation. */
(function (IH, $) {
  'use strict';
  var h = IH.h;

  var rollbackable = ['Superseded', 'RolledBack', 'Validated'];

  IH.page({
    id: 'publications',
    policy: 'read',
    init: function () {
      var canPublish = IH.can('publish');
      var filesSection = IH.byId('pub-files-section');
      var filesHost = IH.byId('pub-files');
      var filesTitle = IH.byId('h-files');
      var filesSeq = 0;
      IH.byId('btn-generate').hidden = !canPublish;

      var list = IH.listView({
        container: IH.byId('pub-list'),
        emptyText: 'No publications yet.',
        fetch: function () { return IH.api('GET', '/admin/publications'); },
        render: function (items) {
          return IH.dataTable({
            caption: 'Publication history',
            columns: [
              { header: 'Publication', rowHeader: true, render: function (p) { return h('div', null, h('span', { 'class': 'fw-semibold', text: '#' + p.id }), h('div', { 'class': 'small ih-muted', text: p.generation })); } },
              { header: 'State', render: function (p) { return IH.badge(p.state); } },
              { header: 'Catalog revision', className: 'ih-num', render: function (p) { return IH.fmtNumber(p.catalogRevision); } },
              { header: 'Entries', className: 'ih-num', render: function (p) { return IH.fmtNumber(p.entryCount); } },
              { header: 'Total size', className: 'ih-num', render: function (p) { return IH.fmtBytes(p.totalBytes); } },
              { header: 'Created', render: function (p) { return IH.fmtDate(p.createdAt); } },
              { header: 'Completed', render: function (p) { return IH.fmtDate(p.completedAt); } },
              { header: 'Manifest SHA-256', className: 'ih-cell-wrap', render: function (p) { return IH.hashText(p.manifestHash); } },
              { header: 'Actions', className: 'ih-col-actions', render: function (p) {
                var box = h('div', { 'class': 'ih-row-actions' },
                  IH.button('Files', { icon: 'Files', ariaLabel: 'Show files of publication #' + p.id, onClick: function () { showFiles(p); } }));
                if (canPublish && rollbackable.indexOf(p.state) >= 0) {
                  box.appendChild(IH.button('Roll back…', { icon: 'RotateCcw', variant: 'btn-outline-danger', ariaLabel: 'Roll back to publication #' + p.id, onClick: function () { rollback(p); } }));
                }
                return box;
              } }
            ],
            rows: items
          });
        }
      });

      function showFiles(p) {
        var my = ++filesSeq;
        filesSection.hidden = false;
        filesTitle.textContent = 'Files of publication #' + p.id + ' (' + p.generation + ')';
        IH.replace(filesHost, IH.loadingNode('Loading files…'));
        filesTitle.focus();
        IH.api('GET', '/admin/publications/' + p.id + '/files').then(function (files) {
          if (my !== filesSeq) return;
          files = Array.isArray(files) ? files : [];
          if (!files.length) { IH.replace(filesHost, IH.emptyNode('This publication has no files.')); return; }
          IH.replace(filesHost, IH.dataTable({
            caption: 'Files of publication #' + p.id,
            columns: [
              { header: 'Path', rowHeader: true, render: function (f) { return h('code', { text: f.path }); } },
              { header: 'Format', render: function (f) { return f.format; } },
              { header: 'Filter', render: function (f) { return f.filterKey; } },
              { header: 'Entries', className: 'ih-num', render: function (f) { return IH.fmtNumber(f.entryCount); } },
              { header: 'Size', className: 'ih-num', render: function (f) { return h('span', null, IH.fmtBytes(f.sizeBytes), h('div', { 'class': 'small ih-muted', text: Number(f.sizeBytes).toLocaleString() + ' bytes' })); } },
              { header: 'SHA-256', className: 'ih-cell-wrap', render: function (f) { return IH.hashText(f.sha256); } }
            ],
            rows: files
          }));
        }, function (err) {
          if (my !== filesSeq) return;
          IH.replace(filesHost, IH.errorNode(err, function () { showFiles(p); }));
        });
      }

      function rollback(p) {
        IH.confirmAction({
          title: 'Roll back to publication #' + p.id,
          what: 'Publication #' + p.id + ' (generation ' + p.generation + ', catalog revision ' + p.catalogRevision + ') becomes the current publication.',
          consequence: 'Every repository file switches to that generation. Listings added or changed since then disappear from the exports until the next publication. Emergency takedowns still apply: the server re-checks the rollback against them.',
          confirmLabel: 'Roll back',
          onConfirm: function (v) { return IH.api('POST', '/admin/publications/' + p.id + '/rollback', { body: { reason: v.reason } }); }
        }).then(function (r) { if (r) { IH.flash('Rolled back to publication #' + p.id + '.'); list.reload(); } });
      }

      $('#btn-generate').on('click', function () {
        IH.formDialog({
          title: 'Generate a publication',
          intro: 'A publication job is queued. It builds every repository file from the current catalog revision, validates them, and switches over only if all of them pass.',
          submitLabel: 'Queue publication',
          onSubmit: function (v) { return IH.api('POST', '/admin/publications/generate', { body: { reason: v.reason } }); }
        }).then(function (r) { if (r) { IH.flash('Publication queued. Reload in a moment to see it.'); list.reload(); } });
      });
      $('#btn-refresh').on('click', function () { list.reload(); });
      list.reload();
    }
  });
})(window.IH, window.jQuery);
