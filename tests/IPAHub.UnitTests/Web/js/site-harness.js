/*
 * Behavioural harness for the public site's scripts (src/IPAHub.Host/wwwroot/js). Runs the real ui.js and page
 * scripts in a node:vm context with a small in-memory DOM and a jQuery subset, drives them the way a browser would
 * (ready callbacks, clicks, history navigation, API answers), and prints what happened as JSON.
 *
 * Usage: node site-harness.js <wwwroot> <scenario> < input.json
 * The DOM model is deliberately small but strict: an unsupported selector or jQuery method throws instead of quietly
 * doing nothing, and focus follows browser rules (only focusable, connected, visible elements take focus; a focused
 * element that becomes hidden or leaves the document gives focus back to <body>).
 * What a page does not have by default is really absent (storage, clipboard, fetch, bootstrap, document.execCommand):
 * a scenario asks for each through createPage options, in a mode that works, refuses or throws. Timers of a second or
 * more (toasts, "Copied", request timeouts) never run by themselves: page.advance(ms) moves that clock.
 * Used by tests/IPAHub.UnitTests/Web/SiteScriptBehaviourTests.cs and SharedUiBehaviourTests.cs.
 */
'use strict';
const fs = require('fs');
const path = require('path');
const vm = require('vm');

/* ---------------- minimal DOM ---------------- */

class FakeText {
  constructor(doc, text) { this.ownerDocument = doc; this.nodeType = 3; this.parentNode = null; this.data = String(text); }
  get textContent() { return this.data; }
  set textContent(v) { this.data = String(v); }
  remove() { if (this.parentNode) this.parentNode.removeChild(this); }
}

class FakeNode {
  constructor(doc, tag) {
    this.ownerDocument = doc;
    this.nodeType = 1;
    this.tagName = String(tag).toUpperCase();
    this.childNodes = [];
    this.parentNode = null;
    this.attrs = new Map();
    this.listeners = {};
    this._value = '';
    this._selected = undefined;
    this.checked = false;
    this.disabled = false;
  }

  get children() { return this.childNodes.filter(n => n.nodeType === 1); }
  get firstChild() { return this.childNodes[0] || null; }
  get id() { return this.getAttribute('id') || ''; }
  set id(v) { this.setAttribute('id', v); }
  get className() { return this.getAttribute('class') || ''; }
  set className(v) { this.setAttribute('class', v); }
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

  setAttribute(n, v) { this.attrs.set(n, String(v)); }
  getAttribute(n) { return this.attrs.has(n) ? this.attrs.get(n) : null; }
  hasAttribute(n) { return this.attrs.has(n); }
  removeAttribute(n) { this.attrs.delete(n); }

  appendChild(c) {
    if (c.parentNode) c.parentNode.removeChild(c);
    c.parentNode = this;
    this.childNodes.push(c);
    return c;
  }
  insertBefore(c, ref) {
    if (!ref) return this.appendChild(c);
    if (c.parentNode) c.parentNode.removeChild(c);
    c.parentNode = this;
    this.childNodes.splice(this.childNodes.indexOf(ref), 0, c);
    return c;
  }
  removeChild(c) {
    const i = this.childNodes.indexOf(c);
    if (i >= 0) this.childNodes.splice(i, 1);
    c.parentNode = null;
    return c;
  }
  remove() { if (this.parentNode) this.parentNode.removeChild(this); }

  get textContent() { return this.childNodes.map(c => c.textContent).join(''); }
  set textContent(v) {
    this.childNodes.forEach(c => { c.parentNode = null; });
    this.childNodes = [];
    if (v !== '' && v !== null && v !== undefined) this.appendChild(new FakeText(this.ownerDocument, v));
  }

  /* form controls */
  get options() { return descendants(this).filter(n => n.tagName === 'OPTION'); }
  get value() {
    if (this.tagName === 'OPTION') return this.hasAttribute('value') ? this.getAttribute('value') : this.textContent;
    if (this.tagName === 'SELECT') {
      if (this._selected === undefined) return this.options.length ? this.options[0].value : '';
      return this._selected;
    }
    return this._value;
  }
  set value(v) {
    v = String(v);
    if (this.tagName === 'SELECT') this._selected = this.options.some(o => o.value === v) ? v : '';
    else this._value = v;
  }
  get elements() {
    const map = {};
    descendants(this).forEach(n => { const name = n.getAttribute('name'); if (name) map[name] = n; });
    return map;
  }
  reset() {
    descendants(this).forEach(n => {
      if (n.tagName === 'INPUT') { n._value = n.getAttribute('value') || ''; n.checked = n.hasAttribute('checked'); }
      if (n.tagName === 'SELECT') n._selected = undefined;
    });
    this.dispatch('reset');
  }

  /* events and focus */
  addEventListener(t, fn) { (this.listeners[t] = this.listeners[t] || []).push(fn); }
  removeEventListener(t, fn) { const l = this.listeners[t] || []; const i = l.indexOf(fn); if (i >= 0) l.splice(i, 1); }
  dispatch(type, init) {
    const ev = Object.assign({ type: type, target: this, defaultPrevented: false, preventDefault() { this.defaultPrevented = true; } }, init || {});
    for (let n = this; n; n = n.parentNode) (n.listeners[type] || []).slice().forEach(fn => fn.call(n, ev));
    return ev;
  }
  click() { if (!this.disabled) this.dispatch('click'); }
  get isConnected() { let n = this; while (n.parentNode) n = n.parentNode; return n === this.ownerDocument.documentElement; }
  get hidden() {
    for (let n = this; n && n.nodeType === 1; n = n.parentNode) {
      if (n.classList.contains('d-none')) return true;
      // A Bootstrap dialog is display: none until it is shown.
      if (n.classList.contains('modal') && !n.classList.contains('show')) return true;
    }
    return false;
  }
  get focusable() {
    if (this.disabled || this.hasAttribute('disabled')) return false;
    if (this.hasAttribute('tabindex')) return true;
    if (this.tagName === 'A') return this.hasAttribute('href');
    return ['BUTTON', 'INPUT', 'SELECT', 'TEXTAREA'].includes(this.tagName);
  }
  focus() { if (this.isConnected && !this.hidden && this.focusable) this.ownerDocument._active = this; }
  blur() { if (this.ownerDocument._active === this) this.ownerDocument._active = null; }
  /* Layout is not modelled: a scenario that needs a size gives the element one (node.rect = { height: 64 }). */
  getBoundingClientRect() {
    if (!this.rect) throw new Error('Layout is not modelled: set rect on <' + this.tagName.toLowerCase() + '> first');
    return Object.assign({ top: 0, left: 0, right: 0, bottom: 0, width: 0, height: 0 }, this.rect);
  }
  /* inline style through the CSSOM only (custom properties); the style attribute stays forbidden to the scripts */
  get style() {
    if (!this._style) {
      const props = {};
      this._style = {
        setProperty: (name, value) => { props[name] = String(value); },
        removeProperty: (name) => { delete props[name]; },
        getPropertyValue: (name) => Object.prototype.hasOwnProperty.call(props, name) ? props[name] : ''
      };
    }
    return this._style;
  }
  /* text selection of a field: [start, end], or null when nothing was selected */
  get selection() { return this._selection || null; }
  select() { this._selection = [0, this.value.length]; }
  setSelectionRange(start, end) { this._selection = [start, end]; }
  contains(n) { for (; n; n = n.parentNode) if (n === this) return true; return false; }
  matches(sel) { return matches(this, sel); }
  querySelector(sel) { return queryAll(this, sel)[0] || null; }
  querySelectorAll(sel) { return queryAll(this, sel); }
}

function descendants(root) {
  const out = [];
  (function walk(n) { n.children.forEach(c => { out.push(c); walk(c); }); })(root);
  return out;
}

function matchesCompound(node, sel) {
  let rest = sel.trim();
  if (!rest || /\s/.test(rest.replace(/\[[^\]]*\]/g, ''))) throw new Error('Unsupported selector (combinators): "' + sel + '"');
  const tag = /^(?:[a-zA-Z][a-zA-Z0-9-]*|\*)/.exec(rest);
  if (tag) {
    if (tag[0] !== '*' && node.tagName !== tag[0].toUpperCase()) return false;
    rest = rest.slice(tag[0].length);
  }
  while (rest) {
    let t;
    if ((t = /^#([\w-]+)/.exec(rest))) { if (node.id !== t[1]) return false; }
    else if ((t = /^\.([\w-]+)/.exec(rest))) { if (!node.classList.contains(t[1])) return false; }
    else if ((t = /^\[([\w-]+)(?:=(?:"([^"]*)"|([^\]"]*)))?\]/.exec(rest))) {
      const want = t[2] !== undefined ? t[2] : t[3];
      if (want === undefined ? !node.hasAttribute(t[1]) : node.getAttribute(t[1]) !== want) return false;
    }
    else if ((t = /^:not\(([^)]*)\)/.exec(rest))) { if (matchesCompound(node, t[1])) return false; }
    else throw new Error('Unsupported selector: "' + sel + '"');
    rest = rest.slice(t[0].length);
  }
  return true;
}

function matches(node, sel) {
  return node.nodeType === 1 && sel.split(',').some(part => matchesCompound(node, part));
}

function queryAll(root, sel) { return descendants(root).filter(n => matches(n, sel)); }

class FakeDocument {
  constructor() {
    this.documentElement = new FakeNode(this, 'html');
    this.body = new FakeNode(this, 'body');
    this.documentElement.appendChild(this.body);
    this._active = null;
    this.hidden = false;
    this.listeners = {};
  }
  createElement(tag) { return new FakeNode(this, tag); }
  createTextNode(text) { return new FakeText(this, text); }
  getElementById(id) { return descendants(this.documentElement).find(n => n.id === id) || null; }
  querySelector(sel) { return queryAll(this.documentElement, sel)[0] || null; }
  querySelectorAll(sel) { return queryAll(this.documentElement, sel); }
  contains(n) {
    // As in browsers: anything but a node (a selector string, a jQuery object) is a TypeError, not "false".
    if (n !== null && !(n instanceof FakeNode) && !(n instanceof FakeText)) throw new TypeError("Failed to execute 'contains' on 'Node': parameter 1 is not of type 'Node'.");
    return !!n && n.isConnected;
  }
  get activeElement() { const a = this._active; return a && a.isConnected && !a.hidden ? a : this.body; }
  addEventListener(t, fn) { (this.listeners[t] = this.listeners[t] || []).push(fn); }
  removeEventListener(t, fn) { const l = this.listeners[t] || []; const i = l.indexOf(fn); if (i >= 0) l.splice(i, 1); }
  dispatch(type) { (this.listeners[type] || []).slice().forEach(fn => fn.call(this, { type: type, target: this })); }
  /** As in browsers, for events built by the page itself (new CustomEvent(...)). */
  dispatchEvent(ev) {
    if (!ev || typeof ev.type !== 'string') throw new TypeError("Failed to execute 'dispatchEvent': parameter 1 is not of type 'Event'.");
    ev.target = this;
    (this.listeners[ev.type] || []).slice().forEach(fn => fn.call(this, ev));
    return true;
  }
}

