/*
 * Behavioural harness for the public site's scripts (src/IPAHub.Host/wwwroot/js). Runs the real ui.js and page
 * scripts in a node:vm context with a small in-memory DOM and a jQuery subset, drives them the way a browser would
 * (ready callbacks, clicks, history navigation, API answers), and prints what happened as JSON.
 *
 * Usage: node site-harness.js <wwwroot> <scenario> < input.json
 * The DOM model is deliberately small but strict: an unsupported selector or jQuery method throws instead of quietly
 * doing nothing, and focus follows browser rules (only focusable, connected, visible elements take focus; a focused
 * element that becomes hidden or leaves the document gives focus back to <body>).
 * Used by tests/IPAHub.UnitTests/Web/SiteScriptBehaviourTests.cs.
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
  get hidden() { for (let n = this; n && n.nodeType === 1; n = n.parentNode) if (n.classList.contains('d-none')) return true; return false; }
  get focusable() {
    if (this.disabled || this.hasAttribute('disabled')) return false;
    if (this.hasAttribute('tabindex')) return true;
    if (this.tagName === 'A') return this.hasAttribute('href');
    return ['BUTTON', 'INPUT', 'SELECT', 'TEXTAREA'].includes(this.tagName);
  }
  focus() { if (this.isConnected && !this.hidden && this.focusable) this.ownerDocument._active = this; }
  blur() { if (this.ownerDocument._active === this) this.ownerDocument._active = null; }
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
  contains(n) {
    // As in browsers: anything but a node (a selector string, a jQuery object) is a TypeError, not "false".
    if (n !== null && !(n instanceof FakeNode) && !(n instanceof FakeText)) throw new TypeError("Failed to execute 'contains' on 'Node': parameter 1 is not of type 'Node'.");
    return !!n && n.isConnected;
  }
  get activeElement() { const a = this._active; return a && a.isConnected && !a.hidden ? a : this.body; }
  addEventListener(t, fn) { (this.listeners[t] = this.listeners[t] || []).push(fn); }
  removeEventListener() { }
  dispatch(type) { (this.listeners[type] || []).slice().forEach(fn => fn.call(this, { type: type, target: this })); }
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
 * A fresh page: document, window (the vm global), jQuery subset, the real ui.js, a recording API stub and live-region
 * capture. respond(path, params) returns the API's answer; throw an object with a status to make the call fail.
 */
function createPage(opts) {
  opts = opts || {};
  const doc = new FakeDocument();
  const h = builder(doc);
  const ready = [];
  const calls = [];
  const announcements = [];
  const windowListeners = {};
  const url = new URL(opts.url || 'https://sideload.test/');
  const location = { origin: url.origin, pathname: url.pathname, search: url.search, href: url.href };
  const sandbox = {
    console: console,
    URL: URL,
    URLSearchParams: URLSearchParams,
    AbortController: AbortController,
    DOMException: DOMException,
    setTimeout: setTimeout,
    clearTimeout: clearTimeout,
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

  const page = {
    doc, h, sandbox, calls, announcements, location,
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
      h('select', { id: 'f-sort', name: 'sort' }, [opt('updated', 'Updated'), opt('name', 'Name'), opt('score', 'Score'), opt('created', 'Created')]),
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
      out.push({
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
