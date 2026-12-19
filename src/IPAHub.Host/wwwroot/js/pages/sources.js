/* Sources directory (/sources): approved sources as compact rows with their fetch status, app count and feed actions.
   Filter state lives in the URL (ui.sourcesState) and is the single source of truth: the controls are written from
   it, never read back as a whole. Every reset sends two requests that share one AbortController: the page of rows
   and the facet summary (chip counts, category counts, the matching total). The summary is optional: without it the
   chips show no counts and the summary line has no total.
   Selected sources are kept for the builder in sessionStorage; coming back from a source restores the loaded rows and
   the scroll position. A page that returns from the back-forward cache reads the stored selection and writes its
   return address again, because another Sources page of the same tab may have changed both meanwhile.
   Counts the API does not send are left out, never shown as zero. */
(function (window, document, $) {
  'use strict';
  var IH = window.IPAHub, ui = IH.ui, fmt = IH.fmt, el = ui.el;
  var PAGE_SIZE = 30;
  var RESTORE_LIMIT = 200;
  var MAX_SELECTED = 50;
  var DEBOUNCE_MS = 400;
  var MAX_QUERY = 100;
  var VIEW_KEY = 'ih-sources-view';
  var SELECTION_KEY = 'ih-source-selection';
  var FILTERS = ['q', 'status', 'trust', 'category'];
  var STATUSES = ['Active', 'Degraded', 'Offline'];
  // Offered before the summary answers, and when it fails: the category slugs of the API, without counts.
  var CATEGORY_SLUGS = ['games', 'apps', 'emulators', 'utilities', 'developer-tools', 'unknown'];

  var state = { q: '', status: '', trust: '', category: '', sort: '' };
  var cursor = null, loaded = 0, matching = null;
  var listSettled = false, summarySettled = false, announced = null;
  var controller = null, debounce = null, typing = false;
  var facets = null, selection = [], selectionStored = true, lastBox = null, restored = null;
  var form, $list, $more;

  /* ---------- session storage (failure means "nothing stored") ---------- */

  function readStore(key) {
    try { return window.sessionStorage.getItem(key); } catch (e) { return null; }
  }

  function writeStore(key, value) {
    try { window.sessionStorage.setItem(key, value); return true; } catch (e) { return false; }
  }

  function clearStore(key) {
    try { window.sessionStorage.removeItem(key); return true; } catch (e) { return false; }
  }

  /* ---------- filter state and controls ---------- */

  function filtersActive() {
    return FILTERS.some(function (key) { return !!state[key]; });
  }

  function filterQuery() {
    return { q: state.q, status: state.status, trust: state.trust, category: state.category };
  }

  /** Selects value when the control offers it; otherwise the first option ("") and the value is dropped. */
  function choose(select, value) {
    var offered = Array.from(select.options).some(function (option) { return option.value === value; });
    select.value = offered ? value : '';
    return offered ? value : '';
  }

  function renderChips() {
    $('#status-chips button.chip').each(function () {
      this.setAttribute('aria-pressed', (this.getAttribute('data-status') || '') === state.status ? 'true' : 'false');
    });
  }

  /** byStatus from the summary, or null: no counts (the summary failed). "All" is the sum. While a new summary is on
      its way the previous counts stay, so the chip row does not change height twice. */
  function renderChipCounts(byStatus) {
    var counts = {}, total = 0;
    (byStatus || []).forEach(function (facet) {
      if (!facet || typeof facet.count !== 'number') return;
      counts[facet.key] = facet.count;
      total += facet.count;
    });
    $('#status-chips button.chip').each(function () {
      var key = this.getAttribute('data-status') || '';
      var n = !byStatus ? null : key ? counts[key] : total;
      $(this).find('.chip-count').text(typeof n === 'number' ? fmt.number(n) : '');
    });
  }

  /** Category options: "Games (12)" with counts from the summary, plain names without it. A category with no
      matching source cannot be chosen, unless it is the current filter (so it can still be seen and changed). */
  function renderCategories() {
    var select = form.elements.category;
    var items = facets
      ? facets.map(function (facet) { return { slug: String(facet.key), count: typeof facet.count === 'number' ? facet.count : null }; })
      : CATEGORY_SLUGS.map(function (slug) { return { slug: slug, count: null }; });
    if (state.category && !items.some(function (item) { return item.slug === state.category; })) {
      items.push({ slug: state.category, count: null });
    }
    $(select).find('option').slice(1).remove();
    items.forEach(function (item) {
      var label = fmt.category(item.slug) + (item.count === null ? '' : ' (' + fmt.number(item.count) + ')');
      var option = el('option', { attrs: { value: item.slug }, text: label });
      option.disabled = item.count === 0 && item.slug !== state.category;
      select.appendChild(option);
    });
    select.value = state.category;
  }

  /** The toggle counts the filters behind it (publisher review, category); search and fetch status stay visible. */
  function renderFilterCount() {
    var n = (state.trust ? 1 : 0) + (state.category ? 1 : 0);
    $('#filter-count').text(n ? String(n) : '').toggleClass('d-none', !n);
  }

  function writeControls() {
    form.elements.q.value = state.q;
    state.sort = choose(form.elements.sort, state.sort);
    state.trust = choose(form.elements.trust, state.trust);
    renderCategories();
    renderChips();
    renderFilterCount();
  }

  /** Writes the state to the address bar and keeps the "back to sources" link of the source page in step. */
  function syncUrl(push) {
    ui.setParams(state, push);
    ui.sourcesState.remember();
  }

  /** A filter changed: new address, cursor discarded, request in flight aborted. */
  function apply(push) {
    syncUrl(push);
    renderChips();
    renderFilterCount();
    load(true, null);
  }

  /* ---------- search typing session ---------- */

  function typedQuery() {
    return form.elements.q.value.trim().slice(0, MAX_QUERY);
  }

  /** Cancels the debounce timer and moves the typed text into the state. True when a timer was pending and the text differs. */
  function takePendingSearch() {
    if (debounce === null) return false;
    window.clearTimeout(debounce);
    debounce = null;
    var q = typedQuery();
    if (q === state.q) return false;
    state.q = q;
    return true;
  }

  /** The first search of a typing session adds a history entry; the following ones replace it. */
  function onSearchInput() {
    window.clearTimeout(debounce);
    debounce = window.setTimeout(function () {
      if (!takePendingSearch()) return;
      apply(!typing);
      typing = true;
    }, DEBOUNCE_MS);
  }

  /** Enter, a change event or leaving the field: search now if text is waiting, and end the typing session. Nothing
      is requested when the debounce already ran, so Enter never loads twice. */
  function endSearch() {
    if (takePendingSearch()) apply(!typing);
    typing = false;
  }

  /** A chip or select: one history entry, which also takes along search text that was still waiting. */
  function setFilter(key, value) {
    var searched = takePendingSearch();
    typing = false;
    if (state[key] === value && !searched) return;
    state[key] = value;
    apply(true);
  }

  function clearFilters(fromEmptyState) {
    window.clearTimeout(debounce);
    debounce = null;
    typing = false;
    var active = filtersActive();
    FILTERS.forEach(function (key) { state[key] = ''; });
    writeControls();
    if (active) apply(true);
    // The empty state's button is gone after the reload: focus goes to the line that reports the result.
    if (fromEmptyState) focusQuietly(document.getElementById('result-summary'));
  }

  function focusQuietly(node) {
    if (!node) return;
    if (!node.hasAttribute('tabindex')) node.setAttribute('tabindex', '-1');
    node.focus({ preventScroll: true });
  }

  /* ---------- summary line ---------- */

  function setSummary(text, announce) {
    $('#result-summary').text(text);
    if (announce) ui.announce(text);
  }

  function summaryText() {
    if (!loaded) return filtersActive() ? 'No sources match these filters.' : 'No sources found.';
    if (matching !== null) {
      return 'Showing ' + fmt.number(loaded) + ' of ' + fmt.number(matching) + (matching === 1 ? ' source.' : ' sources.');
    }
    return 'Showing ' + fmt.number(loaded) + (loaded === 1 ? ' source.' : ' sources.') + (cursor ? ' More available.' : '');
  }

  /** Called when the rows and when the summary arrive, in either order. The line always says what is on the page: if
      the rows are first it is written without the total, and rewritten when the summary answers or fails. It is
      announced once per load, in its final wording. */
  function renderSummary() {
    if (!listSettled) return;
    var text = summaryText();
    var settled = !loaded || summarySettled;
    setSummary(text, settled && text !== announced);
    if (settled) announced = text;
  }

  /* ---------- rows ---------- */

  function fact(name, content) {
    return el('span', { attrs: { 'data-fact': name } }, [content]);
  }

  function sourceRow(s) {
    var id = String(s.id), name = String(s.name);
    // Unknown stays unknown: the app count is shown, and offers a direct Add link, only when the API sent a number.
    var apps = typeof s.publishedAppCount === 'number' ? s.publishedAppCount : null;
    var host = ui.hostOf(s.url);
    var box = el('input', { cls: 'form-check-input src-select', attrs: { type: 'checkbox', value: id } });
    var pick = el('label', { cls: 'src-pick' }, [box, el('span', { text: 'Select' }), ui.srOnly(' ' + name + ' for the builder')]);
    syncBox(box);
    return el('article', { cls: 'source-card src-row', attrs: { 'data-source-id': id } }, [
      el('div', { cls: 'src-head' }, [
        ui.appIcon(s.iconUrl, 40),
        el('div', { cls: 'src-head-text' }, [
          el('h2', { cls: 'source-card-title clamp-2 src-title' }, [
            el('a', { cls: 'stretched-link src-link', attrs: { href: '/source/' + encodeURIComponent(id) }, text: name })
          ]),
          host ? el('p', { cls: 'src-host', text: host }) : null
        ]),
        ui.icon('chevron-right', 'src-chevron')
      ]),
      s.description ? el('p', { cls: 'src-desc', text: s.description }) : null,
      el('div', { cls: 'src-badges' }, [ui.statusBadge(s.status), ui.trustBadge(s.trust)]),
      el('p', { cls: 'fact-line src-facts' }, [
        apps === null ? null : fact('apps', fmt.number(apps) + (apps === 1 ? ' app' : ' apps')),
        fact('fetched', ui.time(s.lastSuccessAt, 'Fetched', 'No successful fetch yet')),
        fact('changed', ui.time(s.lastChangedAt, 'Changed', 'No content change recorded'))
      ]),
      el('div', { cls: 'src-actions' }, [
        pick,
        ui.feeds.quick({
          filters: { sources: [s.id] },
          scope: 'published apps from ' + name,
          name: name,
          idPrefix: 'src-' + id,
          emptyNote: apps !== 0,
          direct: apps !== null && apps > 0 && s.status !== 'Offline'
        })
      ])
    ]);
  }

  /** Loading rows with the height of a real row. They are not .source-card, and the list stays aria-busy. */
  function showSkeleton(count) {
    $list.empty();
    ui.busy($list, true);
    for (var i = 0; i < count; i++) {
      $list.append(el('div', { cls: 'src-skeleton', attrs: { 'aria-hidden': 'true' } }, [
        el('div', { cls: 'src-sk-head' }, [el('div', { cls: 'skeleton src-sk-icon' }), el('div', { cls: 'skeleton src-sk-title' })]),
        el('div', { cls: 'skeleton src-sk-badges' }),
        el('div', { cls: 'skeleton src-sk-facts' }),
        el('div', { cls: 'skeleton src-sk-actions' })
      ]));
    }
    $list.append(ui.srOnly('Loading…'));
  }

  function showEmpty() {
    if (filtersActive()) {
      var clear = el('button', { cls: 'btn btn-outline-primary', attrs: { type: 'button' }, text: 'Clear filters' });
      clear.addEventListener('click', function () { clearFilters(true); });
      ui.emptyState($list, 'No sources match these filters', 'Try fewer filters or a different search.', clear);
      return;
    }
    ui.emptyState($list, 'No sources found', 'No source has been approved yet.',
      el('a', { cls: 'btn btn-outline-primary src-btn', attrs: { href: '/submit' }, text: 'Submit a source' }));
  }

  /* ---------- loading ---------- */

  function loadSummary(signal) {
    function settle(summary) {
      if (signal.aborted) return;
      matching = summary && typeof summary.matching === 'number' ? summary.matching : null;
      facets = summary && Array.isArray(summary.byCategory) ? summary.byCategory : null;
      renderChipCounts(summary && Array.isArray(summary.byStatus) ? summary.byStatus : null);
      renderCategories();
      summarySettled = true;
      renderSummary();
      correctRestoredScroll();
    }
    IH.api.get('/sources/summary', filterQuery(), signal).then(settle, function (err) {
      if (!IH.api.isAbort(err)) settle(null);
    });
  }

  /**
   * reset: a new filter set (or the first load): aborts what is in flight, starts at the first page and asks for the
   * summary again. Otherwise the next page, on the same signal, so a filter change also cancels it.
   * view ({ count, y }, first load after Back or Forward only): one larger page, then the old scroll position.
   */
  function load(reset, view) {
    var settleFocus = null, before = 0, limit = PAGE_SIZE;
    if (reset) {
      if (controller) controller.abort();
      controller = new AbortController();
      cursor = null;
      loaded = 0;
      matching = null;
      listSettled = false;
      summarySettled = false;
      announced = null;
      restored = null;
      if (view) limit = Math.max(PAGE_SIZE, Math.min(RESTORE_LIMIT, view.count));
      showSkeleton(6);
      $more.addClass('d-none');
      setSummary('Loading sources…', false);
      loadSummary(controller.signal);
    } else {
      settleFocus = ui.loadMoreFocus($more);
      before = $list.children('.source-card').length;
      $more.prop('disabled', true).attr('aria-busy', 'true');
    }
    var signal = controller.signal;
    var query = $.extend(filterQuery(), { sort: state.sort, limit: limit, cursor: cursor || '' });
    IH.api.get('/sources', query, signal).then(function (page) {
      if (signal.aborted) return;
      if (reset) $list.empty();
      page.items.forEach(function (s) { $list.append(sourceRow(s)); });
      loaded += page.items.length;
      cursor = page.nextCursor || null;
      listSettled = true;
      ui.busy($list, false);
      if (!loaded) showEmpty();
      ui.icons();
      $more.toggleClass('d-none', !cursor).prop('disabled', false).removeAttr('aria-busy');
      if (settleFocus) settleFocus(!!cursor, $list.children('.source-card')[before], '#result-summary');
      renderSummary();
      if (view) restoreScroll(view.y);
    }, function (err) {
      if (IH.api.isAbort(err) || signal.aborted) return;
      $more.prop('disabled', false).removeAttr('aria-busy');
      if (settleFocus) settleFocus(true);
      if (reset) {
        // The first page failed: nothing to show. A later page keeps the rows that are loaded.
        ui.errorState($list, err, function () { load(true, null); });
        setSummary('Sources could not be loaded.', true);
      } else {
        ui.toast(ui.errorMessage(err), 'error');
      }
    });
  }

  /* ---------- restore after Back / Forward ---------- */

  function rememberView() {
    writeStore(VIEW_KEY, JSON.stringify({
      search: window.location.search,
      count: $list.children('.source-card').length,
      y: Math.max(0, Math.round(window.scrollY || 0))
    }));
  }

  function listTop() {
    return Math.round($list[0].getBoundingClientRect().top + window.scrollY);
  }

  /** Scrolls to the stored position once the rows are in the DOM. The position was measured with the summary on the
      page; if the summary is still on its way, the chip row can grow a line when it lands and move the rows. */
  function restoreScroll(y) {
    window.scrollTo(0, y);
    var at = Math.round(window.scrollY);
    restored = summarySettled ? null : { y: y, at: at, inList: at - listTop() };
  }

  /** The summary landed after a restored scroll: go to the stored position again in the final layout, unless the
      reader scrolled meanwhile. Untouched means still at the same place, or moved along with the rows by the
      browser (scroll anchoring). */
  function correctRestoredScroll() {
    var was = restored;
    restored = null;
    if (!was) return;
    var now = Math.round(window.scrollY);
    if (Math.abs(now - was.at) <= 1 || Math.abs(now - listTop() - was.inList) <= 1) window.scrollTo(0, was.y);
  }

  /** { count, y } when this load is a Back/Forward navigation to the address the view was stored for; else null. */
  function storedView() {
    var type = '', view = null;
    try {
      var entry = window.performance.getEntriesByType('navigation')[0];
      type = entry ? entry.type : '';
    } catch (e) { type = ''; }
    if (type !== 'back_forward') return null;
    try { view = JSON.parse(readStore(VIEW_KEY) || 'null'); } catch (e) { view = null; }
    if (!view || typeof view !== 'object' || view.search !== window.location.search) return null;
    var count = Math.floor(Number(view.count)), y = Math.round(Number(view.y));
    if (!isFinite(count) || count < 1) return null;
    return { count: count, y: isFinite(y) && y > 0 ? y : 0 };
  }

  /** First load and history navigation: the address is the state. Values the API would reject are dropped by
      ui.sourcesState.read, and the address is rewritten when it differs from the normalized state. */
  function fromUrl(firstLoad) {
    window.clearTimeout(debounce);
    debounce = null;
    typing = false;
    var read = ui.sourcesState.read(ui.params()) || {};
    ['q', 'status', 'trust', 'category', 'sort'].forEach(function (key) { state[key] = read[key] ? String(read[key]) : ''; });
    if (STATUSES.indexOf(state.status) < 0) state.status = '';
    writeControls();
    syncUrl(false);
    load(true, firstLoad ? storedView() : null);
  }

  /* ---------- selection for the builder ---------- */

  function parseSelection(text) {
    var ids = [];
    String(text || '').split(',').forEach(function (part) {
      if (!/^[1-9]\d{0,15}$/.test(part)) return;
      var id = Number(part);
      if (Number.isSafeInteger(id) && ids.indexOf(id) < 0 && ids.length < MAX_SELECTED) ids.push(id);
    });
    return ids;
  }

  function selectionText(n) {
    return fmt.number(n) + (n === 1 ? ' source selected' : ' sources selected');
  }

  /** Checked from the selection; at the limit every other box is disabled and points to the "Up to 50 sources" hint. */
  function syncBox(box) {
    var on = selection.indexOf(Number(box.value)) >= 0;
    var off = !on && selection.length >= MAX_SELECTED;
    box.checked = on;
    box.disabled = off;
    if (off) box.setAttribute('aria-describedby', 'selection-limit');
    else box.removeAttribute('aria-describedby');
    if (box.parentNode) box.parentNode.classList.toggle('src-pick-off', off);
  }

  function renderSelection() {
    var n = selection.length;
    document.getElementById('selection-bar').hidden = n === 0;
    document.body.classList.toggle('has-sticky-actions', n > 0);
    document.getElementById('selection-count').textContent = n ? selectionText(n) : '';
    document.getElementById('selection-limit').hidden = n < MAX_SELECTED;
    // A path on this site, built by ui.feeds from numeric ids and an installer key.
    var href = ui.feeds.builderHref({ sources: selection }, ui.installers.preferred());
    document.getElementById('selection-build').setAttribute('href', ui.safeUrl(href) ? href : '/builder');
    $list.find('input.src-select').each(function () { syncBox(this); });
  }

  /** selectionStored says whether the store holds what is in memory. It is false after a failed write: then the
      selection lives in this page only, and must not be replaced by what the store has. */
  function storeSelection() {
    selectionStored = selection.length ? writeStore(SELECTION_KEY, selection.join(',')) : clearStore(SELECTION_KEY);
  }

  function onPick(box) {
    var id = Number(box.value), at = selection.indexOf(id), had = selection.length;
    if (box.checked && at < 0 && selection.length < MAX_SELECTED) selection.push(id);
    else if (!box.checked && at >= 0) selection.splice(at, 1);
    lastBox = box;
    storeSelection();
    renderSelection();
    // The bar has just appeared or changed height, possibly on top of the box that was used: it is moved clear.
    clearOfBar(box);
    var n = selection.length;
    // The bar follows the list in the page. When it first appears, the announcement says where its link is.
    ui.announce(n ? selectionText(n) + '.' + (n >= MAX_SELECTED ? ' Up to ' + MAX_SELECTED + ' sources.' : '')
      + (had === 0 ? ' Open in builder follows the list.' : '') : 'No sources selected.');
  }

  function clearSelection() {
    selection = [];
    storeSelection();
    renderSelection();
    ui.announce('Selection cleared.');
    // The bar and its button are hidden now: focus returns to the box used last, or to the result line.
    if (lastBox && document.contains(lastBox)) lastBox.focus({ preventScroll: true });
    else focusQuietly(document.getElementById('result-summary'));
  }

  /** Back from the back-forward cache: rows, scroll position and controls are as they were left, so nothing is
      requested. What lives in session storage may be stale, though: another Sources page opened in between in this
      tab can have changed or cleared the selection, and has written its own address as the "back to sources" link.
      The selection is read again (unless this page could not store its own), the return address is written again for
      this page's filters, and the bar, the boxes and the builder link (the installer may have been chosen on the
      other page) are redrawn. */
  function onPageShow(e) {
    if (!e.persisted) return;
    if (selectionStored) selection = parseSelection(readStore(SELECTION_KEY));
    ui.sourcesState.remember();
    renderSelection();
  }

  /** The selection bar floats over the list: a control that takes focus underneath it is scrolled clear of it. */
  function keepFocusClear(e) {
    var target = e.target;
    if (target && target.nodeType === 1 && target.matches('a, button, input, select, summary')) clearOfBar(target);
  }

  /** Scrolls the page until target is above the selection bar, when the bar shows and lies over it. The bar sits at
      the bottom edge of the window (fixed above the bottom navigation on a phone, stuck there on a wide screen while
      the end of the list is further down), so the page only ever moves up. A "Select" box counts with its label,
      which is its hit area and carries its text. */
  function clearOfBar(target) {
    var bar = document.getElementById('selection-bar');
    if (bar.hidden || !target || target.nodeType !== 1 || bar.contains(target)) return;
    var area = target.matches('input.src-select') && target.parentNode && target.parentNode.nodeType === 1 ? target.parentNode : target;
    var b = bar.getBoundingClientRect(), r = area.getBoundingClientRect();
    if (r.bottom > b.top && r.top < b.bottom) window.scrollBy(0, Math.ceil(r.bottom - b.top) + 8);
  }

  /** The bar grows when its text wraps or the "Up to 50 sources" line appears: the focused control stays clear of it. */
  function watchBar() {
    if (typeof window.ResizeObserver !== 'function') return;
    new window.ResizeObserver(function () { keepFocusClear({ target: document.activeElement }); })
      .observe(document.getElementById('selection-bar'));
  }

  $(function () {
    form = document.getElementById('source-filters');
    $list = $('#source-list');
    $more = $('#load-more');
    selection = parseSelection(readStore(SELECTION_KEY));
    document.getElementById('label-legend-slot').appendChild(ui.labelLegend('label-legend'));

    $(form).on('submit', function (e) { e.preventDefault(); endSearch(); });
    $(form.elements.q).on('input', onSearchInput).on('change blur', endSearch);
    $(form).on('change', 'select', function () { setFilter(this.name, this.value); });
    $('#status-chips').on('click', 'button.chip', function () { setFilter('status', this.getAttribute('data-status') || ''); });
    $('#clear-filters').on('click', function () { clearFilters(false); });
    $more.on('click', function () { load(false, null); });
    $list.on('change', 'input.src-select', function () { onPick(this); });
    $list.on('click', '.source-card-title a', rememberView);
    $('#selection-clear').on('click', clearSelection);
    document.addEventListener('ih:installer', renderSelection);
    document.addEventListener('focusin', keepFocusClear);
    watchBar();
    window.addEventListener('popstate', function () { fromUrl(false); });
    window.addEventListener('pagehide', rememberView);
    window.addEventListener('pageshow', onPageShow);

    renderSelection();
    fromUrl(true);
    ui.icons();
  });
})(window, document, window.jQuery);
