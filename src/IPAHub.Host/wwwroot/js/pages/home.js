/* Home: real catalog counts (/statistics), categories, recent releases (/updates). Nothing here is hardcoded.
   The search box goes to /explore only with text the API accepts; otherwise it explains why in place. */
(function (window, $) {
  'use strict';
  var IH = window.IPAHub, ui = IH.ui, fmt = IH.fmt, el = ui.el;
  var CATEGORY_PAGES = { games: '/games', apps: '/apps', emulators: '/emulators', utilities: '/utilities' };
  var CATEGORY_ICONS = { games: 'gamepad-2', apps: 'layout-grid', emulators: 'joystick', utilities: 'wrench', 'developer-tools': 'code', unknown: 'circle-help' };

  function statTile(label, value, sub) {
    return el('div', { cls: 'stat-tile' }, [
      el('p', { cls: 'stat-value', text: fmt.number(value) }),
      el('p', { cls: 'stat-label', text: label }),
      sub ? el('p', { cls: 'stat-sub', text: sub }) : null
    ]);
  }

  function renderStats(s) {
    var $stats = $('#stats').empty();
    ui.busy('#stats', false);
    $stats.append(
      statTile('Apps and games', s.applications),
      statTile('Versions tracked', s.versions),
      statTile('Download links', s.downloadLinks, 'Hosted by their publishers'),
      statTile('Active sources', s.activeSources, 'of ' + fmt.number(s.totalSources) + ' approved')
    );
    var $pub = $('#last-publication').empty();
    if (s.lastPublicationAt) $pub.append('Catalog last published ', ui.time(s.lastPublicationAt), '.');
    else $pub.text('The catalog has not been published yet.');
    renderCategories(s.categories || []);
  }

  function renderCategories(categories) {
    var $list = $('#category-list').empty();
    ui.busy('#category-list', false);
    var shown = categories.filter(function (c) { return c.appCount > 0; });
    if (!shown.length) {
      ui.emptyState('#category-list', 'No categories yet', 'Categories appear once sources have been ingested and published.');
      return;
    }
    shown.forEach(function (c) {
      var href = CATEGORY_PAGES[c.slug] || '/explore?category=' + encodeURIComponent(c.slug);
      $list.append(el('li', {}, [
        el('a', { cls: 'category-tile', attrs: { href: href } }, [
          ui.icon(CATEGORY_ICONS[c.slug] || 'folder'),
          el('span', { cls: 'category-name', text: c.name }),
          el('span', { cls: 'category-count', text: fmt.number(c.appCount) }, [ui.srOnly(' apps')])
        ])
      ]));
    });
    ui.icons();
  }

  function loadStats() {
    ui.skeletonLines('#stats', 2);
    ui.skeletonLines('#category-list', 3);
    IH.api.get('/statistics').then(renderStats, function (err) {
      ui.errorState('#stats', err, loadStats);
      $('#category-list').empty();
      ui.busy('#category-list', false);
    });
  }

  function updateRow(u) {
    var when = u.releaseDate || u.firstSeenAt;
    return el('li', { cls: 'update-row' }, [
      ui.appIcon(u.iconUrl, 44),
      el('div', { cls: 'update-body' }, [
        el('a', { cls: 'update-title stretched-link', attrs: { href: '/app/' + encodeURIComponent(String(u.appId)) + '?variant=' + encodeURIComponent(String(u.variantId)) }, text: u.appName }),
        el('p', { cls: 'update-meta' }, [
          'Version ' + u.version,
          u.variantLabel ? ' · ' + u.variantLabel : '',
          ' · ',
          ui.releaseTime(when, u.releaseDate ? 'released' : 'first seen')
        ])
      ])
    ]);
  }

  function loadUpdates() {
    ui.skeletonCards('#recent', 4);
    IH.api.get('/updates', { limit: 8 }).then(function (page) {
      var $r = $('#recent').empty();
      ui.busy('#recent', false);
      if (!page.items.length) {
        ui.emptyState('#recent', 'No releases yet', 'New versions appear here as sources publish them.');
        return;
      }
      $r.append(el('ul', { cls: 'update-list' }, page.items.map(updateRow)));
    }, function (err) {
      ui.errorState('#recent', err, loadUpdates);
    });
  }

  function initSearch() {
    var input = document.getElementById('home-q');
    var hint = document.getElementById('home-q-error');
    if (!input || !input.form || !hint) return;
    function clearHint() {
      input.classList.remove('is-invalid');
      input.setAttribute('aria-invalid', 'false');
      hint.textContent = '';
      hint.classList.add('d-none');
    }
    input.form.addEventListener('submit', function (e) {
      var problem = ui.searchProblem(input.value);
      if (!problem) { clearHint(); return; }
      e.preventDefault();
      input.classList.add('is-invalid');
      input.setAttribute('aria-invalid', 'true');
      hint.textContent = problem;
      hint.classList.remove('d-none');
      input.focus();
    });
    input.addEventListener('input', function () {
      if (input.classList.contains('is-invalid') && !ui.searchProblem(input.value)) clearHint();
    });
  }

  $(function () {
    initSearch();
    loadStats();
    loadUpdates();
  });
})(window, window.jQuery);
