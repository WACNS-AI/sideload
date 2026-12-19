/* Admin discovery queue (spec §5, §13): review candidate evidence, approve with an explicit rights decision, or reject. */
(function (IH, $, window) {
  'use strict';
  var h = IH.h;
  var C = IH.C;

  var rightsOptions = [
    { value: 'Permitted', label: 'Permitted: listings may be published' },
    { value: 'Unknown', label: 'Unknown: add the source but keep its listings unpublished' },
    { value: 'Restricted', label: 'Restricted: add the source, do not publish' },
    { value: 'Revoked', label: 'Revoked: add the source, do not publish' }
  ];

  IH.page({
    id: 'discovery',
    policy: 'read',
    init: function () {
      var canOperate = IH.can('operate');
      var form = IH.byId('cand-filters');
      var stateSel = IH.byId('f-state');
      var params = new window.URLSearchParams(window.location.search);
      IH.fillSelect(stateSel, C.candidateStates, { anyLabel: 'Any state', selected: params.get('state') || 'PendingReview' });

      function card(c) {
        var title = c.detectedName || IH.redactUrl(c.url);
        var actions = h('div', { 'class': 'ih-actions' });
        var open = C.candidateFinalStates.indexOf(c.state) < 0;
        if (canOperate && open) {
          actions.appendChild(IH.button('Approve…', { icon: 'Check', variant: 'btn-primary', onClick: function () { approve(c); } }));
          actions.appendChild(IH.button('Reject…', { icon: 'X', variant: 'btn-outline-danger', onClick: function () { reject(c); } }));
        }
        return h('article', { 'class': 'ih-cand', 'aria-labelledby': 'cand-' + c.id },
          h('div', { 'class': 'd-flex flex-wrap gap-2 align-items-center justify-content-between' },
            h('h2', { id: 'cand-' + c.id, text: title }), IH.badge(c.state)),
          IH.definitionList([
            ['Candidate', '#' + c.id],
            ['URL', IH.urlText(c.url)],
            ['Detected format', c.detectedFormat],
            ['Detected entries', IH.isBlank(c.detectedEntryCount) ? null : IH.fmtNumber(c.detectedEntryCount)],
            ['Discovered from', IH.isBlank(c.discoveredFrom) ? null : IH.urlText(c.discoveredFrom)],
            ['Submitted by', c.submittedBy],
            ['First seen', IH.fmtDate(c.firstSeenAt)],
            ['Last seen', IH.fmtDate(c.lastSeenAt)],
            ['Review note', IH.isBlank(c.reviewNote) ? null : IH.preText(c.reviewNote)]
          ]),
          h('div', null, h('p', { 'class': 'fw-semibold mb-1', text: 'Evidence' }), IH.preText(c.evidence)),
          actions);
      }

      var list = IH.pagedView({
        container: IH.byId('cand-list'),
        noun: 'Candidates',
        emptyText: 'No candidates in this state.',
        fetch: function (cursor) {
          return IH.api('GET', '/admin/candidates', { query: { state: stateSel.value, cursor: cursor, limit: C.pageLimit } });
        },
        render: function (items) { return h('div', { 'class': 'ih-cards' }, items.map(card)); }
      });

      function approve(c) {
        IH.formDialog({
          title: 'Approve candidate #' + c.id,
          size: 'lg',
          intro: [
            h('p', null, 'Approving creates a source for ', IH.urlText(c.url), '.'),
            h('p', { text: 'Choose the rights state explicitly. Sideload never assumes that availability grants permission: only Permitted sources are published.' })
          ],
          fields: [
            { name: 'name', label: 'Source name', value: c.detectedName || '', maxLength: 200 },
            { name: 'rights', label: 'Rights', type: 'select', required: true, options: rightsOptions, placeholderOption: 'Choose a rights state…',
              requiredMessage: 'Choose a rights state. There is no default.' },
            { name: 'rightsEvidence', label: 'Rights evidence', type: 'textarea', rows: 3, maxLength: 2000,
              help: 'Where permission comes from: a link to the publisher\'s statement, a license, a message.',
              validate: function (v, all) { return all.rights === 'Permitted' && !v ? 'Record the evidence for Permitted.' : null; } },
            { name: 'trust', label: 'Trust', type: 'select', options: C.approvalTrustStates.filter(function (t) { return t !== 'Unreviewed'; }), placeholderOption: 'Leave unreviewed',
              help: 'To keep a candidate out, reject it instead.' }
          ],
          submitLabel: 'Approve',
          onSubmit: function (v) {
            return IH.api('POST', '/admin/candidates/' + c.id + '/approve', {
              body: { reason: v.reason, rights: v.rights, rightsEvidence: v.rightsEvidence || null, trust: v.trust || null, name: v.name || null }
            });
          }
        }).then(function (src) {
          if (!src) return;
          IH.flash(src.id ? 'Approved. Source "' + (src.name || IH.redactUrl(src.url)) + '" was created with rights ' + src.rights + '.' : 'Candidate #' + c.id + ' approved.');
          list.refresh();
        });
      }

      function reject(c) {
        IH.confirmAction({
          title: 'Reject candidate #' + c.id,
          what: 'The candidate is marked Rejected and no source is created.',
          confirmLabel: 'Reject',
          onConfirm: function (v) { return IH.api('POST', '/admin/candidates/' + c.id + '/reject', { body: { reason: v.reason } }); }
        }).then(function (r) {
          if (!r) return;
          IH.flash('Candidate #' + c.id + ' rejected.');
          list.refresh();
        });
      }

      $(form).on('submit', function (ev) { ev.preventDefault(); list.reload(); });
      $(form).on('reset', function () { window.setTimeout(function () { stateSel.value = 'PendingReview'; list.reload(); }, 0); });
      $(stateSel).on('change', function () { list.reload(); });
      $('#btn-refresh').on('click', function () { list.refresh(); });
      list.reload();
    }
  });
})(window.IH, window.jQuery, window);
