/* API docs (/api-docs): a readable endpoint list rendered from the live OpenAPI document (/api/openapi/v1.json).
   Every string from the document is inserted as text. */
(function (window, document, $) {
  'use strict';
  var IH = window.IPAHub, ui = IH.ui, el = ui.el;
  var DOC_URL = '/api/openapi/v1.json';
  var METHODS = ['get', 'post', 'put', 'patch', 'delete', 'head', 'options'];
  var spec = null;

  function lastPart(ref) { return String(ref).split('/').pop(); }

  /** The non-null part of a schema: { oneOf: [null, X] } is X. */
  function unwrap(schema) {
    var options = schema && (schema.oneOf || schema.anyOf);
    if (!options) return schema;
    return options.filter(function (o) { return o.type !== 'null'; })[0] || schema;
  }

  function refName(schema) {
    schema = unwrap(schema);
    if (!schema) return '';
    if (schema.$ref) return lastPart(schema.$ref);
    var types = [].concat(schema.type || 'object').filter(function (x) { return x !== 'null'; });
    if (types.indexOf('array') >= 0) return refName(schema.items) + '[]';
    // The server also reads numbers written as text ("integer | string" with a pattern); it always writes numbers.
    if (types.length > 1 && schema.pattern) types = types.filter(function (x) { return x !== 'string'; });
    if (schema.additionalProperties && typeof schema.additionalProperties === 'object') return 'map of ' + refName(schema.additionalProperties);
    return types.join(' | ') + (schema.format ? ' (' + schema.format + ')' : '');
  }

  function nullable(schema) {
    if (!schema) return false;
    return [].concat(schema.type || []).indexOf('null') >= 0 || (schema.oneOf || schema.anyOf || []).some(function (o) { return o.type === 'null'; });
  }

  /** Names of the component schemas a schema refers to itself (through arrays and maps too). */
  function directRefs(schema) {
    schema = unwrap(schema);
    if (!schema) return [];
    if (schema.$ref) return [lastPart(schema.$ref)];
    if (schema.items) return directRefs(schema.items);
    return typeof schema.additionalProperties === 'object' ? directRefs(schema.additionalProperties) : [];
  }

  /** The component schemas behind a schema, the outermost first, each once. */
  function reachable(schema) {
    var all = (spec.components && spec.components.schemas) || {};
    var seen = [];
    var queue = directRefs(schema);
    while (queue.length) {
      var name = queue.shift();
      if (seen.indexOf(name) >= 0 || !all[name]) continue;
      seen.push(name);
      var props = all[name].properties || {};
      Object.keys(props).forEach(function (p) { queue = queue.concat(directRefs(props[p])); });
    }
    return seen;
  }

  function fieldTable(name) {
    var schema = spec.components.schemas[name];
    var props = schema.properties || {};
    return el('div', { cls: 'table-responsive' }, [el('table', { cls: 'table table-sm' }, [
      el('caption', { text: name }),
      el('thead', {}, [el('tr', {}, ['Field', 'Type', 'Can be null'].map(function (t) { return el('th', { attrs: { scope: 'col' }, text: t }); }))]),
      el('tbody', {}, Object.keys(props).map(function (p) {
        return el('tr', {}, [el('td', {}, [el('code', { text: p })]), el('td', { text: refName(props[p]) }), el('td', { text: nullable(props[p]) ? 'Yes' : 'No' })]);
      }))
    ])]);
  }

  /** A closed "Fields" block; its tables are built when it is first opened, because the document has over 100 schemas. */
  function fields(label, schema) {
    if (!schema || !reachable(schema).length) return null;
    var details = el('details', { cls: 'op-fields' }, [el('summary', {}, [label + ' ', el('code', { text: refName(schema) })])]);
    details.addEventListener('toggle', function build() {
      if (!details.open) return;
      details.removeEventListener('toggle', build);
      reachable(schema).forEach(function (name) { details.appendChild(fieldTable(name)); });
    });
    return details;
  }

  function schemaOf(content) {
    if (!content) return null;
    var types = Object.keys(content);
    var json = types.filter(function (t) { return t.indexOf('json') >= 0; })[0] || types[0];
    return json && content[json] ? content[json].schema : null;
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
    var idBase = op.operationId || 'op-' + index;
    var children = [
      el('h4', { cls: 'op-title', attrs: { id: idBase } }, [
        el('span', { cls: 'op-method op-' + method, text: method.toUpperCase() }),
        ' ',
        el('a', { cls: 'op-link', attrs: { href: '#' + idBase } }, [el('code', { cls: 'op-path', text: path })])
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
      children.push(fields('Request body', schemaOf(op.requestBody.content)));
    }
    var responses = op.responses ? Object.keys(op.responses) : [];
    responses.filter(function (code) { return code.charAt(0) === '2'; }).forEach(function (code) {
      children.push(fields('Response', schemaOf(op.responses[code].content)));
    });
    if (responses.length) {
      children.push(el('ul', { cls: 'op-responses', attrs: { 'aria-label': 'Response codes' } }, responses.map(function (code) {
        return el('li', {}, [el('code', { text: code }), ' ', (op.responses[code] || {}).description || '']);
      })));
    }
    return el('article', { cls: 'op', attrs: { 'data-search': (method + ' ' + path + ' ' + (op.summary || '') + ' ' + (op.description || '')).toLowerCase() } }, children);
  }

  function render(doc) {
    spec = doc;
    var groups = {};
    var order = [];
    var count = 0;
    Object.keys(doc.paths || {}).sort().forEach(function (path) {
      var item = doc.paths[path] || {};
      METHODS.forEach(function (m) {
        var op = item[m];
        if (!op || m === 'head') return; // HEAD answers the headers of GET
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
    // Sections in the order of the document's tags, then any tag it does not describe.
    var known = (doc.tags || []).map(function (t) { return t.name; });
    var about = {};
    (doc.tags || []).forEach(function (t) { about[t.name] = t.description; });
    order = known.filter(function (t) { return groups[t]; }).concat(order.filter(function (t) { return known.indexOf(t) < 0; }));
    order.forEach(function (tag) {
      var id = 'tag-' + slug(tag);
      $toc.append(el('li', {}, [el('a', { attrs: { href: '#' + id }, text: tag + ' (' + groups[tag].length + ')' })]));
      var section = el('section', { cls: 'op-group', attrs: { 'aria-labelledby': id } }, [el('h3', { cls: 'h5', attrs: { id: id }, text: tag }),
        about[tag] ? el('p', { cls: 'text-body-secondary', text: about[tag] }) : null]);
      groups[tag].forEach(function (g) { section.appendChild(operation(g.path, g.method, g.op, i++)); });
      $list.append(section);
    });
    $('#api-summary').text(count + ' operations documented.');
    // The list did not exist when the browser looked for the address's #part.
    var target = window.location.hash.length > 1 && document.getElementById(window.location.hash.slice(1));
    if (target) target.scrollIntoView({ behavior: 'instant' });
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
