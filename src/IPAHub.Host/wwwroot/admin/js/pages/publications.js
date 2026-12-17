/* Admin publications (spec §11, §13): history, files with sizes and hashes, generate, rollback with confirmation, and
   resuming automatic publishing after a rollback. A rollback pins the restored generation: the scheduler does not
   replace it until an operator calls POST /admin/publications/unpin { reason }, or a later takedown releases it. The pin
   is read from the server (GET /admin/publications/pin → PublicationPinDto), never guessed from the history; the resume
   button is shown only while it is set. */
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
      var pinHost = IH.byId('pub-pin');
      var resumedFor = null;
      IH.byId('btn-generate').hidden = !canPublish;

      var pinnedId = null;

      /** Shows the server's pin state (PublicationPinDto). Nothing at all, and no resume button, while not pinned. */
      function renderPin(pin) {
        if (!pin || !pin.pinned) {
          pinnedId = null;
          if (resumedFor === null) { IH.clear(pinHost); return; }
          // Shown once, right after this page resumed publishing; the next reload clears it.
          var resumed = resumedFor;
          resumedFor = null;
          IH.replace(pinHost, h('div', { 'class': 'alert alert-info', role: 'status' },
            h('p', { 'class': 'mb-0', text: 'Automatic publishing was resumed. Publication #' + resumed + ' stays current until the next scheduled publication replaces it.' })));
          return;
        }
        resumedFor = null;
        pinnedId = pin.publicationId;
        var p = { id: pin.publicationId, generation: pin.generation || 'unknown' };
        var since = 'Pinned ' + (pin.pinnedAt ? IH.fmtDate(pin.pinnedAt) : '') + (pin.pinnedBy ? ' by ' + pin.pinnedBy : '') + '.';
        var box = h('div', { 'class': 'alert alert-warning', role: 'status' },
          h('p', { 'class': 'fw-semibold mb-1' }, IH.icon('Pin'), ' Publication #' + p.id + ' (generation ' + p.generation + ') is pinned by a rollback.'),
          h('p', { 'class': 'mb-1', text: since }),
          h('p', { 'class': 'mb-2', text: 'Automatic publishing is paused, so catalog changes made since then are not published. A takedown, exclusion or source revocation recorded later releases the pin by itself. Resume automatic publishing once the problem that made you roll back is fixed.' }));
        if (canPublish) box.appendChild(IH.button('Resume automatic publishing…', { icon: 'Play', variant: 'btn-outline-primary', onClick: function () { unpin(p); } }));
        else box.appendChild(h('p', { 'class': 'small mb-0', text: 'An owner or operator can resume automatic publishing.' }));
        IH.replace(pinHost, box);
      }

      function unpin(p) {
        IH.confirmAction({
          title: 'Resume automatic publishing',
          what: 'Publication #' + p.id + ' is no longer pinned.',
          consequence: 'The scheduler publishes the current catalog again as usual; the next publication replaces generation ' + p.generation +
            ' with the catalog as it is now. Fix whatever made you roll back first.',
          confirmLabel: 'Resume publishing',
          danger: false,
          onConfirm: function (v) { return IH.api('POST', '/admin/publications/unpin', { body: { reason: v.reason } }); }
        }).then(function (r) {
          if (!r) return;
          resumedFor = p.id;
          IH.flash('Automatic publishing resumed.');
          list.reload();
        });
      }

      var list = IH.listView({
        container: IH.byId('pub-list'),
        emptyText: 'No publications yet.',
        fetch: function () {
          return Promise.all([IH.api('GET', '/admin/publications'), IH.api('GET', '/admin/publications/pin')]).then(function (results) {
            renderPin(results[1]);
            return results[0];
          });
        },
        render: function (items) {
          return IH.dataTable({
            caption: 'Publication history',
            columns: [
              { header: 'Publication', rowHeader: true, render: function (p) { return h('div', null, h('span', { 'class': 'fw-semibold', text: '#' + p.id }), h('div', { 'class': 'small ih-muted', text: p.generation })); } },
              { header: 'State', render: function (p) {
                return p.id === pinnedId ? h('span', null, IH.badge(p.state), ' ', h('span', { 'class': 'badge text-bg-warning', text: 'Pinned' })) : IH.badge(p.state);
              } },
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
          what: 'Publication #' + p.id + ' (generation ' + p.generation + ', catalog revision ' + p.catalogRevision + ') becomes the current publication and is pinned.',
          consequence: 'Every repository file switches to that generation. While it is pinned, automatic publishing is paused: listings added or changed since then stay out of the exports until someone resumes automatic publishing on this page. Emergency takedowns still apply: the server re-checks the rollback against them.',
          confirmLabel: 'Roll back',
          onConfirm: function (v) { return IH.api('POST', '/admin/publications/' + p.id + '/rollback', { body: { reason: v.reason } }); }
        }).then(function (r) {
          if (!r) return;
          resumedFor = null;
          var text = 'Rolled back to publication #' + p.id + '. It is pinned until automatic publishing is resumed.';
          IH.flash(text, 'warning');
          list.reload();
        });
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
