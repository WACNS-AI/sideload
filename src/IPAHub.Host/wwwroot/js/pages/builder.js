/* Repository builder (/builder): composes a feed URL for one installer from the filters the server accepts
   (categories, sources, limit, updatedWithin, minScore, verified) and the order of its apps (sort) with the shared feed
   helpers (ui.feeds), keeps the
   choices in this page's address (replaced, never pushed), says how many entries the feed holds, previews it in the
   page, and lists the ready-made repositories of the current publication (/api/v1/repositories).
   The URL field, the Add links and "Open full JSON" are updated synchronously; only the entry count waits.
   The count is asked for sparingly: every request for a feed (this page's count and preview, "Open full JSON" and the
   installer's own download) draws from one budget of 30 requests a minute per network. */
(function (window, document, $) {
  'use strict';
  var IH = window.IPAHub, ui = IH.ui, fmt = IH.fmt, el = ui.el;
  // Limits of the server's parser (CustomRepoQuery.MaxLimit and MaxSources). A URL beyond them is rejected with 400,
  // so the builder never offers one: an invalid state empties the URL and disables Copy, Add and Preview.
  var MAX_LIMIT = 1000;
  var MAX_SOURCES = 50;
  var SOURCE_PAGES = 5; // up to 1000 sources at 200 per page
  // The entry count is one HEAD request for the feed. It is sent after a quiet time (longer for the source and category
  // boxes, which are ticked in runs), never sooner than COUNT_GAP_MS after the previous one (at most 10 a minute, a
  // third of the budget), and not at all for a feed whose count was read in the last COUNT_CACHE_MS (the server keeps a
  // feed that long: Cache-Control max-age=300).
  var COUNT_DELAY_MS = 600;
  var COUNT_LIST_DELAY_MS = 2000;
  var COUNT_GAP_MS = 6000;
  var COUNT_CACHE_MS = 300000;
  // After a 429 nothing is sent for the seconds its Retry-After names, kept between these bounds; 60 (the length of
  // the server's window) when it names none.
  var RETRY_MIN_S = 5, RETRY_MAX_S = 120, RETRY_DEFAULT_S = 60;
  var MAX_SOURCE_CHIPS = 6;
  var SCOPE = 'your filtered selection';
  var NO_CATALOG = 'No catalog has been published yet.';
  var NOT_CHECKED = 'Could not check this feed right now.';
  var RATE_STOPPED = 'Too many requests just now, so this feed was not checked. Wait a minute, then change a filter or use Preview.';
  var REPO_GROUPS = ['By installer', 'Other editions', 'Data files'];

  var form;
  var lastValid = true;
  var categoryList = null;  // /categories items once loaded
  var sourceList = null;    // /sources items once loaded
  var sourcesById = Object.create(null);
  var catState = 'loading', srcState = 'loading'; // 'loading' | 'ready' | 'failed'
  var repoState = 'loading';                      // 'loading' | 'some' | 'none' | 'failed'
  // Selection named by the page URL that still waits for its list: applied when the list arrives.
  var pending = { categories: null, sources: null };
  var note = { ignored: [], sources: 0, categories: 0 };
  var installerInUrl = false; // the page URL names an installer, or the user has changed something since
  var current = null;         // what update() last showed: { ok, url, installer, label, filters }
  var lastFeed = null;        // installer and feed URL of the last update()
  var chipKey = null;
  var countTimer = 0, countCtrl = null;
  var countUrl = '';          // the feed the request in flight asks about
  var countSentAt = 0;        // when the last count request was sent (0: none yet)
  var countBlockedUntil = 0;  // after a 429: nothing is sent before this time
  var countRetried = '';      // the feed whose one automatic re-check after a 429 has been used
  var countCache = Object.create(null); // feed URL -> { entries, at }
  var previewCtrl = null;

  /* ---------- reading the form ---------- */

  /** The checked values of a list. A selection named by the page URL counts before its list has loaded, and when it
      never does: the feed offered for a link is the feed that link describes, not a wider one. */
  function selectedValues(name) {
    if (Array.isArray(pending[name])) return pending[name].slice();
    return $(form).find('input[name="' + name + '"]:checked').map(function () { return this.value; }).get();
  }

  /** Removes values from a list's selection, wherever it currently lives (its checkboxes, or the waiting URL selection). */
  function deselect(name, value) {
    if (Array.isArray(pending[name])) {
      pending[name] = pending[name].filter(function (v) { return value !== undefined && v !== value; });
      return;
    }
    $(form).find('input[name="' + name + '"]').filter(function () { return value === undefined || this.value === value; }).prop('checked', false);
  }

  function limitValue() {
    var input = form.elements.limit;
    // A number input holding text the browser cannot parse ("1e", "--") reports value '' with validity.badInput.
    if (input.validity && input.validity.badInput) return { ok: false, value: '' };
    var raw = input.value.trim();
    if (!raw) return { ok: true, value: '' };
    var n = Number(raw);
    var ok = /^\d+$/.test(raw) && n >= 1 && n <= MAX_LIMIT;
    return { ok: ok, value: ok ? String(n) : '' };
  }

  function numberOrNull(value) {
    return value === '' || value === null || value === undefined ? null : Number(value);
  }

  /** The form as the filters object of ui.feeds (contract: categories, sources, limit, updatedWithin, minScore, verified, sort). */
  function filtersOf(limit, sources) {
    return {
      categories: selectedValues('categories'),
      sources: sources,
      limit: numberOrNull(limit.value),
      updatedWithin: numberOrNull(form.elements.updatedWithin.value),
      minScore: numberOrNull(form.elements.minScore.value),
      verified: form.elements.verified.checked,
      sort: form.elements.sort.value
    };
  }

  /** Unfiltered: {origin}/custom/{installer}.json. Filtered: the path form. Built by the shared helper only. */
  function buildUrl(limit, sources) {
    return ui.feeds.url(form.elements.installer.value, filtersOf(limit, sources));
  }

  function hasOption(select, value) {
    return $(select).find('option').filter(function () { return this.value === String(value); }).length > 0;
  }

  function categoryName(slug) {
    var match = (categoryList || []).filter(function (c) { return c.slug === slug; })[0];
    return match ? match.name : fmt.category(slug);
  }

  function plural(n, one, many) {
    return fmt.number(n) + ' ' + (n === 1 ? one : many);
  }

  /* ---------- output: summary, chips, add links, fallback line ---------- */

  /** "SideStore feed with apps from 3 sources in Games, Emulators, updated in the last 30 days, most recently updated first." */
  function summaryText(label, f) {
    var text = label + ' feed with ' + (f.verified ? 'publisher-verified apps' : 'apps');
    text += f.sources.length ? ' from ' + plural(f.sources.length, 'source', 'sources') : ' from all public sources';
    var names = (categoryList || []).filter(function (c) { return f.categories.indexOf(c.slug) >= 0; }).map(function (c) { return c.name; });
    if (!names.length) names = f.categories.map(categoryName);
    text += names.length ? ' in ' + names.join(', ') : ' in all categories';
    if (f.updatedWithin) text += ', updated in the last ' + plural(f.updatedWithin, 'day', 'days');
    if (f.minScore !== null && f.minScore !== undefined) text += ', source quality ' + f.minScore + ' or higher';
    if (f.limit) text += ', at most ' + plural(f.limit, 'app', 'apps');
    text += f.sort === 'name' ? ', sorted by name' : f.sort === 'score' ? ', best source quality first' : ', most recently updated first';
    return text + '.';
  }

  /** A removable selection: the visible name is hidden from assistive technology, which gets the full action instead. */
  function chip(kind, value, name) {
    return el('button', { cls: 'chip bld-chip', attrs: { type: 'button', 'data-kind': kind, 'data-value': value } }, [
      el('span', { attrs: { 'aria-hidden': 'true' }, text: name }),
      ui.icon('x', 'icon-inline'),
      ui.srOnly('Remove ' + name + ' from the selection')
    ]);
  }

  function renderSummary(ok, label, filters, sources) {
    var text = ok ? summaryText(label, ui.feeds.normalize(filters)) : 'Fix the highlighted options to see what this feed contains.';
    var sentence = document.getElementById('selection-text');
    if (sentence.textContent !== text) sentence.textContent = text; // a status region: written only when it changes

    var categories = filters.categories;
    var key = sources.join(',') + '|' + categories.join(',') + '|' + (categoryList ? 1 : 0) + (sourceList ? 1 : 0);
    if (key === chipKey) return;
    chipKey = key;
    var $chips = $('#selection-chips').empty();
    sources.slice(0, MAX_SOURCE_CHIPS).forEach(function (id) {
      var source = sourcesById[id];
      $chips.append(chip('sources', id, source ? source.name : 'Source ' + id));
    });
    if (sources.length > MAX_SOURCE_CHIPS) {
      $chips.append(el('span', { cls: 'bld-more', text: 'and ' + fmt.number(sources.length - MAX_SOURCE_CHIPS) + ' more' }));
    }
    categories.forEach(function (slug) { $chips.append(chip('categories', slug, categoryName(slug))); });
    ui.icons();
  }

  /** One Add link in the output panel and one in the sticky bar (a node cannot sit in two places). Returns whether a link exists. */
  function renderAdd(installer, url) {
    var $panel = $('#custom-add').empty();
    var $bar = $('#bar-add').empty();
    if (!url) return false;
    var link = ui.feeds.addLink(installer, url, { cls: 'btn btn-primary bld-btn', scope: SCOPE });
    if (!link) return false;
    $panel.append(link);
    $bar.append(ui.feeds.addLink(installer, url, { cls: 'btn btn-primary btn-sm bld-btn', scope: SCOPE }));
    return true;
  }

  /** The line under the actions. linkExpected is false only when a valid URL got no Add link from an installer that has one
      (Feather and KSign need an https address). */
  function renderFallback(installer, label, linkExpected) {
    var node = document.getElementById('custom-fallback');
    var entry = ui.installers.get(installer);
    var kind = !entry || !entry.scheme ? 'none' : linkExpected ? 'link' : 'copy';
    var key = installer + ':' + kind;
    if (node.getAttribute('data-shown') === key) return;
    node.setAttribute('data-shown', key);
    var text = kind === 'link' ? 'Nothing opened? Copy the URL and add it in ' + label + '.'
      : kind === 'none' ? label + ' has no add link. Copy the URL and add it in ' + label + '.'
        : 'Copy the URL and add it in ' + label + '.';
    $(node).empty().append(
      document.createTextNode(text + ' '),
      el('a', { attrs: { href: '/install#install-' + encodeURIComponent(installer) }, text: 'How to add a feed in ' + label })
    );
  }

  /* ---------- category labels ---------- */

  /**
   * No source selected: "Games (412)" from /categories. Sources selected: "Games · in 2 of 3 selected sources" from the
   * selected sources' own category lists, or "none in selection". App counts are never added across sources (one app
   * can be listed by several). A selected source whose categories are not known keeps the plain labels.
   */
  function renderCategoryLabels(sources) {
    if (!categoryList) return;
    var selected = sources.map(function (id) { return sourcesById[id]; }).filter(Boolean);
    var known = selected.length > 0 && selected.length === sources.length
      && selected.every(function (s) { return Array.isArray(s.categories); });
    $('#category-options .bld-option').each(function () {
      var slug = this.getAttribute('data-slug');
      var category = categoryList.filter(function (c) { return c.slug === slug; })[0];
      if (!category) return;
      var text, none = false;
      if (known) {
        var n = selected.filter(function (s) {
          return s.categories.some(function (c) { return c.slug === slug && !(c.appCount <= 0); });
        }).length;
        none = n === 0;
        text = none ? ' · none in selection'
          : ' · in ' + fmt.number(n) + ' of ' + plural(selected.length, 'selected source', 'selected sources');
      } else {
        text = ' (' + fmt.number(category.appCount) + ')';
      }
      this.classList.toggle('bld-option-muted', none);
      var noteNode = this.querySelector('.bld-cat-note');
      if (noteNode.textContent !== text) noteNode.textContent = text;
    });
  }

  /* ---------- entry count ---------- */

  function setCount(text) {
    var node = document.getElementById('custom-count');
    if (node.textContent !== text) node.textContent = text; // a status region: written only when it changes
  }

  function countMessage(info, filters) {
    var n = info ? info.entries : null;
    // A missing X-Entries header is "not known", never "empty".
    if (typeof n !== 'number' || !isFinite(n)) return NOT_CHECKED;
    if (n === 0) return 'This feed is currently empty. Some installers reject an empty feed.' + ui.feeds.emptyNote(filters);
    var text = 'This feed contains ' + fmt.number(n) + (n === 1 ? ' app entry.' : ' app entries.');
    var limit = ui.feeds.normalize(filters).limit || MAX_LIMIT;
    if (n === limit) text += ' Showing the ' + fmt.number(n) + ' most recently updated; narrow the filters to see everything.';
    return text;
  }

  /** The count read for this feed in the last COUNT_CACHE_MS, as { entries }, or null. */
  function cachedCount(url, now) {
    var hit = countCache[url];
    if (!hit) return null;
    if (now - hit.at > COUNT_CACHE_MS) { delete countCache[url]; return null; }
    return { entries: hit.entries };
  }

  /** Remembers a count that was really read. An unknown count (no X-Entries) and a failed request are never remembered. */
  function rememberCount(url, info) {
    var n = info ? info.entries : null;
    if (typeof n !== 'number' || !isFinite(n)) return;
    countCache[url] = { entries: n, at: Date.now() };
  }

  /** Whole seconds to stay silent after a 429. The server may name 0 (its window is about to end) or nothing. */
  function retrySeconds(err) {
    var s = err && typeof err.retryAfter === 'number' && isFinite(err.retryAfter) ? Math.ceil(err.retryAfter) : RETRY_DEFAULT_S;
    return Math.min(RETRY_MAX_S, Math.max(RETRY_MIN_S, s));
  }

  /** A 429 for a feed (count or preview): no count request is sent before the time it names. Returns the seconds. */
  function blockCount(err) {
    var seconds = retrySeconds(err);
    countBlockedUntil = Math.max(countBlockedUntil, Date.now() + seconds * 1000);
    return seconds;
  }

  function waitMessage(ms) {
    return 'Too many requests just now. This feed will be checked again in about ' + plural(Math.max(1, Math.ceil(ms / 1000)), 'second', 'seconds')
      + '; adding it to your installer may fail until then.';
  }

  /** Milliseconds until the next count request may be sent: the quiet time after the change, the gap since the
      previous request, or the wait a 429 asked for, whichever is longest. */
  function countDelay(now, quiet) {
    return Math.max(quiet, countSentAt ? countSentAt + COUNT_GAP_MS - now : 0, countBlockedUntil - now);
  }

  /** Aborts the count request in flight, if any. */
  function stopCount() {
    var ctrl = countCtrl;
    countCtrl = null;
    countUrl = '';
    if (ctrl) ctrl.abort();
  }

  /** The one HEAD request for the feed of state. Runs from the timer of refreshCount or of a 429 re-check only. */
  function requestCount(state) {
    var ctrl = new AbortController();
    countCtrl = ctrl;
    countUrl = state.url;
    countSentAt = Date.now(); // an aborted request was still received by the server, so it counts as sent
    ui.feeds.info(state.url, ctrl.signal).then(function (info) {
      rememberCount(state.url, info);
      if (countCtrl !== ctrl) return;
      countCtrl = null;
      countUrl = '';
      countRetried = '';
      setCount(countMessage(info, state.filters));
    }, function (err) {
      if (IH.api.isAbort(err) || countCtrl !== ctrl) return;
      countCtrl = null;
      countUrl = '';
      if (err && err.status === 429) { countLimited(state, err); return; }
      setCount(err && err.status === 503 && err.title === 'No publication yet' ? NO_CATALOG : NOT_CHECKED);
    });
  }

  /**
   * The count request was refused with 429. Requests stop for the time the answer names, the text says so, and the
   * feed is checked once more when that time is over. If that check is refused as well, nothing more is sent until
   * the feed changes. A change made in the meantime sends nothing either: refreshCount only moves the timer.
   */
  function countLimited(state, err) {
    var seconds = blockCount(err);
    if (countRetried === state.url) {
      setCount(RATE_STOPPED);
      return;
    }
    countRetried = state.url;
    setCount(waitMessage(seconds * 1000));
    countTimer = window.setTimeout(function () { requestCount(state); }, countDelay(Date.now(), 0));
  }

  /**
   * Says what the feed contains. A request is made only for a filtered feed while a publication exists, only when the
   * count is not remembered, and no sooner than countDelay allows; a request for another feed is aborted. quiet is the
   * quiet time after the change (COUNT_DELAY_MS when not given). Called again when a list settles.
   */
  function refreshCount(quiet) {
    window.clearTimeout(countTimer);
    var state = current;
    if (!state || !state.ok || !state.url) { stopCount(); setCount(''); return; }
    if (repoState === 'none') { stopCount(); setCount(NO_CATALOG); return; }
    if (!ui.feeds.isFiltered(state.filters)) {
      stopCount();
      setCount('No filters set. The ready-made ' + state.label + ' repository below is complete and cached.');
      return;
    }
    var now = Date.now();
    var known = cachedCount(state.url, now);
    if (known) { stopCount(); setCount(countMessage(known, state.filters)); return; } // returning to a feed sends nothing
    if (countCtrl && countUrl === state.url) return; // this feed is being asked about already
    stopCount();
    setCount(countBlockedUntil > now ? waitMessage(countBlockedUntil - now) : 'Checking this feed…');
    // The selection from the page URL may still change the feed, and /repositories says whether a catalog exists.
    if (repoState === 'loading' || catState === 'loading' || srcState === 'loading') return;
    countTimer = window.setTimeout(function () { requestCount(state); }, countDelay(now, quiet || COUNT_DELAY_MS));
  }

  /* ---------- preview ---------- */

  function previewNodes() {
    return {
      section: document.getElementById('custom-preview'),
      heading: document.getElementById('custom-preview-title'),
      body: document.getElementById('custom-preview-body'),
      pre: document.getElementById('custom-preview-json'),
      truncated: document.getElementById('custom-preview-truncated')
    };
  }

  /** A preview belongs to one feed URL: any change of the URL removes it. */
  function hidePreview() {
    if (previewCtrl) { previewCtrl.abort(); previewCtrl = null; }
    var nodes = previewNodes();
    if (nodes.section.classList.contains('d-none')) return;
    var hadFocus = nodes.section.contains(document.activeElement);
    nodes.section.classList.add('d-none');
    $(nodes.body).empty();
    nodes.pre.textContent = '';
    if (hadFocus) document.getElementById('selection-text').focus();
  }

  function previewError(nodes, err, url) {
    var status = err && typeof err.status === 'number' ? err.status : 0;
    var title, lines = [], retry = true;
    if (status === 400) {
      title = 'The server did not accept these filters';
      var errors = err.errors && typeof err.errors === 'object' ? err.errors : {};
      Object.keys(errors).forEach(function (name) {
        var messages = Array.isArray(errors[name]) ? errors[name] : [errors[name]];
        lines.push(name + ': ' + messages.join(' '));
      });
      if (!lines.length) lines.push(err.detail || 'The server gave no details.');
      retry = false;
    } else if (status === 429) {
      title = 'Too many requests';
      lines.push(err.retryAfter ? 'Try again in ' + plural(err.retryAfter, 'second', 'seconds') + '.' : 'Try again shortly.');
    } else if (status === 503 && err.title === 'No publication yet') {
      title = 'No catalog has been published yet';
      lines.push('A preview is available after the first publication.');
    } else if (status === 503) {
      title = 'Temporarily unavailable';
      lines.push(err.detail || 'The published catalog could not be read just now. Try again shortly.');
    } else if (status === 0) {
      title = (err && err.title) || 'Network error';
      lines.push((err && err.detail) || 'Could not reach the server. Check your connection and try again.');
    } else {
      title = (err && err.title) || 'Could not load the preview';
      lines.push(ui.errorMessage(err));
      retry = ui.isRetryable(err);
    }
    var box = el('div', { cls: 'state-box state-error', attrs: { role: 'alert' } }, [
      ui.icon('triangle-alert', 'state-icon'),
      el('p', { cls: 'state-title', text: title }),
      el('ul', { cls: 'bld-error-list' }, lines.map(function (line) { return el('li', { text: line }); }))
    ]);
    if (retry) {
      var again = el('button', { cls: 'btn btn-outline-primary btn-sm bld-btn', attrs: { type: 'button' } }, [ui.icon('rotate-cw', 'icon-inline'), ' Retry']);
      again.addEventListener('click', function () {
        nodes.heading.focus(); // the button is about to be replaced by the loading state
        loadPreview(url);
      });
      box.appendChild(again);
    }
    $(nodes.body).empty().append(box);
    ui.busy(nodes.body, false);
    ui.icons();
  }

  function loadPreview(url) {
    var nodes = previewNodes();
    if (previewCtrl) previewCtrl.abort();
    var ctrl = new AbortController();
    previewCtrl = ctrl;
    nodes.pre.classList.add('d-none');
    nodes.pre.textContent = '';
    nodes.truncated.classList.add('d-none');
    ui.skeletonLines(nodes.body, 4); // sets aria-busy
    ui.feeds.preview(url, ctrl.signal).then(function (preview) {
      rememberCount(url, preview); // the preview read the same feed: its count needs no request of its own
      if (previewCtrl !== ctrl) return;
      var facts = [];
      if (typeof preview.entries === 'number' && isFinite(preview.entries)) facts.push(plural(preview.entries, 'app entry', 'app entries'));
      if (typeof preview.bytes === 'number' && isFinite(preview.bytes)) facts.push(fmt.bytes(preview.bytes));
      var names = Array.isArray(preview.names) ? preview.names : [];
      $(nodes.body).empty().append(
        facts.length ? el('p', { cls: 'bld-preview-facts', text: facts.join(' · ') }) : null,
        names.length ? el('p', { cls: 'fw-semibold mb-1', text: 'First apps:' }) : null,
        names.length ? el('ul', { cls: 'bld-names' }, names.map(function (name) { return el('li', { text: name }); })) : null
      );
      ui.busy(nodes.body, false);
      var pre = nodes.pre;
      pre.textContent = preview.excerpt;
      pre.classList.remove('d-none');
      nodes.truncated.classList.toggle('d-none', !preview.truncated);
      ui.announce('Preview loaded.' + (facts.length ? ' ' + facts.join(', ') + '.' : ''));
    }, function (err) {
      if (IH.api.isAbort(err) || previewCtrl !== ctrl) return;
      if (err && err.status === 429) blockCount(err); // the budget is shared: the count waits as well
      previewError(nodes, err, url); // Copy and Add stay as they are: a failed preview disables nothing
    });
  }

  /** Shows the preview region, scrolls to it, moves focus to its heading and loads the current feed. */
  function openPreview() {
    var state = current;
    if (!state || !state.ok || !state.url) return;
    var nodes = previewNodes();
    nodes.section.classList.remove('d-none');
    if (typeof nodes.section.scrollIntoView === 'function') nodes.section.scrollIntoView({ block: 'start' });
    nodes.heading.focus({ preventScroll: true });
    loadPreview(state.url);
  }

  /* ---------- validation and output ---------- */

  /** Validates the form, shows field errors and the output, and returns { ok, url, limitOk, sourcesOk, filters }. url is '' when invalid.
      quiet is the quiet time before the entry count of a changed feed is requested (COUNT_DELAY_MS when not given). */
  function update(quiet) {
    var limit = limitValue();
    var sources = selectedValues('sources');
    var sourcesOk = sources.length <= MAX_SOURCES;
    var ok = limit.ok && sourcesOk;
    var installer = form.elements.installer.value;
    var label = ui.installers.label(installer) || installer;
    var filters = filtersOf(limit, sources);

    form.elements.limit.classList.toggle('is-invalid', !limit.ok);
    form.elements.limit.setAttribute('aria-invalid', limit.ok ? 'false' : 'true');
    document.getElementById('source-options').classList.toggle('is-invalid', !sourcesOk);
    document.getElementById('b-sources-error').classList.toggle('d-block', !sourcesOk);
    // At the cap, unchecked boxes are disabled so the selection cannot grow past what the server accepts.
    var atCap = sources.length >= MAX_SOURCES;
    $(form).find('input[name="sources"]').each(function () { this.disabled = atCap && !this.checked; });
    $('#source-count').text(sources.length ? sources.length + ' of ' + MAX_SOURCES + ' selected' : 'All public sources');

    var url = ok ? buildUrl(limit, sources) : '';
    var field = document.getElementById('custom-url');
    field.value = url;
    field.setAttribute('placeholder', ok ? '' : 'Fix the highlighted options to get a URL');
    field.setAttribute('aria-invalid', ok ? 'false' : 'true');
    field.setAttribute('aria-describedby', 'custom-url-error');
    $('#custom-url-slot button').prop('disabled', !ok);
    $('#custom-preview-btn, #bar-copy, #bar-preview').prop('disabled', !ok);
    document.getElementById('custom-url-error').classList.toggle('d-block', !ok);
    var open = document.getElementById('custom-open');
    if (ok) {
      open.setAttribute('href', url);
      open.removeAttribute('aria-disabled');
      open.classList.remove('disabled');
    } else {
      open.removeAttribute('href');
      open.setAttribute('aria-disabled', 'true');
      open.classList.add('disabled');
    }

    renderSummary(ok, label, filters, sources);
    renderCategoryLabels(sources);

    if (lastValid && !ok) {
      ui.announce(!sourcesOk ? 'Too many sources selected. Select at most ' + MAX_SOURCES + '.'
        : 'Maximum apps must be a whole number from 1 to ' + MAX_LIMIT + '.');
    }
    lastValid = ok;

    current = { ok: ok, url: url, installer: installer, label: label, filters: filters };
    // Everything that depends on the feed itself runs only when it changed, not on every keystroke in the form.
    var feed = installer + ' ' + url;
    if (feed !== lastFeed) {
      lastFeed = feed;
      var hasLink = renderAdd(installer, url);
      renderFallback(installer, label, hasLink || !url);
      hidePreview();
      refreshCount(quiet);
    }
    return { ok: ok, url: url, limitOk: limit.ok, sourcesOk: sourcesOk, filters: filters };
  }

  /* ---------- page URL state ---------- */

  /** Writes the selection to the page URL. Always replaces the history entry: the builder adds none of its own.
      state.filters includes a URL selection whose list is still loading, so writing never drops it. */
  function syncUrl(state) {
    if (!state.ok) return; // the URL keeps the last valid state
    var values = ui.feeds.toParams(form.elements.installer.value, state.filters);
    if (!installerInUrl) delete values.installer; // a default or remembered installer is not written into a link
    ui.setParams(values, false);
  }

  /** A change made by the user: show it and keep it in the page URL. list is true for a ticked source or category box
      and a removed chip: several usually follow, so the entry count waits longer for the last one. */
  function changed(list) {
    installerInUrl = true;
    var state = update(list ? COUNT_LIST_DELAY_MS : COUNT_DELAY_MS);
    syncUrl(state);
    return state;
  }

  function ignore(name) {
    if (name && note.ignored.indexOf(name) < 0) note.ignored.push(name);
  }

  function noteText() {
    var parts = [];
    if (note.sources === 1) parts.push('1 source in this link is no longer listed and was removed.');
    else if (note.sources > 1) parts.push(fmt.number(note.sources) + ' sources in this link are no longer listed and were removed.');
    if (note.categories === 1) parts.push('1 category in this link is not offered here and was removed.');
    else if (note.categories > 1) parts.push(fmt.number(note.categories) + ' categories in this link are not offered here and were removed.');
    if (note.ignored.length) parts.push('Ignored: ' + note.ignored.join(', ') + '.');
    return parts.join(' ');
  }

  function renderNote() {
    var host = document.getElementById('builder-note');
    var text = noteText();
    if (host.textContent === text) return;
    $(host).empty();
    if (text) host.appendChild(el('p', { cls: 'alert alert-info small bld-note-text', text: text }));
  }

  function daysLabel(days) {
    return 'Last ' + plural(days, 'day', 'days');
  }

  function scoreLabel(score) {
    return score >= 100 ? '100' : score + '+';
  }

  /** Removes the options setSelect added for values of a link. */
  function dropLinkOptions(select) {
    $(select).find('option[data-from-link]').remove();
  }

  /**
   * Selects the value the page URL carries. Every value here was accepted by ui.feeds.fromParams, so it is one the
   * server accepts (updatedWithin 1-365, minScore 0-100). When the list does not offer it (updatedWithin=14,
   * minScore=75) it gets an option of its own, in numeric order, and is kept: the feed offered for a link is the feed
   * that link describes. Values fromParams rejects are named in its dropped list and never reach this function.
   */
  function setSelect(select, value, label) {
    dropLinkOptions(select);
    var text = value === null || value === undefined ? '' : String(value);
    if (text && !hasOption(select, text)) {
      var option = el('option', { attrs: { value: text, 'data-from-link': 'true' }, text: label(value) });
      var next = $(select).find('option').filter(function () { return this.value !== '' && Number(this.value) > Number(value); }).get(0);
      select.insertBefore(option, next || null);
    }
    select.value = text;
  }

  /** Applies whatever part of the URL selection has its list loaded, then refreshes the output. */
  function applyLists() {
    if (pending.categories !== null && categoryList !== null) {
      var wanted = pending.categories.slice();
      pending.categories = null;
      $(form).find('input[name="categories"]').each(function () {
        var i = wanted.indexOf(this.value);
        this.checked = i >= 0;
        if (i >= 0) wanted.splice(i, 1);
      });
      note.categories = wanted.length;
    }
    if (pending.sources !== null && sourceList !== null) {
      var ids = pending.sources;
      pending.sources = null;
      var listed = ids.filter(function (id) { return !!sourcesById[id]; });
      note.sources = ids.length - listed.length;
      renderSources(listed);
    }
    var state = update();
    renderNote();
    // The URL is rewritten without being asked only to remove what was dropped from it.
    if (noteText()) syncUrl(state);
    refreshCount();
  }

  /** Reads the page URL into the form (on load and on history navigation). */
  function restore() {
    var read = ui.feeds.fromParams(ui.params());
    var filters = read.filters;
    note = { ignored: [], sources: 0, categories: 0 };
    (read.dropped || []).forEach(ignore);
    pending = { categories: filters.categories.slice(), sources: filters.sources.map(String) };
    installerInUrl = !!read.installer;
    // An installer in the URL wins and is not stored; otherwise the remembered one is offered first.
    var installer = read.installer || ui.installers.preferred();
    if (installer && hasOption(form.elements.installer, installer)) form.elements.installer.value = installer;
    form.elements.limit.value = filters.limit === null || filters.limit === undefined ? '' : String(filters.limit);
    setSelect(form.elements.updatedWithin, filters.updatedWithin, daysLabel);
    setSelect(form.elements.minScore, filters.minScore, scoreLabel);
    form.elements.verified.checked = filters.verified === true;
    form.elements.sort.value = filters.sort || '';
    applyLists();
  }

  /* ---------- option lists ---------- */

  function optionRow(name, value, id, labelChildren) {
    return el('div', { cls: 'bld-option' }, [
      el('input', { cls: 'form-check-input bld-check', attrs: { type: 'checkbox', name: name, value: value, id: id } }),
      el('label', { cls: 'form-check-label bld-option-label', attrs: { for: id } }, labelChildren)
    ]);
  }

  function loadCategories() {
    var $box = $('#category-options');
    catState = 'loading';
    ui.skeletonLines($box, 3);
    IH.api.get('/categories').then(function (cats) {
      categoryList = cats;
      catState = 'ready';
      $box.empty();
      ui.busy($box, false);
      if (!cats.length) $box.append(el('p', { cls: 'text-body-secondary small', text: 'No categories yet.' }));
      cats.forEach(function (c) {
        var row = optionRow('categories', c.slug, 'cat-' + String(c.slug).replace(/[^a-z0-9-]/gi, ''), [
          el('span', { cls: 'bld-cat-name', text: c.name }),
          el('span', { cls: 'bld-cat-note', text: ' (' + fmt.number(c.appCount) + ')' })
        ]);
        row.setAttribute('data-slug', c.slug);
        $box.append(row);
      });
      applyLists();
    }, function (err) {
      catState = 'failed';
      ui.errorState($box, err, loadCategories);
      refreshCount();
    });
  }

  function sourceRow(source, checked) {
    var facts = [ui.statusBadge(source.status), ui.trustBadge(source.trust)];
    // Unknown is not zero: the app count is shown only when the API sent one.
    if (typeof source.publishedAppCount === 'number' && isFinite(source.publishedAppCount)) {
      facts.push(el('span', { cls: 'bld-source-apps', text: plural(source.publishedAppCount, 'app', 'apps') }));
    }
    var row = optionRow('sources', String(source.id), 'src-' + String(source.id).replace(/[^a-z0-9-]/gi, ''), [
      el('span', { cls: 'bld-source-name break-anywhere', text: source.name }),
      el('span', { cls: 'bld-source-meta' }, facts)
    ]);
    row.classList.add('bld-source');
    row.setAttribute('data-name', String(source.name).toLowerCase());
    row.querySelector('input').checked = checked;
    return row;
  }

  /** The text filter hides rows by name, but never a checked one. */
  function applySourceFilter() {
    var q = document.getElementById('source-filter').value.trim().toLowerCase();
    var matches = 0, kept = 0;
    $('#source-options .bld-source').each(function () {
      var match = !q || (this.getAttribute('data-name') || '').indexOf(q) >= 0;
      var isChecked = this.querySelector('input').checked;
      if (match) matches++;
      else if (isChecked) kept++;
      this.classList.toggle('d-none', !match && !isChecked);
    });
    var status = '';
    if (q && sourceList && sourceList.length && matches === 0) {
      status = 'No source name contains this text.' + (kept ? ' Your selected sources stay listed.' : '');
    }
    var node = document.getElementById('source-filter-status');
    if (node.textContent !== status) node.textContent = status;
  }

  /** (Re)builds the source rows: the checked ones first, then by name. */
  function renderSources(checkedIds) {
    var $box = $('#source-options').empty();
    ui.busy($box, false);
    if (!sourceList.length) {
      $box.append(el('p', { cls: 'text-body-secondary small', text: 'No public sources yet.' }));
      return;
    }
    var checked = Object.create(null);
    checkedIds.forEach(function (id) { checked[String(id)] = true; });
    sourceList.slice().sort(function (a, b) {
      var first = checked[a.id] === true, second = checked[b.id] === true;
      if (first !== second) return first ? -1 : 1;
      return String(a.name).localeCompare(String(b.name));
    }).forEach(function (s) { $box.append(sourceRow(s, checked[s.id] === true)); });
    ui.icons();
    applySourceFilter();
  }

  function loadSources() {
    var $box = $('#source-options');
    srcState = 'loading';
    ui.skeletonLines($box, 4);
    var all = [];
    function page(cursor, n) {
      return IH.api.get('/sources', { limit: 200, cursor: cursor || '' }).then(function (res) {
        all = all.concat(res.items);
        if (res.nextCursor && n + 1 < SOURCE_PAGES) return page(res.nextCursor, n + 1);
        return all;
      });
    }
    page(null, 0).then(function (sources) {
      sourceList = sources;
      sourcesById = Object.create(null);
      sources.forEach(function (s) { sourcesById[String(s.id)] = s; });
      srcState = 'ready';
      if (pending.sources === null) renderSources(selectedValues('sources'));
      applyLists();
    }, function (err) {
      srcState = 'failed';
      ui.errorState($box, err, loadSources);
      refreshCount();
    });
  }

  /* ---------- ready-made repositories ---------- */

  /** 0: one per installer (key repo.{installer}), 2: data files (format "sources"), 1: every other edition. */
  function repoGroup(repo) {
    var m = /^repo\.([a-z0-9-]+)$/.exec(String(repo.key || ''));
    if (m && ui.installers.get(m[1])) return 0;
    return String(repo.format || '').toLowerCase() === 'sources' ? 2 : 1;
  }

  function repoCard(repo, index) {
    var url = ui.safeUrl(repo.url);
    var add = url ? ui.feeds.addLink(String(repo.key || '').replace(/^repo\./, ''), url, { cls: 'btn btn-primary btn-sm bld-btn', scope: 'ready-made repository' }) : null;
    return el('article', { cls: 'repo-card bld-repo-card' }, [
      el('h3', { cls: 'h6 mb-1', text: repo.title }),
      repo.description ? el('p', { cls: 'small text-body-secondary mb-1', text: repo.description }) : null,
      el('p', { cls: 'small mb-2', text: fmt.format(repo.format) + ' format · ' + fmt.number(repo.entries) + ' entries · ' + fmt.bytes(repo.sizeBytes) }),
      url ? ui.copyField('repo-url-' + index, repo.title + ' URL', url) : el('p', { cls: 'small text-body-secondary', text: 'URL unavailable' }),
      add ? el('div', { cls: 'mt-2' }, [add]) : null
    ]);
  }

  function loadRepositories() {
    var $box = $('#repositories');
    repoState = 'loading';
    ui.skeletonLines($box, 4);
    IH.api.get('/repositories').then(function (repos) {
      $box.empty();
      ui.busy($box, false);
      repoState = repos.length ? 'some' : 'none';
      if (!repos.length) {
        ui.emptyState($box, 'No repositories published yet', 'Static repositories appear after the first successful publication.');
        refreshCount();
        return;
      }
      // Every item lands in exactly one group, so the page shows one card per /repositories item.
      var groups = [[], [], []];
      repos.forEach(function (repo, i) { groups[repoGroup(repo)].push(repoCard(repo, i)); });
      var wide = typeof window.matchMedia === 'function' && window.matchMedia('(min-width: 992px)').matches;
      groups.forEach(function (cards, g) {
        if (!cards.length) return;
        $box.append(el('details', { cls: 'bld-group', attrs: { open: wide } }, [
          el('summary', { cls: 'bld-group-title' }, [REPO_GROUPS[g], ' ', el('span', { cls: 'bld-group-count', text: '(' + fmt.number(cards.length) + ')' })]),
          el('div', { cls: 'repo-list bld-repo-list' }, cards)
        ]));
      });
      ui.icons();
      refreshCount();
    }, function (err) {
      repoState = 'failed'; // unknown, not "no catalog": the feed itself answers that
      ui.errorState($box, err, loadRepositories);
      refreshCount();
    });
  }

  /* ---------- wiring ---------- */

  /** The bar shows below 992 px only; the body class (bottom padding, toasts above the bar) follows it. */
  function watchBar() {
    var narrow = typeof window.matchMedia === 'function' ? window.matchMedia('(max-width: 991.98px)') : null;
    var apply = function () { document.body.classList.toggle('has-sticky-actions', !narrow || narrow.matches); };
    apply();
    if (narrow && typeof narrow.addEventListener === 'function') narrow.addEventListener('change', apply);
  }

  $(function () {
    form = document.getElementById('builder-form');
    $('#custom-url-slot').append(ui.copyField('custom-url', 'Custom repository URL', ''));
    // The source rows carry fetch-status and publisher-review labels: what they mean is said here in text.
    document.getElementById('builder-legend').appendChild(ui.labelLegend('label-legend'));
    watchBar();
    restore();
    loadCategories();
    loadSources();
    loadRepositories();

    // Only a change made by the user is remembered: restore() sets the field without firing this.
    $(form.elements.installer).on('change', function () { ui.installers.remember(this.value); });
    $(form).on('change input', function (e) {
      if (e.target && e.target.id === 'source-filter') return; // the text filter is not part of the feed
      changed(!!e.target && (e.target.name === 'sources' || e.target.name === 'categories'));
    });
    $(form).on('submit', function (e) {
      e.preventDefault();
      var state = update();
      // Enter copies, like the Copy buttons: when the copy is refused, the URL field is focused with its text selected.
      if (state.ok) { ui.copy(state.url, { input: document.getElementById('custom-url') }); return; }
      if (!state.limitOk) form.elements.limit.focus();
      else $('#source-options input[name="sources"]:checked').first().trigger('focus');
    });
    $('#source-filter').on('input', applySourceFilter).on('keydown', function (e) {
      if (e.key === 'Enter') e.preventDefault(); // Enter in the filter must not submit (copy) the form
    });
    $('#clear-sources').on('click', function () {
      deselect('sources');
      applySourceFilter();
      changed();
    });
    $('#reset-builder').on('click', function () {
      deselect('categories');
      deselect('sources');
      form.elements.limit.value = '';
      dropLinkOptions(form.elements.updatedWithin);
      dropLinkOptions(form.elements.minScore);
      form.elements.updatedWithin.value = '';
      form.elements.minScore.value = '';
      form.elements.verified.checked = false;
      form.elements.sort.value = '';
      document.getElementById('source-filter').value = '';
      note = { ignored: [], sources: 0, categories: 0 };
      if (sourceList !== null && pending.sources === null) renderSources([]); // back to the order by name
      var state = changed();
      renderNote();
      ui.announce('All filters cleared. The installer stays ' + (current ? current.label : '') + '.');
      return state;
    });
    $('#selection-chips').on('click', 'button', function () {
      var kind = this.getAttribute('data-kind');
      var value = this.getAttribute('data-value');
      if (kind !== 'sources' && kind !== 'categories') return;
      var index = $('#selection-chips button').index(this);
      deselect(kind, value);
      changed(true);
      // The chips were rebuilt: focus goes to the chip now in that place, or to the summary when none is left.
      var $chips = $('#selection-chips button');
      if ($chips.length) $chips.eq(Math.min(index, $chips.length - 1)).trigger('focus');
      else document.getElementById('selection-text').focus();
    });
    $('#custom-preview-btn, #bar-preview').on('click', openPreview);
    $('#bar-copy').on('click', function () {
      if (current && current.ok) ui.copy(current.url, { input: document.getElementById('custom-url') });
    });
    window.addEventListener('popstate', restore);
    ui.icons();
  });
})(window, document, window.jQuery);
