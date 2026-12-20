/*
 * Behavioural harness for the admin Sources and Discovery pages (src/IPAHub.Host/wwwroot/admin). Parses the real page
 * HTML, runs the real contract.js, admin.js and page script in a node:vm context with a small in-memory DOM, a jQuery
 * subset, Bootstrap Modal/Offcanvas stand-ins and a mocked admin API, drives the page the way a person would (clicks,
 * typed values, form submits, closing the panel) and prints what happened as JSON.
 *
 * Usage: node admin-harness.js <wwwroot> <scenario> < input.json
 * The model is small but strict: an unsupported selector or jQuery method throws instead of quietly doing nothing, and
 * every error thrown by a page script (handlers, promise callbacks, timers) is collected and reported in "errors".
 * Used by tests/IPAHub.UnitTests/AdminUi/AdminUiBehaviourTests.Visibility.cs.
 */
'use strict';
const fs = require('fs');
const path = require('path');
const vm = require('vm');

/* ---------------- minimal DOM ---------------- */

class FakeNodeBase {
  remove() { if (this.parentNode) this.parentNode.removeChild(this); }
  get nextSibling() {
    if (!this.parentNode) return null;
    const list = this.parentNode.childNodes;
    return list[list.indexOf(this) + 1] || null;
  }
}

class FakeText extends FakeNodeBase {
  constructor(doc, text) { super(); this.ownerDocument = doc; this.nodeType = 3; this.parentNode = null; this.data = String(text); }
  get textContent() { return this.data; }
  set textContent(v) { this.data = String(v); }
}

const VOID = new Set(['META', 'LINK', 'INPUT', 'BR', 'HR', 'IMG', 'SOURCE']);

function camelToData(k) { return 'data-' + k.replace(/[A-Z]/g, c => '-' + c.toLowerCase()); }

class FakeElement extends FakeNodeBase {
  constructor(doc, tag) {
    super();
    this.ownerDocument = doc;
    this.nodeType = 1;
    this.tagName = String(tag).toUpperCase();
    this.childNodes = [];
    this.parentNode = null;
    this.attrs = new Map();
    this.listeners = {};
    this._value = '';
    this._selOpt = null;
    this._noneSelected = false;
    this.checked = false;
    const node = this;
    this.dataset = new Proxy({}, {
      get(_, k) { return typeof k === 'string' ? (node.getAttribute(camelToData(k)) ?? undefined) : undefined; },
      set(_, k, v) { node.setAttribute(camelToData(k), String(v)); return true; },
      deleteProperty(_, k) { node.removeAttribute(camelToData(k)); return true; },
      has(_, k) { return node.hasAttribute(camelToData(k)); }
    });
  }

  get children() { return this.childNodes.filter(n => n.nodeType === 1); }
  get firstChild() { return this.childNodes[0] || null; }
  get id() { return this.getAttribute('id') || ''; }
  set id(v) { this.setAttribute('id', v); }
  get name() { return this.getAttribute('name') || ''; }
  set name(v) { this.setAttribute('name', v); }
  get type() {
    if (this.tagName === 'SELECT') return 'select-one';
    if (this.tagName === 'TEXTAREA') return 'textarea';
    return (this.getAttribute('type') || (this.tagName === 'BUTTON' ? 'submit' : 'text')).toLowerCase();
  }
  set type(v) { this.setAttribute('type', v); }
  get className() { return this.getAttribute('class') || ''; }
  set className(v) { this.setAttribute('class', v); }
  get hidden() { return this.hasAttribute('hidden'); }
  set hidden(v) { if (v) this.setAttribute('hidden', ''); else this.removeAttribute('hidden'); }
  get disabled() { return this.hasAttribute('disabled'); }
  set disabled(v) { if (v) this.setAttribute('disabled', ''); else this.removeAttribute('disabled'); }
  get readOnly() { return this.hasAttribute('readonly'); }
  get classList() {
    const node = this;
    const list = () => node.className.split(/\s+/).filter(Boolean);
    const api = {
      contains: c => list().includes(c),
      add: (...cs) => { const l = list(); cs.forEach(c => { if (!l.includes(c)) l.push(c); }); node.className = l.join(' '); },
      remove: (...cs) => { node.className = list().filter(c => !cs.includes(c)).join(' '); },
      toggle: (c, force) => { const on = force === undefined ? !list().includes(c) : !!force; if (on) api.add(c); else api.remove(c); return on; }
    };
    return api;
  }

  setAttribute(n, v) { this.attrs.set(String(n).toLowerCase(), String(v)); }
  getAttribute(n) { const k = String(n).toLowerCase(); return this.attrs.has(k) ? this.attrs.get(k) : null; }
  hasAttribute(n) { return this.attrs.has(String(n).toLowerCase()); }
  removeAttribute(n) { this.attrs.delete(String(n).toLowerCase()); }

