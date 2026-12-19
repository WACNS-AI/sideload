/* Sources directory (/sources): approved sources only, with freshness and quality band. */
(function (window, document, $) {
  'use strict';
  var IH = window.IPAHub, ui = IH.ui, fmt = IH.fmt, el = ui.el;
  var PAGE_SIZE = 30;
  var cursor = null, loaded = 0, controller = null, debounce = null;

  function sourceCard(s) {
    return el('article', { cls: 'source-card' }, [
      el('div', { cls: 'd-flex gap-3' }, [
        ui.appIcon(s.iconUrl, 48),
        el('div', { cls: 'flex-grow-1 min-w-0' }, [
          el('h2', { cls: 'source-card-title' }, [el('a', { cls: 'stretched-link', attrs: { href: '/source/' + encodeURIComponent(String(s.id)) }, text: s.name })]),
          el('p', { cls: 'small text-body-secondary mb-1 text-truncate', text: ui.displayUrl(s.url) }),
          s.description ? el('p', { cls: 'source-card-desc', text: s.description }) : null
        ])
      ]),
      el('div', { cls: 'd-flex flex-wrap gap-2 mt-2' }, [ui.statusBadge(s.status), ui.trustBadge(s.trust)]),
      el('dl', { cls: 'source-facts' }, [
        el('div', {}, [el('dt', { text: 'Entries' }), el('dd', { text: fmt.number(s.entryCount) })]),
        el('div', {}, [el('dt', { text: 'Last successful fetch' }), el('dd', {}, [ui.time(s.lastSuccessAt)])]),
        el('div', {}, [el('dt', { text: 'Last change' }), el('dd', {}, [ui.time(s.lastChangedAt)])]),
        el('div', {}, [el('dt', { text: 'Quality' }), el('dd', { text: ui.qualityText(s.qualityScore, s.qualityBand, s.qualitySamples) })])
      ])
    ]);
  }

  function state() {
    var f = document.getElementById('source-filters');
    return { q: f.elements.q.value.trim(), status: f.elements.status.value, trust: f.elements.trust.value, sort: f.elements.sort.value };
  }

  function load(reset) {
    if (controller) controller.abort();
    controller = new AbortController();
    var $list = $('#source-list'), $more = $('#load-more');
    var settleFocus = reset ? null : ui.loadMoreFocus($more);
    var before = reset ? 0 : $list.find('.source-card').length;
    if (reset) {
      cursor = null;
      loaded = 0;
      ui.skeletonCards($list, 6);
      $more.addClass('d-none');
    } else {
      $more.prop('disabled', true);
    }
    var q = $.extend({ limit: PAGE_SIZE, cursor: cursor || '' }, state());
    IH.api.get('/sources', q, controller.signal).then(function (page) {
      if (reset) $list.empty();
      ui.busy($list, false);
      page.items.forEach(function (s) { $list.append(sourceCard(s)); });
      loaded += page.items.length;
      cursor = page.nextCursor;
      $more.toggleClass('d-none', !cursor).prop('disabled', false);
      if (settleFocus) settleFocus(!!cursor, $list.find('.source-card')[before], '#result-summary');
      if (!loaded) ui.emptyState($list, 'No sources found', 'No approved source matches. You can suggest one on the Submit page.');
      var msg = loaded ? 'Showing ' + fmt.number(loaded) + ' source' + (loaded === 1 ? '' : 's') + (cursor ? '. More available.' : '.') : 'No sources found.';
      $('#result-summary').text(msg);
      ui.announce(msg);
      ui.icons();
    }, function (err) {
      if (IH.api.isAbort(err)) return;
      $more.prop('disabled', false);
      if (settleFocus) settleFocus(true);
      if (reset) ui.errorState($list, err, function () { load(true); });
      else ui.toast(ui.errorMessage(err), 'error');
    });
  }

  function apply(push) {
    ui.setParams(state(), push);
    load(true);
  }

  $(function () {
    var f = document.getElementById('source-filters');
    function readParams() {
      var p = ui.params();
      f.elements.q.value = p.get('q') || '';
      ['status', 'trust', 'sort'].forEach(function (key) {
        var select = f.elements[key], value = p.get(key);
        select.value = Array.from(select.options).some(function (option) { return option.value === value; }) ? value : '';
      });
      window.clearTimeout(debounce);
      load(true);
    }
    readParams();
    $(f).on('submit', function (e) { e.preventDefault(); apply(true); });
    $(f).on('change', 'select', function () { apply(true); });
    $(f).on('input', 'input[name=q]', function () {
      window.clearTimeout(debounce);
      debounce = window.setTimeout(function () { apply(false); }, 400);
    });
    $('#load-more').on('click', function () { load(false); });
    window.addEventListener('popstate', readParams);
  });
})(window, document, window.jQuery);
