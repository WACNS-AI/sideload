/* IPAHub admin core: API client, session gate, shell (nav, user menu, theme), DOM builders, tables, paging, dialogs.
   Security rules (AGENTS.md, spec §14): DOM is built with createElement/textContent only. No HTML strings, no inline
   handlers or styles. Secrets are never stored or logged. URLs from upstream are shown as text, never as links. */
(function (window, document, $) {
  'use strict';

  var C = window.IHContract;
  var DASH = '—';
  var state = { me: null, csrf: null, page: null, initialized: false };
  var uid = 0;

  // ---------------------------------------------------------------- DOM builders

  function nextId(prefix) { uid += 1; return (prefix || 'ih') + '-' + uid; }

  /** Safe href/src: same-origin paths, fragments, or absolute http(s). Anything else becomes "#". */
  function safeUrl(value) {
    var v = String(value);
    if (v.charAt(0) === '#') return v;
    if (v.charAt(0) === '/' && v.charAt(1) !== '/' && v.charAt(1) !== '\\') return v;
    if (/^https?:\/\//i.test(v)) return v;
    return '#';
  }

  function appendChildren(node, children) {
    for (var i = 0; i < children.length; i++) {
      var c = children[i];
      if (c === null || c === undefined || c === false) continue;
      if (Array.isArray(c)) { appendChildren(node, c); continue; }
      node.appendChild(c instanceof window.Node ? c : document.createTextNode(String(c)));
    }
    return node;
  }

  /** h('button', { class: 'btn', type: 'button', text: 'Save' }, child...). Refuses on* handlers, style and HTML. */
  function h(tag, props) {
    var node = document.createElement(tag);
    if (props) {
      Object.keys(props).forEach(function (k) {
        var v = props[k];
        if (v === undefined || v === null || v === false) return;
        if (/^on/i.test(k) || k === 'style' || /html/i.test(k)) throw new Error('Refusing unsafe property: ' + k);
        if (k === 'class') node.className = Array.isArray(v) ? v.filter(Boolean).join(' ') : String(v);
        else if (k === 'text') node.textContent = String(v);
        else if (k === 'value') node.value = String(v);
        else if (k === 'checked') node.checked = !!v;
        else if (k === 'href' || k === 'src' || k === 'action') node.setAttribute(k, safeUrl(v));
        else if (k === 'dataset') Object.keys(v).forEach(function (d) { node.dataset[d] = String(v[d]); });
        else node.setAttribute(k, v === true ? '' : String(v));
      });
    }
    return appendChildren(node, Array.prototype.slice.call(arguments, 2));
  }

  function icon(name, extraClass) {
    var lib = window.lucide;
    if (!lib || !lib.icons || !lib.icons[name]) return null;
    return lib.createElement(lib.icons[name], { 'class': 'ih-icon' + (extraClass ? ' ' + extraClass : ''), 'aria-hidden': 'true', focusable: 'false' });
  }

  function none(label) {
    return h('span', { 'class': 'ih-none' }, h('span', { 'aria-hidden': 'true', text: DASH }), h('span', { 'class': 'visually-hidden', text: label || 'Not available' }));
  }

  function clear(node) { while (node.firstChild) node.removeChild(node.firstChild); return node; }
  function replace(node) { clear(node); return appendChildren(node, Array.prototype.slice.call(arguments, 1)); }
  function byId(id) { return document.getElementById(id); }

  // ---------------------------------------------------------------- formatting

  function isBlank(v) { return v === null || v === undefined || v === ''; }

  function fmtDate(value) {
    if (isBlank(value)) return none();
    var d = new Date(value);
    if (isNaN(d.getTime())) return h('span', { text: String(value) });
    var iso = d.toISOString();
    return h('time', { datetime: iso, title: iso.replace('.000Z', 'Z') + ' (UTC)', text: d.toLocaleString(undefined, { dateStyle: 'medium', timeStyle: 'short' }) });
  }

  function fmtNumber(n) {
    if (isBlank(n)) return none();
    return h('span', { 'class': 'ih-num', text: Number(n).toLocaleString() });
  }

  function bytesText(n) {
    var units = ['B', 'KiB', 'MiB', 'GiB', 'TiB', 'PiB'];
    var v = Number(n); var u = 0;
    while (Math.abs(v) >= 1024 && u < units.length - 1) { v /= 1024; u += 1; }
    return (u === 0 ? String(v) : v.toFixed(v >= 100 ? 0 : 1)) + ' ' + units[u];
  }

  function fmtBytes(n) {
    if (isBlank(n)) return none();
    return h('span', { 'class': 'ih-num', title: Number(n).toLocaleString() + ' bytes', text: bytesText(n) });
  }

  function durationText(seconds) {
    var s = Math.max(0, Math.round(Number(seconds)));
    if (s < 60) return s + ' s';
    var m = Math.floor(s / 60);
    if (m < 60) return m + ' min';
    var hrs = Math.floor(m / 60);
    if (hrs < 24) return hrs + ' h ' + (m % 60) + ' min';
    var days = Math.floor(hrs / 24);
    return days + ' d ' + (hrs % 24) + ' h';
  }

  function fmtDuration(seconds) {
    if (isBlank(seconds)) return none();
    return h('span', { 'class': 'ih-num', title: Math.round(Number(seconds)).toLocaleString() + ' seconds', text: durationText(seconds) });
  }

  function fmtPercent(p) {
    if (isBlank(p)) return none();
    return h('span', { 'class': 'ih-num', text: Number(p).toFixed(1) + ' %' });
  }

  function fmtScore(score) {
    if (isBlank(score)) return none('No score yet');
    return h('span', { 'class': 'ih-num', text: Number(score).toFixed(0) });
  }

  /** Spec §14: never show signed query credentials. Same rule as UrlCanonicalizer.Redact (query replaced by "?…"). */
  function redactUrl(url) {
    if (isBlank(url)) return '';
    var s = String(url);
    var q = s.search(/[?#]/);
    if (q < 0) return s;
    return s.slice(0, q) + (s.charAt(q) === '?' ? '?…' : '');
  }

  /** A URL shown as text (never a clickable link: upstream URLs are untrusted). */
  function urlText(url, alreadyRedacted) {
    if (isBlank(url)) return none();
    var shown = alreadyRedacted ? String(url) : redactUrl(url);
    return h('code', { 'class': 'ih-url', text: shown });
  }

  function hashText(hash) {
    if (isBlank(hash)) return none();
    return h('code', { 'class': 'ih-hash', text: String(hash) });
  }

  var badgeKinds = {
    success: ['Active', 'Permitted', 'PublisherVerified', 'Succeeded', 'Passed', 'Available', 'Current', 'Approved', 'Resolved', 'Enabled', 'Verified', 'Eligible', 'Original', 'Publishable', 'Changed'],
    info: ['PendingApproval', 'Discovered', 'Validating', 'PendingReview', 'Pending', 'Building', 'Validated', 'CommunityReviewed', 'OpenSource', 'PublisherClaimed', 'NotModified', 'Unchanged'],
    warning: ['Degraded', 'Unknown', 'Restricted', 'Failed', 'Expired', 'RolledBack', 'Open', 'Warning', 'Major', 'Unreviewed', 'Modified', 'Unverified', 'Leased', 'Merged', 'NotPublishable', 'TransientFailure'],
    danger: ['Offline', 'Quarantined', 'Blocked', 'Revoked', 'Dead', 'Unavailable', 'Rejected', 'Critical', 'Conflicting', 'TakenDown', 'Excluded', 'PermanentFailure'],
    secondary: ['Disabled', 'Retired', 'Cancelled', 'Superseded', 'Duplicate', 'Dismissed', 'Absent']
  };

  function badgeKind(value) {
    var v = String(value);
    var kinds = Object.keys(badgeKinds);
    for (var i = 0; i < kinds.length; i++) if (badgeKinds[kinds[i]].indexOf(v) >= 0) return kinds[i];
    return 'secondary';
  }

  /** Status badge. The text always carries the meaning; color is only reinforcement (WCAG 1.4.1). */
  function badge(value, label) {
    if (isBlank(value)) return none();
    return h('span', { 'class': 'badge ih-badge ih-badge-' + badgeKind(value), text: label ? label + ': ' + value : humanize(value) });
  }

  /** "PendingApproval" -> "Pending Approval". Product names (source formats) are kept as they are. */
  function humanize(value) {
    var v = String(value);
    if (C.sourceFormats.indexOf(v) >= 0) return v;
    return v.replace(/([a-z])([A-Z])/g, '$1 $2');
  }

  function definitionList(pairs) {
    var dl = h('dl', { 'class': 'ih-dl' });
    pairs.forEach(function (p) {
      if (!p) return;
      var value = p[1];
      dl.appendChild(h('div', { 'class': 'ih-dl-row' }, h('dt', { text: p[0] }), h('dd', null, isBlank(value) ? none() : value)));
    });
    return dl;
  }

  /** Long upstream or server text, shown verbatim and safely. */
  function preText(text) {
    if (isBlank(text)) return none();
    return h('pre', { 'class': 'ih-pre', text: String(text) });
  }

  function prettyJson(text) {
    if (isBlank(text)) return none();
    try { return preText(JSON.stringify(JSON.parse(text), null, 2)); } catch (e) { return preText(text); }
  }

  function details(summary, content) {
    return h('details', { 'class': 'ih-details' }, h('summary', { text: summary }), content);
  }

  // ---------------------------------------------------------------- API client

  function ApiError(status, problem, correlationId, retryAfter) {
    var p = problem && typeof problem === 'object' ? problem : {};
    this.name = 'ApiError';
    this.status = status;
    this.title = p.title || defaultTitle(status);
    this.detail = p.detail || null;
    this.errors = p.errors && typeof p.errors === 'object' ? p.errors : null;
    this.correlationId = correlationId || null;
    this.retryAfter = retryAfter || null;
    this.body = problem === undefined ? null : problem;
    this.message = this.title + (this.detail ? ': ' + this.detail : '');
  }
  ApiError.prototype = Object.create(Error.prototype);
  ApiError.prototype.constructor = ApiError;

  function defaultTitle(status) {
    switch (status) {
      case 0: return 'The server could not be reached';
      case 400: return 'The request was not valid';
      case 401: return 'You are signed out';
      case 403: return 'Your role does not allow this';
      case 404: return 'Not found';
      case 409: return 'Someone else changed this first';
      case 429: return 'Too many requests';
      case 503: return 'The service is temporarily unavailable';
      default: return 'Something went wrong (HTTP ' + status + ')';
    }
  }

  function buildUrl(path, query) {
    var url = C.apiBase + path;
    if (!query) return url;
    var params = new window.URLSearchParams();
    Object.keys(query).forEach(function (k) {
      var v = query[k];
      if (isBlank(v)) return;
      params.append(k, String(v));
    });
    var qs = params.toString();
    return qs ? url + (url.indexOf('?') >= 0 ? '&' : '?') + qs : url;
  }

  /** api('GET', '/admin/sources', { query: {...} }) or api('POST', path, { body: {...} }). Resolves to the JSON body or null. */
  function api(method, path, opts) {
    var o = opts || {};
    var headers = { 'Accept': 'application/json, application/problem+json' };
    var init = { method: method, headers: headers, credentials: 'same-origin', cache: 'no-store', redirect: 'error' };
    if (o.body !== undefined) {
      headers['Content-Type'] = 'application/json';
      init.body = JSON.stringify(o.body);
    }
    if (method !== 'GET' && method !== 'HEAD') {
      var token = state.me ? state.me.csrfToken : state.csrf;
      if (token) headers[C.csrfHeader] = token;
    }
    return window.fetch(buildUrl(path, o.query), init).then(function (resp) {
      var cid = resp.headers.get(C.correlationHeader);
      return resp.text().then(function (text) {
        var data = null;
        if (text) {
          try { data = JSON.parse(text); } catch (e) { data = null; }
        }
        if (!resp.ok) {
          var err = new ApiError(resp.status, data, cid, resp.headers.get('Retry-After'));
          if (resp.status === 401 && !o.allow401) sessionEnded();
          if (resp.status === 403 && data && data.code === C.passwordChangeRequiredCode) toAccountPage();
          throw err;
        }
        return data;
      });
    }, function () {
      throw new ApiError(0, { detail: 'Check your connection and try again.' }, null, null);
    });
  }

  /** Inline RFC 9457 problem details (title, detail, field errors, correlation id). */
  function problemNode(err) {
    var e = err instanceof ApiError ? err : new ApiError(-1, { title: 'Unexpected error', detail: err && err.message ? String(err.message) : null });
    var box = h('div', { 'class': 'alert alert-danger ih-problem', role: 'alert' },
      h('p', { 'class': 'fw-semibold mb-1', text: e.title }),
      e.detail ? h('p', { 'class': 'mb-1', text: e.detail }) : null);
    if (e.status === 403 && !e.detail) box.appendChild(h('p', { 'class': 'mb-1', text: 'Ask an owner if you need this permission.' }));
    if (e.status === 429 && e.retryAfter) box.appendChild(h('p', { 'class': 'mb-1', text: 'Try again in ' + e.retryAfter + ' seconds.' }));
    if (e.errors) {
      var ul = h('ul', { 'class': 'mb-1' });
      Object.keys(e.errors).forEach(function (field) {
        var msgs = Array.isArray(e.errors[field]) ? e.errors[field] : [e.errors[field]];
        msgs.forEach(function (m) { ul.appendChild(h('li', null, field ? h('span', { 'class': 'fw-semibold', text: field + ': ' }) : null, String(m))); });
      });
      box.appendChild(ul);
    }
    if (e.correlationId) box.appendChild(h('p', { 'class': 'small mb-0 ih-muted', text: 'Reference: ' + e.correlationId }));
    return box;
  }

  // ---------------------------------------------------------------- states, flash

  function loadingNode(text) {
    return h('div', { 'class': 'ih-state', role: 'status' },
      h('span', { 'class': 'spinner-border spinner-border-sm', 'aria-hidden': 'true' }),
      h('span', { text: text || 'Loading…' }));
  }

  function emptyNode(text) {
    return h('div', { 'class': 'ih-state ih-empty' }, icon('Inbox'), h('span', { text: text || 'Nothing to show.' }));
  }

  function errorNode(err, retry) {
    var wrap = h('div', { 'class': 'ih-error' }, problemNode(err));
    if (retry) {
      var btn = h('button', { type: 'button', 'class': 'btn btn-outline-secondary btn-sm' }, icon('RefreshCw'), ' Try again');
      $(btn).on('click', retry);
      wrap.appendChild(btn);
    }
    return wrap;
  }

  function flash(message, kind) {
    var region = byId('ih-flash');
    if (!region) return;
    var k = kind || 'success';
    var close = h('button', { type: 'button', 'class': 'btn-close', 'aria-label': 'Dismiss message' });
    var item = h('div', { 'class': 'alert alert-' + k + ' alert-dismissible ih-flash-item' }, h('span', { text: message }), close);
    $(close).on('click', function () { item.remove(); });
    region.appendChild(item);
    if (k === 'success' || k === 'info') window.setTimeout(function () { item.remove(); }, 8000);
  }

  // ---------------------------------------------------------------- must change password

  /** True while the signed-in user has to choose a new password (MeDto.mustChangePassword): only the account page works. */
  function mustChangePassword() { return !!(state.me && state.me.mustChangePassword); }

  /** Sends a session that must change its password to the account page (the server refuses everything else). */
  function toAccountPage() {
    if (state.page && state.page.id === 'account') return false;
    window.location.replace(C.accountPage);
    return true;
  }

  // ---------------------------------------------------------------- roles

  function can(policy) {
    if (!state.me) return false;
    if (policy === 'signedIn') return true;
    var allowed = C.policies[policy];
    if (!allowed) return false;
    var roles = state.me.roles || [];
    for (var i = 0; i < roles.length; i++) if (allowed.indexOf(roles[i]) >= 0) return true;
    return false;
  }

  // ---------------------------------------------------------------- tables and paging

  /** columns: [{ header, render(row) -> Node|string|null, className, rowHeader }] */
  function dataTable(opts) {
    var columns = opts.columns;
    var thead = h('thead', null, h('tr', null, columns.map(function (c) {
      return h('th', { scope: 'col', 'class': c.headerClass || c.className || null }, c.headerNode || c.header);
    })));
    var tbody = h('tbody', null, opts.rows.map(function (row) {
      var tr = h('tr', opts.rowAttrs ? opts.rowAttrs(row) : null);
      columns.forEach(function (c) {
        var v = c.render(row);
        tr.appendChild(h(c.rowHeader ? 'th' : 'td', { scope: c.rowHeader ? 'row' : null, 'class': c.className || null }, isBlank(v) ? none() : v));
      });
      return tr;
    }));
    return h('div', { 'class': 'table-responsive ih-table-wrap' },
      h('table', { 'class': 'table table-hover align-middle ih-table' + (opts.compact ? ' table-sm' : '') },
        opts.caption ? h('caption', { 'class': 'visually-hidden', text: opts.caption }) : null, thead, tbody));
  }

  /**
   * Cursor-paged list (spec §12). mode "pages": previous/next. mode "append": "Load more" accumulates pages so a
   * client-side filter can run over everything loaded.
   * opts: { container, fetch(cursor) -> Promise<Page>, render(items, all) -> Node, emptyText, filter(item) -> bool, mode, noun }
   */
  function pagedView(opts) {
    var container = opts.container;
    var mode = opts.mode || 'pages';
    var stack = [null];
    var index = 0;
    var loaded = [];
    var nextCursor = null;
    var seq = 0;
    var ready = false;

    function draw() {
      var items = opts.filter ? loaded.filter(opts.filter) : loaded;
      var body = items.length ? opts.render(items) : emptyNode(loaded.length && opts.filter ? 'Nothing matches the filter in the loaded entries.' : opts.emptyText);
      var nav = h('nav', { 'class': 'ih-pager', 'aria-label': (opts.noun || 'Results') + ' pages' });
      if (mode === 'pages') {
        var prev = h('button', { type: 'button', 'class': 'btn btn-outline-secondary btn-sm', disabled: index === 0 }, icon('ChevronLeft'), ' Previous');
        var next = h('button', { type: 'button', 'class': 'btn btn-outline-secondary btn-sm', disabled: !nextCursor }, 'Next ', icon('ChevronRight'));
        $(prev).on('click', function () { if (index > 0) { index -= 1; load(); } });
        $(next).on('click', function () { if (nextCursor) { stack[index + 1] = nextCursor; stack.length = index + 2; index += 1; load(); } });
        appendChildren(nav, [prev, h('span', { 'class': 'ih-muted small', text: 'Page ' + (index + 1) }), next]);
      } else {
        nav.appendChild(h('span', { 'class': 'ih-muted small', text: (opts.filter ? items.length + ' shown of ' : '') + loaded.length + ' loaded' }));
        if (nextCursor) {
          var more = h('button', { type: 'button', 'class': 'btn btn-outline-secondary btn-sm' }, 'Load more');
          $(more).on('click', function () { load(true); });
          nav.appendChild(more);
        }
      }
      replace(container, body, nav);
    }

    function load(appendMore) {
      var my = ++seq;
      var cursor = mode === 'pages' ? stack[index] : (appendMore ? nextCursor : null);
      if (!appendMore) replace(container, loadingNode(opts.loadingText));
      container.setAttribute('aria-busy', 'true');
      return opts.fetch(cursor).then(function (page) {
        if (my !== seq) return;
        container.removeAttribute('aria-busy');
        var items = page && Array.isArray(page.items) ? page.items : [];
        loaded = appendMore ? loaded.concat(items) : items;
        nextCursor = page ? page.nextCursor || null : null;
        ready = true;
        draw();
      }, function (err) {
        if (my !== seq) return;
        container.removeAttribute('aria-busy');
        if (appendMore) { flash(err.message || 'Could not load more.', 'danger'); return; }
        replace(container, errorNode(err, function () { load(); }));
      });
    }

    return {
      reload: function () { stack = [null]; index = 0; loaded = []; nextCursor = null; return load(); },
      refresh: function () { return mode === 'pages' ? load() : this.reload(); },
      redraw: function () { if (ready) draw(); },
      items: function () { return loaded; }
    };
  }

  /** Simple list (endpoints returning arrays): loading, error with retry, empty, optional client filter. */
  function listView(opts) {
    var container = opts.container;
    var items = [];
    var seq = 0;
    var ready = false;
    function draw() {
      var shown = opts.filter ? items.filter(opts.filter) : items;
      replace(container, shown.length ? opts.render(shown) : emptyNode(items.length && opts.filter ? 'Nothing matches the filter.' : opts.emptyText));
    }
    function load() {
      var my = ++seq;
      replace(container, loadingNode(opts.loadingText));
      container.setAttribute('aria-busy', 'true');
      return opts.fetch().then(function (data) {
        if (my !== seq) return;
        container.removeAttribute('aria-busy');
        items = Array.isArray(data) ? data : [];
        ready = true;
        draw();
      }, function (err) {
        if (my !== seq) return;
        container.removeAttribute('aria-busy');
        replace(container, errorNode(err, load));
      });
    }
    return { reload: load, redraw: function () { if (ready) draw(); }, items: function () { return items; } };
  }

  function fillSelect(select, values, opts) {
    var o = opts || {};
    clear(select);
    if (o.anyLabel !== undefined) select.appendChild(h('option', { value: '', text: o.anyLabel }));
    values.forEach(function (v) {
      var value = typeof v === 'object' ? v.value : v;
      var label = typeof v === 'object' ? (v.label || v.value) : humanize(v);
      select.appendChild(h('option', { value: value, text: label }));
    });
    if (o.selected !== undefined) select.value = o.selected;
    return select;
  }

  function formValues(form) {
    var out = {};
    $(form).find('input[name], select[name], textarea[name]').each(function () {
      if (this.type === 'checkbox') out[this.name] = this.checked;
      else out[this.name] = String(this.value).trim();
    });
    return out;
  }

  function button(label, opts) {
    var o = opts || {};
    var btn = h('button', { type: o.type || 'button', 'class': 'btn btn-sm ' + (o.variant || 'btn-outline-secondary') + (o.className ? ' ' + o.className : ''), 'aria-label': o.ariaLabel || null, disabled: !!o.disabled },
      o.icon ? icon(o.icon) : null, o.icon ? ' ' : null, label);
    if (o.onClick) $(btn).on('click', o.onClick);
    return btn;
  }

  // ---------------------------------------------------------------- dialogs

  function optionList(f) {
    return (f.options || []).map(function (o) {
      return typeof o === 'object' ? o : { value: o, label: humanize(o) };
    });
  }

  function buildField(f, base) {
    var id = base + '-' + f.name;
    var helpId = f.help ? id + '-help' : null;
    var errId = id + '-err';
    var describedBy = [helpId, errId].filter(Boolean).join(' ');
    var control;
    var wrap;
    var labelText = f.label + (f.required ? '' : (f.optionalHint === false ? '' : ' (optional)'));
    var err = h('div', { 'class': 'invalid-feedback', id: errId });
    var help = f.help ? h('div', { 'class': 'form-text', id: helpId, text: f.help }) : null;
    var checks = [];

    if (f.type === 'checkbox') {
      control = h('input', { 'class': 'form-check-input', type: 'checkbox', id: id, name: f.name, 'aria-describedby': describedBy, checked: !!f.value });
      wrap = h('div', { 'class': 'form-check mb-3' }, control, h('label', { 'class': 'form-check-label', 'for': id, text: f.label }), help, err);
    } else if (f.type === 'checkboxes') {
      var legend = h('legend', { 'class': 'form-label fs-6', text: labelText });
      wrap = h('fieldset', { 'class': 'mb-3', 'aria-describedby': describedBy }, legend);
      optionList(f).forEach(function (o, i) {
        var cid = id + '-' + i;
        var cb = h('input', { 'class': 'form-check-input', type: 'checkbox', id: cid, value: o.value, checked: (f.value || []).indexOf(o.value) >= 0 });
        checks.push(cb);
        wrap.appendChild(h('div', { 'class': 'form-check' }, cb, h('label', { 'class': 'form-check-label', 'for': cid }, o.label,
          o.help ? h('span', { 'class': 'd-block small ih-muted', text: o.help }) : null)));
      });
      appendChildren(wrap, [help, err]);
      control = checks[0] || legend;
    } else {
      var common = { id: id, name: f.name, 'aria-describedby': describedBy, required: !!f.required, placeholder: f.placeholder || null, autocomplete: f.autocomplete || 'off',
        maxlength: f.maxLength || null, readonly: !!f.readOnly, inputmode: f.inputMode || null, spellcheck: f.spellcheck === false ? 'false' : null };
      if (f.type === 'textarea') {
        common['class'] = 'form-control' + (f.mono ? ' font-monospace' : '');
        common.rows = f.rows || 3;
        control = h('textarea', common);
        control.value = isBlank(f.value) ? '' : String(f.value);
      } else if (f.type === 'select') {
        common['class'] = 'form-select';
        control = h('select', common);
        if (f.placeholderOption !== undefined) control.appendChild(h('option', { value: '', text: f.placeholderOption }));
        optionList(f).forEach(function (o) { control.appendChild(h('option', { value: o.value, text: o.label })); });
        control.value = isBlank(f.value) ? '' : String(f.value);
        if (control.selectedIndex < 0) control.selectedIndex = 0;
      } else {
        common['class'] = 'form-control' + (f.mono ? ' font-monospace' : '');
        common.type = f.type || 'text';
        common.min = f.min !== undefined ? f.min : null;
        common.max = f.max !== undefined ? f.max : null;
        common.step = f.step || null;
        common.list = f.list || null;
        control = h('input', common);
        control.value = isBlank(f.value) ? '' : String(f.value);
      }
      wrap = h('div', { 'class': 'mb-3' }, h('label', { 'class': 'form-label', 'for': id, text: labelText }), control, help, err);
    }

    function get() {
      if (f.type === 'checkbox') return control.checked;
      if (f.type === 'checkboxes') return checks.filter(function (c) { return c.checked; }).map(function (c) { return c.value; });
      var raw = String(control.value);
      var v = f.trim === false ? raw : raw.trim();
      if (f.type === 'number') return v === '' ? null : Number(v);
      return v;
    }

    function setError(msg) {
      err.textContent = msg || '';
      var targets = f.type === 'checkboxes' ? checks : [control];
      targets.forEach(function (t) {
        if (msg) { t.classList.add('is-invalid'); t.setAttribute('aria-invalid', 'true'); } else { t.classList.remove('is-invalid'); t.removeAttribute('aria-invalid'); }
      });
      if (f.type === 'checkboxes') err.classList.toggle('d-block', !!msg);
    }

    function validate(all) {
      var v = get();
      if (f.required) {
        if (f.type === 'checkboxes' && !v.length) return 'Choose at least one.';
        if (f.type !== 'checkbox' && f.type !== 'checkboxes' && (v === '' || v === null)) return f.requiredMessage || 'This field is required.';
      }
      if (f.type === 'number' && v !== null) {
        if (!isFinite(v) || (f.integer !== false && Math.floor(v) !== v)) return 'Enter a whole number.';
        if (f.min !== undefined && v < f.min) return 'Enter ' + f.min + ' or more.';
        if (f.max !== undefined && v > f.max) return 'Enter ' + f.max + ' or less.';
      }
      if (typeof v === 'string' && v !== '' && f.minLength && v.length < f.minLength) return 'Enter at least ' + f.minLength + ' characters.';
      if (f.validate) return f.validate(v, all) || null;
      return null;
    }

    return { def: f, wrap: wrap, control: control, get: get, setError: setError, validate: validate, focus: function () { control.focus(); } };
  }

  function reasonField(label, help) {
    return {
      name: 'reason', label: label || 'Reason', type: 'textarea', rows: 2, required: true, minLength: C.reasonMinLength, maxLength: 1000,
      help: help || 'Recorded in the audit log. At least ' + C.reasonMinLength + ' characters.'
    };
  }

  /**
   * Modal form. opts: { title, intro (Node|string|array), fields, submitLabel, danger, size, requireReason (default true),
   * reasonLabel, onSubmit(values, ctx) -> Promise<result|{keepOpen:true}>, cancelLabel }.
   * Resolves with the onSubmit result after success, or null when cancelled. API errors are shown inline.
   */
  function formDialog(opts) {
    return new Promise(function (resolve) {
      var base = nextId('dlg');
      var titleId = base + '-title';
      var fieldsDef = (opts.fields || []).slice();
      if (opts.requireReason !== false) {
        var rf = reasonField(opts.reasonLabel, opts.reasonHelp);
        rf.value = opts.reasonValue || '';
        fieldsDef.push(rf);
      }
      var fields = fieldsDef.map(function (f) { return buildField(f, base); });
      var introBox = h('div', { 'class': 'ih-dialog-intro' });
      var problemBox = h('div', { 'class': 'ih-dialog-problem' });
      var submit = h('button', { type: 'submit', 'class': 'btn ' + (opts.danger ? 'btn-danger' : 'btn-primary') }, opts.submitLabel || 'Save');
      var cancel = h('button', { type: 'button', 'class': 'btn btn-outline-secondary', 'data-bs-dismiss': 'modal', text: opts.cancelLabel || 'Cancel' });
      var form = h('form', { 'class': 'modal-content', novalidate: true },
        h('div', { 'class': 'modal-header' },
          h('h2', { 'class': 'modal-title h5', id: titleId, text: opts.title }),
          h('button', { type: 'button', 'class': 'btn-close', 'data-bs-dismiss': 'modal', 'aria-label': 'Close' })),
        h('div', { 'class': 'modal-body' }, introBox, problemBox, fields.map(function (f) { return f.wrap; })),
        h('div', { 'class': 'modal-footer' }, cancel, submit));
      var modalEl = h('div', { 'class': 'modal fade', tabindex: '-1', 'aria-labelledby': titleId, 'aria-modal': 'true', role: 'dialog' },
        h('div', { 'class': 'modal-dialog modal-dialog-scrollable modal-fullscreen-sm-down' + (opts.size ? ' modal-' + opts.size : '') }, form));
      var opener = document.activeElement;
      var result = null;
      var busy = false;

      function setIntro() { replace.apply(null, [introBox].concat(Array.prototype.slice.call(arguments))); }
      if (opts.intro) setIntro(typeof opts.intro === 'string' ? h('p', { text: opts.intro }) : opts.intro);

      var ctx = {
        setIntro: setIntro,
        setSubmitLabel: function (t) { submit.textContent = t; },
        setSubmitEnabled: function (on) { submit.disabled = !on; },
        showProblem: function (err) { replace(problemBox, problemNode(err)); },
        showNote: function (node) { replace(problemBox, node); },
        clearProblem: function () { clear(problemBox); },
        field: function (name) { for (var i = 0; i < fields.length; i++) if (fields[i].def.name === name) return fields[i]; return null; },
        values: values,
        close: function () { bsModal.hide(); },
        body: form.querySelector('.modal-body')
      };

      function values() {
        var out = {};
        fields.forEach(function (f) { out[f.def.name] = f.get(); });
        return out;
      }

      $(form).on('submit', function (ev) {
        ev.preventDefault();
        if (busy) return;
        var vals = values();
        var firstBad = null;
        fields.forEach(function (f) {
          var msg = f.validate(vals);
          f.setError(msg);
          if (msg && !firstBad) firstBad = f;
        });
        if (firstBad) { firstBad.focus(); return; }
        clear(problemBox);
        busy = true;
        submit.disabled = true;
        var label = submit.textContent;
        replace(submit, h('span', { 'class': 'spinner-border spinner-border-sm me-1', 'aria-hidden': 'true' }), label);
        Promise.resolve().then(function () { return opts.onSubmit ? opts.onSubmit(vals, ctx) : vals; }).then(function (res) {
          busy = false;
          if (submit.querySelector('.spinner-border')) submit.textContent = label;
          if (!submit.dataset.locked) submit.disabled = false;
          if (res && res.keepOpen) return;
          // 202/204 responses have no body (api() resolves null): that is still a success.
          result = res === undefined || res === null ? true : res;
          bsModal.hide();
        }, function (err) {
          busy = false;
          if (submit.querySelector('.spinner-border')) submit.textContent = label;
          submit.disabled = false;
          ctx.showProblem(err);
          problemBox.scrollIntoView({ block: 'nearest' });
        });
      });

      $(modalEl).on('shown.bs.modal', function () {
        var first = fields.length ? fields[0] : null;
        if (opts.focus === 'submit' || !first) submit.focus(); else first.focus();
        if (opts.onShown) opts.onShown(ctx);
      });
      $(modalEl).on('hidden.bs.modal', function () {
        if (opts.onHidden) opts.onHidden(ctx);
        bsModal.dispose();
        modalEl.remove();
        if (opener && document.body.contains(opener) && typeof opener.focus === 'function') opener.focus();
        resolve(result);
      });

      document.body.appendChild(modalEl);
      var bsModal = new window.bootstrap.Modal(modalEl, { backdrop: 'static' });
      ctx.lockSubmit = function (on) { if (on) { submit.dataset.locked = '1'; submit.disabled = true; } else { delete submit.dataset.locked; submit.disabled = false; } };
      bsModal.show();
    });
  }

  /** Confirmation for a destructive action: says what will happen and requires a reason. */
  function confirmAction(opts) {
    var intro = [h('p', { 'class': 'fw-semibold', text: opts.what })];
    if (opts.consequence) intro.push(h('p', { text: opts.consequence }));
    if (opts.extra) intro.push(opts.extra);
    return formDialog({
      title: opts.title,
      intro: intro,
      fields: opts.fields || [],
      reasonValue: opts.reasonValue,
      submitLabel: opts.confirmLabel || 'Confirm',
      danger: opts.danger !== false,
      onSubmit: opts.onConfirm
    });
  }

  /** Shows a secret exactly once (API key creation). The value lives only in this dialog and is wiped on close. */
  function showSecretOnce(opts) {
    return new Promise(function (resolve) {
      var base = nextId('secret');
      var input = h('input', { 'class': 'form-control font-monospace', id: base + '-value', readonly: true, autocomplete: 'off', spellcheck: 'false' });
      input.value = opts.secret;
      var status = h('div', { 'class': 'form-text', role: 'status', 'aria-live': 'polite' });
      var copy = button('Copy', { icon: 'Copy', variant: 'btn-outline-primary' });
      $(copy).on('click', function () {
        var done = function () { status.textContent = 'Copied to the clipboard.'; };
        if (window.navigator.clipboard && window.navigator.clipboard.writeText) {
          window.navigator.clipboard.writeText(input.value).then(done, function () { input.select(); status.textContent = 'Copy failed. The key is selected; press Ctrl+C or Cmd+C.'; });
        } else { input.select(); status.textContent = 'The key is selected; press Ctrl+C or Cmd+C.'; }
      });
      var ack = h('input', { 'class': 'form-check-input', type: 'checkbox', id: base + '-ack' });
      var closeBtn = h('button', { type: 'button', 'class': 'btn btn-primary', 'data-bs-dismiss': 'modal', disabled: true, text: 'Close' });
      $(ack).on('change', function () { closeBtn.disabled = !ack.checked; });
      var titleId = base + '-title';
      var modalEl = h('div', { 'class': 'modal fade', tabindex: '-1', 'aria-labelledby': titleId, 'aria-modal': 'true', role: 'dialog' },
        h('div', { 'class': 'modal-dialog modal-lg modal-dialog-scrollable modal-fullscreen-sm-down' }, h('div', { 'class': 'modal-content' },
          h('div', { 'class': 'modal-header' }, h('h2', { 'class': 'modal-title h5', id: titleId, text: opts.title })),
          h('div', { 'class': 'modal-body' },
            h('div', { 'class': 'alert alert-warning', role: 'alert' }, icon('TriangleAlert'), ' ',
              h('strong', { text: 'This is the only time this key is shown. ' }),
              'Sideload stores only a hash of it. Copy it now into a password manager or secret store; if it is lost, revoke it and create a new one.'),
            opts.description ? h('p', { text: opts.description }) : null,
            h('label', { 'class': 'form-label', 'for': input.id, text: 'API key' }),
            h('div', { 'class': 'input-group' }, input, copy), status),
          // The confirmation sits next to Close in the footer, which stays in view while the body scrolls.
          h('div', { 'class': 'modal-footer ih-secret-footer' },
            h('div', { 'class': 'form-check me-auto' }, ack, h('label', { 'class': 'form-check-label', 'for': ack.id, text: 'I have stored this key somewhere safe.' })),
            closeBtn))));
      var opener = document.activeElement;
      $(modalEl).on('shown.bs.modal', function () { input.focus(); input.select(); });
      $(modalEl).on('hidden.bs.modal', function () {
        input.value = '';
        bsModal.dispose();
        modalEl.remove();
        if (opener && document.body.contains(opener) && typeof opener.focus === 'function') opener.focus();
        resolve();
      });
      document.body.appendChild(modalEl);
      var bsModal = new window.bootstrap.Modal(modalEl, { backdrop: 'static', keyboard: false });
      bsModal.show();
    });
  }

  // ---------------------------------------------------------------- shell: nav, user menu, theme

  function renderNav(activeId) {
    var nav = byId('ih-nav');
    if (!nav) return;
    var sidebar = byId('ih-sidebar');
    // A session that must change its password sees no navigation: only the account page and sign-out work.
    var shown = !!state.me && !mustChangePassword();
    if (sidebar) sidebar.hidden = !shown;
    $('[data-bs-target="#ih-sidebar"]').prop('hidden', !shown);
    var ul = h('ul', { 'class': 'nav flex-column ih-nav' });
    C.pages.forEach(function (p) {
      if (!shown || !can(p.policy)) return;
      var a = h('a', { 'class': 'nav-link' + (p.id === activeId ? ' active' : ''), href: p.href, 'aria-current': p.id === activeId ? 'page' : null }, icon(p.icon), h('span', { text: p.label }));
      ul.appendChild(h('li', { 'class': 'nav-item' }, a));
    });
    replace(nav, ul);
  }

  function renderUserMenu() {
    var box = byId('ih-user');
    if (!box) return;
    if (!state.me) { clear(box); return; }
    var menuId = nextId('user-menu');
    var toggle = h('button', { type: 'button', 'class': 'btn btn-sm btn-outline-secondary dropdown-toggle', id: menuId, 'data-bs-toggle': 'dropdown', 'aria-expanded': 'false' },
      icon('CircleUser'), ' ', h('span', { 'class': 'ih-user-name', text: state.me.userName }));
    var signOut = h('button', { type: 'button', 'class': 'dropdown-item' }, icon('LogOut'), ' Sign out');
    $(signOut).on('click', logout);
    var limited = mustChangePassword();
    var menu = h('ul', { 'class': 'dropdown-menu dropdown-menu-end', 'aria-labelledby': menuId },
      h('li', null, h('span', { 'class': 'dropdown-item-text small ih-muted', text: 'Roles: ' + ((state.me.roles || []).join(', ') || 'none') })),
      limited ? null : h('li', null, h('a', { 'class': 'dropdown-item', href: C.accountPage }, icon('UserCog'), ' Your account')),
      limited ? null : h('li', null, h('a', { 'class': 'dropdown-item', href: '/admin/mfa.html' }, icon('ShieldCheck'), ' Two-factor sign-in ', h('span', { 'class': 'small ih-muted', text: state.me.mfaEnabled ? '(on)' : '(off)' }))),
      h('li', null, h('hr', { 'class': 'dropdown-divider' })),
      h('li', null, signOut));
    replace(box, h('div', { 'class': 'dropdown' }, toggle, menu));
  }

  function initChrome() {
    var select = byId('ih-theme');
    if (select && window.IHTheme) {
      select.value = window.IHTheme.get();
      $(select).on('change', function () { window.IHTheme.set(select.value); });
    }
    if (window.lucide && window.lucide.createIcons) window.lucide.createIcons();
  }

  // ---------------------------------------------------------------- session gate

  function gateEl() { return byId('ih-gate'); }
  function pageEl() { return byId('ih-page'); }

  function showGate() {
    var gate = gateEl(); var page = pageEl();
    if (page) page.hidden = true;
    if (gate) { gate.hidden = false; clear(gate); }
    return gate;
  }

  function sessionEnded() {
    if (!state.me) return;
    state.me = null;
    renderNav(null);
    renderUserMenu();
    showLogin('Your session has ended. Sign in again to continue.');
  }

  function logout() {
    api('POST', C.auth.logout, { body: {} }).then(null, function () { return null; }).then(function () {
      state.me = null;
      state.csrf = null;
      renderNav(null);
      renderUserMenu();
      showLogin('You have signed out.');
    });
  }

  function showLogin(message) {
    var gate = showGate();
    var region = byId('ih-flash');
    if (region) clear(region);
    if (!state.me) renderNav(null);
    var base = nextId('login');
    var problem = h('div', { 'class': 'ih-login-problem' });
    var user = h('input', { 'class': 'form-control', id: base + '-user', name: 'userName', autocomplete: 'username', required: true, autocapitalize: 'none', spellcheck: 'false' });
    var pass = h('input', { 'class': 'form-control', id: base + '-pass', name: 'password', type: 'password', autocomplete: 'current-password', required: true });
    var totp = h('input', { 'class': 'form-control', id: base + '-totp', name: 'totpCode', autocomplete: 'one-time-code', inputmode: 'numeric', maxlength: '10', 'aria-describedby': base + '-totp-help' });
    // Always shown and optional: while an account is restricted, a network with recent failures is answered "sign-in
    // failed" (never "code needed") unless password and code arrive together, so the field cannot wait for that answer.
    var totpWrap = h('div', { 'class': 'mb-3' },
      h('label', { 'class': 'form-label', 'for': totp.id, text: 'Authentication code (only if two-factor sign-in is on)' }), totp,
      h('div', { 'class': 'form-text', id: base + '-totp-help', text: 'The current 6-digit code from your authenticator app. Leave it empty if two-factor sign-in is off for your account. If it is on and sign-in failed from this network, enter the code together with your password.' }));
    // Set only after the server answered mfaRequired: only then is an empty code refused without asking the server.
    var mfaAsked = false;
    var submit = h('button', { type: 'submit', 'class': 'btn btn-primary w-100' }, 'Sign in');
    var form = h('form', { 'class': 'ih-login card', novalidate: true },
      h('div', { 'class': 'card-body' },
        h('h1', { 'class': 'h4 mb-3', text: 'Sign in to Sideload admin' }),
        message ? h('p', { 'class': 'ih-muted', role: 'status', text: message }) : null,
        problem,
        h('div', { 'class': 'mb-3' }, h('label', { 'class': 'form-label', 'for': user.id, text: 'User name' }), user),
        h('div', { 'class': 'mb-3' }, h('label', { 'class': 'form-label', 'for': pass.id, text: 'Password' }), pass),
        totpWrap, submit));
    replace(gate, form);
    user.focus();

    function fail(node) { replace(problem, node); }

    $(form).on('submit', function (ev) {
      ev.preventDefault();
      var userName = String(user.value).trim();
      var password = String(pass.value);
      if (!userName || !password) {
        fail(h('div', { 'class': 'alert alert-danger', role: 'alert', text: 'Enter your user name and password.' }));
        (userName ? pass : user).focus();
        return;
      }
      var code = String(totp.value).replace(/\s+/g, '') || null;
      if (mfaAsked && !code) {
        fail(h('div', { 'class': 'alert alert-danger', role: 'alert', text: 'Enter the code from your authenticator app.' }));
        totp.focus();
        return;
      }
      submit.disabled = true;
      clear(problem);
      api('GET', C.auth.csrf, { allow401: true }).then(function (r) {
        state.csrf = r && r.token ? r.token : null;
        return api('POST', C.auth.login, { body: { userName: userName, password: password, totpCode: code }, allow401: true }).then(null, function (err) {
          // A refused sign-in is 401 with a LoginResponse body; anything else (400, 429, 5xx) is problem details.
          if (err.status === 401 && err.body && typeof err.body === 'object' && err.body.success === false) return err.body;
          throw err;
        });
      }).then(function (res) {
        if (res.success) {
          pass.value = '';
          totp.value = '';
          // An owner chose this password: the account page asks for a new one before anything else works.
          if (res.mustChangePassword && state.page && state.page.id !== 'account') { window.location.replace(C.accountPage); return null; }
          return api('GET', C.auth.me, { allow401: true }).then(function (me) {
            if (state.initialized) { window.location.reload(); return; }
            start(me);
          });
        }
        if (res.mfaRequired) {
          mfaAsked = true;
          if (code) fail(h('div', { 'class': 'alert alert-danger', role: 'alert', text: loginMessage(res.error) }));
          else fail(h('div', { 'class': 'alert alert-info', role: 'status', text: loginMessage('mfa_required') }));
          totp.value = '';
          totp.focus();
          return;
        }
        pass.value = '';
        totp.value = '';
        fail(h('div', { 'class': 'alert alert-danger', role: 'alert', text: loginMessage(res.error) }));
        pass.focus();
      }).then(null, function (err) {
        pass.value = '';
        totp.value = '';
        fail(problemNode(err));
      }).then(function () { submit.disabled = false; });
    });
  }

  /** Text for a LoginResponse.Error code (C.loginErrors). */
  function loginMessage(code) {
    return C.loginErrorMessages[code] || C.loginErrorMessages.invalid_credentials;
  }

  function start(me) {
    state.me = me;
    var page = state.page;
    if (mustChangePassword() && toAccountPage()) return;
    renderNav(page.id);
    renderUserMenu();
    var gate = gateEl();
    if (!can(page.policy)) {
      var first = null;
      C.pages.forEach(function (p) { if (!first && can(p.policy)) first = p; });
      replace(showGate(), h('div', { 'class': 'ih-forbidden' },
        h('h1', { 'class': 'h4', text: 'You do not have access to this page' }),
        h('p', { text: 'Your roles (' + ((me.roles || []).join(', ') || 'none') + ') do not include this section. Ask an owner if you need it.' }),
        first ? h('a', { 'class': 'btn btn-outline-primary', href: first.href, text: 'Go to ' + first.label }) : null));
      return;
    }
    if (gate) { clear(gate); gate.hidden = true; }
    var content = pageEl();
    content.hidden = false;
    state.initialized = true;
    if (window.lucide && window.lucide.createIcons) window.lucide.createIcons();
    page.init({ me: me, can: can });
  }

  function boot() {
    var gate = showGate();
    replace(gate, loadingNode('Checking your session…'));
    api('GET', C.auth.me, { allow401: true }).then(start, function (err) {
      if (err.status === 401) { showLogin(); return; }
      replace(gate, errorNode(err, boot));
    });
  }

  /** Entry point of every admin page: IH.page({ id, policy, init(ctx) }). */
  function page(def) {
    state.page = def;
    initChrome();
    boot();
  }

  function refreshMe() {
    return api('GET', C.auth.me).then(function (me) { state.me = me; renderUserMenu(); return me; });
  }

  /** Replaces the signed-in user (a MeDto, e.g. returned by a password change with a fresh CSRF token) and redraws the
      navigation and user menu, which depend on its roles and mustChangePassword. */
  function setMe(me) {
    state.me = me;
    renderNav(state.page ? state.page.id : null);
    renderUserMenu();
    if (window.lucide && window.lucide.createIcons) window.lucide.createIcons();
    return me;
  }

  window.IH = Object.freeze({
    C: C,
    h: h,
    icon: icon,
    none: none,
    clear: clear,
    replace: replace,
    byId: byId,
    isBlank: isBlank,
    fmtDate: fmtDate,
    fmtNumber: fmtNumber,
    fmtBytes: fmtBytes,
    bytesText: bytesText,
    fmtDuration: fmtDuration,
    durationText: durationText,
    fmtPercent: fmtPercent,
    fmtScore: fmtScore,
    redactUrl: redactUrl,
    urlText: urlText,
    hashText: hashText,
    badge: badge,
    humanize: humanize,
    definitionList: definitionList,
    preText: preText,
    prettyJson: prettyJson,
    details: details,
    api: api,
    ApiError: ApiError,
    problemNode: problemNode,
    loadingNode: loadingNode,
    emptyNode: emptyNode,
    errorNode: errorNode,
    flash: flash,
    can: can,
    me: function () { return state.me; },
    refreshMe: refreshMe,
    setMe: setMe,
    mustChangePassword: mustChangePassword,
    dataTable: dataTable,
    pagedView: pagedView,
    listView: listView,
    fillSelect: fillSelect,
    formValues: formValues,
    button: button,
    reasonField: reasonField,
    formDialog: formDialog,
    confirmAction: confirmAction,
    showSecretOnce: showSecretOnce,
    page: page
  });
})(window, document, window.jQuery);
