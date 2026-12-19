/* Source detail (/source/{id}): freshness, fetch health (accessible bars plus a table), quality band with sample
   count, and the apps this source lists. Unknown values are shown as "Unknown", never as zero. */
(function (window, document, $) {
  'use strict';
  var IH = window.IPAHub, ui = IH.ui, fmt = IH.fmt, el = ui.el;
  var id = ui.idFromPath('source');
  var appsCursor = null;

  var RESULT_TEXT = {
    Changed: 'Fetched, content changed',
    NotModified: 'Not modified (304)',
    Unchanged: 'Fetched, no change',
    TransientFailure: 'Temporary failure',
    PermanentFailure: 'Failure',
    Rejected: 'Rejected by validation'
  };

  function resultClass(r) {
    if (r === 'Changed' || r === 'NotModified' || r === 'Unchanged') return 'ok';
    if (r === 'TransientFailure') return 'warn';
    return 'fail';
  }

  function fact(label, valueNode) {
    return el('div', {}, [el('dt', { text: label }), el('dd', {}, [valueNode])]);
  }

  function installerLinks(source) {
    if (source.entryCount === 0) return null;
    var query = new URLSearchParams({ sources: String(source.id) });
    var links = ['altstore', 'sidestore', 'livecontainer', 'feather', 'ksign'].map(function (installer) {
      return ui.repositoryAddLink(installer, window.location.origin + '/custom/' + installer + '.json?' + query);
    }).filter(Boolean);
    return el('details', { cls: 'mt-3' }, [
      el('summary', { cls: 'fw-semibold', text: 'Add this source’s published apps' }),
      el('div', { cls: 'd-flex flex-wrap gap-2 mt-2' }, links)
    ]);
  }

  function renderDetail(d) {
    var s = d.source;
    document.title = s.name + ' · Sources · Sideload';
    var $h = $('#source-header').empty();
    ui.busy('#source-header', false);
    var dialog = null;
    var report = el('button', { cls: 'btn btn-outline-secondary btn-sm', attrs: { type: 'button' } }, [ui.icon('flag', 'icon-inline'), ' Report this source']);
    report.addEventListener('click', function () {
      dialog = dialog || ui.reportDialog('source', s.id, s.name);
      dialog.show();
    });
    $h.append(
      ui.appIcon(s.iconUrl, 72),
      el('div', { cls: 'app-header-body' }, [
        el('h1', { cls: 'app-title', text: s.name }),
        s.description ? el('p', { cls: 'lead mb-2 text-break', text: s.description }) : null,
        el('div', { cls: 'd-flex flex-wrap gap-2 mb-2' }, [ui.statusBadge(s.status), ui.trustBadge(s.trust), ui.badge(fmt.format(s.format) + ' format', 'neutral', 'file-json')]),
        el('div', { cls: 'mb-2' }, [ui.copyField('source-url', 'Source URL', ui.safeUrl(s.url) || '')]),
        el('div', { cls: 'd-flex flex-wrap gap-2' }, [
          d.website ? ui.externalLink(d.website, 'Website', 'btn btn-outline-primary btn-sm') : null,
          report
        ]),
        installerLinks(s)
      ])
    );

    $('#freshness').empty().append(el('dl', { cls: 'source-facts' }, [
      fact('Last successful fetch', ui.time(s.lastSuccessAt)),
      fact('Last content change', ui.time(s.lastChangedAt)),
      fact('Next scheduled check', d.nextRunAt ? ui.time(d.nextRunAt) : document.createTextNode('Not scheduled')),
      fact('Check frequency tier', document.createTextNode(fmt.words(d.activityTier))),
      fact('Consecutive failures', document.createTextNode(fmt.number(d.consecutiveFailures))),
      fact('Entries', document.createTextNode(fmt.number(s.entryCount))),
      fact('Listed on Sideload since', document.createTextNode(fmt.date(d.createdAt)))
    ]));
    ui.busy('#freshness', false);

    var $q = $('#quality').empty();
    ui.busy('#quality', false);
    var known = s.qualityScore !== null && s.qualityScore !== undefined && s.qualityBand && s.qualityBand !== 'Unknown';
    $q.append(el('p', { cls: 'quality-band quality-' + (known ? String(s.qualityBand).toLowerCase() : 'unknown') }, [
      el('span', { cls: 'quality-label', text: known ? fmt.words(s.qualityBand) : 'Unknown' }),
      known ? el('span', { cls: 'quality-score', text: Math.round(s.qualityScore) + ' / 100' }) : null
    ]));
    $q.append(el('p', { cls: 'small text-body-secondary', text: 'Based on ' + fmt.number(s.qualitySamples) + ' fetch sample' + (s.qualitySamples === 1 ? '' : 's') + '.' +
      (known ? '' : ' There is not enough data for a score yet.') }));
    if (known) {
      $q.append(el('meter', { cls: 'quality-meter', attrs: { min: 0, max: 100, low: 60, high: 80, optimum: 100, value: Math.round(s.qualityScore), 'aria-label': 'Quality score' } }));
    }
    ui.icons();
  }

  function renderHealth(h) {
    var $h = $('#health').empty();
    ui.busy('#health', false);
    var avail = h.availabilityPercent;
    $h.append(el('p', { cls: 'mb-1' }, [
      el('strong', { text: '7-day availability: ' }),
      avail === null || avail === undefined ? 'Unknown' : fmt.percent(avail),
      ' (' + fmt.number(h.samples) + ' sample' + (h.samples === 1 ? '' : 's') + ')'
    ]));
    if (avail !== null && avail !== undefined) {
      $h.append(el('meter', { cls: 'quality-meter', attrs: { min: 0, max: 100, low: 90, high: 99, optimum: 100, value: avail, 'aria-label': '7-day availability' } }));
    }
    var recent = (h.recent || []).slice().sort(function (a, b) { return new Date(a.startedAt) - new Date(b.startedAt); });
    if (!recent.length) {
      $h.append(el('p', { cls: 'text-body-secondary', text: 'No fetches recorded yet.' }));
      return;
    }
    var ok = recent.filter(function (r) { return resultClass(r.result) === 'ok'; }).length;
    var summary = ok + ' of ' + recent.length + ' recent fetches succeeded';
    // Visual strip: one bar per fetch, oldest first. Shape and colour both encode the result; the table below is the text alternative.
    $h.append(el('div', { cls: 'health-strip', attrs: { role: 'img', 'aria-label': summary + ' (oldest to newest).' } }, recent.map(function (r) {
      return el('span', { cls: 'health-bar health-' + resultClass(r.result), attrs: { title: fmt.dateTime(r.startedAt) + ': ' + (RESULT_TEXT[r.result] || r.result) } });
    })));
    $h.append(el('p', { cls: 'small text-body-secondary mt-1', text: summary + '. Legend: tall bar = success, medium = temporary failure, short = failure.' }));

    var rows = recent.slice().reverse().map(function (r) {
      return el('tr', {}, [
        el('td', {}, [ui.time(r.startedAt)]),
        el('td', { text: RESULT_TEXT[r.result] || fmt.words(r.result) }),
        el('td', { text: r.httpStatus === null || r.httpStatus === undefined ? '—' : String(r.httpStatus) }),
        el('td', { text: fmt.number(r.durationMs) + ' ms' }),
        el('td', { text: r.bytes === null || r.bytes === undefined ? '—' : fmt.bytes(r.bytes) }),
        el('td', { text: r.entryCount === null || r.entryCount === undefined ? '—' : fmt.number(r.entryCount) }),
        el('td', { text: r.errorCode || '—' })
      ]);
    });
    $h.append(el('details', { cls: 'mt-2' }, [
      el('summary', { text: 'Fetch log (' + recent.length + ' most recent)' }),
      el('div', { cls: 'table-responsive' }, [
        el('table', { cls: 'table table-sm align-middle' }, [
          el('caption', { cls: 'visually-hidden', text: 'Recent fetches of this source, newest first' }),
          el('thead', {}, [el('tr', {}, ['When', 'Result', 'HTTP', 'Duration', 'Size', 'Entries', 'Error'].map(function (t) {
            return el('th', { attrs: { scope: 'col' }, text: t });
          }))]),
          el('tbody', {}, rows)
        ])
      ])
    ]));
  }

  function loadApps(reset) {
    var $list = $('#source-apps'), $more = $('#apps-more');
    var settleFocus = reset ? null : ui.loadMoreFocus($more);
    var before = reset ? 0 : $list.children('.app-card').length;
    if (reset) { appsCursor = null; ui.skeletonCards($list, 4); $more.addClass('d-none'); } else { $more.prop('disabled', true); }
    IH.api.get('/sources/' + id + '/apps', { limit: 24, cursor: appsCursor || '' }).then(function (page) {
      if (reset) $list.empty();
      ui.busy($list, false);
      page.items.forEach(function (a) { $list.append(ui.appCard(a)); });
      appsCursor = page.nextCursor;
      $more.toggleClass('d-none', !appsCursor).prop('disabled', false);
      if (settleFocus) settleFocus(!!appsCursor, $list.children('.app-card')[before], '#source-apps-title');
      if (reset && !page.items.length) ui.emptyState($list, 'No published apps', 'None of this source’s entries are in the published catalog.');
      ui.icons();
    }, function (err) {
      $more.prop('disabled', false);
      if (settleFocus) settleFocus(true);
      if (reset) ui.errorState($list, err, function () { loadApps(true); });
      else ui.toast(ui.errorMessage(err), 'error');
    });
  }

  function loadHealth() {
    ui.skeletonLines('#health', 3);
    IH.api.get('/sources/' + id + '/health').then(renderHealth, function (err) { ui.errorState('#health', err, loadHealth); });
  }

  function load() {
    ui.skeletonCards('#source-header', 1);
    ui.skeletonLines('#freshness', 4);
    ui.skeletonLines('#quality', 2);
    IH.api.get('/sources/' + id).then(function (d) {
      $('#source-content').removeClass('d-none');
      renderDetail(d);
      loadHealth();
      loadApps(true);
    }, function (err) {
      if (err.status === 404) { notFound(); return; }
      ui.errorState('#source-header', err, load);
      $('#freshness, #quality').empty();
    });
  }

  function notFound() {
    document.title = 'Source not found · Sideload';
    $('#source-content').addClass('d-none');
    ui.emptyState('#source-header', 'Source not found', 'It is not an approved source, or it has been retired.',
      el('a', { cls: 'btn btn-primary btn-sm', attrs: { href: '/sources' }, text: 'All sources' }));
  }

  $(function () {
    if (!id) { notFound(); return; }
    load();
    $('#apps-more').on('click', function () { loadApps(false); });
  });
})(window, document, window.jQuery);