/** h('ul', { id: 'x', class: 'a b' }, [children or strings]) */
function builder(doc) {
  return function h(tag, attrs, children) {
    const n = doc.createElement(tag);
    Object.keys(attrs || {}).forEach(k => {
      if (k === 'value' && tag !== 'option') n._value = String(attrs[k]);
      if (k === 'checked') n.checked = !!attrs[k];
      n.setAttribute(k, attrs[k] === true ? '' : attrs[k]);
    });
    (children || []).forEach(c => { if (c) n.appendChild(typeof c === 'string' ? doc.createTextNode(c) : c); });
    return n;
  };
}

/* ---------------- jQuery subset ---------------- */

function makeJQuery(doc, readyQueue) {
  function toNodes(arg) {
    if (arg === null || arg === undefined) return [];
    if (typeof arg === 'string') {
      if (arg.trim().charAt(0) === '<') throw new Error('The harness does not parse markup: ' + arg);
      return queryAll(doc.documentElement, arg);
    }
    if (arg.jquery) return arg.toArray();
    if (Array.isArray(arg)) return arg.slice();
    return [arg];
  }

  function itemNodes(item) {
    if (item === null || item === undefined) return [];
    if (typeof item === 'string' || typeof item === 'number') {
      if (/</.test(String(item))) throw new Error('Markup passed to append: ' + item);
      return [doc.createTextNode(String(item))];
    }
    if (item.jquery) return item.toArray();
    if (Array.isArray(item)) return item.reduce((all, i) => all.concat(itemNodes(i)), []);
    return [item];
  }

  class JQ {
    constructor(nodes) {
      this.nodes = nodes.filter((n, i) => nodes.indexOf(n) === i);
      this.nodes.forEach((n, i) => { this[i] = n; });
      this.length = this.nodes.length;
      this.jquery = 'harness';
    }
    toArray() { return this.nodes.slice(); }
    each(fn) { this.nodes.forEach((n, i) => fn.call(n, i, n)); return this; }
    empty() { this.nodes.forEach(n => { n.textContent = ''; }); return this; }
    append(...items) {
      const add = items.reduce((all, i) => all.concat(itemNodes(i)), []);
      if (this.nodes.length > 1 && add.some(n => n.nodeType === 1)) throw new Error('append of elements to several targets is not modelled');
      this.nodes.forEach(n => add.forEach(a => n.appendChild(a)));
      return this;
    }
    prepend(...items) {
      const add = items.reduce((all, i) => all.concat(itemNodes(i)), []);
      this.nodes.forEach(n => add.slice().reverse().forEach(a => n.insertBefore(a, n.firstChild)));
      return this;
    }
    text(v) {
      if (v === undefined) return this.nodes.map(n => n.textContent).join('');
      this.nodes.forEach(n => { n.textContent = String(v); });
      return this;
    }
    attr(name, v) {
      if (v === undefined) { const a = this.nodes[0] ? this.nodes[0].getAttribute(name) : null; return a === null ? undefined : a; }
      this.nodes.forEach(n => n.setAttribute(name, v));
      return this;
    }
    removeAttr(name) { this.nodes.forEach(n => n.removeAttribute(name)); return this; }
    prop(name, v) {
      if (v === undefined) return this.nodes[0] ? this.nodes[0][name] : undefined;
      this.nodes.forEach(n => { n[name] = v; });
      return this;
    }
    addClass(c) { this.nodes.forEach(n => n.classList.add(...String(c).split(/\s+/).filter(Boolean))); return this; }
    removeClass(c) { this.nodes.forEach(n => n.classList.remove(...String(c).split(/\s+/).filter(Boolean))); return this; }
    toggleClass(c, on) { this.nodes.forEach(n => n.classList.toggle(c, on === undefined ? undefined : !!on)); return this; }
    hasClass(c) { return this.nodes.some(n => n.classList.contains(c)); }
    find(sel) { return new JQ(this.nodes.reduce((all, n) => all.concat(queryAll(n, sel)), [])); }
    children(sel) { return new JQ(this.nodes.reduce((all, n) => all.concat(n.children.filter(c => !sel || matches(c, sel))), [])); }
    filter(f) { return new JQ(this.nodes.filter((n, i) => typeof f === 'function' ? f.call(n, i, n) : matches(n, f))); }
    not(sel) { return new JQ(this.nodes.filter(n => !matches(n, sel))); }
    is(sel) { return this.nodes.some(n => matches(n, sel)); }
    remove() { this.nodes.forEach(n => n.remove()); return this; }
    on(type, sel, fn) {
      if (typeof sel === 'function') { fn = sel; sel = null; }
      this.nodes.forEach(n => n.addEventListener(type, sel
        ? function (ev) { if (ev.target && ev.target.nodeType === 1 && matches(ev.target, sel)) fn.call(ev.target, ev); }
        : fn));
      return this;
    }
  }

  function $(arg) {
    if (typeof arg === 'function') { readyQueue.push(arg); return undefined; }
    return new JQ(toNodes(arg));
  }
  $.fn = JQ.prototype;
  $.extend = function (target) {
    for (let i = 1; i < arguments.length; i++) {
      const src = arguments[i] || {};
      Object.keys(src).forEach(k => { if (src[k] !== undefined) target[k] = src[k]; });
    }
    return target;
  };
  return $;
}

/* ---------------- page runtime ---------------- */

const wwwroot = process.argv[2];
const scenario = process.argv[3];

function readScript(rel) { return fs.readFileSync(path.join(wwwroot, rel), 'utf8'); }

function settle(ms) { return new Promise(r => setTimeout(r, ms === undefined ? 80 : ms)); }

/**
 * Web Storage. mode 'memory' works; 'throw' refuses every call (SecurityError, as with storage blocked); 'full' reads
 * but refuses to write (QuotaExceededError). data is the content, visible to the scenario.
 */
function fakeStorage(mode, data) {
  const refuse = () => { throw new DOMException('The operation is insecure.', 'SecurityError'); };
  if (mode === 'throw') return { getItem: refuse, setItem: refuse, removeItem: refuse };
  return {
    getItem: k => Object.prototype.hasOwnProperty.call(data, k) ? data[k] : null,
    setItem: (k, v) => {
      if (mode === 'full') throw new DOMException('The quota has been exceeded.', 'QuotaExceededError');
      data[k] = String(v);
    },
    removeItem: k => { delete data[k]; }
  };
}

/** A fetch Response from { status, headers, body }. A HEAD answer never has a body, whatever the server would send. */
function fakeResponse(spec, method) {
  spec = spec || {};
  const headers = {};
  Object.keys(spec.headers || {}).forEach(k => { headers[k.toLowerCase()] = String(spec.headers[k]); });
  const status = spec.status === undefined ? 200 : spec.status;
  const body = method === 'HEAD' || spec.body === undefined || spec.body === null ? ''
    : typeof spec.body === 'string' ? spec.body : JSON.stringify(spec.body);
  return {
    ok: status >= 200 && status < 300,
    status: status,
    headers: { get: n => Object.prototype.hasOwnProperty.call(headers, String(n).toLowerCase()) ? headers[String(n).toLowerCase()] : null },
    json: () => Promise.resolve().then(() => JSON.parse(body)),
    text: () => Promise.resolve(body)
  };
}

/**
 * A fresh page: document, window (the vm global), jQuery subset, the real ui.js, a recording API stub and live-region
 * capture. respond(path, params) returns the API's answer; throw an object with a status to make the call fail.
 * Optional parts of a browser, each absent unless asked for:
 *   local / session: 'memory' | 'throw' | 'full' | 'denied' (reading window.localStorage itself throws), with
 *     localData / sessionData as the initial content (page.local / page.session show the content afterwards);
 *   clipboard: 'resolve' | 'reject' | 'throw' (page.clipboardWrites records what was written);
 *   execCommand: true | false | 'throw' (page.execCalls records the focused field at that moment);
 *   fetch(call, init): returns { status, headers, body }, 'network' (fails) or 'hang' (no answer); page.fetches records;
 *   bootstrap: true for a Modal that shows, hides and is disposed (page.modals; page.installBootstrap() adds it
 *     later, like a script that arrives late); toasts: true for the #toast-region;
 *   resizeObserver: true for a ResizeObserver whose callbacks the scenario runs (page.resizeObservers[i].fire());
 *   prepare(sandbox): last changes before ui.js runs.
 */
