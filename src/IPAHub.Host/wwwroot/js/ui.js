/* IPAHub shared UI: theme toggle, navigation state, toasts and live announcements, formatters, safe DOM builders,
   loading/empty/error states, app cards and the report dialog.
   Rule: API data is only ever inserted with textContent / setAttribute after validation, never parsed as markup. */
(function (window, document, $) {
  'use strict';

  var IH = window.IPAHub = window.IPAHub || {};
  var FALLBACK_ICON = '/img/app-fallback.svg';

  /* ---------- DOM builders ---------- */

  /** Returns an absolute http(s) URL string, or null for anything else (javascript:, data:, malformed...). */
  function safeUrl(value) {
    if (typeof value !== 'string' || !value.trim()) return null;
    try {
      var u = new URL(value.trim(), window.location.origin);
      return u.protocol === 'https:' || u.protocol === 'http:' ? u.href : null;
    } catch (e) {
      return null;
    }
  }

  /** Display form of a URL without query string or fragment (they may carry tokens). */
  function displayUrl(value) {
    var s = safeUrl(value);
    if (!s) return '';
    var u = new URL(s);
    return u.origin + u.pathname;
  }

  function hostOf(value) {
    var s = safeUrl(value);
    return s ? new URL(s).host : '';
  }

  /** Builds an add-source link for installers with a documented import handler. */
  function repositoryAddLink(installer, value) {
    var url = safeUrl(value);
    if (!url) return null;
    var repository = new URL(url);
    if (repository.username || repository.password) return null;
    var installers = {
      altstore: ['AltStore', 'altstore://source?url='],
      sidestore: ['SideStore', 'sidestore://source?url='],
      livecontainer: ['LiveContainer', 'livecontainer://source?url='],
      feather: ['Feather', 'feather://source/'],
      ksign: ['KSign', 'ksign://source/']
    };
    if (!Object.prototype.hasOwnProperty.call(installers, installer)) return null;
    var entry = installers[installer];
    var pathBased = entry[1].endsWith('/');
    // Feather and KSign read the entire HTTPS URL after /source/ without decoding it.
    if (pathBased && !url.startsWith('https://')) return null;
    var link = el('a', { cls: 'btn btn-primary btn-sm', text: 'Add to ' + entry[0] });
    // Keep the generic DOM builder's HTTP(S)-only rule. This scheme comes from the fixed map above.
    link.setAttribute('href', entry[1] + (pathBased ? url : encodeURIComponent(url)));
    return link;
  }

  /**
   * el('a', { cls: 'x', text: 'y', attrs: { href: '/z' } }, [children])
   * href/src are dropped unless they resolve to http(s). Children: nodes or strings (as text).
   */
  function el(tag, opts, children) {
    var node = document.createElement(tag);
    opts = opts || {};
    if (opts.cls) node.className = opts.cls;
    if (opts.text !== undefined && opts.text !== null) node.textContent = String(opts.text);
    if (opts.attrs) {
      Object.keys(opts.attrs).forEach(function (name) {
        var v = opts.attrs[name];
        if (v === undefined || v === null || v === false) return;
        if (/^on/i.test(name) || name.toLowerCase() === 'style') return;
        if (name === 'href' || name === 'src') {
          v = safeUrl(String(v));
          if (!v) return;
        }
        node.setAttribute(name, v === true ? '' : String(v));
      });
    }
    (children || []).forEach(function (c) {
      if (c === null || c === undefined || c === false) return;
      node.appendChild(typeof c === 'string' || typeof c === 'number' ? document.createTextNode(String(c)) : c);
    });
    return node;
  }

  function icon(name, cls) {
    return el('i', { cls: cls || '', attrs: { 'data-lucide': name, 'aria-hidden': 'true' } });
  }

  function refreshIcons() {
    if (window.lucide && typeof window.lucide.createIcons === 'function') window.lucide.createIcons();
  }

  function srOnly(text) {
    return el('span', { cls: 'visually-hidden', text: text });
  }

  function externalLink(url, text, cls) {
    var href = safeUrl(url);
    if (!href) return el('span', { cls: cls || '', text: text });
    return el('a', {
      cls: (cls || '') + ' external-link',
      attrs: { href: href, target: '_blank', rel: 'noopener noreferrer nofollow' }
    }, [text, ' ', icon('external-link', 'icon-inline'), srOnly('(opens in a new tab)')]);
  }

  function appIcon(url, size) {
    var img = el('img', {
      cls: 'app-icon',
      attrs: { alt: '', width: size || 56, height: size || 56, loading: 'lazy', decoding: 'async', referrerpolicy: 'no-referrer' }
    });
    var src = safeUrl(url);
    img.addEventListener('error', function onError() {
      img.removeEventListener('error', onError);
      img.setAttribute('src', FALLBACK_ICON);
    });
    img.setAttribute('src', src || FALLBACK_ICON);
    return img;
  }

  /* ---------- formatters ---------- */

  var locale = undefined; // the browser's locale
  var nf = new Intl.NumberFormat(locale);
  var dateFmt = new Intl.DateTimeFormat(locale, { dateStyle: 'medium' });
  var dateTimeFmt = new Intl.DateTimeFormat(locale, { dateStyle: 'medium', timeStyle: 'short' });
  var rtf = new Intl.RelativeTimeFormat(locale, { numeric: 'auto' });

  function toDate(value) {
    if (value === null || value === undefined || value === '') return null;
    var d = value instanceof Date ? value : new Date(value);
    return isNaN(d.getTime()) ? null : d;
  }

  /** Category slug as the API filters accept it: "developer-tools" from either the slug or the enum name "DeveloperTools". */
  function categorySlug(value) {
    if (!value) return 'unknown';
    return String(value).replace(/([a-z])([A-Z])/g, '$1-$2').toLowerCase();
  }

  var fmt = {
    number: function (n) {
      return typeof n === 'number' && isFinite(n) ? nf.format(n) : 'Unknown';
    },
    bytes: function (n) {
      if (typeof n !== 'number' || !isFinite(n) || n < 0) return 'Unknown';
      var units = ['B', 'KB', 'MB', 'GB', 'TB'];
      var i = 0;
      while (n >= 1024 && i < units.length - 1) { n /= 1024; i++; }
      return new Intl.NumberFormat(locale, { maximumFractionDigits: i === 0 ? 0 : 1 }).format(n) + ' ' + units[i];
    },
    date: function (value) {
      var d = toDate(value);
      return d ? dateFmt.format(d) : 'Unknown';
    },
    dateTime: function (value) {
      var d = toDate(value);
      return d ? dateTimeFmt.format(d) : 'Unknown';
    },
    relative: function (value) {
      var d = toDate(value);
      if (!d) return 'Unknown';
      var seconds = Math.round((d.getTime() - Date.now()) / 1000);
      var abs = Math.abs(seconds);
      if (abs < 45) return rtf.format(0, 'second');
      if (abs < 2700) return rtf.format(Math.round(seconds / 60), 'minute');
      if (abs < 79200) return rtf.format(Math.round(seconds / 3600), 'hour');
      if (abs < 2160000) return rtf.format(Math.round(seconds / 86400), 'day');
      if (abs < 26000000) return rtf.format(Math.round(seconds / 2592000), 'month');
      return rtf.format(Math.round(seconds / 31536000), 'year');
    },
    duration: function (seconds) {
      if (typeof seconds !== 'number' || !isFinite(seconds) || seconds < 0) return 'Unknown';
      if (seconds < 60) return Math.round(seconds) + ' s';
      if (seconds < 3600) return Math.round(seconds / 60) + ' min';
      if (seconds < 86400) return (Math.round(seconds / 360) / 10) + ' h';
      return (Math.round(seconds / 8640) / 10) + ' d';
    },
    percent: function (n) {
      return typeof n === 'number' && isFinite(n)
        ? new Intl.NumberFormat(locale, { maximumFractionDigits: 1 }).format(n) + '%'
        : 'Unknown';
    },
    category: function (value) {
      // The API sends category slugs ("developer-tools"); enum names are accepted too.
      var map = { games: 'Games', apps: 'Apps', emulators: 'Emulators', utilities: 'Utilities', 'developer-tools': 'Developer tools', unknown: 'Uncategorized' };
      return map[categorySlug(value)] || value || 'Uncategorized';
    },
    /** Source/export format names keep their product spelling. */
    format: function (value) {
      var map = { AltStore: 'AltStore', ESign: 'ESign', Scarlet: 'Scarlet', GitHubReleases: 'GitHub releases', Unknown: 'Unknown' };
      return map[value] || value || 'Unknown';
    },
    /** Splits PascalCase enum names for display: "PublisherVerified" -> "Publisher verified". */
    words: function (value) {
      if (!value) return 'Unknown';
      var s = String(value).replace(/_/g, ' ').replace(/([a-z])([A-Z])/g, '$1 $2');
      return s.charAt(0).toUpperCase() + s.slice(1).toLowerCase();
    }
  };

  /** <time> with a relative label and the full local date/time as its accessible title. */
  function time(value, prefix) {
    var d = toDate(value);
    if (!d) return el('span', { text: prefix ? prefix + ' unknown' : 'Unknown' });
    return el('time', { attrs: { datetime: d.toISOString(), title: fmt.dateTime(d) }, text: (prefix ? prefix + ' ' : '') + fmt.relative(d) });
  }

  /* ---------- announcements, toasts ---------- */

  function announce(message) {
    var region = document.getElementById('live-region');
    if (!region) return;
    region.textContent = '';
    window.setTimeout(function () { region.textContent = message; }, 50);
  }

  function toast(message, kind) {
    var region = document.getElementById('toast-region');
    if (!region) return;
    var close = el('button', { cls: 'btn-close btn-close-sm', attrs: { type: 'button', 'aria-label': 'Dismiss notification' } });
    var item = el('div', { cls: 'ih-toast ih-toast-' + (kind || 'info') }, [
      icon(kind === 'error' ? 'circle-alert' : kind === 'success' ? 'circle-check' : 'info'),
      el('span', { cls: 'ih-toast-text', text: message }),
      close
    ]);
    var remove = function () { if (item.parentNode) item.parentNode.removeChild(item); };
    close.addEventListener('click', remove);
    region.appendChild(item);
    refreshIcons();
    window.setTimeout(remove, kind === 'error' ? 10000 : 5000);
  }

  /* ---------- states ---------- */

  function busy(container, on) {
    $(container).attr('aria-busy', on ? 'true' : 'false');
  }

  /**
   * Empties the container and returns where a state (skeleton, empty, error) goes. A <ul>/<ol> may only contain <li>
   * (WCAG 1.3.1), so for a list the state is wrapped in one <li class="state-item">.
   */
  function stateHost(container) {
    var $c = $(container).empty();
    var node = $c[0];
    if (node && (node.tagName === 'UL' || node.tagName === 'OL')) {
      var li = el('li', { cls: 'state-item' });
      node.appendChild(li);
      return $(li);
    }
    return $c;
  }

  function skeletonCards(container, count) {
    var $c = stateHost(container);
    busy(container, true);
    for (var i = 0; i < (count || 6); i++) {
      $c.append(el('div', { cls: 'app-card skeleton-card', attrs: { 'aria-hidden': 'true' } }, [
        el('div', { cls: 'skeleton sk-icon' }),
        el('div', { cls: 'flex-grow-1' }, [el('div', { cls: 'skeleton sk-line w-75' }), el('div', { cls: 'skeleton sk-line w-50' }), el('div', { cls: 'skeleton sk-line w-25' })])
      ]));
    }
    $c.append(srOnly('Loading…'));
  }

  function skeletonLines(container, count) {
    var $c = stateHost(container);
    busy(container, true);
    for (var i = 0; i < (count || 4); i++) {
      $c.append(el('div', { cls: 'skeleton sk-line' + (i % 3 === 2 ? ' w-50' : ''), attrs: { 'aria-hidden': 'true' } }));
    }
    $c.append(srOnly('Loading…'));
  }

  function errorMessage(err) {
    if (!err) return 'Something went wrong.';
    var msg = err.detail || err.message || '';
    if (err.status === 429) {
      msg = 'Too many requests right now.' + (err.retryAfter ? ' Try again in ' + err.retryAfter + ' seconds.' : ' Try again shortly.');
    }
    return msg || 'Something went wrong.';
  }

  /** Whether repeating the same request can succeed: network failures, timeouts, rate limits and server errors.
      Other 4xx answers (validation, not found...) would only fail again, so they get no "Try again". */
  function isRetryable(err) {
    var status = err && typeof err.status === 'number' ? err.status : 0;
    return status === 0 || status === 408 || status === 429 || status >= 500;
  }

  function errorState(container, err, onRetry) {
    var $c = stateHost(container);
    busy(container, false);
    var box = el('div', { cls: 'state-box state-error', attrs: { role: 'alert' } }, [
      icon('triangle-alert', 'state-icon'),
      el('p', { cls: 'state-title', text: (err && err.title) || 'Could not load this' }),
      el('p', { cls: 'state-text', text: errorMessage(err) })
    ]);
    if (onRetry && isRetryable(err)) {
      var btn = el('button', { cls: 'btn btn-outline-primary btn-sm', attrs: { type: 'button' } }, [icon('rotate-cw', 'icon-inline'), ' Try again']);
      btn.addEventListener('click', onRetry);
      box.appendChild(btn);
    }
    $c.append(box);
    refreshIcons();
  }

  function emptyState(container, title, text, action) {
    var $c = stateHost(container);
    busy(container, false);
    $c.append(el('div', { cls: 'state-box' }, [
      icon('inbox', 'state-icon'),
      el('p', { cls: 'state-title', text: title }),
      text ? el('p', { cls: 'state-text', text: text }) : null,
      action || null
    ]));
    refreshIcons();
  }

  /* ---------- badges and cards ---------- */

  function badge(text, kind, iconName) {
    return el('span', { cls: 'ih-badge ih-badge-' + (kind || 'neutral') }, [iconName ? icon(iconName, 'icon-inline') : null, text]);
  }

  function verifiedBadge() {
    var b = badge('Publisher verified', 'verified', 'badge-check');
    b.setAttribute('title', 'The publisher’s provenance was confirmed. This is not a security review of the app.');
    return b;
  }

  var STATUS_KIND = { Active: 'success', Degraded: 'warning', Offline: 'error' };
  function statusBadge(status) {
    var iconName = status === 'Active' ? 'circle-check' : status === 'Degraded' ? 'circle-alert' : status === 'Offline' ? 'circle-x' : 'circle-help';
    return badge(fmt.words(status), STATUS_KIND[status] || 'neutral', iconName);
  }

  function trustBadge(trust) {
    if (trust === 'PublisherVerified') return verifiedBadge();
    return badge(fmt.words(trust), trust === 'CommunityReviewed' ? 'info' : 'neutral', trust === 'CommunityReviewed' ? 'users' : 'circle-help');
  }

  /** "Good (82) · 37 samples" or "Unknown · 3 samples". The band comes from the API; nothing is estimated here. */
  function qualityText(score, band, samples) {
    var label = !band || band === 'Unknown' || score === null || score === undefined
      ? 'Unknown'
      : fmt.words(band) + ' (' + Math.round(score) + ')';
    return label + ' · ' + fmt.number(samples || 0) + ' sample' + (samples === 1 ? '' : 's');
  }

  function appCard(app) {
    var href = '/app/' + encodeURIComponent(String(app.id));
    var released = app.latestReleaseDate ? time(app.latestReleaseDate, 'Released') : time(app.updatedAt, 'Updated');
    var meta = el('ul', { cls: 'app-meta' }, [
      el('li', { text: fmt.category(app.category) }),
      app.latestVersion ? el('li', { text: 'v' + app.latestVersion }) : null,
      el('li', {}, [released]),
      el('li', { text: fmt.number(app.sourceCount) + ' source' + (app.sourceCount === 1 ? '' : 's') }),
      app.variantCount > 1 ? el('li', { text: fmt.number(app.variantCount) + ' variants' }) : null
    ]);
    return el('article', { cls: 'app-card' }, [
      appIcon(app.iconUrl, 56),
      el('div', { cls: 'app-card-body' }, [
        el('h3', { cls: 'app-card-title' }, [el('a', { cls: 'stretched-link', attrs: { href: href }, text: app.name })]),
        el('p', { cls: 'app-card-sub', text: app.developer || app.bundleId }),
        app.subtitle ? el('p', { cls: 'app-card-desc', text: app.subtitle }) : null,
        meta,
        app.verified ? verifiedBadge() : null
      ])
    ]);
  }

  /* ---------- URL state ---------- */

  function params() {
    return new URLSearchParams(window.location.search);
  }

  function setParams(values, push) {
    var p = new URLSearchParams();
    Object.keys(values).forEach(function (k) {
      var v = values[k];
      if (v === undefined || v === null || v === '' || v === false) return;
      p.set(k, String(v));
    });
    var qs = p.toString();
    var url = window.location.pathname + (qs ? '?' + qs : '');
    if (url === window.location.pathname + window.location.search) return;
    if (push) window.history.pushState(null, '', url);
    else window.history.replaceState(null, '', url);
  }

  /** Numeric id from a clean URL such as /app/42. */
  function idFromPath(prefix) {
    var m = new RegExp('^/' + prefix + '/(\\d{1,18})/?$').exec(window.location.pathname);
    return m ? m[1] : null;
  }

  /* ---------- search text (mirrors the API's SearchTerms rules) ---------- */

  var SEARCH_MIN_LENGTH = 2, SEARCH_MAX_LENGTH = 200, SEARCH_MIN_TOKEN = 3;
  // InnoDB's default full-text stopwords, as the API drops them (SearchTerms.Stopwords).
  var SEARCH_STOPWORDS = ['a', 'about', 'an', 'are', 'as', 'at', 'be', 'by', 'com', 'de', 'en', 'for', 'from', 'how', 'i', 'in', 'is',
    'it', 'la', 'of', 'on', 'or', 'that', 'the', 'this', 'to', 'was', 'what', 'when', 'where', 'who', 'will', 'with', 'und', 'www'];
  var BUNDLE_ID = /^[A-Za-z0-9][A-Za-z0-9-]*(\.[A-Za-z0-9-]+)+$/;
  var SEARCH_WORD_CHAR = /[\p{L}\p{Nd}_]/u;

  /** Lower-cased words, split the way SearchTerms.Tokenize splits them on the server: one UTF-16 unit at a time, like a
      .NET char, so half of a surrogate pair (an emoji, a mathematical letter) is never part of a word. No Unicode
      normalization: the host runs with invariant globalization, where the server's Normalize(FormC) leaves text as it
      is, so a decomposed accent (e + U+0301) splits a word there too. */
  function searchTokens(text) {
    var tokens = [], current = '';
    for (var i = 0; i < text.length; i++) {
      var ch = text.charAt(i);
      if (SEARCH_WORD_CHAR.test(ch)) { current += ch.toLowerCase(); continue; }
      if (current) tokens.push(current);
      current = '';
    }
    if (current) tokens.push(current);
    return tokens;
  }

  /**
   * Why the API would reject this search text with 400, or null when it is acceptable (empty means "no search").
   * Same rules as the server: 2 to 200 characters, and either an exact bundle ID or at least one word of 3 or more
   * letters/digits that is not a stopword.
   */
  function searchProblem(value) {
    var text = String(value || '').trim();
    if (!text) return null;
    if (text.length < SEARCH_MIN_LENGTH) return 'Type at least ' + SEARCH_MIN_LENGTH + ' characters to search.';
    if (text.length > SEARCH_MAX_LENGTH) return 'Search text can be at most ' + SEARCH_MAX_LENGTH + ' characters.';
    if (text.length <= 255 && BUNDLE_ID.test(text)) return null;
    var usable = searchTokens(text).some(function (t) { return t.length >= SEARCH_MIN_TOKEN && SEARCH_STOPWORDS.indexOf(t) < 0; });
    return usable ? null : 'Use a word of at least ' + SEARCH_MIN_TOKEN + ' letters (common words such as "the" are ignored), or an exact bundle ID.';
  }

  /* ---------- app list filters (mirror the API's AppListQuery / QueryParams rules) ---------- */

  // OsVersion: up to three dot-separated parts of 1-2 digits, major version 1-99 ("0" and "00" are rejected).
  var MIN_OS = /^(?!0{1,2}(?:\.|$))\d{1,2}(\.\d{1,2}){0,2}$/;
  var TAG_MAX_LENGTH = 64, UPDATED_WITHIN_MAX_DAYS = 3650, MIN_SCORE_MAX = 100;
  // Classifier.Slug of every AppCategory; the API rejects any other category.
  var CATEGORY_SLUGS = ['unknown', 'games', 'apps', 'emulators', 'utilities', 'developer-tools'];
  var WHOLE_NUMBER = /^[+-]?\d+$/;
  var DECIMAL = /^[+-]?(\d+\.?\d*|\.\d+)$/;

  function inRange(value, min, max) { return isFinite(value) && value >= min && value <= max; }

  /**
   * The first filter in state ({ q, category, tag, minOS, updatedWithin, minScore } as strings) that the API would reject with
   * 400, as { field, message }, or null when all are acceptable. Empty values mean "not set". Filters can come from a
   * shared link or history, not only from the form controls, so every one is checked.
   */
  function appFilterProblem(state) {
    state = state || {};
    var text = function (name) { return String(state[name] === undefined || state[name] === null ? '' : state[name]).trim(); };
    var q = searchProblem(text('q'));
    if (q) return { field: 'q', message: q };
    var category = text('category').toLowerCase();
    if (category && CATEGORY_SLUGS.indexOf(category) < 0) return { field: 'category', message: 'Choose a category from the list.' };
    var minOS = text('minOS');
    if (minOS && !MIN_OS.test(minOS)) return { field: 'minOS', message: 'Use a version number such as 15 or 16.4.' };
    if (text('tag').length > TAG_MAX_LENGTH) return { field: 'tag', message: 'A tag can be at most ' + TAG_MAX_LENGTH + ' characters.' };
    var days = text('updatedWithin');
    if (days && !(WHOLE_NUMBER.test(days) && inRange(parseInt(days, 10), 1, UPDATED_WITHIN_MAX_DAYS))) {
      return { field: 'updatedWithin', message: 'Choose an "Updated within" period from the list.' };
    }
    var score = text('minScore');
    if (score && !(DECIMAL.test(score) && inRange(parseFloat(score), 0, MIN_SCORE_MAX))) {
      return { field: 'minScore', message: 'Choose a source quality from the list.' };
    }
    return null;
  }

  /* ---------- "Load more" focus ---------- */

  /**
   * Call before a "Load more" request starts (before the button is disabled). Returns settle(hasMore, firstNew, fallback)
   * to call once the new page is in the DOM: if the button had focus, focus stays on it while more pages exist; when the
   * button is about to hide, focus moves to the first newly added item (its first link or button), or to fallback, so it
   * never drops to <body> (WCAG 2.4.3).
   */
  function loadMoreFocus(button) {
    var btn = $(button)[0];
    var had = !!btn && document.activeElement === btn;
    return function settle(hasMore, firstNew, fallback) {
      if (!had) return;
      if (hasMore) { btn.focus(); return; }
      focusInto(firstNew) || focusInto(fallback);
    };
  }

  /** Focuses node (an element, a jQuery object or a selector), or its first link/button. Returns whether focus moved there. */
  function focusInto(node) {
    // A selector or jQuery object becomes its element: document.contains() throws a TypeError for anything else.
    node = typeof node === 'string' || (node && node.jquery) ? $(node)[0] : node;
    if (!node || node.nodeType !== 1 || !document.contains(node)) return false;
    var target = node.matches('a[href], button, input, select, textarea') ? node : node.querySelector('a[href], button:not([disabled])');
    if (!target) {
      if (!node.hasAttribute('tabindex')) node.setAttribute('tabindex', '-1');
      target = node;
    }
    target.focus();
    return document.activeElement === target;
  }

  /* ---------- clipboard ---------- */

  function copy(text) {
    if (navigator.clipboard && window.isSecureContext) {
      return navigator.clipboard.writeText(text).then(function () { toast('Copied to clipboard', 'success'); });
    }
    return new Promise(function (resolve, reject) {
      var ta = el('textarea', { cls: 'visually-hidden', attrs: { readonly: true } });
      ta.value = text;
      document.body.appendChild(ta);
      ta.select();
      var ok = false;
      try { ok = document.execCommand('copy'); } catch (e) { ok = false; }
      document.body.removeChild(ta);
      if (ok) { toast('Copied to clipboard', 'success'); resolve(); } else { toast('Copy failed. Select the text and copy it manually.', 'error'); reject(new Error('copy failed')); }
    });
  }

  /** A read-only URL field with a copy button. */
  function copyField(id, label, value) {
    var input = el('input', { cls: 'form-control font-monospace', attrs: { id: id, type: 'text', readonly: true, value: value, 'aria-label': label } });
    var btn = el('button', { cls: 'btn btn-primary', attrs: { type: 'button' } }, [icon('copy', 'icon-inline'), ' Copy', srOnly(' ' + label)]);
    btn.addEventListener('click', function () { copy(input.value); });
    input.addEventListener('focus', function () { input.select(); });
    return el('div', { cls: 'input-group' }, [input, btn]);
  }

  /* ---------- report dialog (POST /api/v1/reports) ---------- */

  var REPORT_KINDS = [
    ['correction', 'Wrong or outdated information'],
    ['broken_link', 'Broken download link'],
    ['takedown', 'Rights or takedown request'],
    ['abuse', 'Abuse or harmful content'],
    ['other', 'Something else']
  ];

  function reportDialog(targetType, targetId, targetLabel, defaultKind) {
    var uid = 'report-' + Date.now();
    var alertBox = el('div', { cls: 'alert alert-danger d-none', attrs: { role: 'alert' } });
    var kind = el('select', { cls: 'form-select', attrs: { id: uid + '-kind', required: true } },
      REPORT_KINDS.map(function (k) { return el('option', { attrs: { value: k[0], selected: k[0] === defaultKind }, text: k[1] }); }));
    var message = el('textarea', { cls: 'form-control', attrs: { id: uid + '-msg', rows: 5, required: true, maxlength: 4000, minlength: 10, 'aria-describedby': uid + '-msg-help' } });
    var contact = el('input', { cls: 'form-control', attrs: { id: uid + '-contact', type: 'text', maxlength: 200, autocomplete: 'email', 'aria-describedby': uid + '-contact-help' } });
    var submit = el('button', { cls: 'btn btn-primary', attrs: { type: 'submit' }, text: 'Send report' });
    var titleId = uid + '-title';
    // The form is the .modal-content, so with modal-dialog-scrollable the body scrolls and the footer stays in view.
    var form = el('form', { cls: 'modal-content', attrs: { novalidate: true } }, [
      el('div', { cls: 'modal-header' }, [
        el('h2', { cls: 'modal-title h5', attrs: { id: titleId }, text: 'Report a problem' }),
        el('button', { cls: 'btn-close', attrs: { type: 'button', 'data-bs-dismiss': 'modal', 'aria-label': 'Close' } })
      ]),
      el('div', { cls: 'modal-body' }, [
        el('p', { cls: 'text-body-secondary', text: 'Reporting: ' + targetLabel }),
        alertBox,
        el('div', { cls: 'mb-3' }, [el('label', { cls: 'form-label', attrs: { for: uid + '-kind' }, text: 'What is wrong?' }), kind]),
        el('div', { cls: 'mb-3' }, [
          el('label', { cls: 'form-label', attrs: { for: uid + '-msg' }, text: 'Details (required)' }), message,
          el('div', { cls: 'form-text', attrs: { id: uid + '-msg-help' }, text: 'At least 10 characters. For takedowns, say which rights you hold and what should be removed.' })
        ]),
        el('div', { cls: 'mb-1' }, [
          el('label', { cls: 'form-label', attrs: { for: uid + '-contact' }, text: 'Contact (optional)' }), contact,
          el('div', { cls: 'form-text', attrs: { id: uid + '-contact-help' }, text: 'Only if you want a reply. Moderators see it; it is never published.' })
        ])
      ]),
      el('div', { cls: 'modal-footer' }, [
        el('button', { cls: 'btn btn-outline-secondary', attrs: { type: 'button', 'data-bs-dismiss': 'modal' }, text: 'Cancel' }),
        submit
      ])
    ]);
    var modal = el('div', { cls: 'modal fade', attrs: { tabindex: '-1', 'aria-labelledby': titleId, 'aria-modal': 'true', role: 'dialog' } }, [
      el('div', { cls: 'modal-dialog modal-dialog-centered modal-dialog-scrollable modal-fullscreen-sm-down' }, [form])
    ]);
    document.body.appendChild(modal);
    var bsModal = new window.bootstrap.Modal(modal);

    form.addEventListener('submit', function (ev) {
      ev.preventDefault();
      alertBox.classList.add('d-none');
      var text = message.value.trim();
      if (text.length < 10) {
        message.classList.add('is-invalid');
        alertBox.textContent = 'Please describe the problem in at least 10 characters.';
        alertBox.classList.remove('d-none');
        message.focus();
        return;
      }
      message.classList.remove('is-invalid');
      submit.disabled = true;
      submit.textContent = 'Sending…';
      IH.api.post('/reports', {
        kind: kind.value,
        targetType: targetType,
        targetId: targetId === null || targetId === undefined ? null : Number(targetId),
        message: text,
        contact: contact.value.trim() || null
      }).then(function (res) {
        bsModal.hide();
        form.reset();
        toast('Report #' + res.id + ' received. A moderator will review it.', 'success');
      }, function (err) {
        alertBox.textContent = errorMessage(err);
        alertBox.classList.remove('d-none');
      }).then(function () {
        submit.disabled = false;
        submit.textContent = 'Send report';
      });
    });

    // Bootstrap returns focus to the trigger only for data-bs-toggle buttons; this dialog is opened from script, so it
    // remembers the element that had focus and returns focus there when the dialog closes (WCAG 2.4.3).
    var opener = null;
    modal.addEventListener('hidden.bs.modal', function () {
      var target = opener;
      opener = null;
      if (target && target !== document.body && document.contains(target) && typeof target.focus === 'function') target.focus();
    });

    return {
      show: function () {
        opener = document.activeElement;
        bsModal.show();
      }
    };
  }

  /* ---------- theme toggle and navigation ---------- */

  var THEME_NEXT = { system: 'light', light: 'dark', dark: 'system' };
  var THEME_LABEL = { system: 'system (follows your device)', light: 'light', dark: 'dark' };
  var THEME_ICON = { system: 'monitor', light: 'sun', dark: 'moon' };

  function renderThemeToggle(btn, pref) {
    btn.setAttribute('aria-label', 'Theme: ' + THEME_LABEL[pref] + '. Switch to ' + THEME_LABEL[THEME_NEXT[pref]] + ' theme');
    btn.setAttribute('title', 'Theme: ' + THEME_LABEL[pref]);
    $(btn).empty().append(icon(THEME_ICON[pref]));
  }

  function initTheme() {
    var theme = window.IPAHubTheme;
    if (!theme) return;
    $('.theme-toggle').each(function () {
      var btn = this;
      renderThemeToggle(btn, theme.read());
      btn.addEventListener('click', function () {
        var next = THEME_NEXT[theme.read()] || 'system';
        theme.save(next);
        theme.apply(next);
        $('.theme-toggle').each(function () { renderThemeToggle(this, next); });
        refreshIcons();
        announce('Theme: ' + THEME_LABEL[next]);
      });
    });
  }

  function initNav() {
    var path = window.location.pathname.replace(/\/+$/, '') || '/';
    $('[data-nav]').each(function () {
      var target = this.getAttribute('data-nav');
      var active = target === '/' ? path === '/' : path === target || path.indexOf(target + '/') === 0;
      if (target === '/sources' && path.indexOf('/source/') === 0) active = true;
      if (target === '/explore' && (path.indexOf('/app/') === 0 || ['/games', '/apps', '/emulators', '/utilities'].indexOf(path) >= 0)) active = true;
      if (active) {
        this.classList.add('active');
        this.setAttribute('aria-current', 'page');
      }
    });
  }

  IH.ui = {
    el: el,
    icon: icon,
    icons: refreshIcons,
    srOnly: srOnly,
    safeUrl: safeUrl,
    displayUrl: displayUrl,
    hostOf: hostOf,
    externalLink: externalLink,
    appIcon: appIcon,
    time: time,
    announce: announce,
    toast: toast,
    busy: busy,
    skeletonCards: skeletonCards,
    skeletonLines: skeletonLines,
    errorState: errorState,
    errorMessage: errorMessage,
    isRetryable: isRetryable,
    searchProblem: searchProblem,
    appFilterProblem: appFilterProblem,
    loadMoreFocus: loadMoreFocus,
    focusInto: focusInto,
    emptyState: emptyState,
    badge: badge,
    verifiedBadge: verifiedBadge,
    statusBadge: statusBadge,
    trustBadge: trustBadge,
    qualityText: qualityText,
    appCard: appCard,
    categorySlug: categorySlug,
    params: params,
    setParams: setParams,
    idFromPath: idFromPath,
    copy: copy,
    copyField: copyField,
    repositoryAddLink: repositoryAddLink,
    reportDialog: reportDialog
  };
  IH.fmt = fmt;

  $(function () {
    initTheme();
    initNav();
    refreshIcons();
  });
})(window, document, window.jQuery);
