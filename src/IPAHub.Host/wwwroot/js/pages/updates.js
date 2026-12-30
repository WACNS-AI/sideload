/* Updates feed (/updates): newest releases first, grouped by local day, with category and period filters in the URL. */
(function (window, document, $) {
  'use strict';
  var IH = window.IPAHub, ui = IH.ui, fmt = IH.fmt, el = ui.el;
  var PAGE_SIZE = 40;
  var cursor = null, loaded = 0, lastDay = null, $currentList = null, controller = null;
  var dayFmt = new Intl.DateTimeFormat(undefined, { weekday: 'long', year: 'numeric', month: 'long', day: 'numeric' });

  function state() {
    var f = document.getElementById('update-filters');
    return { category: f.elements.category.value, days: f.elements.days.value };
  }

  function dayKey(d) {
    return d.getFullYear() + '-' + (d.getMonth() + 1) + '-' + d.getDate();
  }

  function append(u) {
    var when = new Date(u.releaseDate || u.firstSeenAt);
    var key = isNaN(when.getTime()) ? 'unknown' : dayKey(when);
    if (key !== lastDay) {
      lastDay = key;
      $('#feed').append(el('h2', { cls: 'feed-day', text: key === 'unknown' ? 'Date unknown' : dayFmt.format(when) }));
      $currentList = $(el('ul', { cls: 'update-list' }));
      $('#feed').append($currentList);
    }
    $currentList.append(el('li', { cls: 'update-row' }, [
      ui.appIcon(u.iconUrl, 44),
      el('div', { cls: 'update-body' }, [
        el('a', { cls: 'update-title stretched-link', attrs: { href: '/app/' + encodeURIComponent(String(u.appId)) + '?variant=' + encodeURIComponent(String(u.variantId)) }, text: u.appName }),
        el('p', { cls: 'update-meta' }, [
          'Version ' + u.version + (u.variantLabel ? ' · ' + u.variantLabel : '') + ' · ' + fmt.category(u.category) + ' · ',
          ui.releaseTime(u.releaseDate || u.firstSeenAt, u.releaseDate ? 'released' : 'first seen')
        ])
      ])
    ]));
  }

  function load(reset) {
    if (controller) controller.abort();
    controller = new AbortController();
    var $feed = $('#feed'), $more = $('#load-more');
    var settleFocus = reset ? null : ui.loadMoreFocus($more);
    var before = reset ? 0 : $feed.find('.update-row').length;
    var filtered = !!(state().category || state().days);
    if (reset) {
      cursor = null; loaded = 0; lastDay = null; $currentList = null;
      ui.skeletonCards($feed, 6);
      $more.addClass('d-none');
    } else {
      $more.prop('disabled', true);
    }
    IH.api.get('/updates', $.extend({ limit: PAGE_SIZE, cursor: cursor || '' }, state()), controller.signal).then(function (page) {
      if (reset) $feed.empty();
      ui.busy($feed, false);
      page.items.forEach(append);
      loaded += page.items.length;
      cursor = page.nextCursor;
      $more.toggleClass('d-none', !cursor).prop('disabled', false);
      if (settleFocus) settleFocus(!!cursor, $feed.find('.update-row')[before], '#result-summary');
      var emptyMsg = null;
      if (!loaded && filtered) {
        ui.emptyState($feed, 'No releases in this period', 'Try a longer period or another category.');
        emptyMsg = 'No releases in this period.';
      } else if (!loaded) {
        // No filter is set, so the catalog itself has nothing yet: say so instead of blaming the filters.
        ui.emptyState($feed, 'No releases are published yet', 'Releases appear here once approved sources have been ingested and published.',
          el('div', { cls: 'd-flex flex-wrap justify-content-center gap-2' }, [
            el('a', { cls: 'btn btn-outline-primary btn-sm', attrs: { href: '/sources' }, text: 'Approved sources' }),
            el('a', { cls: 'btn btn-outline-secondary btn-sm', attrs: { href: '/status' }, text: 'Catalog status' })
          ]));
        emptyMsg = 'No releases are published yet.';
      }
      var msg = loaded ? 'Showing ' + fmt.number(loaded) + ' release' + (loaded === 1 ? '' : 's') + (cursor ? '. More available.' : '.') : emptyMsg;
      $('#result-summary').text(msg);
      ui.announce(msg);
    }, function (err) {
      if (IH.api.isAbort(err)) return;
      $more.prop('disabled', false);
      if (settleFocus) settleFocus(true);
      if (reset) ui.errorState($feed, err, function () { load(true); });
      else ui.toast(ui.errorMessage(err), 'error');
    });
  }

  function readUrl() {
    var f = document.getElementById('update-filters'), p = ui.params();
    var cat = p.get('category') || '';
    if (cat && !$(f.elements.category).find('option').filter(function () { return this.value === cat; }).length) {
      f.elements.category.appendChild(el('option', { attrs: { value: cat }, text: cat }));
    }
    f.elements.category.value = cat;
    f.elements.days.value = ['1', '7', '30', '90'].indexOf(p.get('days')) >= 0 ? p.get('days') : '';
  }

  $(function () {
    var f = document.getElementById('update-filters');
    readUrl();
    IH.api.get('/categories').then(function (cats) {
      var current = f.elements.category.value;
      $(f.elements.category).find('option').not('[value=""]').remove();
      cats.forEach(function (c) { f.elements.category.appendChild(el('option', { attrs: { value: c.slug }, text: c.name })); });
      if (current && !cats.some(function (c) { return c.slug === current; })) {
        f.elements.category.appendChild(el('option', { attrs: { value: current }, text: current }));
      }
      f.elements.category.value = current;
    }, function () { /* filter list is optional */ });
    load(true);
    $(f).on('change', 'select', function () { ui.setParams(state(), true); load(true); });
    $(f).on('submit', function (e) { e.preventDefault(); ui.setParams(state(), true); load(true); });
    $('#load-more').on('click', function () { load(false); });
    window.addEventListener('popstate', function () { readUrl(); load(true); });
  });
})(window, document, window.jQuery);