function createPage(opts) {
  opts = opts || {};
  const doc = new FakeDocument();
  const h = builder(doc);
  const ready = [];
  const calls = [];
  const announcements = [];
  const windowListeners = {};
  const longTimers = [];
  let clock = 0;
  const local = Object.assign({}, opts.localData), session = Object.assign({}, opts.sessionData);
  const clipboardWrites = [], execCalls = [], fetches = [], modals = [], resizeObservers = [];
  const url = new URL(opts.url || 'https://sideload.test/');
  const location = { origin: url.origin, pathname: url.pathname, search: url.search, href: url.href };
  const sandbox = {
    console: console,
    URL: URL,
    URLSearchParams: URLSearchParams,
    AbortController: AbortController,
    DOMException: DOMException,
    // Short timers are real. Long ones (a second or more) wait for page.advance().
    setTimeout: function (fn, ms) {
      const args = Array.prototype.slice.call(arguments, 2);
      if (!(ms >= 1000)) return setTimeout.apply(null, [fn, ms].concat(args));
      const timer = { at: clock + ms, done: false, run: () => fn.apply(null, args) };
      longTimers.push(timer);
      return timer;
    },
    clearTimeout: function (timer) {
      if (longTimers.indexOf(timer) >= 0) timer.done = true;
      else clearTimeout(timer);
    },
    setInterval: function () { return 0; },
    clearInterval: function () { },
    document: doc,
    location: location,
    history: {
      pushState: function (s, t, u) { const n = new URL(u, url); location.pathname = n.pathname; location.search = n.search; },
      replaceState: function (s, t, u) { const n = new URL(u, url); location.pathname = n.pathname; location.search = n.search; }
    },
    navigator: {},
    addEventListener: function (t, fn) { (windowListeners[t] = windowListeners[t] || []).push(fn); },
    removeEventListener: function () { }
  };
  sandbox.window = sandbox;
  sandbox.CustomEvent = function CustomEvent(type, init) {
    this.type = String(type);
    this.detail = init && init.detail !== undefined ? init.detail : null;
  };
  [['localStorage', opts.local, local], ['sessionStorage', opts.session, session]].forEach(([name, mode, data]) => {
    if (mode === 'denied') {
      Object.defineProperty(sandbox, name, { configurable: true, get() { throw new DOMException('The operation is insecure.', 'SecurityError'); } });
    } else if (mode) sandbox[name] = fakeStorage(mode, data);
  });
  if (opts.clipboard) {
    sandbox.navigator.clipboard = {
      writeText: function (text) {
        if (opts.clipboard === 'throw') throw new TypeError('writeText is not available');
        if (opts.clipboard === 'reject') return Promise.reject(new DOMException('Write permission denied.', 'NotAllowedError'));
        clipboardWrites.push(String(text));
        return Promise.resolve();
      }
    };
  }
  if (opts.execCommand !== undefined) {
    doc.execCommand = function (command) {
      const a = doc.activeElement;
      execCalls.push({
        command: command, tag: a.tagName, value: a.value, selection: a.selection, readonly: a.hasAttribute('readonly'),
        cls: a.className, hidden: a.hidden, insideModal: !!(a.parentNode && a.parentNode.classList && a.parentNode.classList.contains('modal'))
      });
      if (opts.execCommand === 'throw') throw new Error('execCommand is not supported');
      return opts.execCommand;
    };
  }
  if (opts.fetch) {
    sandbox.fetch = function (target, init) {
      init = init || {};
      const parsed = new URL(String(target), url);
      const call = { method: init.method || 'GET', url: parsed.href, path: parsed.pathname + parsed.search, aborted: false };
      fetches.push(call);
      return new Promise(function (resolve, reject) {
        const abort = () => { call.aborted = true; reject(new DOMException('The operation was aborted.', 'AbortError')); };
        if (init.signal) {
          if (init.signal.aborted) { abort(); return; }
          init.signal.addEventListener('abort', abort, { once: true });
        }
        Promise.resolve().then(() => opts.fetch(call, init)).then(spec => {
          if (spec === 'hang') return;
          if (spec === 'network') reject(new TypeError('Failed to fetch'));
          else resolve(fakeResponse(spec, call.method));
        }, reject);
      });
    };
  }
  const installBootstrap = () => {
    sandbox.bootstrap = {
      Modal: function Modal(element) {
        const record = { element: element, shown: 0, hidden: 0, disposed: 0 };
        modals.push(record);
        // Like Bootstrap's, a disposed Modal has let go of its element: using it again is a TypeError.
        const alive = () => { if (record.disposed) throw new TypeError('This Modal was disposed.'); };
        // Bootstrap moves focus into the dialog when it opens; closing it leaves focus to the page's own handler.
        this.show = function () { alive(); record.shown++; element.classList.add('show'); element.focus(); element.dispatch('shown.bs.modal'); };
        this.hide = function () { alive(); record.hidden++; element.classList.remove('show'); element.dispatch('hidden.bs.modal'); };
        this.dispose = function () { alive(); record.disposed++; };
      }
    };
  };
  if (opts.bootstrap) installBootstrap();
  if (opts.resizeObserver) {
    sandbox.ResizeObserver = function ResizeObserver(callback) {
      const record = { targets: [], fire: () => callback([], this) };
      resizeObservers.push(record);
      this.observe = function (node) { record.targets.push(node); };
      this.disconnect = function () { record.targets.length = 0; };
    };
  }
  if (opts.prepare) opts.prepare(sandbox);
  sandbox.jQuery = makeJQuery(doc, ready);
  sandbox.IPAHub = {
    api: {
      get: function (p, params, signal, options) {
        calls.push({ path: p, params: params ? JSON.parse(JSON.stringify(params)) : null, fresh: !!(options && options.fresh) });
        return new Promise(function (resolve, reject) {
          let answer;
          try { answer = opts.respond ? opts.respond(p, params) : null; } catch (err) { reject(err); return; }
          resolve(answer);
        });
      },
      isAbort: function (err) { return !!err && err.name === 'AbortError'; }
    }
  };
  vm.createContext(sandbox);

  const live = h('div', { id: 'live-region', 'aria-live': 'polite' });
  doc.body.appendChild(live);
  if (opts.toasts) doc.body.appendChild(h('div', { id: 'toast-region', class: 'toast-region', 'aria-live': 'polite' }));

  const page = {
    doc, h, sandbox, calls, announcements, location, local, session, clipboardWrites, execCalls, fetches, modals, resizeObservers,
    installBootstrap,
    /** Moves the clock of the long timers and runs those that are due. */
    async advance(ms) {
      clock += ms;
      longTimers.filter(t => !t.done && t.at <= clock).forEach(t => { t.done = true; t.run(); });
      await settle();
    },
    toasts() {
      const region = doc.getElementById('toast-region');
      return region ? region.children.map(t => ({ kind: t.className.replace(/^.*ih-toast-/, ''), text: t.querySelector('.ih-toast-text').textContent })) : [];
    },
    run(rel) {
      vm.runInContext(readScript(rel), sandbox, { filename: rel });
      return page;
    },
    async start() {
      while (ready.length) ready.shift()();
      await settle();
    },
    async popstate(search) {
      location.search = search;
      (windowListeners.popstate || []).forEach(fn => fn({ type: 'popstate' }));
      await settle();
    },
    /** The window's pageshow event: persisted is true for a page restored from the back-forward cache. */
    async pageshow(persisted) {
      (windowListeners.pageshow || []).forEach(fn => fn({ type: 'pageshow', persisted: !!persisted }));
      await settle();
    },
    get ui() { return sandbox.IPAHub.ui; },
    text(id) { const n = doc.getElementById(id); return n ? n.textContent : null; },
    describeActive() {
      const a = doc.activeElement;
      return a === doc.body ? 'body' : (a.id ? '#' + a.id : a.tagName.toLowerCase() + ':' + a.textContent.trim());
    }
  };
  page.run('js/ui.js');
  // Record every announcement (the live region keeps only the last one, which is what a screen reader reads).
  const realAnnounce = sandbox.IPAHub.ui.announce;
  sandbox.IPAHub.ui.announce = function (message) { announcements.push(message); return realAnnounce(message); };
  return page;
}

function app(id, name) {
  return {
    id: id, name: name, bundleId: 'com.example.' + id, developer: 'Example', category: 'apps', latestVersion: '1.0',
    updatedAt: '2026-12-01T00:00:00Z', sourceCount: 1, variantCount: 1, iconUrl: null, verified: false
  };
}

/* ---------------- fixtures ---------------- */

function exploreDom(page, preset) {
  const h = page.h, doc = page.doc;
  if (preset) doc.body.setAttribute('data-preset-category', preset);
  const opt = (v, t) => h('option', { value: v }, [t]);
  doc.body.appendChild(h('main', { id: 'main', tabindex: '-1' }, [
    h('form', { id: 'filters' }, [
      h('input', { id: 'f-q', name: 'q', type: 'search' }),
      h('div', { id: 'f-q-error', class: 'invalid-feedback' }),
      preset ? null : h('select', { id: 'f-category', name: 'category' }, [opt('', 'All')]), // category pages have no category field
      h('input', { id: 'f-tag', name: 'tag', type: 'text' }),
      h('datalist', { id: 'tag-options' }),
      h('select', { id: 'f-mod', name: 'modification' }, [opt('', 'Any'), opt('Original', 'Original')]),
      h('input', { id: 'f-minos', name: 'minOS', type: 'text' }),
      h('div', { id: 'f-minos-error', class: 'invalid-feedback' }, ['Use a version number such as 15 or 16.4.']),
      h('select', { id: 'f-updated', name: 'updatedWithin' }, [opt('', 'Any time'), opt('1', 'Day'), opt('7', '7'), opt('30', '30'), opt('90', '90'), opt('365', 'Year')]),
      h('select', { id: 'f-score', name: 'minScore' }, [opt('', 'Any'), opt('40', '40'), opt('60', '60'), opt('80', '80'), opt('90', '90')]),
      h('input', { id: 'f-verified', name: 'verified', type: 'checkbox' }),
      h('select', { id: 'f-sort', name: 'sort' }, [opt('updated', 'Updated'), opt('relevance', 'Best match'), opt('name', 'Name'), opt('score', 'Score'), opt('created', 'Created')]),
      h('button', { id: 'apply', type: 'submit' }, ['Apply']),
      h('span', { id: 'filter-count', class: 'd-none' })
    ]),
    h('p', { id: 'result-summary', 'aria-live': 'off' }),
    h('div', { id: 'results' }),
    h('button', { id: 'load-more', type: 'button', class: 'd-none' }, ['Load more'])
  ]));
}

function statusDom(page) {
  const h = page.h;
  page.doc.body.appendChild(h('main', { id: 'main', tabindex: '-1' }, [
    h('button', { id: 'refresh', type: 'button' }, ['Refresh']),
    h('div', { id: 'overall' }),
    h('div', { id: 'status-facts' }),
    h('p', { id: 'generated-at' }),
    h('div', { id: 'publications' })
  ]));
}

function updatesDom(page) {
  const h = page.h;
  const opt = (v, t) => h('option', { value: v }, [t]);
  page.doc.body.appendChild(h('main', { id: 'main', tabindex: '-1' }, [
    h('form', { id: 'update-filters' }, [
      h('select', { name: 'category' }, [opt('', 'All')]),
      h('select', { name: 'days' }, [opt('', 'Any'), opt('1', '1'), opt('7', '7'), opt('30', '30'), opt('90', '90')])
    ]),
    h('p', { id: 'result-summary' }),
    h('div', { id: 'feed' }),
    h('button', { id: 'load-more', type: 'button', class: 'd-none' }, ['Load more'])
  ]));
}

function stateSummary(page, id) {
  const n = page.doc.getElementById(id);
  const title = n.querySelector('.state-title');
  return {
    childTags: n.children.map(c => c.tagName),
    title: title ? title.textContent : null,
    hasRetry: n.querySelectorAll('button').some(b => /Try again/.test(b.textContent)),
    links: n.querySelectorAll('a[href]').map(a => a.getAttribute('href'))
  };
}

/* ---------------- scenarios ---------------- */