  appendChild(c) {
    if (c.parentNode) c.parentNode.removeChild(c);
    c.parentNode = this;
    this.childNodes.push(c);
    if (this.tagName === 'SELECT' && c.tagName === 'OPTION') this._noneSelected = false;
    return c;
  }
  insertBefore(c, ref) {
    if (!ref) return this.appendChild(c);
    const at = this.childNodes.indexOf(ref);
    if (at < 0) throw new Error('insertBefore: reference node is not a child');
    if (c.parentNode) c.parentNode.removeChild(c);
    c.parentNode = this;
    this.childNodes.splice(this.childNodes.indexOf(ref), 0, c);
    return c;
  }
  removeChild(c) {
    const i = this.childNodes.indexOf(c);
    if (i < 0) throw new Error('removeChild: not a child');
    this.childNodes.splice(i, 1);
    c.parentNode = null;
    const doc = this.ownerDocument;
    if (doc.activeElement && (doc.activeElement === c || (c.nodeType === 1 && c.contains(doc.activeElement)))) doc.activeElement = doc.body;
    return c;
  }
  contains(n) { for (let x = n; x; x = x.parentNode) if (x === this) return true; return false; }

  get textContent() { return this.childNodes.map(c => c.textContent).join(''); }
  set textContent(v) { this.childNodes.slice().forEach(c => this.removeChild(c)); if (String(v) !== '') this.appendChild(new FakeText(this.ownerDocument, v)); }

  /* form controls */
  get options() { return this.tagName === 'SELECT' ? descendants(this).filter(n => n.tagName === 'OPTION') : undefined; }
  get selectedIndex() {
    if (this.tagName !== 'SELECT') return undefined;
    const opts = this.options;
    if (this._noneSelected) return -1;
    if (this._selOpt && opts.includes(this._selOpt)) return opts.indexOf(this._selOpt);
    const marked = opts.findIndex(o => o.hasAttribute('selected'));
    return marked >= 0 ? marked : (opts.length ? 0 : -1);
  }
  set selectedIndex(i) {
    const opts = this.options;
    this._selOpt = opts[i] || null;
    this._noneSelected = !this._selOpt;
  }
  get value() {
    if (this.tagName === 'SELECT') { const i = this.selectedIndex; return i < 0 ? '' : this.options[i].value; }
    if (this.tagName === 'OPTION') return this.hasAttribute('value') ? this.getAttribute('value') : this.textContent;
    if (this.tagName === 'BUTTON') return this.getAttribute('value') || '';
    return this._value;
  }
  set value(v) {
    const s = String(v);
    if (this.tagName === 'SELECT') {
      const opt = this.options.find(o => o.value === s) || null;
      this._selOpt = opt;
      this._noneSelected = !opt;
      return;
    }
    if (this.tagName === 'OPTION' || this.tagName === 'BUTTON') { this.setAttribute('value', s); return; }
    this._value = s;
  }
  defaultReset() {
    if (this.tagName === 'SELECT') { this._selOpt = null; this._noneSelected = false; }
    else if (this.tagName === 'INPUT' && (this.type === 'checkbox' || this.type === 'radio')) this.checked = this.hasAttribute('checked');
    else if (this.tagName === 'INPUT') this._value = this.getAttribute('value') || '';
    else if (this.tagName === 'TEXTAREA') this._value = '';
  }

  /* focus, selection */
  focus() {
    if (!this.ownerDocument.body.contains(this)) return;
    for (let x = this; x; x = x.parentNode) if (x.nodeType === 1 && x.hidden) return;
    this.ownerDocument.activeElement = this;
  }
  blur() { if (this.ownerDocument.activeElement === this) this.ownerDocument.activeElement = this.ownerDocument.body; }
  select() { this.selectedAll = true; }
  scrollIntoView() {}

  /* events */
  addEventListener(type, fn) { (this.listeners[type] = this.listeners[type] || []).push(fn); }
  removeEventListener(type, fn) { this.listeners[type] = (this.listeners[type] || []).filter(f => f !== fn); }
  dispatch(type, init) {
    const ev = Object.assign({
      type: type, target: this, currentTarget: this, defaultPrevented: false,
      preventDefault() { this.defaultPrevented = true; }, stopPropagation() {}
    }, init || {});
    (this.listeners[type] || []).slice().forEach(fn => fn.call(this, ev));
    return ev;
  }

  querySelectorAll(sel) { return queryAll(this, sel); }
  querySelector(sel) { return queryAll(this, sel)[0] || null; }
  closest(sel) { for (let x = this; x && x.nodeType === 1; x = x.parentNode) if (matches(x, sel)) return x; return null; }
}

function descendants(root) {
  const out = [];
  (function walk(n) { n.childNodes.forEach(c => { if (c.nodeType === 1) { out.push(c); walk(c); } }); })(root);
  return out;
}

/* Selectors: comma lists of compound selectors (tag, #id, .class, [attr], [attr=value], [attr="value"]) joined by the
   descendant combinator. Anything else throws. */
function parseCompound(text) {
  const parts = { tag: null, id: null, classes: [], attrs: [] };
  const re = /^([a-zA-Z][a-zA-Z0-9-]*|\*)|#([A-Za-z0-9_-]+)|\.([A-Za-z0-9_-]+)|\[([a-zA-Z-]+)(?:=(?:"([^"]*)"|'([^']*)'|([^\]"']+)))?\]/y;
  let at = 0;
  while (at < text.length) {
    re.lastIndex = at;
    const m = re.exec(text);
    if (!m || m[0] === '') throw new Error('Unsupported selector: ' + text);
    if (m[1] && at === 0) parts.tag = m[1] === '*' ? null : m[1].toUpperCase();
    else if (m[1]) throw new Error('Unsupported selector: ' + text);
    if (m[2]) parts.id = m[2];
    if (m[3]) parts.classes.push(m[3]);
    if (m[4]) parts.attrs.push({ name: m[4].toLowerCase(), value: m[5] ?? m[6] ?? m[7] ?? null });
    at = re.lastIndex;
  }
  return parts;
}

