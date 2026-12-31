/* Source detail (/source/{id}): header, a status block (fetch status, publisher review, listing rights), the shared
   "Add to installer" block for this source's published apps, the publisher's own feed kept apart from it, freshness,
   quality, fetch health (bars with a visible key, a stacked log on phones and a table from 576 px) and the apps this
   source lists, filtered by category and build type with that state in the URL.
   Unknown values are omitted or shown as unknown, never as zero. */
(function (window, document, $) {
  'use strict';
  var IH = window.IPAHub, ui = IH.ui, fmt = IH.fmt, el = ui.el;
  var id = ui.idFromPath('source');

  var MODIFICATIONS = ['Original', 'OpenSource', 'Modified', 'Unknown'];
  var RESULT_TEXT = {
    Changed: 'Fetched, content changed',
    NotModified: 'Not modified (304)',
    Unchanged: 'Fetched, no change',
    TransientFailure: 'Temporary failure',
    PermanentFailure: 'Failure',
    Rejected: 'Rejected by validation'
  };
  var REVIEW_TEXT = {
    PublisherVerified: "Reviewers confirmed this feed comes from the apps' publisher. This is not a security review.",
    CommunityReviewed: 'Reviewed by the community. The publisher has not been confirmed.',
    Unreviewed: 'Not reviewed yet.'
  };
  var HEALTH_KEY = [['ok', 'success'], ['warn', 'temporary failure'], ['fail', 'failure']];

  var detail = null;                                // the loaded SourceDetail
  var failed = false;                               // not found or detail error: the blocks below the header are hidden
  var filters = { category: '', modification: '' }; // app list state, mirrored in the URL
  var appsCursor = null, appsLoaded = 0, appsController = null, healthController = null;
  var description = null;                           // { text, toggle, heading } of the header, when the source has a description
  var reportDialog = null;

  function known(n) {
    return typeof n === 'number' && isFinite(n);
  }

  function resultClass(r) {
    if (r === 'Changed' || r === 'NotModified' || r === 'Unchanged') return 'ok';
    if (r === 'TransientFailure') return 'warn';
    return 'fail';
  }

  /** ' (19 Dec 2026, 05:11)' after a relative time, or null when the time is unknown. */
  function exactSuffix(value) {
    var exact = ui.exactTime(value);
    return exact ? ' (' + exact + ')' : null;
  }

  /** The exact time on its own line, or null when the time is unknown. */
  function exactLine(value) {
    var exact = ui.exactTime(value);
    return exact ? el('span', { cls: 'sd-exact', text: exact }) : null;
  }

  function line(children) {
    return el('div', { cls: 'sd-line' }, children);
  }

  function fact(label, children) {
    return el('div', {}, [el('dt', { text: label }), el('dd', {}, children)]);
  }

  /* ---------- header ---------- */

  /** "Show more" is offered only while the clamped description really hides text. */
  function syncDescriptionToggle() {
    if (!description || description.toggle.getAttribute('aria-expanded') === 'true') return;
    var text = description.text;
    description.toggle.classList.toggle('d-none', text.scrollHeight <= text.clientHeight + 1);
  }

  /** Opens or closes the description. Closing a long one removes its height above the viewport (about 2000 px for
      4000 characters on a phone) and no browser scrolls back by itself, so the header is brought back into view;
      "nearest" leaves the page alone when the header is already visible. The clamp is measured again as well: the
      width may have changed while the text was open, and a button that reveals nothing is taken away. */
  function setDescriptionExpanded(expand) {
    var text = description.text, toggle = description.toggle, heading = description.heading;
    text.classList.toggle('clamp-3', !expand);
    toggle.setAttribute('aria-expanded', expand ? 'true' : 'false');
    toggle.textContent = expand ? 'Show less' : 'Show more';
    if (expand) return;
    syncDescriptionToggle();
    if (toggle.classList.contains('d-none')) {
      // A hidden button cannot keep the focus: it goes to the source's name instead of back to <body>.
      if (!heading.hasAttribute('tabindex')) heading.setAttribute('tabindex', '-1');
      heading.focus({ preventScroll: true });
    }
    document.getElementById('source-header').scrollIntoView({ block: 'nearest' });
  }

  function renderHeader(s) {
    var $h = $('#source-header').empty();
    ui.busy('#source-header', false);
    var title = el('h1', { cls: 'app-title sd-title', text: s.name });
    var children = [ui.appIcon(s.iconUrl, 56), title];
    description = null;
    if (s.description && String(s.description).trim()) {
      var text = el('p', { cls: 'sd-desc clamp-3 text-break', attrs: { id: 'source-description' }, text: String(s.description).trim() });
      var toggle = el('button', {
        cls: 'btn btn-link sd-desc-toggle d-none',
        attrs: { type: 'button', 'aria-expanded': 'false', 'aria-controls': 'source-description' },
        text: 'Show more'
      });
      toggle.addEventListener('click', function () {
        setDescriptionExpanded(toggle.getAttribute('aria-expanded') !== 'true');
      });
      description = { text: text, toggle: toggle, heading: title };
      children.push(el('div', { cls: 'sd-desc-wrap' }, [text, toggle]));
    }
    $h.append(el('div', { cls: 'sd-header' }, children));
    syncDescriptionToggle();
  }

  /* ---------- status block ---------- */

  function statusRow(key, label, badge, lines) {
    return el('div', { cls: 'sd-status-row', attrs: { 'data-label': key } }, [
      el('dt', { cls: 'sd-status-label', text: label }),
      el('dd', { cls: 'sd-status-value' }, [badge, lines.length ? el('div', { cls: 'sd-status-text' }, lines) : null])
    ]);
  }

  /** Failed attempts in a row: the summary's own field, or the detail's; null when neither is a number. */
  function failureCount(d) {
    if (known(d.source.consecutiveFailures)) return d.source.consecutiveFailures;
    return known(d.consecutiveFailures) ? d.consecutiveFailures : null;
  }

  /** The feed's entry count is only known once a fetch has succeeded; before that the stored 0 means "not counted". */
  function entriesKnown(s) {
    return known(s.entryCount) && (s.entryCount > 0 || !!s.lastSuccessAt);
  }

  function renderStatus(d) {
    var s = d.source;
    var failures = failureCount(d);
    var fetchLines = [line([ui.time(s.lastSuccessAt, 'Fetched', 'No successful fetch yet'), exactSuffix(s.lastSuccessAt)])];
    if (failures > 0) {
      var attempted = !!s.lastFetchAt && !!ui.exactTime(s.lastFetchAt);
      fetchLines.push(line([
        failures === 1 ? '1 failed attempt' : fmt.number(failures) + ' failed attempts in a row',
        attempted ? ', last attempt ' : null,
        attempted ? ui.time(s.lastFetchAt) : null,
        attempted ? exactSuffix(s.lastFetchAt) : null
      ]));
    }
    var rows = [
      statusRow('fetch', 'Fetch status', ui.statusBadge(s.status), fetchLines),
      statusRow('review', 'Publisher review', ui.trustBadge(s.trust), REVIEW_TEXT[s.trust] ? [line([REVIEW_TEXT[s.trust]])] : [])
    ];
    var rights = ui.rightsBadge(s.rights);
    if (rights) {
      rows.push(statusRow('rights', 'Listing rights', rights,
        [line([el('a', { cls: 'sd-link', attrs: { href: '/transparency#rights' }, text: 'How listing works' })])]));
    }
    $('#source-status').empty().append(el('dl', { cls: 'sd-status' }, rows));
    ui.busy('#source-status', false);

    var counts = [];
    if (known(s.publishedAppCount)) {
      counts.push(fmt.number(s.publishedAppCount) + (s.publishedAppCount === 1 ? ' app' : ' apps') + ' published on Sideload');
    }
    if (entriesKnown(s)) {
      counts.push(fmt.number(s.entryCount) + (s.entryCount === 1 ? ' entry' : ' entries') + " in the publisher's feed");
    }
    $('#source-counts').text(counts.join(' · ')).toggleClass('d-none', !counts.length);
    $('#source-legend').empty().append(ui.labelLegend('label-legend'));
  }

  /* ---------- feed block and the publisher's own feed ---------- */

  function renderFeed(s) {
    $('#source-feed-panel').empty().append(ui.feeds.panel({
      filters: { sources: [id] }, scope: 'published apps from ' + s.name, idPrefix: 'sf',
      emptyNote: s.publishedAppCount !== 0 // a source that lists no apps has an empty feed for that reason alone
    }));
    ui.busy('#source-feed-panel', false);
  }

  function renderUpstream(d) {
    var s = d.source;
    var url = ui.safeUrl(s.url);
    if (/^https:\/\/t\.me\/c\//.test(url || '')) {
      // The address of a private channel opens for its members only.
      $('#source-upstream-body').empty().append(el('p', { cls: 'mb-0', text: 'This source is a private Telegram channel, so it has no public address. Sideload offers its files.' }));
      ui.busy('#source-upstream-body', false);
      return;
    }
    // One name for the field and its Copy button: the button's hidden text says what the visible label says.
    var name = "Publisher's feed URL";
    var field = ui.copyField('source-url', name, ui.safeUrl(s.url) || '');
    // The visible <label> names the field, so what is read out matches what is shown (WCAG 2.5.3).
    var input = field.querySelector('input');
    if (input) input.removeAttribute('aria-label');
    $('#source-upstream-body').empty().append(el('div', {}, [
      el('label', { cls: 'form-label sd-url-label', attrs: { for: 'source-url' }, text: name }),
      field,
      el('p', { cls: 'sd-format' }, [ui.badge(fmt.format(s.format) + ' format', 'neutral', 'file-json')]),
      el('div', { cls: 'sd-actions' }, [
        url ? ui.externalLink(url, 'Open feed', 'btn btn-outline-primary sd-action') : null,
        ui.safeUrl(d.website) ? ui.externalLink(d.website, 'Website', 'btn btn-outline-secondary sd-action') : null
      ])
    ]));
    ui.busy('#source-upstream-body', false);
  }

  /* ---------- freshness and quality ---------- */

  function renderFreshness(d) {
    var s = d.source;
    var failures = failureCount(d);
    $('#freshness').empty().append(el('dl', { cls: 'source-facts sd-facts' }, [
      fact('Last successful fetch', [ui.time(s.lastSuccessAt, '', 'No successful fetch yet'), exactLine(s.lastSuccessAt)]),
      fact('Last content change', [
        ui.time(s.lastChangedAt, '', 'No change recorded yet'),
        exactLine(s.lastChangedAt),
        el('span', { cls: 'sd-fact-note', text: "When the feed's content last differed from the previous fetch." })
      ]),
      fact('Next scheduled check', d.nextRunAt ? [ui.time(d.nextRunAt), exactLine(d.nextRunAt)] : ['Not scheduled']),
      fact('Check frequency tier', [fmt.words(d.activityTier)]),
      fact('Consecutive failures', [failures === null ? 'Unknown' : fmt.number(failures)]),
      fact("Entries in the publisher's feed", [entriesKnown(s) ? fmt.number(s.entryCount) : 'Unknown']),
      fact('Listed on Sideload since', [fmt.date(d.createdAt)])
    ]));
    ui.busy('#freshness', false);
  }

  function renderQuality(s) {
    var $q = $('#quality').empty();
    ui.busy('#quality', false);
    var scored = known(s.qualityScore) && s.qualityBand && s.qualityBand !== 'Unknown';
    $q.append(el('p', { cls: 'quality-band quality-' + (scored ? String(s.qualityBand).toLowerCase() : 'unknown') }, [
      el('span', { cls: 'quality-label', text: scored ? fmt.words(s.qualityBand) : 'Unknown' }),
      scored ? el('span', { cls: 'quality-score', text: Math.round(s.qualityScore) + ' / 100' }) : null
    ]));
    $q.append(el('p', { cls: 'small text-body-secondary', text: 'Based on ' + fmt.number(s.qualitySamples) + ' fetch sample' + (s.qualitySamples === 1 ? '' : 's') + '.' +
      (scored ? '' : ' There is not enough data for a score yet.') }));
    if (scored) {
      $q.append(el('meter', { cls: 'quality-meter', attrs: { min: 0, max: 100, low: 60, high: 80, optimum: 100, value: Math.round(s.qualityScore), 'aria-label': 'Quality score' } }));
    }
  }

  function renderDetail(d) {
    var s = d.source;
    document.title = s.name + ' · Sources · Sideload';
    renderHeader(s);
    renderStatus(d);
    renderFeed(s);
    renderUpstream(d);
    renderFreshness(d);
    renderQuality(s);
    syncFilterControls();
    $('#source-report').prop('disabled', false);
    ui.icons();
    ui.announce('Source loaded');
  }

  /* ---------- fetch health ---------- */

  /** One fetch as a stacked row (phones): time and result first, then the values that are known. */
  function logItem(r) {
    var facts = [];
    if (known(r.httpStatus)) facts.push('HTTP ' + r.httpStatus);
    if (known(r.durationMs)) facts.push(fmt.number(r.durationMs) + ' ms');
    if (known(r.bytes)) facts.push(fmt.bytes(r.bytes));
    if (known(r.entryCount)) facts.push(fmt.number(r.entryCount) + (r.entryCount === 1 ? ' entry' : ' entries'));
    if (r.errorCode) facts.push('Error: ' + r.errorCode);
    return el('li', { cls: 'sd-log-row' }, [
      el('p', { cls: 'sd-log-main' }, [
        el('span', {}, [ui.time(r.startedAt), exactSuffix(r.startedAt)]),
        el('span', { cls: 'sd-log-result', text: RESULT_TEXT[r.result] || fmt.words(r.result) })
      ]),
      facts.length ? el('p', { cls: 'sd-log-detail', text: facts.join(' · ') }) : null
    ]);
  }

  function logTableRow(r) {
    return el('tr', {}, [
      el('td', {}, [ui.time(r.startedAt), exactLine(r.startedAt)]),
      el('td', { text: RESULT_TEXT[r.result] || fmt.words(r.result) }),
      el('td', { text: known(r.httpStatus) ? String(r.httpStatus) : '—' }),
      el('td', { text: known(r.durationMs) ? fmt.number(r.durationMs) + ' ms' : '—' }),
      el('td', { text: known(r.bytes) ? fmt.bytes(r.bytes) : '—' }),
      el('td', { text: known(r.entryCount) ? fmt.number(r.entryCount) : '—' }),
      el('td', { text: r.errorCode || '—' })
    ]);
  }

  function renderHealth(h) {
    var $h = $('#health').empty();
    ui.busy('#health', false);
    var avail = h.availabilityPercent;
    $h.append(el('p', { cls: 'mb-1' }, [
      el('strong', { text: '7-day availability: ' }),
      known(avail) ? fmt.percent(avail) : 'Unknown',
      ' (' + fmt.number(h.samples) + ' sample' + (h.samples === 1 ? '' : 's') + ')'
    ]));
    if (known(avail)) {
      $h.append(el('meter', { cls: 'quality-meter', attrs: { min: 0, max: 100, low: 90, high: 99, optimum: 100, value: avail, 'aria-label': '7-day availability' } }));
    }
    var recent = (h.recent || []).slice().sort(function (a, b) { return new Date(a.startedAt) - new Date(b.startedAt); });
    if (!recent.length) {
      $h.append(el('p', { cls: 'text-body-secondary', text: 'No fetches recorded yet.' }));
      return;
    }
    var ok = recent.filter(function (r) { return resultClass(r.result) === 'ok'; }).length;
    var summary = ok + ' of ' + recent.length + ' recent fetches succeeded';
    // One bar per fetch, oldest first. Height and colour both encode the result; the key and the log are the text alternative.
    $h.append(el('div', { cls: 'health-strip sd-strip', attrs: { role: 'img', 'aria-label': summary + ' (oldest to newest).' } }, recent.map(function (r) {
      return el('span', { cls: 'health-bar health-' + resultClass(r.result) });
    })));
    $h.append(el('p', { cls: 'small text-body-secondary mt-1 mb-0', text: summary + '. The newest fetch is on the right; a narrow screen leaves out the oldest bars.' }));
    $h.append(el('ul', { cls: 'sd-key', attrs: { 'aria-label': 'Key to the bars' } }, HEALTH_KEY.map(function (k) {
      return el('li', { cls: 'sd-key-item' }, [
        el('span', { cls: 'sd-key-sample', attrs: { 'aria-hidden': 'true' } }, [el('span', { cls: 'health-bar health-' + k[0] })]),
        k[1]
      ]);
    })));

    var newestFirst = recent.slice().reverse();
    $h.append(el('details', { cls: 'mt-2' }, [
      el('summary', { cls: 'sd-log-summary', attrs: { id: 'fetch-log-title' }, text: 'Fetch log (' + recent.length + ' most recent)' }),
      // Below 576 px the stacked list is shown, from 576 px the table (source.css switches them; only one is exposed).
      el('ul', { cls: 'sd-log', attrs: { 'aria-labelledby': 'fetch-log-title' } }, newestFirst.map(logItem)),
      el('div', { cls: 'table-responsive sd-log-table', attrs: { tabindex: '0', role: 'region', 'aria-labelledby': 'fetch-log-title' } }, [
        el('table', { cls: 'table table-sm align-middle' }, [
          el('caption', { cls: 'visually-hidden', text: 'Recent fetches of this source, newest first' }),
          el('thead', {}, [el('tr', {}, ['When', 'Result', 'HTTP', 'Duration', 'Size', 'Entries', 'Error'].map(function (t) {
            return el('th', { attrs: { scope: 'col' }, text: t });
          }))]),
          el('tbody', {}, newestFirst.map(logTableRow))
        ])
      ])
    ]));
  }

  function loadHealth() {
    if (healthController) healthController.abort();
    healthController = new AbortController();
    var signal = healthController.signal;
    ui.skeletonLines('#health', 3);
    IH.api.get('/sources/' + id + '/health', null, signal).then(function (h) {
      if (!signal.aborted) renderHealth(h);
    }, function (err) {
      if (IH.api.isAbort(err) || signal.aborted) return;
      ui.errorState('#health', err, loadHealth);
    });
  }

  /* ---------- apps of this source: category and build type, state in the URL ---------- */

  /** Reads category and modification from the URL. Unknown values are dropped and the URL is rewritten (replace, never
      push), so the page never sends a filter the API answers with 400. Returns whether the filters changed. */
  function readFilters() {
    var p = ui.params();
    var category = String(p.get('category') || '').trim().toLowerCase();
    if (category && ui.appFilterProblem({ category: category })) category = '';
    var wanted = String(p.get('modification') || '').trim().toLowerCase();
    var modification = MODIFICATIONS.filter(function (m) { return m.toLowerCase() === wanted; })[0] || '';
    var changed = category !== filters.category || modification !== filters.modification;
    filters = { category: category, modification: modification };
    ui.setParams(filters, false);
    return changed;
  }

  /** Category options come from the source ("Games (12)"); a category from the URL that the source does not list still
      gets an option (without a count), so the control shows what is applied. */
  function syncFilterControls() {
    var category = document.getElementById('sa-category');
    var listed = detail && Array.isArray(detail.source.categories) ? detail.source.categories : [];
    while (category.options.length > 1) category.remove(1);
    var found = false;
    listed.forEach(function (c) {
      if (!c || !c.slug) return;
      if (c.slug === filters.category) found = true;
      category.appendChild(el('option', {
        attrs: { value: c.slug },
        text: (c.name || fmt.category(c.slug)) + (known(c.appCount) ? ' (' + fmt.number(c.appCount) + ')' : '')
      }));
    });
    if (filters.category && !found) {
      category.appendChild(el('option', { attrs: { value: filters.category }, text: fmt.category(filters.category) }));
    }
    category.value = filters.category;
    document.getElementById('sa-modification').value = filters.modification;
  }

  /** An explicit action: one history entry per change, and the request in flight is dropped. */
  function applyFilters(next) {
    filters = next;
    ui.setParams(filters, true);
    loadApps(true, true);
  }

  function clearFilters() {
    applyFilters({ category: '', modification: '' });
    syncFilterControls();
    document.getElementById('sa-category').focus(); // the "Clear filters" button is gone with the empty state
  }

  function appCard(app) {
    var others = known(app.sourceCount) ? app.sourceCount - 1 : 0;
    // The verified badge of a card describes the app across all its sources, not this source's listing: left out here.
    return ui.appCard(app, { verified: false, note: app.sourceCount > 1 ? 'Also in ' + fmt.number(others) + ' other source' + (others === 1 ? '' : 's') : null });
  }

  /** Empty first page. Returns the text for the summary line. */
  function showNoApps() {
    if (filters.category || filters.modification) {
      var clear = el('button', { cls: 'btn btn-outline-primary sd-action', attrs: { type: 'button' }, text: 'Clear filters' });
      clear.addEventListener('click', clearFilters);
      ui.emptyState('#source-apps', 'No apps match these filters', 'This source lists no published app with this category and build type.', clear);
      return 'No apps match these filters.';
    }
    ui.emptyState('#source-apps', 'No published apps', "None of this source's entries are in the published catalog.");
    return 'No published apps.';
  }

  /** reset: first page for the current filters (aborts the request in flight). announceResult: false on the initial
      load, where the single live region carries "Source loaded". */
  function loadApps(reset, announceResult) {
    var $list = $('#source-apps'), $more = $('#apps-more'), $summary = $('#apps-summary');
    var settleFocus = reset ? null : ui.loadMoreFocus($more);
    var before = reset ? 0 : $list.children('.app-card').length;
    if (appsController) appsController.abort();
    appsController = new AbortController();
    var signal = appsController.signal;
    if (reset) {
      appsCursor = null;
      appsLoaded = 0;
      ui.skeletonCards($list, 4);
      $more.addClass('d-none').prop('disabled', false).removeAttr('aria-busy');
      $summary.text('Loading apps…');
    } else {
      $more.prop('disabled', true).attr('aria-busy', 'true');
    }
    var cursor = appsCursor || '', category = filters.category, modification = filters.modification;
    IH.api.get('/sources/' + id + '/apps', { limit: 24, cursor: cursor, category: category, modification: modification }, signal).then(function (page) {
      if (signal.aborted) return;
      var items = page.items || [];
      if (reset) $list.empty();
      ui.busy($list, false);
      items.forEach(function (app) { $list.append(appCard(app)); });
      appsLoaded += items.length;
      appsCursor = page.nextCursor || null;
      $more.toggleClass('d-none', !appsCursor).prop('disabled', false).removeAttr('aria-busy');
      var message = appsLoaded
        ? 'Showing ' + fmt.number(appsLoaded) + ' app' + (appsLoaded === 1 ? '' : 's') + (appsCursor ? '. More available.' : '.')
        : showNoApps();
      $summary.text(message);
      if (settleFocus) settleFocus(!!appsCursor, $list.children('.app-card')[before], '#source-apps-title');
      if (announceResult) ui.announce(message);
      ui.icons();
    }, function (err) {
      if (IH.api.isAbort(err) || signal.aborted) return;
      $more.prop('disabled', false).removeAttr('aria-busy');
      if (settleFocus) settleFocus(true);
      if (reset) {
        ui.errorState($list, err, function () { loadApps(true, true); });
        $summary.text('Apps could not be loaded.');
      } else {
        ui.toast(ui.errorMessage(err), 'error'); // the loaded cards stay
      }
    });
  }

  /* ---------- page ---------- */

  function abortLists() {
    if (healthController) healthController.abort();
    if (appsController) appsController.abort();
    healthController = null;
    appsController = null;
  }

  function notFound() {
    failed = true;
    abortLists();
    document.title = 'Source not found · Sideload';
    $('#source-content').addClass('d-none');
    ui.emptyState('#source-header', 'Source not found', 'It is not a public source, or it has been retired.',
      el('a', { cls: 'btn btn-primary sd-action', attrs: { href: '/sources' }, text: 'All sources' }));
  }

  /** The detail, the fetch health and the first page of apps are requested together; each block has its own skeleton. */
  function load() {
    failed = false;
    detail = null;
    $('#source-content').removeClass('d-none');
    ui.skeletonCards('#source-header', 1);
    ui.skeletonLines('#source-status', 3);
    $('#source-counts').text('').addClass('d-none');
    $('#source-legend').empty();
    ui.skeletonLines('#source-feed-panel', 3);
    ui.skeletonLines('#source-upstream-body', 2);
    ui.skeletonLines('#freshness', 4);
    ui.skeletonLines('#quality', 2);
    $('#source-report').prop('disabled', true);
    IH.api.get('/sources/' + id).then(function (d) {
      detail = d;
      renderDetail(d);
    }, function (err) {
      if (err && err.status === 404) { notFound(); return; }
      failed = true;
      abortLists();
      $('#source-content').addClass('d-none');
      ui.errorState('#source-header', err, load);
    });
    loadHealth();
    loadApps(true, false);
  }

  $(function () {
    var back = document.getElementById('source-back');
    var target = ui.sourcesState.returnHref();
    if (back && /^\/sources(\?[^#]*)?$/.test(target) && ui.safeUrl(target)) back.setAttribute('href', target);
    if (!id) { notFound(); return; }

    readFilters();
    syncFilterControls();
    load();

    $('#sa-category, #sa-modification').on('change', function () {
      applyFilters({ category: document.getElementById('sa-category').value, modification: document.getElementById('sa-modification').value });
    });
    $('#apps-more').on('click', function () { loadApps(false, true); });
    $('#source-report').on('click', function () {
      if (!detail) return;
      reportDialog = reportDialog || ui.reportDialog('source', detail.source.id, detail.source.name);
      reportDialog.show();
    });
    window.addEventListener('popstate', function () {
      var changed = readFilters();
      syncFilterControls();
      if (changed && !failed) loadApps(true, true);
    });
    var resizeFrame = 0;
    window.addEventListener('resize', function () {
      window.cancelAnimationFrame(resizeFrame);
      resizeFrame = window.requestAnimationFrame(syncDescriptionToggle);
    });
  });
})(window, document, window.jQuery);
