/* Status (/status): /api/v1/status refreshed every 60 s while the page is visible, plus recent publications.
   Only changes of the overall state are announced to screen readers, not every refresh. A failed refresh after a good
   one is a state of its own (Outage on 503, otherwise Status unknown): the last good figures stay visible but are
   marked stale, so the page never keeps claiming "Operational" during an outage. Every request bypasses the browser
   cache: the API allows 60 s of caching, which is as long as the refresh interval. */
(function (window, document, $) {
  'use strict';
  var IH = window.IPAHub, ui = IH.ui, fmt = IH.fmt, el = ui.el;
  var REFRESH_MS = 60000;
  var timer = null, lastStatus = null, lastShown = null, lastGoodAt = null, inFlight = false;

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

  function showOverall(k) {
    var $o = $('#overall').empty();
    ui.busy('#overall', false);
    $o.append(el('p', { cls: 'status-overall status-' + k[0] }, [ui.icon(k[1]), el('span', { text: k[2] })]));
    if (lastShown !== null && lastShown !== k[2]) ui.announce('Status changed: ' + k[2]);
    lastShown = k[2];
  }

  /** "12 Dec 2026, 14:03 (2 minutes ago)": the absolute time stays readable however long the page has been open. */
  function reportedAt(value) {
    return [ui.time(value), document.createTextNode(' (' + fmt.dateTime(value) + ')')];
  }

  function render(s) {
    var k = overallKind(s.status);
    showOverall(k);
    $('#status-facts').removeClass('status-stale');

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
    $('#generated-at').empty().append('Reported ').append(reportedAt(s.generatedAt)).append('. Refreshes every minute while this page is open.');
    lastStatus = s.status;
    lastGoodAt = s.generatedAt || new Date().toISOString();
    ui.icons();
  }

  /** A refresh failed after at least one good report: show that state instead of the stale one. */
  function renderFailure(err) {
    var outage = err && err.status === 503;
    showOverall(outage ? ['error', 'circle-x', 'Outage'] : ['neutral', 'circle-help', 'Status unknown']);
    var why = outage ? 'The status service reports that it is unavailable.' : 'The latest status could not be loaded: ' + ui.errorMessage(err);
    var $facts = $('#status-facts').addClass('status-stale');
    $facts.find('.status-stale-note').remove();
    $facts.prepend(el('p', { cls: 'status-stale-note alert alert-warning py-2 px-3 small', attrs: { role: 'note' } }, [
      why + ' The figures below are from the last good report at ' + fmt.dateTime(lastGoodAt) + ' and may be out of date.'
    ]));
    $('#generated-at').empty().append('Last good report ').append(reportedAt(lastGoodAt))
      .append('. Last attempt failed ', ui.time(new Date()), '. Retrying every minute while this page is open.');
    ui.icons();
  }

  function refresh(manual) {
    if (inFlight) return;
    inFlight = true;
    if (lastStatus === null) { ui.skeletonLines('#overall', 1); ui.skeletonLines('#status-facts', 5); }
    IH.api.get('/status', null, null, { fresh: true }).then(function (s) {
      render(s);
      return true;
    }, function (err) {
      if (lastStatus === null) {
        ui.errorState('#overall', err, function () { refresh(true); });
        $('#status-facts').empty();
        ui.busy('#status-facts', false);
      } else {
        renderFailure(err);
      }
      return false;
    }).then(function (ok) {
      inFlight = false;
      if (manual) ui.announce(ok ? 'Status refreshed.' : 'Status could not be refreshed.');
    });
  }

  function loadPublications(fresh) {
    ui.skeletonLines('#publications', 3);
    IH.api.get('/publications', null, null, { fresh: !!fresh }).then(function (rows) {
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
    }, function (err) { ui.errorState('#publications', err, function () { loadPublications(true); }); });
  }

  function schedule() {
    window.clearInterval(timer);
    timer = document.hidden ? null : window.setInterval(function () { refresh(false); }, REFRESH_MS);
  }

  $(function () {
    refresh(false);
    loadPublications();
    schedule();
    $('#refresh').on('click', function () { refresh(true); loadPublications(true); });
    document.addEventListener('visibilitychange', function () {
      if (!document.hidden) refresh(false);
      schedule();
    });
  });
})(window, document, window.jQuery);