function matchesCompound(node, c) {
  if (c.tag && node.tagName !== c.tag) return false;
  if (c.id && node.id !== c.id) return false;
  if (c.classes.some(k => !node.classList.contains(k))) return false;
  return c.attrs.every(a => {
    if (a.name === 'type' && a.value !== null) return node.type === a.value.toLowerCase();
    return a.value === null ? node.hasAttribute(a.name) : node.getAttribute(a.name) === a.value;
  });
}

function matchesChain(node, chain) {
  if (!matchesCompound(node, chain[chain.length - 1])) return false;
  let i = chain.length - 2;
  for (let x = node.parentNode; x && i >= 0; x = x.parentNode) if (x.nodeType === 1 && matchesCompound(x, chain[i])) i--;
  return i < 0;
}

function matches(node, sel) {
  return String(sel).split(',').map(s => s.trim()).filter(Boolean)
    .some(s => matchesChain(node, s.split(/\s+/).map(parseCompound)));
}

function queryAll(root, sel) { return descendants(root).filter(n => matches(n, sel)); }

class FakeDocument {
  constructor() {
    this.documentElement = new FakeElement(this, 'html');
    this.head = new FakeElement(this, 'head');
    this.body = new FakeElement(this, 'body');
    this.documentElement.appendChild(this.head);
    this.documentElement.appendChild(this.body);
    this.activeElement = this.body;
  }
  createElement(tag) { return new FakeElement(this, tag); }
  createTextNode(text) { return new FakeText(this, text); }
  getElementById(id) { return descendants(this.documentElement).find(n => n.id === id) || null; }
  querySelectorAll(sel) { return queryAll(this.documentElement, sel); }
  querySelector(sel) { return this.querySelectorAll(sel)[0] || null; }
  contains(n) { return this.documentElement.contains(n); }
}

/* ---------------- HTML page parsing (the admin pages are plain, well-formed HTML) ---------------- */

const ENTITIES = { amp: '&', lt: '<', gt: '>', quot: '"', apos: "'", middot: '\u00b7', hellip: '\u2026', nbsp: '\u00a0', mdash: '\u2014', ndash: '\u2013' };
function decode(text) { return text.replace(/&([a-z]+);/g, (m, n) => ENTITIES[n] ?? m); }

