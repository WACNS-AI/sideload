/* App detail (/app/{id}): metadata, screenshots, variants, version history with downloads per source, provenance
   and a report form. "Publisher verified" is provenance only; nothing here says an app or file is harmless. */
(function (window, document, $) {
  'use strict';
  var IH = window.IPAHub, ui = IH.ui, fmt = IH.fmt, el = ui.el;
  var VERSION_PAGE = 10;
  var id = ui.idFromPath('app');
  var variantId = null, cursor = null, controller = null;

  var LINK_STATE = {
    Available: ['Reachable at last check', 'success', 'circle-check'],
    Unavailable: ['Unreachable at last check', 'error', 'circle-x'],
    Expired: ['Link expired', 'warning', 'clock-alert'],
    Unknown: ['Not checked yet', 'neutral', 'circle-help']
  };

  function renderHeader(a) {
    document.title = a.name + ' · Sideload';
    var $h = $('#app-header').empty();
    ui.busy('#app-header', false);
    var verified = a.variants.some(function (v) { return v.verified; });
    $h.append(
      ui.appIcon(a.iconUrl, 96),
      el('div', { cls: 'app-header-body' }, [
        el('h1', { cls: 'app-title', text: a.name }),
        a.subtitle ? el('p', { cls: 'lead mb-1', text: a.subtitle }) : null,
        el('p', { cls: 'text-body-secondary mb-2', text: a.developer ? 'By ' + a.developer : 'Developer unknown' }),
        el('ul', { cls: 'app-meta' }, [
          el('li', {}, [el('a', { attrs: { href: '/explore?category=' + encodeURIComponent(ui.categorySlug(a.category)) }, text: fmt.category(a.category) })]),
          el('li', {}, [el('span', { cls: 'visually-hidden', text: 'Bundle ID: ' }), el('code', { cls: 'bundle-id', text: a.bundleId })]),
          el('li', {}, [ui.time(a.updatedAt, 'Updated')])
        ]),
        verified ? ui.verifiedBadge() : null,
        a.tags && a.tags.length ? el('ul', { cls: 'tag-list', attrs: { 'aria-label': 'Tags' } }, a.tags.map(function (t) {
          return el('li', {}, [el('span', { cls: 'tag', attrs: { 'data-tag-name': t }, text: t })]);
        })) : null
      ])
    );
    linkTags();
    var reportBtn = el('button', { cls: 'btn btn-outline-secondary btn-sm', attrs: { type: 'button' } }, [ui.icon('flag', 'icon-inline'), ' Report a problem']);
    var dialog = null;
    reportBtn.addEventListener('click', function () {
      dialog = dialog || ui.reportDialog('application', a.id, a.name);
      dialog.show();
    });
    $('#app-actions').empty().append(reportBtn);
  }

  /** AppDetail carries tag names; the Explore filter takes slugs, so names are matched against /tags and linked when known. */
  function linkTags() {
    if (!$('#app-header [data-tag-name]').length) return;
    IH.api.get('/tags').then(function (tags) {
      var slugs = {};
      tags.forEach(function (t) { slugs[t.name] = t.slug; });
      $('#app-header [data-tag-name]').each(function () {
        var name = this.getAttribute('data-tag-name');
        if (!slugs[name]) return;
        $(this).replaceWith(el('a', { cls: 'tag', attrs: { href: '/explore?tag=' + encodeURIComponent(slugs[name]) }, text: name }));
      });
    }, function () { /* tags stay as plain labels */ });
  }

  function renderAbout(a) {
    var $d = $('#app-description').empty();
    if (a.description) $d.append(el('p', { cls: 'description', text: a.description }));
    else $d.append(el('p', { cls: 'text-body-secondary', text: 'No description provided by the sources.' }));

    var shots = (a.screenshots || []).map(ui.safeUrl).filter(Boolean);
    var $s = $('#screenshots').empty();
    if (!shots.length) {
      $('#screenshots-section').addClass('d-none');
      return;
    }
    $('#screenshots-section').removeClass('d-none');
    shots.forEach(function (src, i) {
      var img = el('img', {
        cls: 'screenshot',
        attrs: { src: src, alt: 'Screenshot ' + (i + 1) + ' of ' + shots.length + ' of ' + a.name, loading: 'lazy', decoding: 'async', referrerpolicy: 'no-referrer' }
      });
      img.addEventListener('error', function () {
        img.closest('li').classList.add('d-none');
        if (!$s.children('li').not('.d-none').length) $('#screenshots-section').addClass('d-none');
      });
      $s.append(el('li', {}, [img]));
    });
  }

  function renderVariants(a) {
    var $v = $('#variants').empty();
    if (!a.variants.length) {
      ui.emptyState('#variants', 'No published variants', null);
      return;
    }
    a.variants.forEach(function (v) {
      var btn = el('button', {
        cls: 'variant-option',
        attrs: { type: 'button', 'aria-pressed': v.id === variantId ? 'true' : 'false', 'data-variant': v.id }
      }, [
        el('span', { cls: 'variant-label', text: v.label }),
        el('span', { cls: 'variant-meta' }, [
          fmt.words(v.modification) + ' · ' + (v.latestVersion ? 'v' + v.latestVersion : 'no version') + ' · ' +
          fmt.number(v.versionCount) + ' version' + (v.versionCount === 1 ? '' : 's')
        ]),
        v.verified ? ui.verifiedBadge() : el('span', { cls: 'variant-meta', text: 'Provenance: ' + fmt.words(v.provenance) })
      ]);
      btn.addEventListener('click', function () {
        if (variantId === v.id) return;
        variantId = v.id;
        $('#variants .variant-option').attr('aria-pressed', 'false');
        btn.setAttribute('aria-pressed', 'true');
        loadVersions(true);
      });
      $v.append(btn);
    });
    ui.icons();
  }

  function hashLine(d) {
    if (!d.sha256) return el('p', { cls: 'dl-hash text-body-secondary', text: 'SHA-256: not provided' });
    return el('p', { cls: 'dl-hash' }, [
      el('span', { cls: 'dl-hash-label', text: d.sha256Observed ? 'SHA-256 (observed by Sideload): ' : 'SHA-256 (claimed by source, not checked): ' }),
      el('code', { text: d.sha256 })
    ]);
  }

  var downloadDialogs = {};
  function reportLinkButton(d) {
    var btn = el('button', { cls: 'btn btn-link btn-sm px-0 mt-1', attrs: { type: 'button' } }, ['Report this link', ui.srOnly(' from ' + d.sourceName)]);
    btn.addEventListener('click', function () {
      downloadDialogs[d.id] = downloadDialogs[d.id] || ui.reportDialog('download', d.id, 'Download link from ' + d.sourceName, 'broken_link');
      downloadDialogs[d.id].show();
    });
    return btn;
  }

  function downloadItem(d) {
    var state = LINK_STATE[d.state] || LINK_STATE.Unknown;
    var host = ui.hostOf(d.url);
    var href = ui.safeUrl(d.url);
    return el('li', { cls: 'download' }, [
      el('div', { cls: 'download-main' }, [
        el('div', {}, [
          el('a', { cls: 'fw-semibold', attrs: { href: '/source/' + encodeURIComponent(String(d.sourceId)) }, text: d.sourceName }),
          el('p', { cls: 'small text-body-secondary mb-0' }, [
            'Size: ' + fmt.bytes(d.sizeBytes) + ' · ',
            ui.badge(state[0], state[1], state[2]),
            d.lastCheckedAt ? ' ' : '',
            d.lastCheckedAt ? ui.time(d.lastCheckedAt, 'checked') : null
          ])
        ]),
        href
          ? el('a', { cls: 'btn btn-primary btn-sm', attrs: { href: href, target: '_blank', rel: 'noopener noreferrer nofollow' } }, [
            ui.icon('download', 'icon-inline'), ' Get from ' + (host || 'upstream'), ui.srOnly(' for ' + d.sourceName + ' (opens in a new tab)')
          ])
          : el('span', { cls: 'text-body-secondary small', text: 'Link not available' })
      ]),
      hashLine(d),
      reportLinkButton(d)
    ]);
  }

  function versionItem(v) {
    var title = 'Version ' + v.version + (v.build ? ' (build ' + v.build + ')' : '');
    var downloads = v.downloads || [];
    return el('li', { cls: 'version' }, [
      el('h3', { cls: 'version-title', text: title }),
      el('ul', { cls: 'app-meta' }, [
        el('li', { text: v.releaseDate ? 'Released ' + fmt.date(v.releaseDate) : 'Release date unknown' }),
        el('li', {}, [ui.time(v.firstSeenAt, 'First seen')]),
        el('li', { text: 'Minimum iOS: ' + (v.minOS || 'unknown') })
      ]),
      v.changelog ? el('details', { cls: 'changelog' }, [el('summary', { text: 'What’s new' }), el('p', { cls: 'description', text: v.changelog })]) : null,
      downloads.length
        ? el('ul', { cls: 'download-list', attrs: { 'aria-label': 'Downloads for ' + title } }, downloads.map(downloadItem))
        : el('p', { cls: 'text-body-secondary small', text: 'No download links are currently listed for this version.' })
    ]);
  }

  function loadVersions(reset) {
    if (controller) controller.abort();
    controller = new AbortController();
    var $list = $('#versions');
    var $more = $('#versions-more');
    var settleFocus = reset ? null : ui.loadMoreFocus($more);
    var before = reset ? 0 : $list.children('li:not(.state-item)').length;
    if (reset) {
      cursor = null;
      ui.skeletonLines($list, 5);
      $more.addClass('d-none');
    } else {
      $more.prop('disabled', true);
    }
    IH.api.get('/apps/' + id + '/versions', { variant: variantId, limit: VERSION_PAGE, cursor: cursor || '' }, controller.signal).then(function (page) {
      if (reset) $list.empty();
      ui.busy($list, false);
      page.items.forEach(function (v) { $list.append(versionItem(v)); });
      cursor = page.nextCursor;
      $more.toggleClass('d-none', !cursor).prop('disabled', false);
      if (settleFocus) settleFocus(!!cursor, $list.children('li:not(.state-item)')[before], '#versions-title');
      if (reset && !page.items.length) ui.emptyState($list, 'No published versions', 'This variant has no versions in the current catalog.');
      ui.icons();
      ui.announce(reset ? 'Version history loaded.' : 'More versions loaded.');
    }, function (err) {
      if (IH.api.isAbort(err)) return;
      $more.prop('disabled', false);
      if (settleFocus) settleFocus(true);
      if (reset) ui.errorState($list, err, function () { loadVersions(true); });
      else ui.toast(ui.errorMessage(err), 'error');
    });
  }

  function loadProvenance() {
    ui.skeletonLines('#provenance', 3);
    IH.api.get('/apps/' + id + '/sources').then(function (rows) {
      var $p = $('#provenance').empty();
      ui.busy('#provenance', false);
      if (!rows.length) {
        ui.emptyState('#provenance', 'No sources listed', null);
        return;
      }
      $p.append(el('ul', { cls: 'provenance-list' }, rows.map(function (s) {
        return el('li', {}, [
          el('div', { cls: 'd-flex flex-wrap gap-2 align-items-center' }, [
            el('a', { cls: 'fw-semibold', attrs: { href: '/source/' + encodeURIComponent(String(s.sourceId)) }, text: s.sourceName }),
            ui.trustBadge(s.trust),
            s.absent ? ui.badge('No longer listed by this source', 'warning', 'circle-minus') : null
          ]),
          el('p', { cls: 'small text-body-secondary mb-0' }, [
            fmt.number(s.versionCount) + ' version' + (s.versionCount === 1 ? '' : 's') + ' · first seen ' + fmt.date(s.firstSeenAt) +
            ' · last seen ' + fmt.date(s.lastSeenAt)
          ])
        ]);
      })));
      ui.icons();
    }, function (err) {
      ui.errorState('#provenance', err, loadProvenance);
    });
  }

  function load() {
    ui.skeletonCards('#app-header', 1);
    IH.api.get('/apps/' + id).then(function (a) {
      $('#app-content').removeClass('d-none');
      renderHeader(a);
      renderAbout(a);
      var preferred = a.variants.filter(function (v) { return v.verified; })[0] || a.variants[0];
      variantId = preferred ? preferred.id : null;
      renderVariants(a);
      if (variantId !== null) loadVersions(true);
      else ui.emptyState('#versions', 'No published versions', null);
      loadProvenance();
      ui.icons();
    }, function (err) {
      if (err.status === 404) {
        notFound();
        return;
      }
      ui.errorState('#app-header', err, load);
    });
  }

  function notFound() {
    document.title = 'App not found · Sideload';
    $('#app-content').addClass('d-none');
    ui.emptyState('#app-header', 'App not found',
      'It is not in the published catalog. It may have been removed, taken down, or not published yet.',
      el('a', { cls: 'btn btn-primary btn-sm', attrs: { href: '/explore' }, text: 'Explore the catalog' }));
  }

  $(function () {
    if (!id) { notFound(); return; }
    load();
    $('#versions-more').on('click', function () { loadVersions(false); });
  });
})(window, document, window.jQuery);
