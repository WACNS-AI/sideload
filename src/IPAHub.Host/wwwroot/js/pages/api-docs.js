/* API docs (/api-docs): a readable endpoint list rendered from the live OpenAPI document (/api/openapi/v1.json).
   Every string from the document is inserted as text. */
(function (window, document, $) {
  'use strict';
  var IH = window.IPAHub, ui = IH.ui, el = ui.el;
  var DOC_URL = '/api/openapi/v1.json';
  var METHODS = ['get', 'post', 'put', 'patch', 'delete', 'head', 'options'];
  var spec = null;

  function refName(schema) {
    if (!schema) return '';
    if (schema.$ref) return String(schema.$ref).split('/').pop();
    if (schema.type === 'array') return refName(schema.items) + '[]';
    var t = Array.isArray(schema.type) ? schema.type.filter(function (x) { return x !== 'null'; }).join(' | ') : schema.type;
    return (t || 'object') + (schema.format ? ' (' + schema.format + ')' : '');
  }

  function contentSchema(content) {
    if (!content) return '';
    var types = Object.keys(content);
    var json = types.filter(function (t) { return t.indexOf('json') >= 0; })[0] || types[0];
    return json && content[json] ? refName(content[json].schema) : '';
  }

  function resolveParam(p) {
    if (p && p.$ref && spec && spec.components && spec.components.parameters) {
      return spec.components.parameters[String(p.$ref).split('/').pop()] || p;
    }
    return p;
  }

  function slug(text) {
    return String(text).toLowerCase().replace(/[^a-z0-9]+/g, '-').replace(/^-|-$/g, '');
  }

  function operation(path, method, op, index) {
    var params = (op.parameters || []).map(resolveParam);
    var idBase = 'op-' + index;
    var children = [
      el('h3', { cls: 'op-title', attrs: { id: idBase } }, [
        el('span', { cls: 'op-method op-' + method, text: method.toUpperCase() }),
        ' ',
        el('code', { cls: 'op-path', text: path })
      ]),
      op.summary ? el('p', { cls: 'mb-1', text: op.summary }) : null,
      op.description ? el('p', { cls: 'small text-body-secondary', text: op.description }) : null
    ];
    if (params.length) {
      children.push(el('div', { cls: 'table-responsive' }, [el('table', { cls: 'table table-sm' }, [
        el('caption', { text: 'Parameters' }),
        el('thead', {}, [el('tr', {}, ['Name', 'In', 'Type', 'Required', 'Description'].map(function (t) { return el('th', { attrs: { scope: 'col' }, text: t }); }))]),
        el('tbody', {}, params.map(function (p) {
          return el('tr', {}, [
            el('td', {}, [el('code', { text: p.name || '' })]),
            el('td', { text: p.in || '' }),
            el('td', { text: refName(p.schema) }),
            el('td', { text: p.required ? 'Yes' : 'No' }),
            el('td', { text: p.description || '' })
          ]);
        }))
      ])]));
    }
    if (op.requestBody) {
      children.push(el('p', { cls: 'small mb-1' }, [el('strong', { text: 'Request body: ' }), el('code', { text: contentSchema(op.requestBody.content) || 'see schema' })]));
    }
    var responses = op.responses ? Object.keys(op.responses) : [];
    if (responses.length) {
      children.push(el('ul', { cls: 'op-responses' }, responses.map(function (code) {
        var r = op.responses[code] || {};
        var schema = contentSchema(r.content);
        return el('li', {}, [el('code', { text: code }), ' ', r.description || '', schema ? ' → ' : '', schema ? el('code', { text: schema }) : null]);
      })));
    }
    return el('article', { cls: 'op', attrs: { 'data-search': (method + ' ' + path + ' ' + (op.summary || '') + ' ' + (op.description || '')).toLowerCase() } }, children);
  }

  function render(doc) {
    spec = doc;
    var info = doc.info || {};
    // The OpenAPI document's title is the server assembly name; the page shows the public product name instead.
    $('#api-version').text('Sideload public API' + (info.version ? ' · version ' + info.version : '') + (doc.openapi ? ' · OpenAPI ' + doc.openapi : ''));
    var groups = {};
    var order = [];
    var count = 0;
    Object.keys(doc.paths || {}).sort().forEach(function (path) {
      var item = doc.paths[path] || {};
      METHODS.forEach(function (m) {
        var op = item[m];
        if (!op) return;
        var tag = op.tags && op.tags.length ? op.tags[0] : (path.split('/')[3] || 'other');
        if (!groups[tag]) { groups[tag] = []; order.push(tag); }
        groups[tag].push({ path: path, method: m, op: op });
        count++;
      });
    });
    var $list = $('#api-list').empty();
    ui.busy('#api-list', false);
    var $toc = $('#api-toc').empty();
    if (!count) {
      ui.emptyState($list, 'No documented endpoints', 'The OpenAPI document has no paths.');
      return;
    }
    var i = 0;
    order.forEach(function (tag) {
      var id = 'tag-' + slug(tag);
      $toc.append(el('li', {}, [el('a', { attrs: { href: '#' + id }, text: tag + ' (' + groups[tag].length + ')' })]));
      var section = el('section', { cls: 'op-group', attrs: { 'aria-labelledby': id } }, [el('h2', { cls: 'h5', attrs: { id: id }, text: tag })]);
      groups[tag].forEach(function (g) { section.appendChild(operation(g.path, g.method, g.op, i++)); });
      $list.append(section);
    });
    $('#api-summary').text(count + ' operations documented.');
  }

  function filter(q) {
    q = q.trim().toLowerCase();
    var shown = 0;
    $('#api-list .op').each(function () {
      var match = !q || (this.getAttribute('data-search') || '').indexOf(q) >= 0;
      this.classList.toggle('d-none', !match);
      if (match) shown++;
    });
    $('#api-list .op-group').each(function () {
      this.classList.toggle('d-none', !$(this).find('.op').not('.d-none').length);
    });
    ui.announce(shown + ' operation' + (shown === 1 ? '' : 's') + ' shown.');
  }

  function load() {
    ui.skeletonLines('#api-list', 6);
    IH.api.get(DOC_URL).then(render, function (err) { ui.errorState('#api-list', err, load); });
  }

  $(function () {
    load();
    var debounce = null;
    $('#api-filter').on('input', function () {
      var v = this.value;
      window.clearTimeout(debounce);
      debounce = window.setTimeout(function () { filter(v); }, 200);
    });
  });
})(window, document, window.jQuery);