function loadHtml(doc, html) {
  const body = html.slice(html.indexOf('<body'));
  const re = /<!--[\s\S]*?-->|<\/([a-zA-Z0-9]+)\s*>|<([a-zA-Z][a-zA-Z0-9]*)((?:\s+[^\s=>]+(?:\s*=\s*(?:"[^"]*"|'[^']*'|[^\s>]+))?)*)\s*\/?>|([^<]+)/g;
  const attrRe = /([^\s=>]+)(?:\s*=\s*(?:"([^"]*)"|'([^']*)'|([^\s>]+)))?/g;
  let current = null;
  let m;
  while ((m = re.exec(body))) {
    if (m[0].startsWith('<!--')) continue;
    if (m[1]) {
      const tag = m[1].toUpperCase();
      if (tag === 'BODY' || tag === 'HTML') { current = doc.body; continue; }
      if (tag === 'SCRIPT') continue;
      for (let x = current; x && x !== doc.body; x = x.parentNode) if (x.tagName === tag) { current = x.parentNode; break; }
      continue;
    }
    if (m[2]) {
      const tag = m[2].toUpperCase();
      if (tag === 'SCRIPT') continue;
      const el = tag === 'BODY' ? doc.body : doc.createElement(tag);
      let a;
      attrRe.lastIndex = 0;
      while ((a = attrRe.exec(m[3] || ''))) el.setAttribute(a[1], decode(a[2] ?? a[3] ?? a[4] ?? ''));
      if (tag === 'BODY') { current = doc.body; continue; }
      current.appendChild(el);
      if (!VOID.has(tag) && !m[0].endsWith('/>')) current = el;
      continue;
    }
    if (m[4] && current) current.appendChild(doc.createTextNode(decode(m[4])));
  }
}

/* ---------------- jQuery subset ---------------- */

function makeJQuery(doc) {
  function wrap(nodes) {
    const set = {
      length: nodes.length,
      on(type, fn) { nodes.forEach(n => n.addEventListener(type, fn)); return set; },
      find(sel) { const out = []; nodes.forEach(n => n.querySelectorAll(sel).forEach(x => { if (!out.includes(x)) out.push(x); })); return wrap(out); },
      prop(name, value) {
        if (value === undefined) return nodes.length ? nodes[0][name] : undefined;
        nodes.forEach(n => { n[name] = value; });
        return set;
      },
      each(fn) { nodes.forEach((n, i) => fn.call(n, i, n)); return set; }
    };
    nodes.forEach((n, i) => { set[i] = n; });
    return set;
  }
  const $ = function (arg) {
    if (typeof arg === 'string') {
      if (arg.trim().startsWith('<')) throw new Error('jQuery HTML strings are not supported (and not allowed)');
      return wrap(doc.querySelectorAll(arg));
    }
    if (typeof arg === 'function') throw new Error('$(fn) is not used by the admin pages');
    if (arg && (arg.nodeType === 1 || arg === doc)) return wrap([arg]);
    throw new Error('Unsupported jQuery argument');
  };
  $.fn = {};
  return $;
}

/* ---------------- page ---------------- */

const wwwroot = process.argv[2];
const scenario = process.argv[3];
function readFile(rel) { return fs.readFileSync(path.join(wwwroot, rel), 'utf8'); }
function wait(ms) { return new Promise(r => setTimeout(r, ms === undefined ? 5 : ms)); }
async function settle() { for (let i = 0; i < 8; i++) await wait(2); }

function jsonResponse(status, body) {
  const text = body === undefined || body === null ? '' : JSON.stringify(body);
  return {
    ok: status >= 200 && status < 300,
    status: status,
    headers: { get: () => null },
    text: () => Promise.resolve(text)
  };
}

/**
 * opts: { page: 'sources'|'discovery', roles, sources, candidates, created, failures: { 'METHOD /path': { status, body } },
 *         html: text transform name, search, clipboard: 'works'|'refuses'|'absent' }
 */
function createPage(opts) {
  const doc = new FakeDocument();
  let html = readFile('admin/' + opts.page + '.html');
  if (opts.withoutVisibilityFilter) {
    html = html.replace(/\s*<div class="ih-filter" id="f-visibility-wrap"[\s\S]*?<\/select>\s*<\/div>/, '');
    if (html.includes('f-visibility')) throw new Error('could not remove the visibility filter from the page');
  }
  loadHtml(doc, html);

  const errors = [];
  const requests = [];
  const flashes = [];
  const storageWrites = [];
  const consoleCalls = [];
  const historyCalls = [];
  const clipboardWrites = [];
  const held = [];
  const windowListeners = {};
  const sources = (opts.sources || []).map(s => Object.assign({}, s));

  function route(method, url, body) {
    const u = new URL(url, 'https://admin.test');
    const p = u.pathname.replace(/^\/api\/v1/, '');
    const key = method + ' ' + p;
    if (opts.failures && opts.failures[key]) return opts.failures[key];
    if (key === 'GET /auth/me') return { status: 200, body: { userName: 'tester', roles: opts.roles || ['Owner'], csrfToken: 'csrf-test', mfaEnabled: false, mustChangePassword: false } };
    if (key === 'GET /admin/sources') {
      const vis = u.searchParams.get('visibility');
      const items = sources.filter(s => !vis || (s.visibility || 'Listed') === vis);
      return { status: 200, body: { items: items, nextCursor: null } };
    }
    let m = /^\/admin\/sources\/(\d+)$/.exec(p);
    if (m && method === 'GET') { const s = sources.find(x => x.id === Number(m[1])); return s ? { status: 200, body: s } : { status: 404, body: { title: 'Not found', detail: 'Source ' + m[1] + ' not found.' } }; }
    if (m && method === 'PATCH') {
      const s = sources.find(x => x.id === Number(m[1]));
      Object.keys(body).forEach(k => { if (body[k] !== null && k !== 'reason') s[k] = body[k]; });
      if (body.visibility === 'Listed') s.privateFeed = null;
      return { status: 200, body: s };
    }
    if (/^\/admin\/sources\/\d+\/history$/.test(p)) return { status: 200, body: [] };
    m = /^\/admin\/sources\/(\d+)\/feed-token$/.exec(p);
    if (m && method === 'POST') {
      const s = sources.find(x => x.id === Number(m[1]));
      const created = Object.assign({ sourceId: s.id, rotated: !!s.privateFeed }, opts.created);
      s.privateFeed = { prefix: created.prefix, createdAt: created.createdAt };
      return { status: 200, body: created };
    }
    m = /^\/admin\/sources\/(\d+)\/feed-token\/revoke$/.exec(p);
    if (m && method === 'POST') { const s = sources.find(x => x.id === Number(m[1])); s.privateFeed = null; return { status: 200, body: s }; }
    if (key === 'POST /admin/sources') return { status: 201, body: { id: 501, name: body.name || 'New source', url: body.url, visibility: body.visibility || 'Listed', status: 'PendingApproval', trust: 'Unreviewed', rights: 'Unknown', format: 'Unknown' } };
    if (key === 'GET /admin/candidates') return { status: 200, body: { items: opts.candidates || [], nextCursor: null } };
    m = /^\/admin\/candidates\/(\d+)\/approve$/.exec(p);
    if (m) return { status: 200, body: { id: 601, name: body.name || 'Approved', url: 'https://example.test/repo.json', rights: body.rights, visibility: body.visibility || 'Listed' } };
    return { status: 404, body: { title: 'No mock for ' + key } };
  }

  function fetch(url, init) {
    const body = init && init.body ? JSON.parse(init.body) : undefined;
    const record = { method: init.method, url: url, headers: Object.assign({}, init.headers), body: body === undefined ? null : body };
    requests.push(record);
    const r = route(init.method, url, body);
    // opts.hold: 'METHOD /path' keys whose answer (already applied by the mock server) waits for page.release().
    const key = init.method + ' ' + new URL(url, 'https://admin.test').pathname.replace(/^\/api\/v1/, '');
    if (Array.isArray(opts.hold) && opts.hold.indexOf(key) >= 0) {
      return new Promise(resolve => held.push(() => resolve(jsonResponse(r.status, r.body))));
    }
    return Promise.resolve(jsonResponse(r.status, r.body));
  }

  class Modal {
    constructor(el) { this.el = el; el.bsInstance = this; this.open = false; }
    show() { this.open = true; this.el.classList.add('show'); setTimeout(() => guard(() => this.el.dispatch('shown.bs.modal')), 0); }
    hide() {
      if (!this.open) return;
      this.open = false;
      this.el.classList.remove('show');
      guard(() => this.el.dispatch('hide.bs.modal'));
      setTimeout(() => guard(() => this.el.dispatch('hidden.bs.modal')), 0);
    }
    dispose() { this.disposed = true; }
  }
  class Offcanvas {
    constructor(el) { this.el = el; el.bsInstance = this; this.open = false; }
    show() { this.open = true; this.el.classList.add('show'); guard(() => this.el.dispatch('shown.bs.offcanvas')); }
    hide() {
      if (!this.open) return;
      this.open = false;
      this.el.classList.remove('show');
      guard(() => this.el.dispatch('hide.bs.offcanvas'));
      guard(() => this.el.dispatch('hidden.bs.offcanvas'));
    }
  }

  function guard(fn) {
    try { return fn(); } catch (e) { errors.push(String(e && e.stack || e)); return undefined; }
  }

  function storage(name) {
    const data = new Map();
    return {
      getItem: k => (data.has(k) ? data.get(k) : null),
      setItem: (k, v) => { storageWrites.push({ store: name, key: String(k), value: String(v) }); data.set(String(k), String(v)); },
      removeItem: k => data.delete(k),
      clear: () => data.clear()
    };
  }

  const recordConsole = kind => (...args) => consoleCalls.push({ kind: kind, text: args.map(String).join(' ') });
  const clipboard = opts.clipboard === 'absent' ? undefined : {
    writeText: text => {
      clipboardWrites.push(String(text));
      return opts.clipboard === 'refuses' ? Promise.reject(new Error('denied')) : Promise.resolve();
    }
  };

  const window = {
    document: doc,
    Node: FakeNodeBase,
    navigator: { clipboard: clipboard },
    location: {
      search: opts.search || '', pathname: '/admin/' + opts.page + '.html', href: 'https://admin.test/admin/' + opts.page + '.html',
      replace: u => historyCalls.push({ kind: 'location.replace', url: String(u) }), reload: () => historyCalls.push({ kind: 'location.reload' })
    },
    history: {
      pushState: (s, t, u) => historyCalls.push({ kind: 'pushState', url: String(u), state: JSON.stringify(s) }),
      replaceState: (s, t, u) => historyCalls.push({ kind: 'replaceState', url: String(u), state: JSON.stringify(s) })
    },
    localStorage: storage('local'),
    sessionStorage: storage('session'),
    console: { log: recordConsole('log'), info: recordConsole('info'), warn: recordConsole('warn'), error: recordConsole('error'), debug: recordConsole('debug'), trace: recordConsole('trace') },
    URL: URL,
    URLSearchParams: URLSearchParams,
    TextEncoder: TextEncoder,
    Promise: Promise,
    JSON: JSON,
    Date: Date,
    Math: Math,
    Object: Object,
    Array: Array,
    Number: Number,
    String: String,
    RegExp: RegExp,
    Error: Error,
    setTimeout: (fn, ms) => setTimeout(() => guard(fn), ms),
    clearTimeout: clearTimeout,
    fetch: fetch,
    bootstrap: { Modal: Modal, Offcanvas: Offcanvas },
    addEventListener: (type, fn) => { (windowListeners[type] = windowListeners[type] || []).push(fn); },
    removeEventListener: (type, fn) => { windowListeners[type] = (windowListeners[type] || []).filter(f => f !== fn); }
  };
  window.window = window;
  window.jQuery = makeJQuery(doc);
  window.$ = window.jQuery;
  const context = vm.createContext(window);

  const onRejection = e => errors.push('unhandled rejection: ' + String(e && e.stack || e));
  process.on('unhandledRejection', onRejection);

  ['admin/js/contract.js', 'admin/js/admin.js', 'admin/js/pages/' + opts.page + '.js'].forEach(rel => {
    guard(() => vm.runInContext(readFile(rel), context, { filename: rel }));
    // opts.contractWithout: the members an older cached contract.js lacks (the admin scripts are cached for an hour).
    if (rel === 'admin/js/contract.js' && Array.isArray(opts.contractWithout)) {
      const older = {};
      Object.keys(window.IHContract).forEach(k => { if (opts.contractWithout.indexOf(k) < 0) older[k] = window.IHContract[k]; });
      window.IHContract = Object.freeze(older);
    }
  });

  // Flash messages are recorded as they appear (they remove themselves after a while).
  const flashHost = doc.getElementById('ih-flash');
  if (flashHost) {
    const append = flashHost.appendChild.bind(flashHost);
    flashHost.appendChild = c => { flashes.push(c.textContent); return append(c); };
  }

  const page = {
    doc, window, errors, requests, flashes, storageWrites, consoleCalls, historyCalls, clipboardWrites,
    byId: id => doc.getElementById(id),
    q: sel => doc.querySelector(sel),
    qa: sel => doc.querySelectorAll(sel),
    click(el) {
      if (!el) throw new Error('click: no element');
      if (el.disabled) throw new Error('click: element is disabled');
      guard(() => el.dispatch('click'));
      const dismiss = el.getAttribute('data-bs-dismiss');
      if (dismiss) {
        const host = el.closest('.' + dismiss);
        if (host && host.bsInstance) guard(() => host.bsInstance.hide());
      }
      if (el.tagName === 'BUTTON' && el.type === 'submit') {
        const form = el.closest('form');
        if (form) guard(() => form.dispatch('submit'));
      }
    },
    setValue(el, value) {
      if (!el) throw new Error('setValue: no element');
      el.value = value;
      if (el.tagName === 'SELECT' && el.value !== String(value)) throw new Error('setValue: no option ' + value + ' in ' + (el.name || el.id));
      guard(() => el.dispatch('input'));
      guard(() => el.dispatch('change'));
    },
    reset(form) {
      descendants(form).forEach(n => n.defaultReset());
      guard(() => form.dispatch('reset'));
    },
    /** The open dialog (the newest .modal in the document). */
    modal() { const all = doc.querySelectorAll('.modal'); return all[all.length - 1] || null; },
    field(scope, name) { return scope.querySelector('[name="' + name + '"]'); },
    async submitModal(values) {
      const m = page.modal();
      if (!m) throw new Error('no dialog is open');
      Object.keys(values || {}).forEach(k => page.setValue(page.field(m, k), values[k]));
      guard(() => m.querySelector('form').dispatch('submit'));
      await settle();
    },
    panel() { return doc.getElementById('source-panel'); },
    /** Answers every held request (opts.hold). */
    release() { held.splice(0).forEach(fn => fn()); },
    /** Fires a window event, e.g. pagehide when the browser leaves the page (possibly into the back/forward cache). */
    dispatchWindow(type, init) {
      const ev = Object.assign({ type: type, target: window, preventDefault() {}, stopPropagation() {} }, init || {});
      (windowListeners[type] || []).slice().forEach(fn => guard(() => fn.call(window, ev)));
    },
    closePanel() { const p = page.panel(); if (p && p.bsInstance) guard(() => p.bsInstance.hide()); },
    /** Every string the document holds: text, attribute values and form field values. */
    everything() {
      const out = [];
      (function walk(n) {
        if (n.nodeType === 3) { out.push(n.data); return; }
        n.attrs.forEach(v => out.push(v));
        if (n._value) out.push(n._value);
        n.childNodes.forEach(walk);
      })(doc.documentElement);
      return out.join('\n');
    },
    done() { process.removeListener('unhandledRejection', onRejection); }
  };
  return page;
}

/* ---------------- descriptions ---------------- */

function apiRequests(page, method, prefix) {
  return page.requests.filter(r => r.method === method && r.url.split('?')[0] === '/api/v1' + prefix);
}

function listRows(page) {
  return page.qa('#source-list tbody tr').map(tr => {
    const cell = tr.querySelector('th');
    return {
      name: cell.querySelector('button').textContent,
      badges: cell.querySelectorAll('.ih-badge-unlisted').map(b => ({ text: b.textContent, className: b.className }))
    };
  });
}

function describeFeedPanel(page) {
  const box = page.byId('private-feed-panel');
  if (!box) return null;
  const once = page.byId('private-feed-once');
  return {
    className: box.className,
    text: box.textContent,
    state: (box.querySelector('.ih-feed-state') || { textContent: null }).textContent,
    buttons: box.querySelectorAll('button').map(b => b.id || b.textContent.trim()),
    once: once ? {
      className: once.className,
      inPanel: box.contains(once),
      heading: once.querySelector('p').textContent,
      rows: once.querySelectorAll('.ih-feed-row').map(r => {
        const input = r.querySelector('input');
        const add = r.querySelector('a');
        const label = r.querySelector('label');
        return {
          installer: r.getAttribute('data-installer'),
          label: label.textContent,
          labelFor: label.getAttribute('for'),
          inputId: input.id,
          url: input.value,
          readOnly: input.readOnly,
          copy: r.querySelectorAll('.ih-feed-copy').length,
          add: add ? { href: add.getAttribute('href'), rel: add.getAttribute('rel'), text: add.textContent, className: add.className } : null
        };
      }),
      focused: page.doc.activeElement ? page.doc.activeElement.id : null
    } : null
  };
}

function summary(page, extra) {
  const out = Object.assign({
    errors: page.errors,
    flashes: page.flashes,
    storageWrites: page.storageWrites,
    consoleCalls: page.consoleCalls,
    historyCalls: page.historyCalls
  }, extra);
  page.done();
  return out;
}

async function boot(opts) {
  const page = createPage(opts);
  await settle();
  return page;
}

async function openSource(page, id) {
  const button = page.qa('#source-list tbody th button').find(b => b.textContent === page.sourceName(id));
  page.click(button);
  await settle();
}

/* ---------------- scenarios ---------------- */

const scenarios = {
  /** The list: badge per row, the Visibility filter sends visibility=, Clear drops it. */
  async 'sources-list'(input) {
    const page = await boot(Object.assign({ page: 'sources' }, input));
    const sel = page.byId('f-visibility');
    const wrap = page.byId('f-visibility-wrap');
    const filter = sel ? {
      name: sel.name,
      inForm: !!sel.closest('#source-filters'),
      shown: !!wrap && !wrap.hidden,
      labelled: !!page.q('label[for="f-visibility"]'),
      options: sel.options.map(o => ({ value: o.value, text: o.textContent })),
      beforeActions: !!wrap && wrap.nextSibling !== null && descendantsAfter(wrap).some(n => n.classList && n.classList.contains('ih-filter-actions'))
    } : null;
    const initialRows = listRows(page);
    const initialUrls = apiRequests(page, 'GET', '/admin/sources').map(r => r.url);
    page.requests.length = 0;
    if (sel) page.setValue(sel, 'Unlisted');
    await settle();
    const filteredUrls = apiRequests(page, 'GET', '/admin/sources').map(r => r.url);
    const filteredRows = listRows(page);
    page.requests.length = 0;
    page.reset(page.byId('source-filters'));
    await settle();
    const clearedUrls = apiRequests(page, 'GET', '/admin/sources').map(r => r.url);
    return summary(page, { filter, initialRows, initialUrls, filteredUrls, filteredRows, clearedUrls, selectedAfterClear: sel ? sel.value : null });
  },

  /** Add source: the dialog has a Visibility select (Listed by default) and the request carries it. */
  async 'sources-add'(input) {
    const page = await boot(Object.assign({ page: 'sources' }, input));
    page.click(page.byId('btn-add-source'));
    await settle();
    const m = page.modal();
    const vis = page.field(m, 'visibility');
    const defaultValue = vis ? vis.value : null;
    const options = vis ? vis.options.map(o => o.value) : null;
    const values = { url: 'https://example.test/repo.json', reason: 'adding a test source' };
    if (input.choose) values.visibility = input.choose;
    await page.submitModal(values);
    const posts = apiRequests(page, 'POST', '/admin/sources');
    return summary(page, { defaultValue, options, bodies: posts.map(r => r.body), csrf: posts.map(r => r.headers['X-CSRF-Token'] || null) });
  },

  /** Edit: changing the visibility asks for confirmation with the consequence, then PATCHes only what changed. */
  async 'sources-edit'(input) {
    const page = await boot(Object.assign({ page: 'sources' }, input));
    page.sourceName = id => input.sources.find(s => s.id === id).name;
    await openSource(page, input.open);
    const form = page.panel().querySelector('form');
    const vis = form.querySelector('[name="visibility"]');
    const initial = vis ? vis.value : null;
    if (input.choose) page.setValue(vis, input.choose);
    Object.keys(input.set || {}).forEach(k => page.setValue(form.querySelector('[name="' + k + '"]'), input.set[k]));
    const note = vis ? vis.parentNode.nextSibling : null;
    const noteText = note ? note.textContent : null;
    page.setValue(form.querySelector('[name="reason"]'), 'changing visibility in a test');
    page.click(form.querySelector('button[type="submit"]'));
    await settle();
    const m = page.modal();
    const confirmation = m ? m.querySelector('.ih-dialog-intro').textContent : null;
    if (m) await page.submitModal({});
    const patches = page.requests.filter(r => r.method === 'PATCH');
    return summary(page, { initial, noteText, confirmation, bodies: patches.map(r => r.body), feedPanel: describeFeedPanel(page) });
  },

  /** The private-feed panel of the source that is opened, for the signed-in roles. */
  async 'sources-panel'(input) {
    const page = await boot(Object.assign({ page: 'sources' }, input));
    page.sourceName = id => input.sources.find(s => s.id === id).name;
    await openSource(page, input.open);
    const dl = page.panel().querySelector('.ih-dl');
    return summary(page, { feedPanel: describeFeedPanel(page), details: dl ? dl.textContent : null });
  },

  /** Generate or Rotate, then the one-time block, then one way of leaving it (close, done, other, reload). */
  async 'sources-feed-token'(input) {
    const page = await boot(Object.assign({ page: 'sources' }, input));
    page.sourceName = id => input.sources.find(s => s.id === id).name;
    await openSource(page, input.open);
    const button = page.byId(input.button || 'btn-feed-generate');
    page.click(button);
    await settle();
    const dialog = page.modal();
    const dialogText = dialog ? dialog.querySelector('.ih-dialog-intro').textContent : null;
    const dialogTitle = dialog ? dialog.querySelector('.modal-title').textContent : null;
    const dialogDanger = dialog ? dialog.querySelector('button[type="submit"]').className : null;
    await page.submitModal({ reason: 'creating the feed in a test' });
    const posts = page.requests.filter(r => r.method === 'POST' && /\/feed-token$/.test(r.url));
    const problem = page.modal() ? page.modal().querySelector('.ih-dialog-problem').textContent : null;
    const shown = describeFeedPanel(page);
    let copyStatus = null;
    if (input.copy && shown && shown.once) {
      const row = page.qa('#private-feed-once .ih-feed-row')[0];
      page.click(row.querySelector('.ih-feed-copy'));
      await settle();
      copyStatus = row.querySelector('[role="status"]').textContent;
    }
    const inputsBefore = page.qa('#private-feed-once input');
    const tokenShownBefore = input.created ? page.everything().includes(input.created.token) : null;
    switch (input.leave) {
      case 'close': page.closePanel(); break;
      case 'done': page.click(page.qa('#private-feed-once button').find(b => b.textContent.trim() === 'Done')); break;
      case 'other': await openSource(page, input.other); break;
      case 'reload': page.click(page.byId('btn-refresh')); break;
      case 'filter': page.setValue(page.byId('f-visibility'), 'Listed'); break;
      case 'pagehide': page.dispatchWindow('pagehide', { persisted: true }); break;
      default: break;
    }
    await settle();
    const all = page.everything();
    const token = input.created ? input.created.token : null;
    return summary(page, {
      bodies: posts.map(r => r.body), urls: posts.map(r => r.url), csrf: posts.map(r => r.headers['X-CSRF-Token'] || null),
      dialogTitle, dialogText, dialogDanger, problem, shown, copyStatus,
      clipboardWrites: page.clipboardWrites,
      after: describeFeedPanel(page),
      onceGone: !page.byId('private-feed-once'),
      tokenShownBefore: tokenShownBefore,
      tokenInDocument: token ? all.includes(token) : null,
      inputsBlanked: inputsBefore.every(i => i.value === ''),
      focusAfter: page.doc.activeElement ? (page.doc.activeElement.id || page.doc.activeElement.tagName) : null
    });
  },

  /** Generate or Rotate whose answer is held while the dialog is cancelled (and, with closePanel, the panel closed). */
  async 'sources-feed-token-cancel'(input) {
    const page = await boot(Object.assign({ page: 'sources', hold: ['POST /admin/sources/' + input.open + '/feed-token'] }, input));
    page.sourceName = id => input.sources.find(s => s.id === id).name;
    await openSource(page, input.open);
    page.click(page.byId(input.button || 'btn-feed-generate'));
    await settle();
    const dialog = page.modal();
    page.setValue(page.field(dialog, 'reason'), 'creating the feed in a test');
    page.click(dialog.querySelector('button[type="submit"]'));
    await settle();
    const posted = page.requests.filter(r => r.method === 'POST' && /\/feed-token$/.test(r.url)).length;
    page.click(dialog.querySelector('.modal-footer button[data-bs-dismiss="modal"]'));
    await settle();
    const dialogGone = !page.doc.body.contains(dialog);
    if (input.closePanel) page.closePanel();
    await settle();
    page.release();
    await settle();
    const token = input.created.token;
    const shown = describeFeedPanel(page);
    return summary(page, {
      posted, dialogGone, shown,
      panelOpen: page.panel().classList.contains('show'),
      tokenInDocument: page.everything().includes(token)
    });
  },

  /** Revoke: Operator posts feed-token/revoke with a reason; the panel then says there is no address. */
  async 'sources-feed-revoke'(input) {
    const page = await boot(Object.assign({ page: 'sources' }, input));
    page.sourceName = id => input.sources.find(s => s.id === id).name;
    await openSource(page, input.open);
    page.click(page.byId('btn-feed-revoke'));
    await settle();
    const dialogText = page.modal().querySelector('.ih-dialog-intro').textContent;
    await page.submitModal({ reason: 'revoking the feed in a test' });
    const posts = page.requests.filter(r => r.method === 'POST' && /\/feed-token\/revoke$/.test(r.url));
    return summary(page, { dialogText, bodies: posts.map(r => r.body), urls: posts.map(r => r.url), after: describeFeedPanel(page) });
  },

  /** Discovery: the Approve dialog has a Visibility select (Listed by default) and the request carries it. */
  async 'discovery-approve'(input) {
    const page = await boot(Object.assign({ page: 'discovery' }, input));
    const approve = page.qa('#cand-list button').find(b => b.textContent.trim().startsWith('Approve'));
    page.click(approve);
    await settle();
    const m = page.modal();
    const vis = page.field(m, 'visibility');
    const defaultValue = vis ? vis.value : null;
    const options = vis ? vis.options.map(o => o.value) : null;
    const values = { rights: 'Permitted', rightsEvidence: 'https://example.test/permission', reason: 'approving in a test' };
    if (input.choose) values.visibility = input.choose;
    await page.submitModal(values);
    const posts = page.requests.filter(r => r.method === 'POST' && /\/approve$/.test(r.url));
    return summary(page, { defaultValue, options, bodies: posts.map(r => r.body) });
  }
};

function descendantsAfter(node) {
  const out = [];
  for (let x = node.nextSibling; x; x = x.nextSibling) out.push(x);
  return out;
}

(async function main() {
  const chunks = [];
  for await (const chunk of process.stdin) chunks.push(chunk);
  const raw = Buffer.concat(chunks).toString('utf8').trim();
  const input = raw ? JSON.parse(raw) : {};
  if (!scenarios[scenario]) throw new Error('Unknown scenario: ' + scenario);
  const result = await scenarios[scenario](input);
  process.stdout.write(JSON.stringify(result));
})().catch(err => {
  process.stderr.write(String(err && err.stack || err));
  process.exit(1);
});
