/* Status (/status): /api/v1/status refreshed every 60 s while the page is visible, plus recent publications.
   Only changes of the overall state are announced to screen readers, not every refresh. */
(function (window, document, $) {
  'use strict';
  var IH = window.IPAHub, ui = IH.ui, fmt = IH.fmt, el = ui.el;
  var REFRESH_MS = 60000;
  var timer = null, lastStatus = null, inFlight = false;

  function overallKind(status) {
    var s = String(status || '').toLowerCase();
    if (s === 'ok' || s === 'operational' || s === 'healthy') return ['success', 'circle-check', 'Operational'];
    if (s === 'degraded') return ['warning', 'circle-alert', 'Degraded'];
    if (s === 'down' || s === 'unavailable' || s === 'outage') return ['error', 'circle-x', 'Outage'];
    return ['neutral', 'circle-help', fmt.words(status)];
  }

  function fact(label, value) {
    return el('div', {}, [el('dt', { text: label }), el('dd', {}, [typeof value === 'string' ? document.createTextNode(value) : value])]);
  }

  function render(s) {
    var k = overallKind(s.status);
    var $o = $('#overall').empty();
    ui.busy('#overall', false);
    $o.append(el('p', { cls: 'status-overall status-' + k[0] }, [ui.icon(k[1]), el('span', { text: k[2] })]));

    var pub = s.publication;
    $('#status-facts').empty().append(el('dl', { cls: 'source-facts' }, [
      fact('Database', fmt.words(s.database)),
      fact('Current publication', pub ? pub.generation : 'None yet'),
      fact('Publication age', pub ? fmt.duration(pub.ageSeconds) : 'Unknown'),
      fact('Published listings', pub ? fmt.number(pub.listings) : 'Unknown'),
      fact('Catalog revision', fmt.number(s.catalogRevision)),
      fact('Unpublished changes since', s.catalogDirtySince ? ui.time(s.catalogDirtySince) : 'No pending changes'),
      fact('Jobs waiting', fmt.number(s.queueDepth)),
      fact('Oldest waiting job', s.oldestJobAgeSeconds === null || s.oldestJobAgeSeconds === undefined ? 'None' : fmt.duration(s.oldestJobAgeSeconds)),
      fact('Sources active', fmt.number(s.sourcesActive)),
      fact('Sources degraded', fmt.number(s.sourcesDegraded)),
      fact('Sources offline', fmt.number(s.sourcesOffline))
    ]));
    ui.busy('#status-facts', false);
    $('#generated-at').empty().append('Reported ', ui.time(s.generatedAt), '. Refreshes every minute while this page is open.');
    if (lastStatus !== null && lastStatus !== s.status) ui.announce('Status changed: ' + k[2]);
    lastStatus = s.status;
    ui.icons();
  }

  function refresh(manual) {
    if (inFlight) return;
    inFlight = true;
    if (lastStatus === null) { ui.skeletonLines('#overall', 1); ui.skeletonLines('#status-facts', 5); }
    IH.api.get('/status').then(render, function (err) {
      if (lastStatus === null) {
        ui.errorState('#overall', err, function () { refresh(true); });
        $('#status-facts').empty();
      } else {
        ui.toast('Could not refresh status: ' + ui.errorMessage(err), 'error');
      }
    }).then(function () {
      inFlight = false;
      if (manual) ui.announce('Status refreshed.');
    });
  }

  function loadPublications() {
    ui.skeletonLines('#publications', 3);
    IH.api.get('/publications').then(function (rows) {
      var $p = $('#publications').empty();
      ui.busy('#publications', false);
      if (!rows.length) { ui.emptyState($p, 'No publications yet', null); return; }
      $p.append(el('div', { cls: 'table-responsive' }, [el('table', { cls: 'table table-sm align-middle' }, [
        el('caption', { cls: 'visually-hidden', text: 'Recent catalog publications, newest first' }),
        el('thead', {}, [el('tr', {}, ['Created', 'State', 'Revision', 'Entries', 'Size'].map(function (t) { return el('th', { attrs: { scope: 'col' }, text: t }); }))]),
        el('tbody', {}, rows.map(function (r) {
          return el('tr', {}, [
            el('td', {}, [ui.time(r.createdAt)]),
            el('td', { text: fmt.words(r.state) }),
            el('td', { text: fmt.number(r.catalogRevision) }),
            el('td', { text: fmt.number(r.entryCount) }),
            el('td', { text: fmt.bytes(r.totalBytes) })
          ]);
        }))
      ])]));
    }, function (err) { ui.errorState('#publications', err, loadPublications); });
  }

  function schedule() {
    window.clearInterval(timer);
    timer = document.hidden ? null : window.setInterval(function () { refresh(false); }, REFRESH_MS);
  }

  $(function () {
    refresh(false);
    loadPublications();
    schedule();
    $('#refresh').on('click', function () { refresh(true); loadPublications(); });
    document.addEventListener('visibilitychange', function () {
      if (!document.hidden) refresh(false);
      schedule();
    });
  });
})(window, document, window.jQuery);
