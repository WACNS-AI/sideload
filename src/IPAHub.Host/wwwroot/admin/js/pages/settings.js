/* Admin settings: versioned key/value editor. PATCH sends ExpectedVersion; on 409 the newer value is reloaded and shown
   before the owner decides whether to save again. Editing is owner-only; other roles see the list read-only. */
(function (IH, $) {
  'use strict';
  var h = IH.h;

  IH.page({
    id: 'settings',
    policy: 'read',
    init: function () {
      var canEdit = IH.can('owner');
      if (!canEdit) {
        IH.replace(IH.byId('settings-note'), h('p', { 'class': 'alert alert-info', role: 'note', text: 'Only owners can change settings. You can view them.' }));
      }

      var list = IH.listView({
        container: IH.byId('settings-list'),
        emptyText: 'No settings have been stored.',
        fetch: function () { return IH.api('GET', '/admin/settings'); },
        render: function (items) {
          var columns = [
            { header: 'Key', rowHeader: true, render: function (s) { return h('code', { text: s.key }); } },
            { header: 'Value', className: 'ih-cell-wrap', render: function (s) { return IH.preText(s.value); } },
            { header: 'Version', className: 'ih-num', render: function (s) { return IH.fmtNumber(s.version); } },
            { header: 'Updated', render: function (s) { return h('div', null, IH.fmtDate(s.updatedAt), s.updatedBy ? h('div', { 'class': 'small ih-muted', text: 'by ' + s.updatedBy }) : null); } }
          ];
          if (canEdit) {
            columns.push({ header: 'Actions', className: 'ih-col-actions', render: function (s) {
              return IH.button('Edit…', { icon: 'Pencil', ariaLabel: 'Edit ' + s.key, onClick: function () { edit(s); } });
            } });
          }
          return IH.dataTable({ caption: 'Settings', columns: columns, rows: items });
        }
      });

      function edit(setting) {
        var expected = setting.version;
        IH.formDialog({
          title: 'Edit ' + setting.key,
          size: 'lg',
          intro: h('p', null, 'Editing version ', h('strong', { text: String(setting.version) }), '. If someone saves this setting before you, their value is shown here first.'),
          fields: [
            { name: 'value', label: 'Value', type: 'textarea', rows: 6, mono: true, value: setting.value, maxLength: 4000, trim: false, spellcheck: false, optionalHint: false }
          ],
          submitLabel: 'Save',
          onSubmit: function (v, ctx) {
            return IH.api('PATCH', '/admin/settings', { body: { key: setting.key, value: v.value, expectedVersion: expected, reason: v.reason } }).then(null, function (err) {
              if (err.status !== 409) throw err;
              return IH.api('GET', '/admin/settings').then(function (all) {
                var newer = null;
                (all || []).forEach(function (s) { if (s.key === setting.key) newer = s; });
                if (!newer) throw err;
                var mine = v.value;
                expected = newer.version;
                ctx.field('value').control.value = newer.value;
                ctx.setIntro(h('p', null, 'Editing version ', h('strong', { text: String(newer.version) }), '.'));
                ctx.showNote(h('div', { 'class': 'alert alert-warning', role: 'alert' },
                  h('p', { 'class': 'fw-semibold mb-1', text: 'This setting was changed while you were editing it.' }),
                  h('p', { 'class': 'mb-1' }, 'Version ' + newer.version + ' was saved', newer.updatedBy ? ' by ' + newer.updatedBy : '', ' at ', IH.fmtDate(newer.updatedAt),
                    '. The field now shows that newer value. Review it, then save again to replace it.'),
                  h('p', { 'class': 'small fw-semibold mb-0', text: 'Your unsaved value:' }), IH.preText(mine)));
                list.reload();
                return { keepOpen: true };
              });
            });
          }
        }).then(function (r) { if (r) { IH.flash('Saved ' + setting.key + '.'); list.reload(); } });
      }

      $('#btn-refresh').on('click', function () { list.reload(); });
      list.reload();
    }
  });
})(window.IH, window.jQuery);
