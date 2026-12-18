/* Explore and the category pages (/games, /apps, /emulators, /utilities are Explore with a preset category).
   Filter state lives in the URL; results page with the API cursor ("Load more"). Search text and the iOS version are
   checked with the API's own rules before a request is sent, so typing never produces a 400 error box. */
(function (window, document, $) {
  'use strict';
  var IH = window.IPAHub, ui = IH.ui, fmt = IH.fmt, el = ui.el;
  var PAGE_SIZE = 24;
  var FIELDS = ['q', 'category', 'tag', 'modification', 'minOS', 'updatedWithin', 'minScore', 'verified', 'sort', 'order'];
  var SORTS = { updated: 'desc', name: 'asc', score: 'desc', created: 'desc' };
  // The API's OsVersion rule: up to three dot-separated parts of 1-2 digits, major version 1-99 ("0" and "00" are rejected).
  var MIN_OS = /^(?!0{1,2}(?:\.|$))\d{1,2}(\.\d{1,2}){0,2}$/;
  var CATEGORY_NAMES = { games: 'games', apps: 'apps', emulators: 'emulators', utilities: 'utilities' };

  var preset = document.body.getAttribute('data-preset-category') || '';
  var $form, cursor = null, loaded = 0, controller = null, debounce = null;

  function readForm() {
    var f = $form[0];
    var sort = f.elements.sort.value || 'updated';
    return {
      q: f.elements.q.value.trim(),
      category: preset || f.elements.category.value,
      tag: f.elements.tag.value.trim(),
      modification: f.elements.modification.value,
      minOS: f.elements.minOS.value.trim(),
      updatedWithin: f.elements.updatedWithin.value,
      minScore: f.elements.minScore.value,
      verified: f.elements.verified.checked ? 'true' : '',
      sort: sort,
      order: SORTS[sort] || 'desc'
    };
  }

  function ensureOption(select, value, label) {
    if (!value) return;
    if (!$(select).find('option').filter(function () { return this.value === value; }).length) {
      select.appendChild(el('option', { attrs: { value: value }, text: label || value }));
    }
  }

  function writeForm(p) {
    var f = $form[0];
    f.elements.q.value = p.get('q') || '';
    if (!preset) {
      ensureOption(f.elements.category, p.get('category') || '');
      f.elements.category.value = p.get('category') || '';
    }
    f.elements.tag.value = p.get('tag') || '';
    f.elements.modification.value = p.get('modification') || '';
    f.elements.minOS.value = p.get('minOS') || '';
    ['updatedWithin', 'minScore'].forEach(function (name) {
      ensureOption(f.elements[name], p.get(name) || '');
      f.elements[name].value = p.get(name) || '';
    });
    f.elements.verified.checked = p.get('verified') === 'true';
    f.elements.sort.value = SORTS[p.get('sort')] ? p.get('sort') : 'updated';
  }

  /** URL state: the preset category is implied by the page, so it is not repeated in the query string. */
  function urlState(state) {
    var s = $.extend({}, state);
    if (preset) delete s.category;
    if (s.sort === 'updated') { delete s.sort; delete s.order; } else { delete s.order; }
    return s;
  }

  function markField(input, problem, errorId) {
    input.classList.toggle('is-invalid', !!problem);
    input.setAttribute('aria-invalid', problem ? 'true' : 'false');
    var hint = errorId ? document.getElementById(errorId) : null;
    if (hint && problem) hint.textContent = problem;
  }

  /** Search text problem (API rules), or null. Marks the field. */
  function searchProblem(state) {
    var problem = ui.searchProblem(state.q);
    markField($form[0].elements.q, problem, 'f-q-error');
    return problem;
  }

  function validate(state) {
    var osOk = !state.minOS || MIN_OS.test(state.minOS);
    markField($form[0].elements.minOS, osOk ? null : 'Use a version number such as 15 or 16.4.', null);
    var q = searchProblem(state);
    return osOk && !q;
  }

  /** Results area when the URL itself carries search text the API would reject: explain instead of requesting. */
  function showSearchHint(problem) {
    if (controller) controller.abort();
    cursor = null;
    loaded = 0;
    $('#load-more').addClass('d-none');
    ui.emptyState('#results', 'Refine your search', problem);
    $('#result-summary').text('Search not run. ' + problem);
    ui.announce('Search not run. ' + problem);
  }

  /**
   * push=true: an explicit action (submit, select change); a search problem is announced. push=false: debounced typing;
   * nothing is requested while the text is not yet searchable and the field shows why. Returns false when not applied.
   */
  function apply(push) {
    var state = readForm();
    if (!validate(state)) {
      var problem = ui.searchProblem(state.q);
      if (push && problem) ui.announce(problem);
      return false;
    }
    ui.setParams(urlState(state), push);
    load(true);
    return true;
  }

  /** Initial load and history navigation: show a hint for unsearchable text in the URL instead of a 400 error. */
  function loadFromUrl() {
    var state = readForm();
    validate(state);
    var problem = ui.searchProblem(state.q);
    if (problem) { showSearchHint(problem); return; }
    load(true);
  }

  /** Empty result: honest about an empty catalog (or category) when no filter is set, "no match" only when one is. */
  function showEmpty(n) {
    if (n) {
      var clear = el('button', { cls: 'btn btn-outline-primary btn-sm', attrs: { type: 'button' }, text: 'Clear filters' });
      clear.addEventListener('click', clearFilters);
      ui.emptyState('#results', 'No apps match these filters', 'Try fewer filters or a different search.', clear);
      return 'No apps match these filters.';
    }
    var title = preset
      ? 'No ' + (CATEGORY_NAMES[preset] || fmt.category(preset).toLowerCase()) + ' are published yet'
      : 'Nothing is published yet';
    var links = el('div', { cls: 'd-flex flex-wrap justify-content-center gap-2' }, [
      el('a', { cls: 'btn btn-outline-primary btn-sm', attrs: { href: '/sources' }, text: 'Approved sources' }),
      el('a', { cls: 'btn btn-outline-secondary btn-sm', attrs: { href: '/status' }, text: 'Catalog status' })
    ]);
    ui.emptyState('#results', title,
      'The catalog lists apps once approved sources have been ingested and published. Check back later.', links);
    return title + '.';
  }

  function activeFilterCount(state) {
    return ['q', 'tag', 'modification', 'minOS', 'updatedWithin', 'minScore', 'verified']
      .filter(function (k) { return !!state[k]; }).length + (preset || !state.category ? 0 : 1);
  }

  function load(reset) {
    var state = readForm();
    if (controller) controller.abort();
    controller = new AbortController();
    var signal = controller.signal;
    var $results = $('#results');
    var $more = $('#load-more');
    var settleFocus = reset ? null : ui.loadMoreFocus($more);
    var before = reset ? 0 : $results.children('.app-card').length;
    if (reset) {
      cursor = null;
      loaded = 0;
      ui.skeletonCards($results, 6);
      $more.addClass('d-none');
    } else {
      $more.prop('disabled', true).attr('aria-busy', 'true');
    }
    var n = activeFilterCount(state);
    $('#filter-count').text(n ? String(n) : '').toggleClass('d-none', !n);

    var query = $.extend({}, state, { limit: PAGE_SIZE, cursor: cursor || '' });
    IH.api.get('/apps', query, signal).then(function (page) {
      if (reset) $results.empty();
      ui.busy($results, false);
      page.items.forEach(function (app) { $results.append(ui.appCard(app)); });
      loaded += page.items.length;
      cursor = page.nextCursor;
      ui.icons();
      var emptyMsg = loaded ? null : showEmpty(n);
      $more.toggleClass('d-none', !cursor).prop('disabled', false).removeAttr('aria-busy');
      if (settleFocus) settleFocus(!!cursor, $results.children('.app-card')[before], '#result-summary');
      var msg = loaded
        ? 'Showing ' + fmt.number(loaded) + ' app' + (loaded === 1 ? '' : 's') + (cursor ? '. More available.' : '.')
        : emptyMsg;
      $('#result-summary').text(msg);
      ui.announce(msg);
    }, function (err) {
      if (IH.api.isAbort(err)) return;
      $more.prop('disabled', false).removeAttr('aria-busy');
      if (settleFocus) settleFocus(true);
      if (reset) {
        ui.errorState($results, err, function () { load(true); });
        $('#result-summary').text('');
      } else {
        ui.toast(ui.errorMessage(err), 'error');
      }
    });
  }

  function clearFilters() {
    $form[0].reset(); // the reset handler re-applies
    $form[0].elements.q.focus();
  }

  function loadFacets() {
    var f = $form[0];
    if (!preset) {
      IH.api.get('/categories').then(function (cats) {
        var current = new URLSearchParams(window.location.search).get('category') || '';
        $(f.elements.category).find('option').not('[value=""]').remove();
        cats.forEach(function (c) {
          f.elements.category.appendChild(el('option', { attrs: { value: c.slug }, text: c.name + ' (' + fmt.number(c.appCount) + ')' }));
        });
        ensureOption(f.elements.category, current);
        f.elements.category.value = current;
      }, function () { /* the filter still works with a typed URL value */ });
    }
    IH.api.get('/tags').then(function (tags) {
      var list = document.getElementById('tag-options');
      $(list).empty();
      tags.forEach(function (t) { list.appendChild(el('option', { attrs: { value: t.slug }, text: t.name })); });
    }, function () { /* tag suggestions are optional */ });
  }

  $(function () {
    $form = $('#filters');
    writeForm(ui.params());
    loadFacets();
    loadFromUrl();

    $form.on('submit', function (e) {
      e.preventDefault();
      if (!apply(true)) {
        var invalid = $form.find('.is-invalid')[0];
        if (invalid) invalid.focus();
      }
    });
    $form.on('change', 'select, input[type=checkbox]', function () { apply(true); });
    $form.on('input', 'input[name=q], input[name=tag], input[name=minOS]', function () {
      window.clearTimeout(debounce);
      debounce = window.setTimeout(function () { apply(false); }, 400);
    });
    $form.on('reset', function () {
      window.setTimeout(function () { apply(true); }, 0);
    });
    $('#load-more').on('click', function () { load(false); });
    window.addEventListener('popstate', function () {
      writeForm(ui.params());
      loadFromUrl();
    });
  });
})(window, document, window.jQuery);