const scenarios = {
  /** ui.searchProblem for each text: null or the message. */
  async search(input) {
    const page = createPage();
    return input.cases.map(text => page.ui.searchProblem(text));
  },

  /** ui.appFilterProblem for each state: null or { field, message }. */
  async filters(input) {
    const page = createPage();
    return input.cases.map(state => page.ui.appFilterProblem(state));
  },

  /** Loading, empty and error states rendered into a <ul>, an <ol> and a <div>. */
  async states() {
    const page = createPage();
    const h = page.h, ui = page.ui;
    ['list', 'olist', 'block'].forEach((id, i) => page.doc.body.appendChild(h(['ul', 'ol', 'div'][i], { id: id })));
    const out = {};
    const record = (name, id, fn) => { fn('#' + id); out[name] = stateSummary(page, id); };
    record('skeletonInUl', 'list', c => ui.skeletonCards(c, 3));
    record('linesInOl', 'olist', c => ui.skeletonLines(c, 2));
    record('emptyInUl', 'list', c => ui.emptyState(c, 'Nothing here', 'Later.'));
    record('serverErrorInUl', 'list', c => ui.errorState(c, { status: 500, title: 'Server error' }, function () { }));
    record('networkErrorInOl', 'olist', c => ui.errorState(c, { status: 0, title: 'Network error' }, function () { }));
    record('rateLimitedInDiv', 'block', c => ui.errorState(c, { status: 429, title: 'Too many requests' }, function () { }));
    record('validationErrorInUl', 'list', c => ui.errorState(c, { status: 400, title: 'Invalid request' }, function () { }));
    record('notFoundInDiv', 'block', c => ui.errorState(c, { status: 404, title: 'Not found' }, function () { }));
    record('emptyInDiv', 'block', c => ui.emptyState(c, 'Nothing here', 'Later.'));
    return out;
  },

  /** ui.loadMoreFocus: where focus lands after the next page is in the DOM. */
  async loadMoreFocus() {
    const out = {};
    async function run(name, setup) {
      const page = createPage();
      const h = page.h;
      const results = h('div', { id: 'results' }, [h('article', { class: 'app-card' }, [h('a', { href: '/app/1' }, ['First'])])]);
      const more = h('button', { id: 'load-more', type: 'button' }, ['Load more']);
      const other = h('input', { id: 'elsewhere', type: 'text' });
      page.doc.body.appendChild(h('main', {}, [other, h('p', { id: 'result-summary' }, ['Showing 1 app.']), results, more]));
      const added = h('article', { class: 'app-card' }, [h('h3', {}, [h('a', { href: '/app/2' }, ['Second'])])]);
      const bare = h('article', { id: 'bare', class: 'app-card' }, ['No links']);
      const ctx = { page, results, more, other, added, bare };
      out[name] = await setup(ctx);
    }
    const describe = (ctx) => ({ active: ctx.page.describeActive(), tabindex: ctx.page.doc.activeElement.getAttribute('tabindex') });

    await run('moreRemainKeepsButton', async (c) => {
      c.more.focus();
      const settle = c.page.ui.loadMoreFocus('#load-more');
      c.more.disabled = true; c.results.appendChild(c.added); c.more.disabled = false;
      settle(true, c.added, '#result-summary');
      return describe(c);
    });
    await run('lastPageMovesToFirstNewLink', async (c) => {
      c.more.focus();
      const settle = c.page.ui.loadMoreFocus(c.page.sandbox.jQuery('#load-more'));
      c.results.appendChild(c.added); c.more.classList.add('d-none');
      settle(false, c.added, '#result-summary');
      return describe(c);
    });
    await run('lastPageWithoutLinksFocusesTheItem', async (c) => {
      c.more.focus();
      const settle = c.page.ui.loadMoreFocus('#load-more');
      c.results.appendChild(c.bare); c.more.classList.add('d-none');
      settle(false, c.bare, '#result-summary');
      return describe(c);
    });
    await run('lastPageWithNothingNewFocusesFallback', async (c) => {
      c.more.focus();
      const settle = c.page.ui.loadMoreFocus('#load-more');
      c.more.classList.add('d-none');
      settle(false, undefined, '#result-summary');
      return describe(c);
    });
    await run('detachedItemFallsBack', async (c) => {
      c.more.focus();
      const settle = c.page.ui.loadMoreFocus('#load-more');
      c.more.classList.add('d-none');
      settle(false, c.added, '#result-summary');
      return describe(c);
    });
    await run('buttonWithoutFocusLeavesFocusAlone', async (c) => {
      c.other.focus();
      const settle = c.page.ui.loadMoreFocus('#load-more');
      c.results.appendChild(c.added); c.more.classList.add('d-none');
      settle(false, c.added, '#result-summary');
      return describe(c);
    });
    return out;
  },

  /** Explore pages opened at each URL: what was requested, announced and shown. */
  async explore(input) {
    const out = [];
    for (const c of input.cases) {
      const page = createPage({
        url: 'https://sideload.test' + c.url,
        respond: (p) => {
          if (p === '/apps') {
            if (c.appsError) throw c.appsError;
            return { items: (c.apps || []).map((n, i) => app(i + 1, n)), nextCursor: null };
          }
          return [];
        }
      });
      exploreDom(page, c.preset);
      page.run('js/pages/explore.js');
      await page.start();
      if (typeof c.popstate === 'string') await page.popstate(c.popstate);
      const f = page.doc.getElementById('filters').elements;
      for (const step of c.steps || []) {
        if (step.q !== undefined && step.q !== null) f.q.value = step.q;
        if (step.sort) f.sort.value = step.sort;
        f.sort.dispatch('change');
        await settle();
      }
      out.push({
        sort: f.sort.value,
        filterCount: page.text('filter-count'),
        url: page.location.pathname + page.location.search,
        appsRequests: page.calls.filter(x => x.path === '/apps').map(x => x.params),
        announcements: page.announcements,
        summary: page.text('result-summary'),
        results: stateSummary(page, 'results'),
        invalid: ['q', 'category', 'minOS', 'tag', 'updatedWithin', 'minScore'].filter(n => f[n] && f[n].getAttribute('aria-invalid') === 'true')
      });
    }
    return out;
  },

  /** Explore "Load more" pressed with the keyboard until the last page: where focus goes. */
  async exploreLoadMore() {
    let call = 0;
    const page = createPage({
      url: 'https://sideload.test/explore',
      respond: (p) => {
        if (p !== '/apps') return [];
        call++;
        return call === 1 ? { items: [app(1, 'Alpha'), app(2, 'Beta')], nextCursor: 'c1' }
          : call === 2 ? { items: [app(3, 'Gamma')], nextCursor: 'c2' }
            : { items: [app(4, 'Delta')], nextCursor: null };
      }
    });
    exploreDom(page);
    page.run('js/pages/explore.js');
    await page.start();
    const more = page.doc.getElementById('load-more');
    const steps = [];
    for (let i = 0; i < 2; i++) {
      more.focus();
      more.click();
      await settle();
      steps.push({ active: page.describeActive(), buttonHidden: more.hidden, cursorSent: page.calls.filter(x => x.path === '/apps').pop().params.cursor });
    }
    return { steps: steps, announcements: page.announcements };
  },

  /** Status page: the overall state and what is announced over a series of refreshes. */
  async status(input) {
    const queue = input.steps.slice();
    let current = null;
    const page = createPage({
      url: 'https://sideload.test/status',
      respond: (p) => {
        if (p === '/publications') return [];
        if (p === '/status') {
          if (current.fail) throw { status: current.fail, title: 'Failed', detail: 'HTTP ' + current.fail };
          return { status: current.status, database: 'Ok', publication: null, catalogRevision: 1, queueDepth: 0, generatedAt: '2026-12-18T10:00:00Z' };
        }
        throw new Error('unexpected ' + p);
      }
    });
    statusDom(page);
    page.run('js/pages/status.js');
    const out = [];
    for (const step of queue) {
      current = step;
      const before = page.announcements.length;
      if (step.trigger === 'load') await page.start();
      else if (step.trigger === 'click') { page.doc.getElementById('refresh').click(); await settle(); }
      else if (step.trigger === 'visible') { page.doc.dispatch('visibilitychange'); await settle(); }
      const facts = page.doc.getElementById('status-facts');
      out.push({
        overall: page.text('overall').trim(),
        announcements: page.announcements.slice(before),
        liveRegion: page.text('live-region'),
        stale: facts.classList.contains('status-stale'),
        staleNote: !!facts.querySelector('.status-stale-note'),
        freshRequest: page.calls.filter(x => x.path === '/status').every(x => x.fresh)
      });
    }
    return out;
  },

  /** api.js: the fetch cache mode of a normal and of a fresh GET, and how a 503 problem answer reaches the caller. */
  async apiFresh() {
    const page = createPage();
    const fetches = [];
    page.sandbox.fetch = function (url, init) {
      fetches.push({ url: url, cache: init.cache === undefined ? null : init.cache });
      const failing = /status/.test(url) && fetches.length > 2;
      return Promise.resolve({
        ok: !failing,
        status: failing ? 503 : 200,
        headers: { get: (n) => n === 'Content-Type' ? (failing ? 'application/problem+json' : 'application/json') : null },
        json: () => Promise.resolve(failing ? { title: 'Unavailable', status: 503 } : {})
      });
    };
    page.run('js/api.js');
    const api = page.sandbox.IPAHub.api;
    await api.get('/status');
    await api.get('/status', null, null, { fresh: true });
    let error = null;
    await api.get('/status', null, null, { fresh: true }).catch(e => { error = { status: e.status, title: e.title }; });
    return { fetches: fetches, error: error };
  },

  /** Updates feed with an empty answer, with and without filters. */
  async updates(input) {
    const out = [];
    for (const c of input.cases) {
      const page = createPage({ url: 'https://sideload.test' + c.url, respond: (p) => p === '/updates' ? { items: [], nextCursor: null } : [] });
      updatesDom(page);
      page.run('js/pages/updates.js');
      await page.start();
      out.push({ summary: page.text('result-summary'), feed: stateSummary(page, 'feed'), announcements: page.announcements });
    }
    return out;
  }
};

/* ---------------- shared UI scenarios (SharedUiBehaviourTests.cs) ---------------- */

/** A plain JSON copy of a value made by the page (objects from the vm context, frozen entries, Dates). */
function plain(value) { return value === undefined ? null : JSON.parse(JSON.stringify(value)); }

/** What a rejected ui.feeds call carried. */
function failure(err) {
  return { name: err && err.name, status: err && err.status, title: err && err.title, detail: err && err.detail, retryAfter: err && err.retryAfter, errors: plain(err && err.errors) };
}

/** A page with the real api.js (ApiError, parseRetryAfter) on top of the given browser parts. */
function feedPage(opts) {
  const page = createPage(Object.assign({ toasts: true, local: 'memory', session: 'memory' }, opts));
  page.run('js/api.js');
  return page;
}

function describeLink(a) {
  return a ? { text: a.textContent, href: a.getAttribute('href'), cls: a.className, target: a.getAttribute('target'), rel: a.getAttribute('rel') } : null;
}

/** Everything a test may want to know about a .feed-panel. */
function describePanel(panel) {
  const one = sel => panel.querySelector(sel);
  const select = one('select[data-feed-installer]');
  const count = one('[data-feed-count]');
  const input = one('input[data-feed-url]');
  const label = select ? panel.querySelectorAll('label').find(l => l.getAttribute('for') === select.id) : null;
  const actions = panel.querySelectorAll('a, button');
  return {
    id: panel.id,
    scope: one('.feed-scope') ? one('.feed-scope').textContent : null,
    installerLabel: label ? label.textContent : null,
    options: select ? select.options.map(o => o.value) : null,
    optionLabels: select ? select.options.map(o => o.textContent) : null,
    installer: select ? select.value : null,
    add: describeLink(one('a[data-feed-add]')),
    noLink: one('.feed-no-link') ? one('.feed-no-link').textContent : null,
    url: input ? input.value : null,
    urlReadonly: input ? input.hasAttribute('readonly') : null,
    urlId: input ? input.id : null,
    copy: one('button[data-feed-copy]') ? one('button[data-feed-copy]').textContent : null,
    count: count ? { text: count.textContent, state: count.getAttribute('data-state'), live: count.getAttribute('aria-live'), hidden: count.hidden } : null,
    help: one('.feed-help') ? one('.feed-help').textContent : null,
    helpLink: describeLink(one('.feed-help') && one('.feed-help').querySelector('a')),
    untested: one('.feed-untested') ? { text: one('.feed-untested').textContent, hidden: one('.feed-untested').hidden } : null,
    json: describeLink(one('a[data-feed-json]')),
    builder: describeLink(one('a[data-feed-builder]')),
    addIsFirstAction: actions.length > 0 && actions[0].hasAttribute('data-feed-add')
  };
}

