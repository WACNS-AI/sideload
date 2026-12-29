/* Admin proxies and tokens: the GitHub tokens (C.gitHubTokenRoutes.tokens) and the outbound proxies that source fetches
   take turns with (C.proxyRoutes.proxies). A token is write-only like a login: its field is emptied when the dialog closes. Every
   admin role sees the list; every change is Owner only (the server enforces it regardless). A proxy's login is write-only:
   the server returns only hasLogin, and the import text is emptied when its dialog closes. Import, check and prune run in
   the background on the server; while one runs the page polls its progress. */
(function (IH, $) {
  'use strict';
  var h = IH.h;
  var C = IH.C;
  var path = C.proxyRoutes.proxies;
  var tokensPath = C.gitHubTokenRoutes.tokens;
  var tokenShape = new RegExp(C.gitHubTokenPattern);
  var pollMs = 1500;

  var runNames = { 'import': 'Adding proxies', check: 'Checking all proxies', prune: 'Removing proxies that do not work' };
  var outcomes = {
    added: ['success', 'Added'], failed: ['danger', 'Not working'], known: ['secondary', 'Already in the list'],
    'too-many': ['warning', 'List is full'], skipped: ['secondary', 'Not checked'], unreadable: ['warning', 'Not readable'],
    'list-failed': ['danger', 'List not downloaded']
  };

  function statusBadge(kind, text) { return h('span', { 'class': 'badge ih-badge ih-badge-' + kind, text: text }); }

  function plural(n, one, many) { return n + ' ' + (n === 1 ? one : many); }

  function checkCell(p) {
    if (!p.loginReadable) return h('div', null, statusBadge('danger', 'Login not readable'), h('div', { 'class': 'small ih-muted', text: 'Not used. Remove this proxy and add it again.' }));
    if (p.checkOk === null) return statusBadge('secondary', 'Not checked');
    return h('div', null, statusBadge(p.checkOk ? 'success' : 'danger', p.checkOk ? 'Working' : 'Not working'),
      h('div', { 'class': 'small', text: p.checkMessage + (p.checkLatencyMs === null ? '' : ', ' + p.checkLatencyMs + ' ms') }),
      h('div', { 'class': 'small ih-muted' }, IH.fmtDate(p.checkedAt)));
  }

  function usageCell(u) {
    var resting = u.restingUntil ? h('div', null, statusBadge('warning', 'Resting'), h('span', { 'class': 'small ih-muted' }, ' until ', IH.fmtDate(u.restingUntil))) : null;
    if (!u.calls) return h('div', null, resting, h('span', { 'class': 'small ih-muted', text: 'Not used since the last restart' }));
    return h('div', null, resting,
      h('div', { 'class': 'small', text: plural(u.calls, 'request', 'requests') + ', ' + plural(u.problems, 'problem', 'problems') }),
      u.lastProblem ? h('div', { 'class': 'small ih-muted', text: 'Last problem: ' + u.lastProblem }) : null);
  }

  function runNode(run, canEdit, stop) {
    if (run.running) {
      return h('div', { 'class': 'alert alert-info', role: 'status' },
        h('p', { 'class': 'fw-semibold mb-1', text: (runNames[run.kind] || run.kind) + '…' }),
        h('p', { 'class': 'mb-2', text: run.total ? run.done + ' of ' + run.total + ' checked.' : 'Preparing.' }),
        canEdit ? IH.button('Stop', { icon: 'CircleStop', onClick: stop }) : null);
    }
    var parts = [];
    if (run.kind === 'import') {
      parts.push(plural(run.added, 'proxy added', 'proxies added'), run.notWorking + ' not working', run.known + ' already in the list');
      if (run.unreadable) parts.push(run.unreadable + ' not readable');
      if (run.skipped) parts.push(run.skipped + ' left out');
    } else {
      parts.push(run.working + ' working', run.notWorking + ' not working');
      if (run.kind === 'prune') parts.push(run.removed + ' removed');
    }
    var lines = run.lines || [];
    return h('div', null,
      h('div', { 'class': 'alert ' + (run.error ? 'alert-danger' : 'alert-secondary'), role: 'status' },
        h('p', { 'class': 'fw-semibold mb-1' }, (runNames[run.kind] || run.kind) + (run.stopped ? ' (stopped)' : ''), h('span', { 'class': 'fw-normal' }, ' · ', IH.fmtDate(run.finishedAt))),
        h('p', { 'class': 'mb-0', text: run.error || parts.join(', ') + '.' })),
      lines.length ? IH.details('Details (' + lines.length + (lines.length >= 200 ? ', the first ones' : '') + ')', IH.dataTable({
        caption: 'Result per proxy',
        columns: [
          { header: 'Proxy', rowHeader: true, className: 'ih-cell-wrap', render: function (l) { return h('code', { text: l.label }); } },
          { header: 'Result', render: function (l) { var o = outcomes[l.outcome] || ['secondary', l.outcome]; return statusBadge(o[0], o[1]); } },
          { header: 'Message', className: 'ih-cell-wrap', render: function (l) { return IH.isBlank(l.message) ? IH.none() : l.message; } }
        ],
        rows: lines
      })) : null);
  }

  function urlLines(value) {
    return String(value || '').split(/\s+/).filter(function (u) { return u !== ''; });
  }

  IH.page({
    id: 'proxies',
    policy: 'read',
    init: function () {
      var canEdit = IH.can('owner');
      var page = null;
      var timer = null;
      var filter = IH.byId('proxy-filter');
      if (!canEdit) {
        IH.replace(IH.byId('proxy-note'), h('p', { 'class': 'alert alert-info', role: 'note', text: 'Only owners can add, check or remove tokens and proxies. You can view them.' }));
      }
      IH.byId('owner-actions').hidden = !canEdit;

      var list = IH.listView({
        container: IH.byId('proxy-list'),
        emptyText: 'No proxies yet.',
        filter: function (p) {
          if (filter.value === 'working') return p.checkOk === true && p.loginReadable;
          if (filter.value === 'failed') return p.checkOk === false || !p.loginReadable;
          if (filter.value === 'unchecked') return p.checkOk === null;
          return true;
        },
        fetch: function () { return IH.api('GET', path).then(function (r) { show(r); return r.proxies; }); },
        render: function (items) {
          var columns = [
            { header: 'Proxy', rowHeader: true, className: 'ih-cell-wrap', render: function (p) {
              return h('div', null, h('code', { text: p.label }), p.hasLogin ? h('div', { 'class': 'small ih-muted', text: 'With login (hidden)' }) : null);
            } },
            { header: 'Last check', className: 'ih-cell-wrap', render: checkCell },
            { header: 'Use', className: 'ih-cell-wrap', render: function (p) { return usageCell(p.usage); } },
            { header: 'Added', render: function (p) { return IH.fmtDate(p.createdAt); } }
          ];
          if (canEdit) {
            columns.push({ header: 'Actions', className: 'ih-col-actions', render: function (p) {
              return h('div', { 'class': 'ih-row-actions' },
                IH.button('Remove…', { icon: 'Trash2', variant: 'btn-outline-danger', ariaLabel: 'Remove ' + p.label, onClick: function () { remove(p); } }));
            } });
          }
          return IH.dataTable({ caption: 'Outbound proxies', columns: columns, rows: items });
        }
      });

      function show(r) {
        page = r;
        var hosts = r.hosts || [];
        var direct = r.useDirect || !r.proxies.length;
        IH.replace(IH.byId('proxy-usage'),
          h('p', { 'class': 'mb-1' }, h('strong', { text: 'Used for: ' }), hosts.length ? h('code', { text: hosts.join(', ') }) : 'no host, so proxies are off',
            '. ' + plural(r.proxies.length, 'proxy', 'proxies') + ' stored, at most ' + r.maxProxies + '.'),
          h('div', null, h('strong', { text: 'Direct connection: ' }), direct ? 'in use' : 'not used while proxies are stored', usageCell(r.direct)));
        showRun(r.run);
      }

      function showRun(run) {
        IH.byId('run-section').hidden = !run;
        IH.byId('h-run').textContent = run && run.running ? 'Running now' : 'Last run';
        if (run) IH.replace(IH.byId('proxy-run'), runNode(run, canEdit, stop)); else IH.clear(IH.byId('proxy-run'));
        ['btn-import', 'btn-check', 'btn-prune', 'btn-clear'].forEach(function (id) {
          IH.byId(id).disabled = !!(run && run.running) || (id !== 'btn-import' && !page.proxies.length);
        });
        window.clearTimeout(timer);
        if (run && run.running) timer = window.setTimeout(poll, pollMs);
      }

      /** While a run goes only its progress is redrawn; the list is reloaded once it ends. */
      function poll() {
        IH.api('GET', path).then(function (r) {
          if (r.run && r.run.running) { page = r; showRun(r.run); } else list.reload();
        }, function () { timer = window.setTimeout(poll, pollMs * 4); });
      }

      function stop() {
        IH.api('POST', path + '/stop', { body: {} }).then(poll, function (err) { IH.flash(err.message || 'The run could not be stopped.', 'danger'); });
      }

      function started(r) { if (r) list.reload(); }

      function add() {
        IH.formDialog({
          title: 'Add proxies',
          size: 'lg',
          intro: 'Each proxy is checked first, and only the ones that work are added. This runs in the background.',
          fields: [
            { name: 'text', label: 'Proxies', type: 'textarea', rows: 6, mono: true, spellcheck: false, maxLength: C.proxyImportTextMaxLength,
              placeholder: 'host:port\nhost:port:user:password\nsocks5://user:password@host:port',
              help: 'One per line. Logins are stored encrypted and never shown again.',
              validate: function (v, all) { return v === '' && !urlLines(all.urls).length ? 'Enter at least one proxy or one list address.' : null; } },
            { name: 'defaultScheme', label: 'Type of proxies written without one', type: 'select', required: true, options: C.proxySchemes.map(function (s) { return { value: s, label: s }; }), value: C.proxySchemes[0] },
            { name: 'urls', label: 'Addresses of proxy lists', type: 'textarea', rows: 2, mono: true, spellcheck: false,
              help: 'Up to ' + C.proxyImportUrlsMax + ' https addresses, one per line. Each list is downloaded once, now.',
              validate: function (v) {
                var urls = urlLines(v);
                if (urls.length > C.proxyImportUrlsMax) return 'Enter at most ' + C.proxyImportUrlsMax + ' addresses.';
                return urls.every(function (u) { return /^https:\/\//i.test(u); }) ? null : 'Each address must start with https://.';
              } }
          ],
          submitLabel: 'Check and add',
          onShown: function (ctx) {
            var text = ctx.field('text');
            var id = text.control.id + '-file';
            var file = h('input', { 'class': 'form-control', type: 'file', id: id, accept: '.txt,.csv,text/plain,text/csv' });
            text.wrap.appendChild(h('div', { 'class': 'mt-2' }, h('label', { 'class': 'form-label', 'for': id, text: 'Or read them from a file (optional)' }), file));
            $(file).on('change', function () {
              var chosen = file.files && file.files[0];
              if (!chosen) return;
              if (chosen.size > C.proxyImportTextMaxLength) { text.setError('The file is larger than 1 MB.'); return; }
              chosen.text().then(function (content) {
                text.control.value = (text.control.value ? text.control.value + '\n' : '') + content;
                text.setError(null);
              }, function () { text.setError('The file could not be read.'); });
            });
          },
          onHidden: function (ctx) { ctx.field('text').control.value = ''; ctx.field('urls').control.value = ''; },
          onSubmit: function (v) {
            return IH.api('POST', path + '/import', { body: { text: v.text || null, defaultScheme: v.defaultScheme, urls: urlLines(v.urls), reason: v.reason } });
          }
        }).then(started);
      }

      function checkAll() {
        IH.confirmAction({
          title: 'Check all proxies',
          what: 'Every stored proxy is checked again. Nothing is removed.',
          confirmLabel: 'Check all',
          danger: false,
          onConfirm: function (v) { return IH.api('POST', path + '/check', { body: { reason: v.reason } }); }
        }).then(started);
      }

      function prune() {
        IH.confirmAction({
          title: 'Remove proxies that do not work',
          what: 'Every stored proxy is checked again, and the ones that do not work are removed with their logins.',
          consequence: 'If you stop the run part way, nothing is removed.',
          confirmLabel: 'Check and remove',
          onConfirm: function (v) { return IH.api('POST', path + '/prune', { body: { reason: v.reason } }); }
        }).then(started);
      }

      function clearAll() {
        IH.confirmAction({
          title: 'Remove all proxies',
          what: 'All ' + plural(page.proxies.length, 'proxy', 'proxies') + ' and their logins are removed.',
          consequence: 'Every fetch then uses the server\'s own connection. This cannot be undone.',
          confirmLabel: 'Remove all',
          onConfirm: function (v) { return IH.api('DELETE', path, { query: { reason: v.reason } }); }
        }).then(function (r) { if (r) { IH.flash('All proxies removed.'); list.reload(); } });
      }

      function remove(p) {
        IH.confirmAction({
          title: 'Remove ' + p.label,
          what: 'The proxy ' + p.label + ' is removed' + (p.hasLogin ? ' with its stored login.' : '.'),
          confirmLabel: 'Remove proxy',
          onConfirm: function (v) { return IH.api('DELETE', path + '/' + encodeURIComponent(String(p.id)), { query: { reason: v.reason } }); }
        }).then(function (r) { if (r) { IH.flash(p.label + ' removed.'); list.reload(); } });
      }

      // ------------------------------------------------ GitHub tokens

      IH.byId('btn-add-token').hidden = !canEdit;
      var tokens = IH.listView({
        container: IH.byId('token-list'),
        emptyText: 'No GitHub token yet.',
        fetch: function () { return IH.api('GET', tokensPath); },
        render: function (items) {
          var columns = [
            { header: 'Token', rowHeader: true, className: 'ih-cell-wrap', render: function (t) { return h('div', null, t.name, h('div', { 'class': 'small ih-muted' }, h('code', { text: t.hint }))); } },
            { header: 'Last check', className: 'ih-cell-wrap', render: function (t) {
              if (!t.readable) return h('div', null, statusBadge('danger', 'Not readable'), h('div', { 'class': 'small ih-muted', text: 'Not used. Remove this token and add it again.' }));
              return h('div', null, statusBadge(t.checkOk ? 'success' : 'danger', t.checkOk ? 'Working' : 'Not used'),
                h('div', { 'class': 'small', text: t.checkMessage }), h('div', { 'class': 'small ih-muted' }, IH.fmtDate(t.checkedAt)));
            } },
            { header: 'Use', className: 'ih-cell-wrap', render: function (t) { return usageCell(t.usage); } },
            { header: 'Added', render: function (t) { return IH.fmtDate(t.createdAt); } }
          ];
          if (canEdit) {
            columns.push({ header: 'Actions', className: 'ih-col-actions', render: function (t) {
              return h('div', { 'class': 'ih-row-actions' },
                t.readable ? IH.button('Check…', { icon: 'ListChecks', ariaLabel: 'Check ' + t.name, onClick: function () { checkToken(t); } }) : null,
                IH.button('Remove…', { icon: 'Trash2', variant: 'btn-outline-danger', ariaLabel: 'Remove ' + t.name, onClick: function () { removeToken(t); } }));
            } });
          }
          return IH.dataTable({ caption: 'GitHub tokens', columns: columns, rows: items });
        }
      });

      function tokenPath(t) { return tokensPath + '/' + encodeURIComponent(String(t.id)); }

      function addToken() {
        IH.formDialog({
          title: 'Add a GitHub token',
          intro: 'The token is checked with GitHub first. It is sent only to api.github.com.',
          fields: [
            { name: 'name', label: 'Name', required: true, maxLength: C.gitHubTokenNameMaxLength, help: 'Shown only in this admin, for example "Sideload public read".' },
            { name: 'token', label: 'Token', type: 'password', required: true, autocomplete: 'new-password', spellcheck: false, mono: true, maxLength: C.gitHubTokenMaxLength,
              placeholder: 'github_pat_…', help: 'Stored encrypted and never shown again.',
              validate: function (v, all) {
                if (!tokenShape.test(v)) return 'This does not look like a GitHub token: it starts with github_pat_ or ghp_.';
                return [all.reason, all.name].some(function (t) { return String(t || '').indexOf(v) >= 0; }) ? 'Do not put the token into the name or the reason.' : null;
              } }
          ],
          submitLabel: 'Check and add',
          onHidden: function (ctx) { ctx.field('token').control.value = ''; },
          onSubmit: function (v) { return IH.api('POST', tokensPath, { body: { name: v.name, token: v.token, reason: v.reason } }); }
        }).then(function (r) { if (r) { IH.flash('Token ' + r.name + ' added.'); tokens.reload(); } });
      }

      function checkToken(t) {
        IH.confirmAction({
          title: 'Check ' + t.name,
          what: 'GitHub is asked whether the token still works and has no private access. If not, it is no longer used.',
          confirmLabel: 'Check token',
          danger: false,
          onConfirm: function (v) { return IH.api('POST', tokenPath(t) + '/check', { body: { reason: v.reason } }); }
        }).then(function (r) { if (r) tokens.reload(); });
      }

      function removeToken(t) {
        IH.confirmAction({
          title: 'Remove ' + t.name,
          what: 'The token ' + t.name + ' is removed from Sideload.',
          consequence: 'It stays valid on GitHub until you revoke it there or it expires.',
          confirmLabel: 'Remove token',
          onConfirm: function (v) { return IH.api('DELETE', tokenPath(t), { query: { reason: v.reason } }); }
        }).then(function (r) { if (r) { IH.flash(t.name + ' removed.'); tokens.reload(); } });
      }

      $('#btn-add-token').on('click', addToken);
      tokens.reload();

      $('#btn-import').on('click', add);
      $('#btn-check').on('click', checkAll);
      $('#btn-prune').on('click', prune);
      $('#btn-clear').on('click', clearAll);
      $('#btn-refresh').on('click', function () { tokens.reload(); list.reload(); });
      $(filter).on('change', function () { list.redraw(); });
      list.reload();
    }
  });
})(window.IH, window.jQuery);
