/* IPAHub shared UI: theme toggle, navigation state, toasts and live announcements, formatters, safe DOM builders,
   loading/empty/error states, labels and app cards, clipboard with a manual fallback, the installer registry and the
   remembered installer, custom feed URLs with the "Add to installer" block, and the report dialog.
   Rules: API data is only ever inserted with textContent / setAttribute after validation, never parsed as markup.
   Nothing here reads storage, the clipboard, the network or Bootstrap while the script loads: only inside functions. */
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
  var exactFmt = new Intl.DateTimeFormat(locale, { dateStyle: 'long', timeStyle: 'short' });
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
      var map = { AltStore: 'AltStore', ESign: 'ESign', Scarlet: 'Scarlet', GitHubReleases: 'GitHub releases', GitLabReleases: 'GitLab releases', Telegram: 'Telegram channel', Unknown: 'Unknown' };
      return map[value] || value || 'Unknown';
    },
    /** Splits PascalCase enum names for display: "PublisherVerified" -> "Publisher verified". */
    words: function (value) {
      if (!value) return 'Unknown';
      var s = String(value).replace(/_/g, ' ').replace(/([a-z])([A-Z])/g, '$1 $2');
      return s.charAt(0).toUpperCase() + s.slice(1).toLowerCase();
    }
  };

  /**
   * <time> with a relative label and the full local date/time as its title. A missing value is plain text: `none` when
   * given (e.g. "No successful fetch yet"), otherwise "{prefix} unknown" or "Unknown".
   */
  function time(value, prefix, none) {
    var d = toDate(value);
    if (!d) return el('span', { text: none !== undefined && none !== null ? none : (prefix ? prefix + ' unknown' : 'Unknown') });
    return el('time', { attrs: { datetime: d.toISOString(), title: fmt.dateTime(d) }, text: (prefix ? prefix + ' ' : '') + fmt.relative(d) });
  }

  /** `time` for a release. A publisher ahead of the reader's time zone can date one tomorrow: that is shown as today, and
   *  any later date as the date itself, never as "in 1 hour". */
  function releaseTime(value, prefix) {
    var d = toDate(value);
    if (!d || d.getTime() <= Date.now()) return time(value, prefix);
    var label = d.getTime() - Date.now() < 86400000 ? rtf.format(0, 'day') : fmt.date(d);
    return el('time', { attrs: { datetime: d.toISOString(), title: fmt.dateTime(d) }, text: (prefix ? prefix + ' ' : '') + label });
  }

  /** The full local date and time as text ("December 18, 2026 at 10:00 AM"), or '' when there is none. */
  function exactTime(value) {
    var d = toDate(value);
    return d ? exactFmt.format(d) : '';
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

  /* ---------- badges, labels and cards ---------- */

  function badge(text, kind, iconName) {
    return el('span', { cls: 'ih-badge ih-badge-' + (kind || 'neutral') }, [iconName ? icon(iconName, 'icon-inline') : null, text]);
  }

  // Shown as the badge's title and, because a title is not available to everyone, as visible text in labelLegend().
  var VERIFIED_NOTE = 'The publisher’s provenance was confirmed. This is not a security review of the app.';
  var VERIFIED_TEXT = { source: 'Publisher-verified source', build: 'Publisher-verified build' };

  /** "Publisher verified", or for kind 'source' / 'build' what exactly the publisher's provenance was confirmed for. */
  function verifiedBadge(kind) {
    var text = Object.prototype.hasOwnProperty.call(VERIFIED_TEXT, kind) ? VERIFIED_TEXT[kind] : 'Publisher verified';
    var b = badge(text, 'verified', 'badge-check');
    b.setAttribute('title', VERIFIED_NOTE);
    return b;
  }

  // A source's status is about Sideload's fetches of its feed, so the label says "Fetch", never anything about the apps.
  var STATUS_KIND = { Active: 'success', Degraded: 'warning', Offline: 'error' };
  var STATUS_TEXT = { Active: 'Fetch OK', Degraded: 'Fetch degraded', Offline: 'Fetch offline' };
  var STATUS_ICON = { Active: 'circle-check', Degraded: 'circle-alert', Offline: 'circle-x' };
  function statusBadge(status) {
    var known = Object.prototype.hasOwnProperty.call(STATUS_TEXT, status);
    return badge(known ? STATUS_TEXT[status] : fmt.words(status), known ? STATUS_KIND[status] : 'neutral', known ? STATUS_ICON[status] : 'circle-help');
  }

  function trustBadge(trust) {
    if (trust === 'PublisherVerified') return verifiedBadge();
    return badge(fmt.words(trust), trust === 'CommunityReviewed' ? 'info' : 'neutral', trust === 'CommunityReviewed' ? 'users' : 'circle-help');
  }

  /** "Listing permitted" for the rights state Permitted (the only one a public source has); null for anything else. */
  function rightsBadge(rights) {
    return rights === 'Permitted' ? badge('Listing permitted', 'neutral', 'scale') : null;
  }

  /** A closed <details> that explains the three kinds of label in visible text (nothing depends on a tooltip). */
  function labelLegend(id) {
    var rights = el('a', { text: 'How listing rights are handled' });
    rights.setAttribute('href', '/transparency#rights');
    return el('details', { cls: 'label-legend', attrs: { id: id } }, [
      el('summary', { text: 'What do these labels mean?' }),
      el('dl', {}, [
        el('dt', { text: 'Fetch status' }),
        el('dd', { text: '“Fetch OK”, “Fetch degraded” and “Fetch offline” say whether Sideload’s recent fetches of the feed succeeded. They say nothing about the apps in it.' }),
        el('dt', { text: 'Publisher review' }),
        el('dd', { text: '“Publisher verified”, “Community reviewed” and “Unreviewed” say who confirmed where the feed comes from. ' + VERIFIED_NOTE }),
        el('dt', { text: 'Listing rights' }),
        el('dd', {}, ['“Listing permitted” means the listing is recorded as permitted. ', rights, '.'])
      ])
    ]);
  }

  /** How a build relates to the original app. Anything the source did not state reads "Build type not stated". */
  function modificationLabel(value) {
    return value === 'Original' ? 'Original' : value === 'OpenSource' ? 'Open source' : value === 'Modified' ? 'Modified' : 'Build type not stated';
  }

  /** "Beta", "Nightly" or "Stable"; null when the channel is not stated or is a value this site does not show. */
  function channelLabel(value) {
    return value === 'Beta' || value === 'Nightly' || value === 'Stable' ? value : null;
  }

  /** "Good (82) · 37 samples" or "Unknown · 3 samples". The band comes from the API; nothing is estimated here. */
  function qualityText(score, band, samples) {
    var label = !band || band === 'Unknown' || score === null || score === undefined
      ? 'Unknown'
      : fmt.words(band) + ' (' + Math.round(score) + ')';
    return label + ' · ' + fmt.number(samples || 0) + ' sample' + (samples === 1 ? '' : 's');
  }

  /** opts (optional): { verified: false } leaves the verified badge out; { note: 'Also in 2 other sources' } adds a meta item. */
  function appCard(app, opts) {
    opts = opts || {};
    var href = '/app/' + encodeURIComponent(String(app.id));
    var released = app.latestReleaseDate ? releaseTime(app.latestReleaseDate, 'Released') : time(app.updatedAt, 'Updated');
    var meta = el('ul', { cls: 'app-meta' }, [
      el('li', { text: fmt.category(app.category) }),
      app.latestVersion ? el('li', { text: 'v' + app.latestVersion }) : null,
      el('li', {}, [released]),
      el('li', { text: fmt.number(app.sourceCount) + ' source' + (app.sourceCount === 1 ? '' : 's') }),
      app.variantCount > 1 ? el('li', { text: fmt.number(app.variantCount) + ' variants' }) : null,
      opts.note ? el('li', { text: opts.note }) : null
    ]);
    return el('article', { cls: 'app-card' }, [
      appIcon(app.iconUrl, 56),
      el('div', { cls: 'app-card-body' }, [
        el('h3', { cls: 'app-card-title' }, [el('a', { cls: 'stretched-link', attrs: { href: href }, text: app.name })]),
        el('p', { cls: 'app-card-sub', text: app.developer || app.bundleId }),
        app.subtitle ? el('p', { cls: 'app-card-desc', text: app.subtitle }) : null,
        meta,
        app.verified && opts.verified !== false ? verifiedBadge() : null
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

  /* ---------- Sources page state (shared so the source page can link back to the list as it was left) ---------- */

  var SOURCES_RETURN_STORE = 'ih-sources-return';
  var SOURCES_RETURN = /^\/sources(\?[^#]*)?$/;
  var SOURCE_STATUSES = ['Active', 'Degraded', 'Offline'];
  var SOURCE_TRUSTS = ['PublisherVerified', 'CommunityReviewed', 'Unreviewed'];
  var SOURCE_SORTS = ['AppsDesc', 'AppsAsc', 'ChangedDesc'];
  // Sorts of earlier links: entry counts became published app counts, and sorting by name is the default (no value).
  var SOURCE_SORT_ALIASES = { entriesdesc: 'AppsDesc', entriesasc: 'AppsAsc', name: '' };
  var SOURCE_Q_MAX = 100;

  /** URLSearchParams from one, from a query string, or the page's own when nothing is given. */
  function toSearchParams(value) {
    if (value === undefined || value === null) return params();
    if (typeof value === 'string') return new URLSearchParams(value);
    return value;
  }

  /** The entry of list that equals value without regard to case, or ''. */
  function matchName(list, value) {
    var wanted = String(value === null || value === undefined ? '' : value).trim().toLowerCase();
    for (var i = 0; wanted && i < list.length; i++) if (list[i].toLowerCase() === wanted) return list[i];
    return '';
  }

  /**
   * The Sources filters in a URL as { q, status, trust, category, sort }, each in the spelling the API expects or ''.
   * Values match without regard to case, q is trimmed and cut to 100 characters, and anything unknown becomes '', so
   * what this returns can be sent to GET /api/v1/sources as it is.
   */
  function sourcesStateRead(searchParams) {
    var p = toSearchParams(searchParams);
    var sort = String(p.get('sort') || '').trim().toLowerCase();
    return {
      q: String(p.get('q') || '').trim().slice(0, SOURCE_Q_MAX).trim(),
      status: matchName(SOURCE_STATUSES, p.get('status')),
      trust: matchName(SOURCE_TRUSTS, p.get('trust')),
      category: matchName(CATEGORY_SLUGS, p.get('category')),
      sort: Object.prototype.hasOwnProperty.call(SOURCE_SORT_ALIASES, sort) ? SOURCE_SORT_ALIASES[sort] : matchName(SOURCE_SORTS, sort)
    };
  }

  /** On /sources: stores the list's address (path and filters) for this tab. Returns whether it was stored. */
  function sourcesStateRemember() {
    var here = window.location.pathname.replace(/\/+$/, '') + window.location.search;
    if (!SOURCES_RETURN.test(here)) return false;
    try {
      window.sessionStorage.setItem(SOURCES_RETURN_STORE, here);
      return true;
    } catch (e) {
      return false;
    }
  }

  /** Where "Back to sources" goes: the stored list address when it is one, otherwise /sources. Never another site. */
  function sourcesStateReturnHref() {
    try {
      var stored = window.sessionStorage.getItem(SOURCES_RETURN_STORE);
      if (typeof stored === 'string' && SOURCES_RETURN.test(stored)) return stored;
    } catch (e) { /* no storage: the plain list */ }
    return '/sources';
  }

  /* ---------- search text (mirrors the API's SearchTerms rules) ---------- */

  var SEARCH_MIN_LENGTH = 2, SEARCH_MAX_LENGTH = 200, SEARCH_MIN_TOKEN = 3;
  // InnoDB's default full-text stopwords, as the API drops them (SearchTerms.Stopwords).
  var SEARCH_STOPWORDS = ['a', 'about', 'an', 'are', 'as', 'at', 'be', 'by', 'com', 'de', 'en', 'for', 'from', 'how', 'i', 'in', 'is',
    'it', 'la', 'of', 'on', 'or', 'that', 'the', 'this', 'to', 'was', 'what', 'when', 'where', 'who', 'will', 'with', 'und', 'www'];
  var BUNDLE_ID = /^[A-Za-z0-9][A-Za-z0-9_-]*(\.[A-Za-z0-9_-]+)+$/;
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

  var COPY_FAILED = 'Copy failed. Select the text and copy it manually.';

  /**
   * Copies through a temporary text field and document.execCommand, for browsers and contexts without the Clipboard
   * API. iOS only copies from an editable field that is rendered and has a selection set with setSelectionRange, so
   * the field is a textarea that is not read-only, moved off screen by .copy-buffer (never display: none).
   */
  function legacyCopy(text) {
    var previous = document.activeElement;
    var host = document.body;
    // An open Bootstrap dialog pulls focus back from anything outside it, which would drop the selection.
    for (var n = previous; n && n.nodeType === 1; n = n.parentNode) {
      if (n.classList.contains('modal')) { host = n; break; }
    }
    var buffer = el('textarea', { cls: 'copy-buffer', attrs: { tabindex: '-1', inputmode: 'none', 'aria-label': 'Text being copied' } });
    buffer.value = text;
    host.appendChild(buffer);
    var ok = false;
    try {
      buffer.focus();
      buffer.select();
      buffer.setSelectionRange(0, text.length);
      ok = document.execCommand('copy') === true;
    } catch (e) {
      ok = false;
    }
    host.removeChild(buffer);
    if (previous && previous !== document.body && document.contains(previous) && typeof previous.focus === 'function') previous.focus();
    return ok;
  }

  /** Focuses a text field and selects all of its text, so it can be copied by hand. */
  function selectField(input) {
    if (!input || input.nodeType !== 1 || typeof input.focus !== 'function') return;
    try {
      input.focus();
      if (typeof input.select === 'function') input.select();
      if (typeof input.setSelectionRange === 'function') input.setSelectionRange(0, String(input.value || '').length);
    } catch (e) { /* a field that cannot be selected stays as it is */ }
  }

  /**
   * Copies text. Resolves true after a "Copied to clipboard" toast, or false after an error toast and announcement;
   * it never rejects. The Clipboard API is tried first; when it is missing or refuses, the execCommand path. When both
   * fail and opts.input is a field, that field is focused with its text selected so the user can copy it by hand.
   * Without a Clipboard API the execCommand path runs before this function returns: some browsers only allow it
   * while the click that asked for the copy is still being handled.
   */
  function copy(text, opts) {
    opts = opts || {};
    text = text === null || text === undefined ? '' : String(text);
    var viaApi = null;
    try {
      var clipboard = window.navigator && window.navigator.clipboard;
      if (clipboard && typeof clipboard.writeText === 'function') {
        viaApi = Promise.resolve(clipboard.writeText(text)).then(function () { return true; }, function () { return false; });
      }
    } catch (e) {
      viaApi = null;
    }
    var copied = viaApi
      ? viaApi.then(function (ok) { return ok || legacyCopy(text); })
      : Promise.resolve(legacyCopy(text));
    return copied.then(function (ok) {
      if (ok) {
        toast('Copied to clipboard', 'success');
        return true;
      }
      toast(COPY_FAILED, 'error');
      announce(COPY_FAILED);
      selectField(opts.input);
      return false;
    }).then(null, function () { return false; });
  }

  /** A "Copy" button for a field: it reads "Copied" for 2 seconds after success; after a failure the field is selected. */
  function copyButton(input, label, cls) {
    var text = document.createTextNode(' Copy');
    var btn = el('button', { cls: cls || 'btn btn-primary', attrs: { type: 'button' } }, [icon('copy', 'icon-inline'), text, srOnly(' ' + label)]);
    var timer = null;
    btn.addEventListener('click', function () {
      copy(input.value, { input: input }).then(function (ok) {
        if (!ok) return;
        text.textContent = ' Copied';
        window.clearTimeout(timer);
        timer = window.setTimeout(function () { text.textContent = ' Copy'; }, 2000);
      });
    });
    return btn;
  }

  /** A read-only URL field with a copy button. */
  function copyField(id, label, value) {
    var input = el('input', { cls: 'form-control font-monospace', attrs: { id: id, type: 'text', readonly: true, value: value, 'aria-label': label } });
    if (value !== undefined && value !== null) input.value = String(value);
    input.addEventListener('focus', function () { input.select(); });
    return el('div', { cls: 'input-group' }, [input, copyButton(input, label)]);
  }

  /* ---------- installers ---------- */

  var INSTALLER_STORE = 'ih-installer';
  var INSTALLER_EVENT = 'ih:installer';

  function installerEntry(key, label, scheme, pathBased) {
    return Object.freeze({ key: key, label: label, scheme: scheme, pathBased: pathBased });
  }

  // In InstallerKeys.All order. scheme: the installer's "add source" link prefix, null when it has none. pathBased: the
  // raw https URL follows the prefix (Feather, KSign); the others take it percent-encoded after "?url=".
  var INSTALLERS = Object.freeze([
    installerEntry('altstore', 'AltStore', 'altstore://source?url=', false),
    installerEntry('sidestore', 'SideStore', 'sidestore://source?url=', false),
    installerEntry('livecontainer', 'LiveContainer', 'livecontainer://source?url=', false),
    installerEntry('feather', 'Feather', 'feather://source/', true),
    installerEntry('esign', 'ESign', null, false),
    installerEntry('ksign', 'KSign', 'ksign://source/', true),
    installerEntry('scarlet', 'Scarlet', null, false)
  ]);

  function installerGet(key) {
    for (var i = 0; i < INSTALLERS.length; i++) if (INSTALLERS[i].key === key) return INSTALLERS[i];
    return null;
  }

  function installerLabel(key) {
    var entry = installerGet(key);
    return entry ? entry.label : '';
  }

  /** The remembered installer key, or null. A stored value that is not a key is removed. Never throws. */
  function installerPreferred() {
    try {
      var store = window.localStorage;
      var value = store.getItem(INSTALLER_STORE);
      if (value === null || value === undefined) return null;
      if (installerGet(value)) return value;
      store.removeItem(INSTALLER_STORE);
    } catch (e) { /* storage unavailable or refused: nothing is remembered */ }
    return null;
  }

  function installerChanged(key) {
    if (typeof window.CustomEvent !== 'function') return;
    document.dispatchEvent(new window.CustomEvent(INSTALLER_EVENT, { detail: { key: key } }));
  }

  /** Stores the installer and tells the page ('ih:installer' on document). False for an unknown key or failed storage. */
  function installerRemember(key) {
    if (!installerGet(key)) return false;
    try {
      window.localStorage.setItem(INSTALLER_STORE, key);
    } catch (e) {
      return false;
    }
    installerChanged(key);
    return true;
  }

  function installerForget() {
    try {
      window.localStorage.removeItem(INSTALLER_STORE);
    } catch (e) { /* nothing was stored */ }
    installerChanged(null);
  }

  /** Every installer, the remembered one first. */
  function installerOrdered() {
    var preferred = installerGet(installerPreferred());
    if (!preferred) return INSTALLERS.slice();
    return [preferred].concat(INSTALLERS.filter(function (entry) { return entry !== preferred; }));
  }

  /* ---------- custom feeds: filters and URLs (mirror CustomRepoQuery and CustomRepoQueryParser) ---------- */

  var FEED_MAX_LIMIT = 1000, FEED_MAX_SOURCES = 50, FEED_MAX_UPDATED_WITHIN = 365;
  // The orders the server knows besides its default ('updated', most recently updated first), which is never written.
  var FEED_SORTS = ['name', 'score'];
  var DIGITS = /^\d+$/;
  var UNSIGNED_DECIMAL = /^(\d+\.?\d*|\.\d+)$/;

  function isUnset(value) { return value === null || value === undefined || value === ''; }

  /** An array from an array or a comma-separated string. */
  function listOf(value) {
    if (isUnset(value)) return [];
    return Array.isArray(value) ? value : String(value).split(',');
  }

  /** The whole number in [min, max] that a number or a string of digits stands for; NaN for anything else. */
  function wholeNumber(value, min, max) {
    var n = NaN;
    if (typeof value === 'number') n = value;
    else if (typeof value === 'string' && DIGITS.test(value.trim())) n = Number(value.trim());
    return Number.isInteger(n) && n >= min && n <= max ? n : NaN;
  }

  /** A score from 0 to 100 rounded to 3 decimals as the server rounds it (half to even), or null when it is not one. */
  function scoreNumber(value) {
    var n;
    if (typeof value === 'number') n = value;
    else {
      var text = String(value).trim();
      if (text.length > 16 || !UNSIGNED_DECIMAL.test(text)) return null;
      n = parseFloat(text);
    }
    if (!isFinite(n) || n < 0 || n > 100) return null;
    var scaled = n * 1000, floor = Math.floor(scaled), rest = scaled - floor;
    var rounded = rest > 0.5 ? floor + 1 : rest < 0.5 ? floor : (floor % 2 === 0 ? floor : floor + 1);
    return rounded / 1000;
  }

  /** The sort a value names: 'name' or 'score', null for the default 'updated', undefined for anything else. */
  function feedSort(value) {
    var text = String(value).trim().toLowerCase();
    if (text === 'updated') return null;
    return FEED_SORTS.indexOf(text) >= 0 ? text : undefined;
  }

  /** A score as the server writes it ("0.###"): at most 3 decimals, no trailing zeros. */
  function scoreText(n) {
    return n.toFixed(3).replace(/\.?0+$/, '');
  }

  /**
   * Filters in one spelling: { categories: sorted unique slugs, sources: ascending unique ids, limit: 1-999 or null
   * (1000 is the default and reads null), updatedWithin: days or null, minScore: number or null, verified: boolean,
   * sort: 'name', 'score' or null ('updated' is the default and reads null), valid }.
   * valid is false when the server would reject the request: an unknown category or sort, an id that is not a
   * positive whole number, more than 50 sources, or a number out of range. Such a value is left out of the result,
   * and a result that is not valid stays so when it is normalized again.
   */
  function feedNormalize(filters) {
    filters = filters || {};
    var valid = filters.valid !== false;

    var categories = [];
    listOf(filters.categories).forEach(function (value) {
      var text = String(value === null || value === undefined ? '' : value).trim();
      if (!text) return;
      var slug = categorySlug(text);
      if (CATEGORY_SLUGS.indexOf(slug) < 0) { valid = false; return; }
      if (categories.indexOf(slug) < 0) categories.push(slug);
    });
    categories.sort(); // code unit order, which is the server's ordinal order for these ASCII slugs

    var sources = [];
    listOf(filters.sources).forEach(function (value) {
      if (typeof value === 'string' && !value.trim()) return;
      var id = wholeNumber(value, 1, Number.MAX_SAFE_INTEGER);
      if (isNaN(id)) { valid = false; return; }
      if (sources.indexOf(id) < 0) sources.push(id);
    });
    sources.sort(function (a, b) { return a - b; });
    if (sources.length > FEED_MAX_SOURCES) valid = false;

    var limit = null;
    if (!isUnset(filters.limit)) {
      var l = wholeNumber(filters.limit, 1, FEED_MAX_LIMIT);
      if (isNaN(l)) valid = false;
      else if (l < FEED_MAX_LIMIT) limit = l;
    }

    var updatedWithin = null;
    if (!isUnset(filters.updatedWithin)) {
      var days = wholeNumber(filters.updatedWithin, 1, FEED_MAX_UPDATED_WITHIN);
      if (isNaN(days)) valid = false;
      else updatedWithin = days;
    }

    var minScore = null;
    if (!isUnset(filters.minScore)) {
      minScore = scoreNumber(filters.minScore);
      if (minScore === null) valid = false;
    }

    var sort = null;
    if (!isUnset(filters.sort)) {
      sort = feedSort(filters.sort);
      if (sort === undefined) { sort = null; valid = false; }
    }

    return {
      categories: categories,
      sources: sources,
      limit: limit,
      updatedWithin: updatedWithin,
      minScore: minScore,
      verified: filters.verified === true || filters.verified === 'true',
      sort: sort,
      valid: valid
    };
  }

  /** True when the feed is not the installer's default one: any filter, or an order other than the default. */
  function feedIsFiltered(filters) {
    var n = feedNormalize(filters);
    return n.categories.length > 0 || n.sources.length > 0 || n.limit !== null || n.updatedWithin !== null || n.minScore !== null || n.verified || n.sort !== null;
  }

  /**
   * CustomRepoQuery.CanonicalPath for these filters, e.g. "categories=apps,games_limit=1000_sources=3,12": names in
   * ordinal order, the limit always written, verified only when true, sort only when it is not the default.
   * '' when the filters are not valid.
   */
  function feedCanonical(filters) {
    var n = feedNormalize(filters);
    if (!n.valid) return '';
    var parts = [];
    if (n.categories.length) parts.push('categories=' + n.categories.join(','));
    parts.push('limit=' + (n.limit === null ? FEED_MAX_LIMIT : n.limit));
    if (n.minScore !== null) parts.push('minScore=' + scoreText(n.minScore));
    if (n.sort !== null) parts.push('sort=' + n.sort);
    if (n.sources.length) parts.push('sources=' + n.sources.join(','));
    if (n.updatedWithin !== null) parts.push('updatedWithin=' + n.updatedWithin);
    if (n.verified) parts.push('verified=true');
    return parts.join('_');
  }

  /**
   * The feed's absolute URL on this site: /custom/{installer}.json without filters, otherwise the path form
   * /custom/{installer}/{canonical}.json (never a query string: AltStore and SideStore drop the query when they
   * derive a source's identity). '' for an unknown installer or filters the server would reject.
   */
  function feedUrl(installer, filters) {
    if (!installerGet(installer)) return '';
    var n = feedNormalize(filters);
    if (!n.valid) return '';
    var base = window.location.origin + '/custom/' + installer;
    return feedIsFiltered(n) ? base + '/' + feedCanonical(n) + '.json' : base + '.json';
  }

  /**
   * The builder's state from its URL parameters: { installer: key or null, filters: normalized, dropped: names }.
   * A value the server would reject is dropped (the rest of a list is kept, and only the first 50 sources) and its
   * parameter name is listed in dropped, so the page can say so and rewrite its URL.
   */
  function feedFromParams(searchParams) {
    var p = toSearchParams(searchParams);
    var dropped = [];
    function raw(name) {
      var value = p.get(name);
      return value === null || value === undefined ? '' : String(value).trim();
    }

    var installer = null;
    var key = raw('installer').toLowerCase();
    if (key) {
      if (installerGet(key)) installer = key;
      else dropped.push('installer');
    }

    var categories = [], badCategory = false;
    if (raw('categories')) {
      raw('categories').split(',').forEach(function (part) {
        var slug = part.trim().toLowerCase();
        if (CATEGORY_SLUGS.indexOf(slug) >= 0) categories.push(slug);
        else badCategory = true;
      });
    }
    if (badCategory) dropped.push('categories');

    var sources = [], badSource = false;
    if (raw('sources')) {
      raw('sources').split(',').forEach(function (part) {
        var id = wholeNumber(part, 1, Number.MAX_SAFE_INTEGER);
        if (isNaN(id)) badSource = true;
        else if (sources.indexOf(id) < 0) sources.push(id);
      });
    }
    if (sources.length > FEED_MAX_SOURCES) {
      sources = sources.slice(0, FEED_MAX_SOURCES);
      badSource = true;
    }
    if (badSource) dropped.push('sources');

    function number(name, min, max) {
      if (!raw(name)) return null;
      var n = wholeNumber(raw(name), min, max);
      if (!isNaN(n)) return n;
      dropped.push(name);
      return null;
    }
    var limit = number('limit', 1, FEED_MAX_LIMIT);
    var updatedWithin = number('updatedWithin', 1, FEED_MAX_UPDATED_WITHIN);

    var minScore = null;
    if (raw('minScore')) {
      minScore = scoreNumber(raw('minScore'));
      if (minScore === null) dropped.push('minScore');
    }

    var verified = false;
    var flag = raw('verified').toLowerCase();
    if (flag === 'true' || flag === '1') verified = true;
    else if (flag && flag !== 'false' && flag !== '0') dropped.push('verified');

    var sort = null;
    if (raw('sort')) {
      sort = feedSort(raw('sort'));
      if (sort === undefined) { sort = null; dropped.push('sort'); }
    }

    return {
      installer: installer,
      filters: feedNormalize({ categories: categories, sources: sources, limit: limit, updatedWithin: updatedWithin, minScore: minScore, verified: verified, sort: sort }),
      dropped: dropped
    };
  }

  /** The builder's URL parameters for ui.setParams, as strings; anything not set is left out. */
  function feedToParams(installer, filters) {
    var n = feedNormalize(filters);
    var out = {};
    if (installerGet(installer)) out.installer = installer;
    if (n.categories.length) out.categories = n.categories.join(',');
    if (n.sources.length) out.sources = n.sources.join(',');
    if (n.limit !== null) out.limit = String(n.limit);
    if (n.updatedWithin !== null) out.updatedWithin = String(n.updatedWithin);
    if (n.minScore !== null) out.minScore = scoreText(n.minScore);
    if (n.verified) out.verified = 'true';
    if (n.sort !== null) out.sort = n.sort;
    return out;
  }

  /** "/builder?sources=12,15&categories=games": the builder opened with these filters and, when known, this installer. */
  function feedBuilderHref(filters, installer) {
    var values = feedToParams(installer, filters);
    var query = Object.keys(values).map(function (name) {
      return name + '=' + encodeURIComponent(values[name]).replace(/%2C/g, ',');
    }).join('&');
    return '/builder' + (query ? '?' + query : '');
  }

  /**
   * An "Add to {Installer}" link that hands the feed URL to the installer, or null when there is none to offer: the
   * installer has no add link (ESign, Scarlet), the URL is not http(s) or carries credentials, or it is not https for
   * Feather and KSign, which read the whole HTTPS URL after /source/ without decoding it.
   * opts: { cls (default 'btn btn-primary btn-sm'), scope (appended as visually hidden text) }. A click remembers the installer.
   */
  function feedAddLink(installer, value, opts) {
    opts = opts || {};
    var entry = installerGet(installer);
    if (!entry || !entry.scheme) return null;
    var url = safeUrl(value);
    if (!url) return null;
    var target = new URL(url);
    if (target.username || target.password) return null;
    if (entry.pathBased && !url.startsWith('https://')) return null;
    var link = el('a', { cls: opts.cls || 'btn btn-primary btn-sm', text: 'Add to ' + entry.label });
    if (opts.scope) link.appendChild(srOnly(' (' + opts.scope + ')'));
    // The generic DOM builder keeps href to http(s). This scheme comes from the fixed registry above.
    link.setAttribute('href', entry.scheme + (entry.pathBased ? url : encodeURIComponent(url)));
    link.setAttribute('data-add-installer', entry.key); // site.css gives every add link a 40 px high target
    link.addEventListener('click', function () { installerRemember(entry.key); });
    return link;
  }

  /** Builds an add-source link for installers with a documented import handler (see feedAddLink). */
  function repositoryAddLink(installer, value) {
    return feedAddLink(installer, value);
  }

  /* ---------- custom feeds: what a feed contains (HEAD and GET of the feed itself) ---------- */

  var FEED_TIMEOUT_MS = 20000;
  var FEED_EXCERPT_MAX = 4000, FEED_NAMES_MAX = 20;
  var NO_PUBLICATION = 'No publication yet'; // the title of the 503 a feed answers before the first catalog is published
  var FEED_ERROR_TITLES = { 400: 'Invalid request', 404: 'Not found', 429: 'Too many requests', 500: 'Server error', 503: 'Temporarily unavailable' };

  /** An IH.api.ApiError (api.js is loaded before this file; looked up when called, not while loading). */
  function apiError(status, title, detail, retryAfter, errors) {
    var ApiError = IH.api && IH.api.ApiError;
    if (typeof ApiError === 'function') return new ApiError(status, title, detail, retryAfter, errors);
    var e = new Error(detail || title);
    e.name = 'ApiError';
    e.status = status;
    e.title = title;
    e.detail = detail || '';
    e.retryAfter = retryAfter;
    e.errors = errors || null;
    return e;
  }

  function headerNumber(res, name) {
    var value = res.headers.get(name);
    return value !== null && value !== undefined && DIGITS.test(String(value).trim()) ? parseInt(String(value).trim(), 10) : null;
  }

  function feedProblem(res) {
    var type = res.headers.get('Content-Type') || '';
    var retryAfter = IH.api && typeof IH.api.parseRetryAfter === 'function' ? IH.api.parseRetryAfter(res.headers.get('Retry-After')) : null;
    var body = type.indexOf('json') >= 0
      ? Promise.resolve().then(function () { return res.json(); }).then(null, function () { return null; })
      : Promise.resolve(null);
    return body.then(function (problem) {
      problem = problem && typeof problem === 'object' ? problem : {};
      var title = typeof problem.title === 'string' && problem.title
        ? problem.title
        : FEED_ERROR_TITLES[res.status] || (res.status >= 500 ? 'Server error' : 'Request failed');
      return apiError(res.status, title, typeof problem.detail === 'string' ? problem.detail : '', retryAfter, problem.errors);
    });
  }

  /**
   * One request for a feed of this site with a 20 second timeout and the caller's AbortSignal; no automatic retry.
   * read(res, controller) turns a successful answer into the result (it may return a promise; the timeout covers it).
   * Rejects with an ApiError, or with the AbortError when the caller aborted.
   */
  function feedRequest(method, url, signal, read) {
    var target = safeUrl(url);
    if (!target || new URL(target).origin !== window.location.origin) {
      return Promise.reject(apiError(400, 'Invalid request', 'This is not a feed URL of this site.', null));
    }
    if (typeof window.fetch !== 'function' || typeof window.AbortController !== 'function') {
      return Promise.reject(apiError(0, 'Network error', 'Could not reach the server. Check your connection and try again.', null));
    }
    var ctrl = new window.AbortController();
    var timedOut = false;
    var timer = window.setTimeout(function () { timedOut = true; ctrl.abort(); }, FEED_TIMEOUT_MS);
    var forward = function () { ctrl.abort(); };
    if (signal) {
      if (signal.aborted) ctrl.abort();
      else signal.addEventListener('abort', forward, { once: true });
    }
    function cleanup() {
      window.clearTimeout(timer);
      if (signal) signal.removeEventListener('abort', forward);
    }
    return Promise.resolve().then(function () {
      return window.fetch(target, {
        method: method,
        headers: { 'Accept': 'application/json, application/problem+json' },
        credentials: 'same-origin',
        signal: ctrl.signal
      });
    }).then(function (res) {
      if (res.ok) return read(res, ctrl);
      return feedProblem(res).then(function (problem) { throw problem; });
    }).then(function (value) {
      cleanup();
      return value;
    }, function (err) {
      cleanup();
      if (err && err.name === 'ApiError') throw err;
      if (timedOut) throw apiError(0, 'Request timed out', 'The server took too long to answer. Try again.', null);
      if (err && err.name === 'AbortError') throw err;
      throw apiError(0, 'Network error', 'Could not reach the server. Check your connection and try again.', null);
    });
  }

  function feedHeaders(res) {
    var modified = Date.parse(res.headers.get('Last-Modified') || '');
    return {
      entries: headerNumber(res, 'X-Entries'),
      generation: res.headers.get('X-Generation') || null,
      lastModified: isNaN(modified) ? null : new Date(modified),
      bytes: headerNumber(res, 'Content-Length')
    };
  }

  /**
   * What a feed's headers say, from a HEAD request: { entries, generation, lastModified, bytes }, each null when the
   * server did not send it. Rejects with an ApiError.
   * A HEAD answer has no body, so a 503 cannot say by its title whether no catalog was published yet or the read only
   * failed just now. Its headers can: the server sends Retry-After with the failed read and not before the first
   * publication. A 503 with Retry-After is therefore final (the server asked for a wait, so nothing more is sent);
   * only for a 503 without it a GET reads the problem details. If that GET succeeds instead, its headers are the
   * answer and its body is not downloaded.
   */
  function feedInfo(url, signal) {
    return feedRequest('HEAD', url, signal, feedHeaders).then(null, function (err) {
      if (!err || err.name !== 'ApiError' || err.status !== 503 || err.title !== FEED_ERROR_TITLES[503]) throw err;
      if (err.retryAfter !== null && err.retryAfter !== undefined) throw err; // also for a wait of 0 seconds
      return feedRequest('GET', url, signal, function (res, ctrl) {
        var info = feedHeaders(res);
        ctrl.abort();
        return info;
      });
    });
  }

  /** Length of text in UTF-8 bytes. */
  function utf8Length(text) {
    var bytes = 0;
    for (var i = 0; i < text.length; i++) {
      var c = text.charCodeAt(i);
      if (c < 0x80) bytes += 1;
      else if (c < 0x800) bytes += 2;
      else if (c >= 0xD800 && c <= 0xDBFF && i + 1 < text.length && (text.charCodeAt(i + 1) & 0xFC00) === 0xDC00) { bytes += 4; i++; }
      else bytes += 3;
    }
    return bytes;
  }

  /**
   * A look into a feed, from a GET: { entries (X-Entries, else the length of its apps array, else null), bytes
   * (Content-Length, else the size of the text), names (the first 20 app names; [] when the format has no apps
   * array), excerpt (pretty-printed JSON, at most 4000 characters), truncated }. Rejects with an ApiError.
   */
  function feedPreview(url, signal) {
    return feedRequest('GET', url, signal, function (res) {
      return res.text().then(function (text) {
        text = String(text === null || text === undefined ? '' : text);
        var value = null, parsed = true;
        try { value = JSON.parse(text); } catch (e) { parsed = false; }
        var apps = parsed && value && Array.isArray(value.apps) ? value.apps : null;
        var names = [];
        for (var i = 0; apps && i < apps.length && names.length < FEED_NAMES_MAX; i++) {
          if (apps[i] && typeof apps[i].name === 'string') names.push(apps[i].name);
        }
        var entries = headerNumber(res, 'X-Entries');
        if (entries === null && apps) entries = apps.length;
        var bytes = headerNumber(res, 'Content-Length');
        if (bytes === null) bytes = utf8Length(text);
        var pretty = parsed ? JSON.stringify(value, null, 2) : text;
        var excerpt = pretty.slice(0, FEED_EXCERPT_MAX);
        // Never end on half of a surrogate pair.
        if (excerpt.length < pretty.length && /[\uD800-\uDBFF]$/.test(excerpt)) excerpt = excerpt.slice(0, -1);
        return { entries: entries, bytes: bytes, names: names, excerpt: excerpt, truncated: pretty.length > FEED_EXCERPT_MAX };
      });
    });
  }

  /* ---------- custom feeds: the "Add to installer" block, its dialog and the compact row actions ---------- */

  // Controllers of the blocks in the page, by their root element: one document listener keeps every block and row in
  // step with the remembered installer, however many rows a list has.
  var feedControllers = new WeakMap();
  var feedListening = false;

  function feedSync(key) {
    feedDialogsRetire(null); // dialogs of rows that are gone are not kept in step: they are removed
    var nodes = document.querySelectorAll('.feed-panel, .feed-quick');
    for (var i = 0; i < nodes.length; i++) {
      var controller = feedControllers.get(nodes[i]);
      if (controller) controller.sync(key);
    }
  }

  function feedListen() {
    if (feedListening) return;
    feedListening = true;
    document.addEventListener(INSTALLER_EVENT, function (ev) {
      feedSync(ev && ev.detail ? ev.detail.key : null);
    });
    // A page restored from the back-forward cache did not hear the event of the page the reader came back from, where
    // another installer may have been chosen: its blocks and rows are put in step with what is stored now.
    window.addEventListener('pageshow', function (ev) {
      if (ev && ev.persisted) feedSync(installerPreferred());
    });
  }

  function entriesText(n) {
    return 'This feed contains ' + n + ' app entr' + (n === 1 ? 'y' : 'ies') + '.';
  }

  /**
   * Added to the "empty" line of a feed limited to chosen sources: the two export rules that can leave such a feed
   * empty while the source's page lists apps. A feed carries one link per version (the catalog's preferred one), and
   * nothing from a source Offline longer than the freshness window. '' for a feed with no source filter. A caller
   * that knows the source lists no apps passes emptyNote: false to the block, since neither rule is the reason then.
   */
  var FEED_EMPTY_SOURCES_NOTE = ' A feed carries one link per version, so a version that another source also lists can appear under that source instead. A source that has been offline for a long time is left out of feeds.';
  function feedEmptyNote(filters) {
    var sources = feedNormalize(filters).sources;
    return sources && sources.length ? FEED_EMPTY_SOURCES_NOTE : '';
  }

  /**
   * The block behind ui.feeds.panel and ui.feeds.dialog: { node, render(), sync(key), setLive(on) }.
   * render() rebuilds the installer-dependent parts and checks the feed once; a block that is not live (its dialog is
   * closed) only notes an installer change and renders when it is shown.
   */
  function feedPanelController(opts) {
    opts = opts || {};
    var prefix = String(opts.idPrefix || 'feed');
    var filters = feedNormalize(opts.filters);
    var scope = opts.scope ? String(opts.scope) : 'published apps';
    var current = installerGet(opts.installer) ? opts.installer : (installerPreferred() || INSTALLERS[0].key);
    var live = true;
    var addLink = null;
    var pending = null, checks = 0;

    var select = el('select', { cls: 'form-select', attrs: { id: prefix + '-installer', 'data-feed-installer': true } },
      INSTALLERS.map(function (entry) { return el('option', { attrs: { value: entry.key }, text: entry.label }); }));
    select.value = current;
    var action = el('div', { cls: 'feed-action' });
    var help = el('p', { cls: 'feed-help' });
    var input = el('input', { cls: 'form-control font-monospace', attrs: { id: prefix + '-url', type: 'text', readonly: true, 'data-feed-url': true } });
    input.addEventListener('focus', function () { input.select(); });
    var copyBtn = copyButton(input, 'feed URL', 'btn btn-outline-primary');
    copyBtn.setAttribute('data-feed-copy', '');
    var count = opts.count === false ? null : el('p', { cls: 'feed-count d-none', attrs: { 'data-feed-count': true, role: 'status', 'aria-live': 'polite' } });
    var json = el('a', { attrs: { target: '_blank', rel: 'noopener noreferrer nofollow', 'data-feed-json': true } },
      ['Open feed JSON', ' ', icon('external-link', 'icon-inline'), srOnly('(opens in a new tab)')]);
    var builder = opts.builderLink === false ? null : el('a', { attrs: { 'data-feed-builder': true }, text: 'Customize in builder' });

    var node = el('div', { cls: 'feed-panel', attrs: { id: prefix + '-panel' } }, [
      el('p', { cls: 'feed-scope', text: 'Adds a feed with ' + scope + ' to your installer. It does not install an app.' }),
      el('div', { cls: 'feed-field' }, [el('label', { cls: 'form-label', attrs: { for: prefix + '-installer' }, text: 'Installer' }), select]),
      action,
      help,
      el('div', { cls: 'feed-field' }, [
        el('label', { cls: 'form-label', attrs: { for: prefix + '-url' }, text: 'Feed URL' }),
        el('div', { cls: 'feed-url' }, [input, copyBtn])
      ]),
      count,
      el('p', { cls: 'feed-links' }, [json, builder])
    ]);

    function setCount(state, text) {
      if (!count) return;
      count.setAttribute('data-state', state);
      count.textContent = text;
      count.classList.toggle('d-none', !text);
    }

    /** One HEAD of the feed. A check that was overtaken (installer changed, shown again) is aborted and ignored. */
    function check() {
      if (pending) pending.abort();
      pending = null;
      var mine = ++checks;
      if (!count) return;
      var url = input.value;
      if (!url || typeof window.AbortController !== 'function') { setCount('none', ''); return; }
      setCount('checking', 'Checking this feed…');
      var ctrl = pending = new window.AbortController();
      feedInfo(url, ctrl.signal).then(function (info) {
        if (mine !== checks) return;
        pending = null;
        if (info.entries === null) { setCount('unknown', ''); return; } // the count was not sent: say nothing, not zero
        if (info.entries === 0) {
          setCount('empty', 'This feed is currently empty. Some installers reject an empty feed.' + (opts.emptyNote === false ? '' : feedEmptyNote(filters)));
          if (addLink) { addLink.classList.remove('btn-primary'); addLink.classList.add('btn-outline-primary'); }
          return;
        }
        setCount('ok', entriesText(info.entries));
      }, function (err) {
        if (mine !== checks) return;
        pending = null;
        if (err && err.name === 'AbortError') { setCount('none', ''); return; }
        setCount('error', err && err.status === 503 && err.title === NO_PUBLICATION
          ? 'No catalog has been published yet.'
          : 'Could not check this feed right now.');
      });
    }

    function render() {
      var entry = installerGet(current);
      var url = feedUrl(current, filters);
      action.textContent = '';
      addLink = url ? feedAddLink(current, url, { cls: 'btn btn-primary feed-add', scope: scope }) : null;
      if (addLink) {
        addLink.setAttribute('data-feed-add', '');
        action.appendChild(addLink);
      } else if (!url) {
        action.appendChild(el('p', { cls: 'feed-invalid', text: 'These filters do not make a feed. Change them in the builder.' }));
      } else if (entry.scheme) {
        // The installer has an add link, but not for this address (Feather and KSign only take https).
        action.appendChild(el('p', { cls: 'feed-no-link', text: 'An add link for ' + entry.label + ' needs an https address. Copy the URL and add it in ' + entry.label + '.' }));
      } else {
        action.appendChild(el('p', { cls: 'feed-no-link', text: entry.label + ' has no add link. Copy the URL and add it in ' + entry.label + '.' }));
      }

      help.textContent = '';
      if (addLink) help.appendChild(document.createTextNode('Nothing opened? Copy the URL and add it in ' + entry.label + '. '));
      var steps = el('a', { text: 'Steps for ' + entry.label });
      steps.setAttribute('href', '/install#install-' + entry.key);
      help.appendChild(steps);

      input.value = url;
      copyBtn.disabled = !url;
      if (url) json.setAttribute('href', url);
      else json.removeAttribute('href');
      if (builder) builder.setAttribute('href', feedBuilderHref(filters, current));
      refreshIcons();
      check();
    }

    select.addEventListener('change', function () {
      if (!installerGet(select.value)) return;
      current = select.value;
      installerRemember(current);
      render();
    });

    var controller = {
      node: node,
      render: render,
      /** Follows the installer another control just remembered. */
      sync: function (key) {
        if (!installerGet(key) || key === current) return;
        current = key;
        select.value = key;
        if (live) render();
      },
      setLive: function (on) {
        live = !!on;
        if (!live && pending) { pending.abort(); pending = null; checks++; }
      }
    };
    feedControllers.set(node, controller);
    feedListen();
    return controller;
  }

  /**
   * The "Add to installer" block for a feed. opts: { filters, scope, idPrefix, installer?, builderLink?, count? }.
   * scope completes "Adds a feed with …"; idPrefix must be unique in the page. The feed is checked once now and after
   * each installer change.
   */
  function feedPanel(opts) {
    var controller = feedPanelController(opts);
    controller.render();
    return controller.node;
  }

  var DIALOG_FAILED = 'This dialog could not be opened. Reload the page and try again.';

  // The feed dialogs that have a modal in the document. Their ids come from idPrefix, and a list page builds its rows
  // again with the same prefixes, so a dialog must not outlive the control that opens it (see feedDialogsRetire).
  var feedDialogs = [];

  /**
   * Before a dialog is built, and when the remembered installer changes: removes the dialog of every control that left
   * the page, and any other dialog with the given idPrefix. Two elements with one id would make the new dialog's
   * labels and title name the older, hidden ones, and the closed dialog of a row that is gone would stay in the
   * document for the rest of the visit. A dialog that is open at that moment is removed when it has closed.
   */
  function feedDialogsRetire(prefix) {
    feedDialogs.slice().forEach(function (entry) {
      if (entry.prefix === prefix || entry.orphaned()) entry.retire();
    });
  }

  /**
   * The same block in a dialog, built on the first show(). Like the report dialog it is opened from script, so it
   * remembers the element that had focus and returns focus there when it closes (WCAG 2.4.3). show(opener) names
   * that element instead: Safari does not focus a button when it is clicked.
   * The dialog is kept between shows while its opener is in the page. It is disposed and removed when its opener has
   * left the page, or when another dialog with the same idPrefix is built; a later show() builds it again.
   * Without Bootstrap's script (it did not load) show() builds and requests nothing and says so in a toast.
   */
  function feedDialog(opts) {
    opts = opts || {};
    var prefix = String(opts.idPrefix || 'feed-dialog');
    var controller = null, modal = null, bsModal = null, opener = null;
    var returnTo = null;  // the opener of the last show(), kept after closing: when it has left the page, so may the dialog
    var open = false;     // from show() until 'hidden.bs.modal': Bootstrap is still working on the modal
    var doomed = false;   // retired while open: removed as soon as it has closed

    function destroy() {
      var at = feedDialogs.indexOf(entry);
      if (at >= 0) feedDialogs.splice(at, 1);
      if (!modal) return;
      controller.setLive(false);
      if (typeof bsModal.dispose === 'function') bsModal.dispose();
      if (modal.parentNode) modal.parentNode.removeChild(modal);
      controller = modal = bsModal = returnTo = null;
      open = doomed = false;
    }

    var entry = {
      prefix: prefix,
      orphaned: function () { return !!returnTo && !document.contains(returnTo); },
      /** A Modal is never disposed while it is shown or closing (its transition still uses it): then it goes on closing. */
      retire: function () {
        if (open) doomed = true;
        else destroy();
      }
    };

    function build() {
      feedDialogsRetire(prefix);
      controller = feedPanelController({
        filters: opts.filters, scope: opts.scope, idPrefix: prefix, installer: opts.installer, builderLink: opts.builderLink, count: opts.count,
        emptyNote: opts.emptyNote
      });
      var titleId = prefix + '-title';
      modal = el('div', { cls: 'modal fade feed-dialog', attrs: { tabindex: '-1', 'aria-labelledby': titleId, 'aria-modal': 'true', role: 'dialog' } }, [
        el('div', { cls: 'modal-dialog modal-dialog-centered modal-fullscreen-sm-down' }, [
          el('div', { cls: 'modal-content' }, [
            el('div', { cls: 'modal-header' }, [
              el('h2', { cls: 'modal-title h5', attrs: { id: titleId }, text: 'Add to your installer' }),
              el('button', { cls: 'btn-close', attrs: { type: 'button', 'data-bs-dismiss': 'modal', 'aria-label': 'Close' } })
            ]),
            el('div', { cls: 'modal-body' }, [controller.node]),
            el('div', { cls: 'modal-footer' }, [
              el('button', { cls: 'btn btn-outline-secondary', attrs: { type: 'button', 'data-bs-dismiss': 'modal' }, text: 'Close' })
            ])
          ])
        ])
      ]);
      document.body.appendChild(modal);
      bsModal = new window.bootstrap.Modal(modal); // show() has checked that it is there
      feedDialogs.push(entry);
      modal.addEventListener('hidden.bs.modal', function () {
        open = false;
        controller.setLive(false);
        var target = opener;
        opener = null;
        if (target && target !== document.body && document.contains(target) && typeof target.focus === 'function') target.focus();
        if (doomed || entry.orphaned()) destroy();
      });
    }

    return {
      show: function (from) {
        var bs = window.bootstrap;
        if (!bs || typeof bs.Modal !== 'function') {
          // Nothing is built, so nothing half-made is left for the next attempt, and the feed is not requested.
          toast(DIALOG_FAILED, 'error');
          announce(DIALOG_FAILED);
          return;
        }
        if (doomed) return; // still on screen or closing, and replaced by another dialog: the next show() builds anew
        opener = returnTo = from && from.nodeType === 1 ? from : document.activeElement;
        if (!modal) build();
        open = true;
        controller.setLive(true);
        controller.render();
        bsModal.show();
      }
    };
  }

  /**
   * Compact feed actions for a row (div.feed-quick). opts: { filters, scope, name, idPrefix, direct }.
   * With direct and a remembered installer that has an add link: "Add to {Installer}" plus "More"; otherwise one
   * "Add feed" button. The button opens ui.feeds.dialog. The row follows the remembered installer ('ih:installer').
   */
  function feedQuick(opts) {
    opts = opts || {};
    var prefix = String(opts.idPrefix || 'feed-quick');
    var name = opts.name ? String(opts.name) : '';
    var label = document.createTextNode('');
    var hidden = srOnly('');
    var more = el('button', { cls: 'btn btn-outline-primary btn-sm', attrs: { type: 'button', 'data-feed-more': true, 'aria-haspopup': 'dialog' } }, [label, hidden]);
    var node = el('div', { cls: 'feed-quick' }, [more]);
    var link = null, shown;
    var dialog = null;

    more.addEventListener('click', function () {
      dialog = dialog || feedDialog({ filters: opts.filters, scope: opts.scope, idPrefix: prefix + '-dialog', emptyNote: opts.emptyNote });
      dialog.show(more);
    });

    /** Keeps the "More"/"Add feed" button (a dialog may return focus to it) and replaces the link only when it changes. */
    function render() {
      var preferred = opts.direct === true ? installerGet(installerPreferred()) : null;
      var key = preferred && preferred.scheme ? preferred.key : null;
      if (key === shown) return;
      var next = key ? feedAddLink(key, feedUrl(key, opts.filters), { cls: 'btn btn-primary btn-sm', scope: name || opts.scope }) : null;
      if (link) node.removeChild(link);
      link = next;
      shown = next ? key : null;
      if (link) {
        link.setAttribute('data-feed-add', '');
        node.insertBefore(link, more);
      }
      label.textContent = link ? 'More' : 'Add feed';
      hidden.textContent = !name ? '' : link ? ' ways to add ' + name : ': ' + name;
      more.className = link ? 'btn btn-outline-secondary btn-sm' : 'btn btn-outline-primary btn-sm';
    }

    render();
    feedControllers.set(node, { sync: render });
    feedListen();
    return node;
  }

  /* ---------- choosing among variants and comparing hashes ---------- */

  /**
   * The variant to show first: the one with wantedId when it exists; otherwise publisher-verified ones first, then
   * unmodified builds without a channel, then the one most sources list, then the newest release, then the lowest id.
   * null for an empty list.
   */
  function pickVariant(variants, wantedId) {
    if (!Array.isArray(variants) || !variants.length) return null;
    if (!isUnset(wantedId)) {
      for (var i = 0; i < variants.length; i++) if (String(variants[i].id) === String(wantedId)) return variants[i];
    }
    function plain(v) { return v.modification !== 'Modified' && isUnset(v.channel) ? 0 : 1; }
    function sources(v) { return Array.isArray(v.sourceIds) ? v.sourceIds.length : 0; }
    function released(v) { var d = toDate(v.latestReleaseDate); return d ? d.getTime() : -Infinity; }
    function order(a, b) { return a < b ? -1 : a > b ? 1 : 0; }
    return variants.slice().sort(function (a, b) {
      return order(a.verified === true ? 0 : 1, b.verified === true ? 0 : 1)
        || order(plain(a), plain(b))
        || order(sources(b), sources(a))
        || order(released(b), released(a))
        || order(Number(a.id), Number(b.id));
    })[0];
  }

  /**
   * Whether the links of one version name the same file: 'unknown' with fewer than two links or any link without a
   * SHA-256; otherwise 'claimed-same' / 'claimed-differ', or 'observed-same' / 'observed-differ' when Sideload observed
   * every hash itself. Hashes are compared without regard to case.
   */
  function hashAgreement(downloads) {
    if (!Array.isArray(downloads) || downloads.length < 2) return 'unknown';
    var hashes = [];
    var observed = true;
    for (var i = 0; i < downloads.length; i++) {
      var d = downloads[i] || {};
      if (typeof d.sha256 !== 'string' || !d.sha256.trim()) return 'unknown';
      hashes.push(d.sha256.trim().toLowerCase());
      if (d.sha256Observed !== true) observed = false;
    }
    var same = hashes.every(function (h) { return h === hashes[0]; });
    return (observed ? 'observed-' : 'claimed-') + (same ? 'same' : 'differ');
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

  /* ---------- sticky action bars ---------- */

  /**
   * Keeps --ih-sticky-actions-h at the real height of the page's .sticky-actions bar. The bar grows when its buttons
   * wrap on a narrow screen, and the room that .has-sticky-actions reserves (page padding, scroll padding for focused
   * controls, toasts) must always clear it. A hidden bar leaves the stylesheet's default in place.
   */
  function initStickyActions() {
    if (typeof window.ResizeObserver !== 'function') return;
    var bars = document.querySelectorAll('.sticky-actions');
    if (!bars.length) return;
    var root = document.documentElement;
    var observer = new window.ResizeObserver(function () {
      var height = 0;
      for (var i = 0; i < bars.length; i++) height = Math.max(height, Math.ceil(bars[i].getBoundingClientRect().height));
      if (height > 0) root.style.setProperty('--ih-sticky-actions-h', height + 'px');
      else root.style.removeProperty('--ih-sticky-actions-h');
    });
    for (var j = 0; j < bars.length; j++) observer.observe(bars[j]);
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
    releaseTime: releaseTime,
    exactTime: exactTime,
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
    rightsBadge: rightsBadge,
    labelLegend: labelLegend,
    modificationLabel: modificationLabel,
    channelLabel: channelLabel,
    qualityText: qualityText,
    appCard: appCard,
    categorySlug: categorySlug,
    params: params,
    setParams: setParams,
    idFromPath: idFromPath,
    sourcesState: {
      read: sourcesStateRead,
      remember: sourcesStateRemember,
      returnHref: sourcesStateReturnHref
    },
    copy: copy,
    copyField: copyField,
    installers: {
      all: INSTALLERS,
      get: installerGet,
      label: installerLabel,
      preferred: installerPreferred,
      remember: installerRemember,
      forget: installerForget,
      ordered: installerOrdered
    },
    feeds: {
      MAX_LIMIT: FEED_MAX_LIMIT,
      MAX_SOURCES: FEED_MAX_SOURCES,
      MAX_UPDATED_WITHIN: FEED_MAX_UPDATED_WITHIN,
      normalize: feedNormalize,
      isFiltered: feedIsFiltered,
      canonical: feedCanonical,
      url: feedUrl,
      fromParams: feedFromParams,
      toParams: feedToParams,
      builderHref: feedBuilderHref,
      addLink: feedAddLink,
      info: feedInfo,
      emptyNote: feedEmptyNote,
      preview: feedPreview,
      panel: feedPanel,
      dialog: feedDialog,
      quick: feedQuick
    },
    repositoryAddLink: repositoryAddLink,
    pickVariant: pickVariant,
    hashAgreement: hashAgreement,
    reportDialog: reportDialog
  };
  IH.fmt = fmt;

  $(function () {
    initTheme();
    initNav();
    initStickyActions();
    refreshIcons();
  });
})(window, document, window.jQuery);
