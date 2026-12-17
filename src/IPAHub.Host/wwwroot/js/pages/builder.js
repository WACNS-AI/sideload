/* Repository builder (/builder): composes a live /custom/{installer}.json URL from the filters the API accepts
   (categories, sources, limit, updatedWithin, minScore, verified), and lists the static repositories of the
   current publication (/api/v1/repositories). */
(function (window, document, $) {
  'use strict';
  var IH = window.IPAHub, ui = IH.ui, fmt = IH.fmt, el = ui.el;
  var MAX_LIMIT = 1000;
  var SOURCE_PAGES = 5; // up to 1000 sources at 200 per page
  var form;

  function selectedValues(name) {
    return $(form).find('input[name="' + name + '"]:checked').map(function () { return this.value; }).get();
  }

  function limitValue() {
    var raw = form.elements.limit.value.trim();
    if (!raw) return { ok: true, value: '' };
    var n = Number(raw);
    var ok = /^\d+$/.test(raw) && n >= 1 && n <= MAX_LIMIT;
    return { ok: ok, value: ok ? String(n) : '' };
  }

  function buildUrl() {
    var installer = form.elements.installer.value;
    var p = new URLSearchParams();
    var cats = selectedValues('categories');
    var sources = selectedValues('sources');
    var limit = limitValue();
    if (cats.length) p.set('categories', cats.join(','));
    if (sources.length) p.set('sources', sources.join(','));
    if (limit.value) p.set('limit', limit.value);
    if (form.elements.updatedWithin.value) p.set('updatedWithin', form.elements.updatedWithin.value);
    if (form.elements.minScore.value) p.set('minScore', form.elements.minScore.value);
    if (form.elements.verified.checked) p.set('verified', 'true');
    var qs = p.toString();
    return window.location.origin + '/custom/' + encodeURIComponent(installer) + '.json' + (qs ? '?' + qs : '');
  }

  function update() {
    var limit = limitValue();
    form.elements.limit.classList.toggle('is-invalid', !limit.ok);
    form.elements.limit.setAttribute('aria-invalid', limit.ok ? 'false' : 'true');
    var url = buildUrl();
    document.getElementById('custom-url').value = url;
    var open = document.getElementById('custom-open');
    open.setAttribute('href', url);
    var nSources = selectedValues('sources').length;
    $('#source-count').text(nSources ? nSources + ' selected' : 'All approved sources');
  }

  function checkbox(name, value, label, idPrefix) {
    var id = idPrefix + '-' + String(value).replace(/[^a-z0-9-]/gi, '');
    return el('div', { cls: 'form-check' }, [
      el('input', { cls: 'form-check-input', attrs: { type: 'checkbox', name: name, value: value, id: id } }),
      el('label', { cls: 'form-check-label', attrs: { for: id }, text: label })
    ]);
  }

  function loadCategories() {
    var $box = $('#category-options');
    ui.skeletonLines($box, 3);
    IH.api.get('/categories').then(function (cats) {
      $box.empty();
      ui.busy($box, false);
      if (!cats.length) { $box.append(el('p', { cls: 'text-body-secondary small', text: 'No categories yet.' })); return; }
      cats.forEach(function (c) { $box.append(checkbox('categories', c.slug, c.name + ' (' + fmt.number(c.appCount) + ')', 'cat')); });
    }, function (err) { ui.errorState($box, err, loadCategories); });
  }

  function loadSources() {
    var $box = $('#source-options');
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
      $box.empty();
      ui.busy($box, false);
      if (!sources.length) { $box.append(el('p', { cls: 'text-body-secondary small', text: 'No approved sources yet.' })); return; }
      sources.sort(function (a, b) { return a.name.localeCompare(b.name); }).forEach(function (s) {
        var row = checkbox('sources', String(s.id), s.name, 'src');
        row.setAttribute('data-name', s.name.toLowerCase());
        $box.append(row);
      });
    }, function (err) { ui.errorState($box, err, loadSources); });
  }

  function loadRepositories() {
    var $box = $('#repositories');
    ui.skeletonLines($box, 4);
    IH.api.get('/repositories').then(function (repos) {
      $box.empty();
      ui.busy($box, false);
      if (!repos.length) {
        ui.emptyState($box, 'No repositories published yet', 'Static repositories appear after the first successful publication.');
        return;
      }
      repos.forEach(function (r, i) {
        var url = ui.safeUrl(r.url);
        $box.append(el('article', { cls: 'repo-card' }, [
          el('h3', { cls: 'h6 mb-1', text: r.title }),
          r.description ? el('p', { cls: 'small text-body-secondary mb-1', text: r.description }) : null,
          el('p', { cls: 'small mb-2', text: fmt.format(r.format) + ' format · ' + fmt.number(r.entries) + ' entries · ' + fmt.bytes(r.sizeBytes) }),
          url ? ui.copyField('repo-url-' + i, r.title + ' URL', url) : el('p', { cls: 'small text-body-secondary', text: 'URL unavailable' })
        ]));
      });
      ui.icons();
    }, function (err) { ui.errorState($box, err, loadRepositories); });
  }

  $(function () {
    form = document.getElementById('builder-form');
    $('#custom-url-slot').append(ui.copyField('custom-url', 'Custom repository URL', ''));
    var fromUrl = ui.params().get('installer');
    if (fromUrl && $(form.elements.installer).find('option').filter(function () { return this.value === fromUrl; }).length) {
      form.elements.installer.value = fromUrl;
    }
    update();
    loadCategories();
    loadSources();
    loadRepositories();
    $(form).on('change input', update);
    $(form).on('submit', function (e) { e.preventDefault(); update(); ui.copy(document.getElementById('custom-url').value); });
    $('#source-filter').on('input', function () {
      var q = this.value.trim().toLowerCase();
      $('#source-options .form-check').each(function () {
        var name = this.getAttribute('data-name') || '';
        this.classList.toggle('d-none', !!q && name.indexOf(q) < 0);
      });
    });
    $('#clear-sources').on('click', function () {
      $(form).find('input[name="sources"]').prop('checked', false);
      update();
    });
    ui.icons();
  });
})(window, document, window.jQuery);