function describeQuick(node) {
  return {
    cls: node.className,
    children: node.children.map(c => c.tagName.toLowerCase() + (c.hasAttribute('data-feed-add') ? '[add]' : c.hasAttribute('data-feed-more') ? '[more]' : '')),
    add: describeLink(node.querySelector('a[data-feed-add]')),
    more: node.querySelector('button[data-feed-more]').textContent,
    moreCls: node.querySelector('button[data-feed-more]').className
  };
}

Object.assign(scenarios, {
  /**
   * ui.js loaded where storage, clipboard, fetch and bootstrap are absent, and where merely reading them throws: no
   * error either way, nothing touched, and every documented name exported.
   */
  async sharedLoad() {
    const out = {};
    for (const mode of ['absent', 'throwing']) {
      const touched = [];
      let error = null, page = null;
      try {
        page = createPage({
          prepare(sandbox) {
            if (mode !== 'throwing') return;
            const guard = (target, name) => Object.defineProperty(target, name, {
              configurable: true,
              get() { touched.push(name); throw new Error(name + ' was read while ui.js loaded'); }
            });
            ['localStorage', 'sessionStorage', 'fetch', 'bootstrap'].forEach(n => guard(sandbox, n));
            guard(sandbox.navigator, 'clipboard');
          }
        });
        await page.start();
      } catch (err) {
        error = String(err && err.stack || err);
      }
      const ui = page ? page.ui : {};
      out[mode] = {
        error: error,
        touched: touched,
        ui: Object.keys(ui).filter(k => typeof ui[k] === 'function'),
        installers: Object.keys(ui.installers || {}),
        feeds: Object.keys(ui.feeds || {}),
        sourcesState: Object.keys(ui.sourcesState || {}),
        limits: ui.feeds ? [ui.feeds.MAX_LIMIT, ui.feeds.MAX_SOURCES, ui.feeds.MAX_UPDATED_WITHIN] : null
      };
    }
    return out;
  },

  /** ui.feeds.normalize / isFiltered / canonical / url for each { installer, filters }. */
  async feedUrls(input) {
    const page = createPage();
    const feeds = page.ui.feeds;
    return input.cases.map(c => ({
      normalized: plain(feeds.normalize(c.filters)),
      filtered: feeds.isFiltered(c.filters),
      canonical: feeds.canonical(c.filters),
      url: feeds.url(c.installer, c.filters)
    }));
  },

  /** ui.feeds.fromParams for each query string, and toParams / builderHref / fromParams again for each state. */
  async feedParams(input) {
    const page = createPage({ url: 'https://sideload.test/builder?installer=ksign&limit=7' });
    const feeds = page.ui.feeds;
    return {
      parsed: input.queries.map(q => plain(feeds.fromParams(new URLSearchParams(q)))),
      fromString: plain(feeds.fromParams('categories=games&verified=1')),
      fromPage: plain(feeds.fromParams()),
      trips: input.states.map(s => {
        const params = plain(feeds.toParams(s.installer, s.filters));
        const href = feeds.builderHref(s.filters, s.installer);
        return {
          params: params,
          href: href,
          back: plain(feeds.fromParams(new URLSearchParams(params))),
          backFromHref: plain(feeds.fromParams(new URLSearchParams(href.split('?')[1] || '')))
        };
      })
    };
  },

  /** The installer registry and the remembered installer under each kind of storage. */
  async installers() {
    const out = {};
    const events = page => {
      const seen = [];
      page.doc.addEventListener('ih:installer', ev => seen.push(ev.detail.key));
      return seen;
    };

    let page = createPage({ local: 'memory' });
    let seen = events(page);
    let i = page.ui.installers;
    out.all = plain(i.all);
    out.get = { known: plain(i.get('feather')), unknown: i.get('nope'), inherited: i.get('constructor') };
    out.label = { known: i.label('sidestore'), unknown: i.label('nope') };
    out.memory = {
      before: i.preferred(),
      orderedBefore: i.ordered().map(e => e.key),
      rememberUnknown: i.remember('nope'),
      rememberLabel: i.remember('SideStore'),
      storedAfterUnknown: plain(page.local),
      remember: i.remember('sidestore'),
      stored: page.local['ih-installer'],
      preferred: i.preferred(),
      ordered: i.ordered().map(e => e.key),
      second: i.remember('ksign'),
      preferredSecond: i.preferred()
    };
    i.forget();
    out.memory.afterForget = { preferred: i.preferred(), stored: plain(page.local) };
    out.memory.events = seen;

    page = createPage({ local: 'memory', localData: { 'ih-installer': 'SideStore', other: 'kept' } });
    out.junk = { preferred: page.ui.installers.preferred(), stored: plain(page.local), ordered: page.ui.installers.ordered().map(e => e.key) };

    for (const mode of ['throw', 'denied', 'full', 'none']) {
      page = createPage(mode === 'none' ? {} : { local: mode, localData: mode === 'full' ? { 'ih-installer': 'feather' } : {} });
      seen = events(page);
      i = page.ui.installers;
      let error = null;
      const result = {};
      try {
        result.preferred = i.preferred();
        result.remember = i.remember('altstore');
        result.preferredAfter = i.preferred();
        result.ordered = i.ordered().map(e => e.key)[0];
        i.forget();
      } catch (err) {
        error = String(err);
      }
      result.error = error;
      result.events = seen;
      out[mode] = result;
    }
    return out;
  },

  /** ui.feeds.addLink / ui.repositoryAddLink for every installer and for what must be refused. */
  async addLinks(input) {
    const page = createPage({ local: 'memory' });
    const ui = page.ui;
    const out = {};
    out.links = input.installers.map(key => ({
      key: key,
      https: describeLink(ui.feeds.addLink(key, input.url)),
      http: describeLink(ui.feeds.addLink(key, input.url.replace('https://', 'http://'))),
      legacy: describeLink(ui.repositoryAddLink(key, input.url))
    }));
    out.refused = input.refused.map(value => ui.feeds.addLink('altstore', value) === null && ui.repositoryAddLink('sidestore', value) === null);
    out.unknownInstaller = ui.feeds.addLink('nope', input.url);
    out.inheritedName = ui.feeds.addLink('constructor', input.url);
    const custom = ui.feeds.addLink('sidestore', input.url, { cls: 'btn btn-link', scope: 'published apps from Example Repo' });
    out.custom = { cls: custom.className, text: custom.textContent, hidden: custom.querySelector('.visually-hidden').textContent };
    const seen = [];
    page.doc.addEventListener('ih:installer', ev => seen.push(ev.detail.key));
    custom.click();
    out.click = { stored: page.local['ih-installer'], events: seen };
    return out;
  },

  /** ui.copy and ui.copyField with each combination of Clipboard API and execCommand. */
  async copy() {
    const unhandled = [];
    const onUnhandled = reason => unhandled.push(String(reason));
    process.on('unhandledRejection', onUnhandled);
    const out = {};

    async function run(name, opts, act) {
      const page = createPage(Object.assign({ toasts: true }, opts));
      const field = page.h('input', { id: 'field', type: 'text', readonly: true, value: 'https://sideload.test/custom/sidestore.json' });
      const elsewhere = page.h('button', { id: 'elsewhere', type: 'button' }, ['Elsewhere']);
      page.doc.body.appendChild(page.h('main', {}, [elsewhere, field]));
      elsewhere.focus();
      let threw = null, result;
      try {
        result = await (act ? act(page, field) : page.ui.copy('some text', { input: field }));
      } catch (err) {
        threw = String(err);
      }
      await settle();
      out[name] = {
        result: result === undefined ? null : result,
        threw: threw,
        toasts: page.toasts(),
        live: page.text('live-region'),
        written: page.clipboardWrites,
        exec: page.execCalls,
        active: page.describeActive(),
        fieldSelection: field.selection,
        buffersLeft: page.doc.querySelectorAll('.copy-buffer').length
      };
      return page;
    }

    await run('clipboardApi', { clipboard: 'resolve', execCommand: true });
    await run('rejectedThenLegacy', { clipboard: 'reject', execCommand: true });
    await run('throwsThenLegacy', { clipboard: 'throw', execCommand: true });
    await run('absentThenLegacy', { execCommand: true });
    await run('bothFail', { clipboard: 'reject', execCommand: false });
    await run('legacyThrows', { clipboard: 'reject', execCommand: 'throw' });
    await run('nothingAvailable', {});
    await run('failWithoutInput', { execCommand: false }, page => page.ui.copy('some text'));
    await run('legacyInsideDialog', { execCommand: true }, async page => {
      const inside = page.h('button', { id: 'inside', type: 'button' }, ['Copy']);
      page.doc.body.appendChild(page.h('div', { class: 'modal show', tabindex: '-1' }, [inside]));
      inside.focus();
      return page.ui.copy('from a dialog');
    });

    // Without a Clipboard API the legacy path has run by the time ui.copy returns (inside the click being handled);
    // after a refused Clipboard API call it can only run later.
    out.legacyRanBeforeReturn = ['absent', 'throw', 'reject'].map(mode => {
      const page = createPage(Object.assign({ toasts: true, execCommand: true }, mode === 'absent' ? {} : { clipboard: mode }));
      page.ui.copy('now');
      return page.execCalls.length;
    });
    await settle();

    // copyField: the button's text after success and after the 2 seconds, and after a failure.
    async function field(name, opts) {
      const labels = [];
      const page = await run(name, opts, async (p) => {
        const group = p.ui.copyField('repo-url', 'Repository URL', 'https://sideload.test/repo.json');
        p.doc.body.appendChild(group);
        const button = group.querySelector('button');
        out[name + 'Dom'] = { cls: group.className, children: group.children.map(c => c.tagName), inputId: group.children[0].id, readonly: group.children[0].hasAttribute('readonly') };
        labels.push(button.textContent);
        button.focus();
        button.click();
        await settle();
        labels.push(button.textContent);
        await p.advance(1999);
        labels.push(button.textContent);
        await p.advance(1);
        labels.push(button.textContent);
        return null;
      });
      out[name].labels = labels;
      out[name].inputSelection = page.doc.getElementById('repo-url').selection;
    }
    await field('fieldCopied', { clipboard: 'resolve' });
    await field('fieldFailed', { clipboard: 'reject', execCommand: false });

    await settle();
    process.removeListener('unhandledRejection', onUnhandled);
    out.unhandled = unhandled;
    return out;
  },

  /** ui.feeds.info and ui.feeds.preview against scripted answers. */
  async feedNetwork() {
    const out = {};
    const base = 'https://sideload.test';
    const problem = (status, title, detail, extra) => ({
      status: status,
      headers: Object.assign({ 'Content-Type': 'application/problem+json' }, extra && extra.headers),
      body: Object.assign({ title: title, status: status, detail: detail }, extra && extra.body)
    });

    async function run(name, fetch, act, url) {
      const page = feedPage({ fetch: fetch });
      const ctrl = new AbortController();
      let result;
      const promise = act(page, url || base + '/custom/altstore.json', ctrl).then(v => { result = { ok: plain(v) }; }, e => { result = { error: failure(e) }; });
      await settle();
      if (!result) {
        await page.advance(19999);
        result = result || null;
        out[name + 'WaitedForTimeout'] = !result;
        await page.advance(1);
      }
      await promise;
      out[name] = Object.assign(result, { requests: page.fetches.map(f => f.method + ' ' + f.path + (f.aborted ? ' (aborted)' : '')) });
    }
    const info = (page, url, ctrl) => page.ui.feeds.info(url, ctrl.signal);
    const preview = (page, url, ctrl) => page.ui.feeds.preview(url, ctrl.signal);

    await run('infoHeaders', () => ({ headers: { 'X-Entries': '12', 'X-Generation': 'gen-7', 'Last-Modified': 'Fri, 18 Dec 2026 10:00:00 GMT', 'Content-Length': '345' }, body: { apps: [] } }), info);
    await run('infoBare', () => ({ status: 200 }), info);
    await run('infoNotFound', () => problem(404, 'Unknown installer', 'Unknown installer. Supported: altstore.'), info);
    await run('infoRateLimited', () => problem(429, 'Too many requests', 'Slow down.', { headers: { 'Retry-After': '7' } }), info);
    await run('infoNoPublication', () => problem(503, 'No publication yet', 'The first catalog has not been published.'), info);
    await run('infoUnavailable', () => problem(503, 'Temporarily unavailable', 'Try again shortly.', { headers: { 'Retry-After': '5' } }), info);
    // The server asked for a wait: no second request, even one that would have been answered, and even for a wait of 0.
    await run('infoRetryLater', call => call.method === 'HEAD' ? problem(503, 'Temporarily unavailable', '', { headers: { 'Retry-After': '5' } }) : { headers: { 'X-Entries': '4' }, body: { apps: [1, 2, 3, 4] } }, info);
    await run('infoRetryNow', call => call.method === 'HEAD' ? problem(503, 'Temporarily unavailable', '', { headers: { 'Retry-After': '0' } }) : { headers: { 'X-Entries': '4' }, body: { apps: [1, 2, 3, 4] } }, info);
    await run('infoRecovers', call => call.method === 'HEAD' ? problem(503, 'Temporarily unavailable', '') : { headers: { 'X-Entries': '4', 'X-Generation': 'gen-8' }, body: { apps: [1, 2, 3, 4] } }, info);
    await run('infoNetwork', () => 'network', info);
    await run('infoTimeout', () => 'hang', info);
    await run('infoAborted', () => 'hang', (page, url, ctrl) => { const p = page.ui.feeds.info(url, ctrl.signal); ctrl.abort(); return p; });
    await run('infoOtherOrigin', () => ({ status: 200 }), info, 'https://elsewhere.example/custom/altstore.json');
    await run('infoNotAUrl', () => ({ status: 200 }), info, 'javascript:alert(1)');

    const apps = [];
    for (let n = 1; n <= 25; n++) apps.push(n === 2 ? { name: 5 } : n === 3 ? { bundleIdentifier: 'no.name' } : { name: n === 1 ? 'Café ☕ 😀' : 'App ' + n });
    const altstore = { name: 'Sideload', apps: apps };
    await run('previewApps', () => ({ body: altstore }), preview);
    out.previewApps.expected = { excerpt: JSON.stringify(altstore, null, 2), bytes: Buffer.byteLength(JSON.stringify(altstore), 'utf8') };
    await run('previewHeaders', () => ({ headers: { 'X-Entries': '7', 'Content-Length': '99' }, body: altstore }), preview);
    const big = { name: 'Big', apps: [] };
    for (let n = 0; n < 400; n++) big.apps.push({ name: 'Application number ' + n, bundleIdentifier: 'com.example.app' + n });
    await run('previewLong', () => ({ body: big }), preview);
    out.previewLong.ok.excerptLength = out.previewLong.ok.excerpt.length;
    out.previewLong.ok.excerptIsPrefix = JSON.stringify(big, null, 2).indexOf(out.previewLong.ok.excerpt) === 0;
    delete out.previewLong.ok.excerpt;
    await run('previewNoApps', () => ({ body: { META: { repoName: 'Sideload' }, Tweaked: [{ name: 'One' }] } }), preview);
    await run('previewNotJson', () => ({ body: 'plain text' }), preview);
    await run('previewInvalid', () => problem(400, 'Invalid custom repository filter', '', { body: { errors: { limit: ['Must be a whole number from 1 to 1000.'] } } }), preview);
    await run('previewNoPublication', () => problem(503, 'No publication yet', 'The first catalog has not been published.'), preview);
    return out;
  }
});

Object.assign(scenarios, {
  /** ui.feeds.panel: hooks, installer changes, the count line for each kind of answer, options and events. */
  async feedPanel() {
    const out = {};
    const entries = n => () => ({ headers: n === null ? {} : { 'X-Entries': String(n) } });
    const requests = page => page.fetches.map(f => f.method + ' ' + f.path + (f.aborted ? ' (aborted)' : ''));
    const mount = (page, opts) => {
      const panel = page.ui.feeds.panel(Object.assign({ filters: { sources: [12] }, scope: 'published apps from Example Repo', idPrefix: 'sf' }, opts));
      page.doc.body.appendChild(page.h('section', { id: 'source-feed' }, [panel]));
      return panel;
    };
    const choose = async (panel, key) => {
      const select = panel.querySelector('select[data-feed-installer]');
      select.value = key;
      select.dispatch('change');
      await settle();
    };

    // Nothing remembered: every hook, then installer changes.
    let page = feedPage({ fetch: entries(3) });
    const seen = [];
    page.doc.addEventListener('ih:installer', ev => seen.push(ev.detail.key));
    let panel = mount(page);
    out.checking = describePanel(panel).count;
    await settle();
    out.first = describePanel(panel);
    out.firstStored = plain(page.local);
    out.cls = panel.className;
    await choose(panel, 'sidestore');
    out.sidestore = describePanel(panel);
    out.sidestoreStored = page.local['ih-installer'];
    await choose(panel, 'feather');
    out.feather = describePanel(panel);
    await choose(panel, 'esign');
    out.esign = describePanel(panel);
    await choose(panel, 'scarlet');
    out.scarlet = describePanel(panel);
    out.events = seen.slice();
    out.requests = requests(page);
    // Another control remembers an installer: the block follows it.
    page.ui.installers.remember('ksign');
    await settle();
    out.followed = describePanel(panel);
    page.ui.installers.forget();
    await settle();
    out.afterForget = describePanel(panel).installer;

    // The count line.
    async function count(name, fetch, opts) {
      const p = feedPage({ fetch: fetch, localData: { 'ih-installer': 'sidestore' } });
      const node = mount(p, opts);
      await settle();
      const d = describePanel(node);
      out[name] = { count: d.count, add: d.add, requests: requests(p) };
    }
    await count('one', entries(1));
    await count('many', entries(1000));
    await count('empty', entries(0));
    await count('emptyNoApps', entries(0), { emptyNote: false }); // the caller knows the source lists no apps
    await count('emptyNoSources', entries(0), { filters: { categories: ['games'] } });
    out.emptyNote = {
      none: page.ui.feeds.emptyNote(),
      nul: page.ui.feeds.emptyNote(null),
      category: page.ui.feeds.emptyNote({ categories: ['games'] }),
      invalid: page.ui.feeds.emptyNote({ sources: ['x'] }),
      source: page.ui.feeds.emptyNote({ sources: [12] })
    };
    await count('unknown', entries(null));
    await count('network', () => 'network');
    await count('rateLimited', () => ({ status: 429, headers: { 'Retry-After': '3' } }));
    await count('serverError', () => ({ status: 500 }));
    await count('noPublication', () => ({ status: 503, headers: { 'Content-Type': 'application/problem+json' }, body: { title: 'No publication yet', status: 503 } }));
    await count('unavailable', () => ({ status: 503, headers: { 'Content-Type': 'application/problem+json', 'Retry-After': '5' }, body: { title: 'Temporarily unavailable', status: 503 } }));

    // A check overtaken by an installer change is aborted and never reported as a failure.
    page = feedPage({ fetch: call => call.path.indexOf('/altstore') >= 0 ? 'hang' : entries(5)() });
    panel = mount(page);
    await settle();
    const whileWaiting = describePanel(panel).count;
    await choose(panel, 'livecontainer');
    out.overtaken = { whileWaiting: whileWaiting, count: describePanel(panel).count, requests: requests(page) };

    // The remembered installer is selected; opts.installer wins without being stored.
    page = feedPage({ fetch: entries(2), localData: { 'ih-installer': 'livecontainer' } });
    panel = mount(page);
    await settle();
    out.remembered = describePanel(panel);
    page = feedPage({ fetch: entries(2), localData: { 'ih-installer': 'livecontainer' } });
    panel = mount(page, { installer: 'ksign' });
    await settle();
    out.override = { installer: describePanel(panel).installer, add: describePanel(panel).add, stored: page.local['ih-installer'] };
    panel.querySelector('a[data-feed-add]').click();
    await settle();
    out.override.storedAfterAddClick = page.local['ih-installer'];
    out.override.requests = requests(page);

    // Options: no builder link, no count, no filters; then filters the server would reject.
    page = feedPage({ fetch: entries(2) });
    panel = mount(page, { builderLink: false, count: false, filters: {}, scope: 'every published app', idPrefix: 'all' });
    await settle();
    out.plain = Object.assign(describePanel(panel), { requests: requests(page) });
    page = feedPage({ fetch: entries(2) });
    panel = mount(page, { filters: { limit: 5000 } });
    await settle();
    out.invalid = Object.assign(describePanel(panel), {
      requests: requests(page),
      invalidText: panel.querySelector('.feed-invalid') ? panel.querySelector('.feed-invalid').textContent : null,
      copyDisabled: panel.querySelector('button[data-feed-copy]').disabled
    });

    // Storage that refuses: nothing is remembered and nothing throws.
    page = feedPage({ fetch: entries(2), local: 'throw' });
    panel = mount(page);
    await settle();
    await choose(panel, 'sidestore');
    out.noStorage = { installer: describePanel(panel).installer, add: describePanel(panel).add, preferred: page.ui.installers.preferred() };

    // Served over plain http (a development host): Feather and KSign take https only, and the block says so.
    page = feedPage({ fetch: entries(2), url: 'http://sideload.test/source/12', localData: { 'ih-installer': 'feather' } });
    panel = mount(page);
    await settle();
    out.plainHttp = { feather: describePanel(panel) };
    await choose(panel, 'altstore');
    out.plainHttp.altstore = describePanel(panel);

    // Copy in the block: Clipboard API, and both paths failing.
    page = feedPage({ fetch: entries(2), clipboard: 'resolve' });
    panel = mount(page);
    await settle();
    panel.querySelector('button[data-feed-copy]').click();
    await settle();
    out.copied = { written: page.clipboardWrites, button: panel.querySelector('button[data-feed-copy]').textContent, toasts: page.toasts() };
    page = feedPage({ fetch: entries(2), clipboard: 'reject', execCommand: false });
    panel = mount(page);
    await settle();
    panel.querySelector('button[data-feed-copy]').focus();
    panel.querySelector('button[data-feed-copy]').click();
    await settle();
    out.copyFailed = { active: page.describeActive(), selection: panel.querySelector('input[data-feed-url]').selection, toasts: page.toasts(), live: page.text('live-region') };
    return out;
  },

  /** ui.feeds.dialog: built on the first show, labelled, checks the feed each time it opens, returns focus. */
  async feedDialog() {
    const page = feedPage({ fetch: () => ({ headers: { 'X-Entries': '9' } }), bootstrap: true, localData: { 'ih-installer': 'sidestore' } });
    const opener = page.h('button', { id: 'opener', type: 'button' }, ['Add feed']);
    page.doc.body.appendChild(page.h('main', {}, [opener]));
    const dialog = page.ui.feeds.dialog({ filters: { categories: ['games'] }, scope: 'published games', idPrefix: 'dlg' });
    const out = { before: { modals: page.doc.querySelectorAll('.modal').length, requests: page.fetches.length, keys: Object.keys(dialog) } };
    opener.focus();
    dialog.show();
    await settle();
    const modal = page.doc.querySelector('.modal');
    const title = page.doc.getElementById(modal.getAttribute('aria-labelledby'));
    out.open = {
      modals: page.doc.querySelectorAll('.modal').length,
      role: modal.getAttribute('role'),
      title: title ? title.textContent : null,
      titleTag: title ? title.tagName : null,
      fullscreen: !!modal.querySelector('.modal-fullscreen-sm-down'),
      cls: modal.className,
      closeLabel: modal.querySelector('.btn-close').getAttribute('aria-label'),
      panel: describePanel(modal.querySelector('.feed-panel')),
      shown: page.modals[0].shown,
      focusInside: modal.contains(page.doc.activeElement),
      requests: page.fetches.length
    };
    modal.querySelector('.btn-close').focus();
    modal.classList.remove('show');
    modal.dispatch('hidden.bs.modal');
    out.closed = { active: page.describeActive() };
    // While the dialog is closed its block does not check the feed when the installer changes elsewhere.
    page.ui.installers.remember('altstore');
    await settle();
    out.closed.requests = page.fetches.length;
    opener.focus();
    dialog.show();
    await settle();
    out.reopened = {
      modals: page.doc.querySelectorAll('.modal').length,
      built: page.modals.length,
      shown: page.modals[0].shown,
      requests: page.fetches.map(f => f.method + ' ' + f.path),
      installer: describePanel(modal.querySelector('.feed-panel')).installer
    };
    // show(opener): the element to return to is named, wherever focus was.
    modal.classList.remove('show');
    modal.dispatch('hidden.bs.modal');
    const second = page.h('button', { id: 'second-opener', type: 'button' }, ['Add feed']);
    page.doc.body.appendChild(second);
    dialog.show(second);
    await settle();
    modal.classList.remove('show');
    modal.dispatch('hidden.bs.modal');
    out.namedOpener = { active: page.describeActive() };
    opener.focus();
    dialog.show();
    await settle();
    // The opener is gone when the dialog closes: nothing throws and focus is not forced anywhere.
    opener.remove();
    modal.classList.remove('show');
    modal.dispatch('hidden.bs.modal');
    out.openerGone = { active: page.describeActive(), modals: page.doc.querySelectorAll('.modal').length, disposed: page.modals.map(m => m.disposed) };
    // Its dialog went with it. Asked for again from a control that is there, the same object builds a new one.
    dialog.show(second);
    await settle();
    const rebuilt = page.doc.querySelector('.modal');
    out.shownAgain = {
      modals: page.doc.querySelectorAll('.modal').length,
      sameElement: rebuilt === modal,
      built: page.modals.length,
      shown: page.modals.map(m => m.shown),
      panel: describePanel(rebuilt.querySelector('.feed-panel')),
      requests: page.fetches.length
    };
    return out;
  },

  /**
   * Dialogs of rows that the page rebuilt or removed, and of two controls that were given one idPrefix: there is never
   * a second dialog with the same ids, and none stays behind once the control that opens it has left the page.
   */
  async feedDialogRows() {
    const page = feedPage({ fetch: () => ({ headers: { 'X-Entries': '2' } }), bootstrap: true });
    const out = {};
    const row = (id) => {
      const node = page.ui.feeds.quick({ filters: { sources: [id] }, scope: 'published apps from Repo ' + id, name: 'Repo ' + id, idPrefix: 'q' + id, direct: true });
      const article = page.h('article', { class: 'source-card' }, [node]);
      page.doc.body.appendChild(article);
      return { article: article, more: node.querySelector('button[data-feed-more]') };
    };
    const open = () => page.doc.querySelectorAll('.modal').filter(m => m.classList.contains('show'));
    const close = modal => { modal.classList.remove('show'); modal.dispatch('hidden.bs.modal'); };
    const state = () => {
      const ids = descendants(page.doc.documentElement).map(n => n.id).filter(Boolean);
      const shown = open();
      const modal = shown[shown.length - 1] || null;
      return {
        modals: page.doc.querySelectorAll('.modal').length,
        panels: page.doc.querySelectorAll('.feed-panel').length,
        shown: shown.length,
        duplicateIds: ids.filter((id, i) => ids.indexOf(id) !== i),
        // Each label of the dialog on screen names a control inside that dialog (the first element with that id).
        labels: modal ? modal.querySelectorAll('label').map(l => {
          const target = page.doc.getElementById(l.getAttribute('for'));
          return l.textContent + (target && modal.contains(target) ? ': ' + target.tagName.toLowerCase() : ': not in this dialog');
        }) : [],
        titleInside: modal ? modal.contains(page.doc.getElementById(modal.getAttribute('aria-labelledby'))) : null,
        url: modal ? modal.querySelector('input[data-feed-url]').value : null,
        built: page.modals.length,
        disposed: page.modals.map(m => m.disposed),
        active: modal && modal.contains(page.doc.activeElement) ? 'in the dialog' : page.describeActive()
      };
    };

    // The page rebuilds its rows (a filter or sort changed): the same source gets a new row with the same idPrefix.
    const first = row(12);
    first.more.click();
    await settle();
    out.first = state();
    close(open()[0]);
    first.article.remove();
    const again = row(12);
    again.more.click();
    await settle();
    out.rebuilt = state();

    // A row with a closed dialog is gone for good. The next installer change does not visit its block: it is removed.
    close(open()[0]);
    out.closedWithRow = state(); // while the row is there the dialog is kept for the next time
    again.article.remove();
    const requests = page.fetches.length;
    page.ui.installers.remember('sidestore');
    await settle();
    out.afterInstallerChange = state();
    out.requestsForGoneRow = page.fetches.length - requests;

    // The same when another row's dialog is built before any installer change.
    const gone = row(15);
    gone.more.click();
    await settle();
    close(open()[0]);
    gone.article.remove();
    const other = row(16);
    other.more.click();
    await settle();
    out.otherRow = state();

    // The row leaves the page while its dialog is open: the dialog goes when it closes, and nothing takes focus.
    other.article.remove();
    out.removedWhileOpen = state();
    close(open()[0]);
    out.removedThenClosed = state();

    // Two controls that are both in the page were given one idPrefix: only the one last opened has a dialog.
    const a = page.h('button', { id: 'open-a', type: 'button' }, ['A']), b = page.h('button', { id: 'open-b', type: 'button' }, ['B']);
    page.doc.body.appendChild(page.h('main', {}, [a, b]));
    const games = page.ui.feeds.dialog({ filters: { categories: ['games'] }, scope: 'published games', idPrefix: 'dlg' });
    const apps = page.ui.feeds.dialog({ filters: { categories: ['apps'] }, scope: 'published apps', idPrefix: 'dlg' });
    games.show(a);
    await settle();
    close(open()[0]);
    apps.show(b);
    await settle();
    out.samePrefix = state();
    close(open()[0]);
    out.samePrefixClosed = state(); // its opener is still there: the dialog is kept for the next time
    games.show(a); // the one that lost its dialog builds a new one
    await settle();
    out.samePrefixBack = state();
    // The other is asked for while this one is still open: a Modal is never disposed while it is on screen.
    apps.show(b);
    await settle();
    out.whileOpen = state();
    close(open()[0]);
    out.afterFirstCloses = state();
    close(open()[0]);
    out.end = state();
    return out;
  },

  /** ui.feeds.dialog where Bootstrap's script did not load: nothing is built or requested, and the page says so. */
  async feedDialogNoBootstrap() {
    const page = feedPage({ fetch: () => ({ headers: { 'X-Entries': '2' } }) });
    const opener = page.h('button', { id: 'opener', type: 'button' }, ['Add feed']);
    const node = page.ui.feeds.quick({ filters: { sources: [12] }, scope: 'published apps from Example Repo', name: 'Example Repo', idPrefix: 'q12' });
    page.doc.body.appendChild(page.h('main', {}, [opener, node]));
    const dialog = page.ui.feeds.dialog({ filters: {}, scope: 'published apps', idPrefix: 'dlg' });
    const out = { errors: [] };
    const attempt = fn => { try { fn(); } catch (err) { out.errors.push(String(err && err.message || err)); } };
    const look = () => ({
      modals: page.doc.querySelectorAll('.modal').length,
      panels: page.doc.querySelectorAll('.feed-panel').length,
      requests: page.fetches.map(f => f.method + ' ' + f.path),
      toasts: page.toasts(),
      live: page.text('live-region'),
      active: page.describeActive()
    });
    opener.focus();
    attempt(() => dialog.show());
    await settle();
    out.direct = look();
    attempt(() => dialog.show(opener)); // asked again: still nothing half-built to trip over
    attempt(() => node.querySelector('button[data-feed-more]').click());
    await settle();
    out.again = look();

    // The script arrives after all: the same dialog object opens normally.
    page.installBootstrap();
    attempt(() => dialog.show(opener));
    await settle();
    out.later = look();
    out.later.shown = page.modals.map(m => m.shown);
    out.later.active = page.doc.querySelector('.modal').contains(page.doc.activeElement) ? 'in the dialog' : out.later.active;
    return out;
  },

  /** ui.feeds.quick: the direct link only with a remembered installer that has an add link; follows 'ih:installer'. */
  async feedQuick() {
    const out = {};
    const make = (page, opts) => {
      const node = page.ui.feeds.quick(Object.assign({ filters: { sources: [12] }, scope: 'published apps from Example Repo', name: 'Example Repo', idPrefix: 'q12', direct: true }, opts));
      page.doc.body.appendChild(page.h('article', { class: 'source-card' }, [node]));
      return node;
    };
    const fetch = () => ({ headers: { 'X-Entries': '2' } });

    out.nothingRemembered = describeQuick(make(feedPage({ fetch: fetch }), {}));
    out.remembered = describeQuick(make(feedPage({ fetch: fetch, localData: { 'ih-installer': 'sidestore' } }), {}));
    out.rememberedWithoutScheme = describeQuick(make(feedPage({ fetch: fetch, localData: { 'ih-installer': 'esign' } }), {}));
    out.notDirect = describeQuick(make(feedPage({ fetch: fetch, localData: { 'ih-installer': 'sidestore' } }), { direct: false }));
    out.noName = describeQuick(make(feedPage({ fetch: fetch, localData: { 'ih-installer': 'sidestore' } }), { name: undefined }));
    out.noStorage = describeQuick(make(feedPage({ fetch: fetch, local: 'denied' }), {}));

    // Follows the remembered installer, keeping the button (a dialog returns focus to it).
    const page = feedPage({ fetch: fetch, bootstrap: true });
    const node = make(page, {});
    const other = make(page, { idPrefix: 'q15', name: 'Other Repo', filters: { sources: [15] } });
    const more = node.querySelector('button[data-feed-more]');
    const steps = [];
    const step = (name) => steps.push(Object.assign({ step: name, sameButton: node.querySelector('button[data-feed-more]') === more, other: describeQuick(other).children }, describeQuick(node)));
    step('start');
    page.ui.installers.remember('altstore');
    step('altstore');
    const link = node.querySelector('a[data-feed-add]');
    link.click(); // remembers the same installer: the link being followed must stay in the document
    step('clicked');
    steps[steps.length - 1].sameLink = node.querySelector('a[data-feed-add]') === link && link.isConnected;
    page.ui.installers.remember('ksign');
    step('ksign');
    page.ui.installers.remember('scarlet');
    step('scarlet');
    page.ui.installers.forget();
    step('forgotten');
    out.steps = steps;
    out.requestsBeforeDialog = page.fetches.length;

    // The button opens the dialog for this row's feed, and focus returns to the button.
    // The button is clicked without having focus first, as in Safari, which does not focus a clicked button.
    page.ui.installers.remember('sidestore');
    more.click();
    await settle();
    const modal = page.doc.querySelector('.modal');
    out.dialog = {
      modals: page.doc.querySelectorAll('.modal').length,
      panel: describePanel(modal.querySelector('.feed-panel')),
      requests: page.fetches.map(f => f.method + ' ' + f.path)
    };
    // Choosing another installer in the dialog updates the row behind it.
    const select = modal.querySelector('select[data-feed-installer]');
    select.value = 'livecontainer';
    select.dispatch('change');
    await settle();
    out.dialog.rowAfterChange = describeQuick(node);
    modal.classList.remove('show');
    modal.dispatch('hidden.bs.modal');
    out.dialog.focusBackOnButton = page.doc.activeElement === more;
    more.click();
    await settle();
    out.dialog.modalsAfterSecondOpen = page.doc.querySelectorAll('.modal').length;
    return out;
  },

  /**
   * A page restored from the back-forward cache: the installer was chosen on the page the reader came back from, so
   * this document heard no 'ih:installer'. Its rows and blocks follow what is stored when it is shown again.
   */
  async feedBackForward() {
    const fetch = () => ({ headers: { 'X-Entries': '2' } });
    const page = feedPage({ fetch: fetch, localData: { 'ih-installer': 'altstore' } });
    const quick = page.ui.feeds.quick({ filters: { sources: [12] }, scope: 'published apps from Example Repo', name: 'Example Repo', idPrefix: 'q12', direct: true });
    page.doc.body.appendChild(page.h('article', { class: 'source-card' }, [quick]));
    const panel = page.ui.feeds.panel({ filters: { sources: [12] }, scope: 'published apps from Example Repo', idPrefix: 'p12' });
    page.doc.body.appendChild(panel);
    await settle();
    const seen = [];
    page.doc.addEventListener('ih:installer', ev => seen.push(ev.detail.key));
    const look = () => ({ quick: describeQuick(quick), panel: describePanel(panel).installer, requests: page.fetches.length });
    const out = { start: look() };

    page.local['ih-installer'] = 'sidestore'; // written by another page of the site; no event reaches this document
    out.untouched = look();
    await page.pageshow(false);               // the pageshow that follows an ordinary load
    out.ordinaryShow = look();
    await page.pageshow(true);
    out.restored = look();
    await page.pageshow(true);                // nothing changed in between: nothing is built or requested again
    out.restoredAgain = look();

    delete page.local['ih-installer'];        // forgotten elsewhere
    await page.pageshow(true);
    out.forgotten = look();
    out.events = seen;                        // putting the page in step stores nothing and announces nothing
    out.stored = page.local['ih-installer'] === undefined ? null : page.local['ih-installer'];
    return out;
  },

  /** ui.sourcesState: reading the filters from a URL, and the stored way back to the list. */
  async sourcesState(input) {
    const page = createPage({ url: 'https://sideload.test/sources?q=repo&status=active', session: 'memory' });
    const state = page.ui.sourcesState;
    const out = { read: input.queries.map(q => plain(state.read(new URLSearchParams(q)))) };
    out.readPage = plain(state.read());
    out.readString = plain(state.read('?trust=unreviewed'));
    out.returnBefore = state.returnHref();
    out.remember = state.remember();
    out.stored = page.session['ih-sources-return'];
    out.returnAfter = state.returnHref();
    out.returns = input.stored.map(value => { page.session['ih-sources-return'] = value; return state.returnHref(); });

    const elsewhere = createPage({ url: 'https://sideload.test/source/5?category=games', session: 'memory' });
    out.elsewhere = { remember: elsewhere.ui.sourcesState.remember(), stored: plain(elsewhere.session) };
    const bare = createPage({ url: 'https://sideload.test/sources/', session: 'memory' });
    out.bare = { remember: bare.ui.sourcesState.remember(), stored: bare.session['ih-sources-return'] };
    out.failing = ['throw', 'denied', 'none'].map(mode => {
      const p = createPage(Object.assign({ url: 'https://sideload.test/sources?q=x' }, mode === 'none' ? {} : { session: mode }));
      return { remember: p.ui.sourcesState.remember(), returnHref: p.ui.sourcesState.returnHref() };
    });
    return out;
  },

  /** The room kept for a page's .sticky-actions bar (--ih-sticky-actions-h on <html>) as the bar's height changes. */
  async stickyActions() {
    const page = createPage({ resizeObserver: true });
    const bar = page.h('div', { id: 'selection-bar', class: 'sticky-actions' });
    page.doc.body.appendChild(page.h('main', {}, [bar]));
    await page.start();
    const root = page.doc.documentElement;
    const height = h => {
      bar.rect = { height: h };
      page.resizeObservers.forEach(o => o.fire());
      return root.style.getPropertyValue('--ih-sticky-actions-h');
    };
    const out = { observed: page.resizeObservers.map(o => o.targets.map(t => t.id)) };
    out.oneRow = height(64);
    out.wrapped = height(112.4);
    out.hidden = height(0);
    out.shownAgain = height(64);

    const without = createPage({ resizeObserver: true });
    await without.start();
    out.pageWithoutBar = without.resizeObservers.length;

    // A browser without ResizeObserver: the stylesheet's default stays, and nothing throws.
    const old = createPage();
    old.doc.body.appendChild(old.h('div', { class: 'sticky-actions' }));
    await old.start();
    out.withoutObserver = old.doc.documentElement.style.getPropertyValue('--ih-sticky-actions-h');
    return out;
  },

  /** ui.pickVariant for each { variants, wanted } and ui.hashAgreement for each list of links. */
  async variants(input) {
    const page = createPage();
    return {
      picks: input.picks.map(c => { const v = page.ui.pickVariant(c.variants, c.wanted); return v ? v.id : null; }),
      notAList: page.ui.pickVariant(null, 1),
      hashes: input.hashes.map(d => page.ui.hashAgreement(d)),
      hashNotAList: page.ui.hashAgreement(null)
    };
  },

  /** Badges, labels, the legend, times and app cards. */
  async labels() {
    const page = createPage();
    const ui = page.ui;
    const badge = b => b ? { text: b.textContent, cls: b.className, icon: b.querySelector('i') ? b.querySelector('i').getAttribute('data-lucide') : null, title: b.getAttribute('title') } : null;
    const legend = ui.labelLegend('label-legend');
    const when = new Date(Date.now() - 3 * 3600 * 1000);
    const node = n => ({ tag: n.tagName, text: n.textContent, datetime: n.getAttribute('datetime'), title: n.getAttribute('title') });
    const card = (a, opts) => {
      const c = ui.appCard(Object.assign(app(7, 'Seven'), a), opts);
      return { badges: c.querySelectorAll('.ih-badge').map(b => b.textContent), meta: c.querySelectorAll('li').map(li => li.textContent), href: c.querySelector('a').getAttribute('href') };
    };
    return {
      status: ['Active', 'Degraded', 'Offline', 'PendingReview', null].map(s => badge(ui.statusBadge(s))),
      trust: ['PublisherVerified', 'CommunityReviewed', 'Unreviewed'].map(t => badge(ui.trustBadge(t))),
      verified: [undefined, 'source', 'build', 'other', 'constructor'].map(k => badge(ui.verifiedBadge(k))),
      rights: ['Permitted', 'Unknown', 'Disputed', null, undefined].map(r => badge(ui.rightsBadge(r))),
      modification: ['Original', 'OpenSource', 'Modified', 'Unknown', null, undefined, 'Weird'].map(m => ui.modificationLabel(m)),
      channel: ['Beta', 'Nightly', 'Stable', 'beta', 'Alpha', '', null, undefined].map(c => ui.channelLabel(c)),
      legend: {
        tag: legend.tagName, id: legend.id, cls: legend.className, open: legend.hasAttribute('open'),
        summary: legend.querySelector('summary').textContent,
        terms: legend.querySelectorAll('dt').map(t => t.textContent),
        text: legend.textContent,
        links: legend.querySelectorAll('a').map(a => a.getAttribute('href'))
      },
      time: {
        none: node(ui.time(null, undefined, 'No successful fetch yet')),
        nonePrefixed: node(ui.time(null, 'Updated', 'Never updated')),
        prefix: node(ui.time(null, 'Updated')),
        bare: node(ui.time(undefined)),
        invalid: node(ui.time('not a date', undefined, 'No successful fetch yet')),
        value: node(ui.time(when, 'checked', 'No successful fetch yet')),
        iso: when.toISOString()
      },
      exact: { none: ui.exactTime(null), invalid: ui.exactTime('nope'), value: ui.exactTime('2026-12-18T10:00:00Z') },
      cards: {
        verified: card({ verified: true }),
        verifiedHidden: card({ verified: true }, { verified: false }),
        unverified: card({ verified: false }, {}),
        note: card({ verified: true }, { note: 'Also in 2 other sources' })
      }
    };
  }
});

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
