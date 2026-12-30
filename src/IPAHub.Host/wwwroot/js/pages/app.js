/* App detail (/app/{id}): metadata, screenshots, variants (the chosen one is kept in ?variant=), the sources that list
   the app with a way to add each source's feed, and the version history with the download links per source: which
   link Sideload's feeds prefer and whether the stated or computed hashes agree.
   "Publisher verified" is provenance only; nothing here says an app or file is harmless.
   Fields the API added later (channel, sourceIds, verifiedSourceIds, status, variantIds, sourceTrust, preferred) may be
   missing or null: then less is shown, never a guessed value. */
(function (window, document, $) {
  'use strict';
  var IH = window.IPAHub, ui = IH.ui, fmt = IH.fmt, el = ui.el;
  var VERSION_PAGE = 10;
  // The id in the address. An application merged into another answers with the target's detail; from then on the
  // target's id is used for every request and for the address.
  var id = ui.idFromPath('app');
  var app = null, labels = {}, variantId = null, cursor = null, controller = null, summarySlot = null;

  var LINK_STATE = {
    Available: ['Reachable at last check', 'success', 'circle-check'],
    Unavailable: ['Unreachable at last check', 'error', 'circle-x'],
    Expired: ['Link expired', 'warning', 'clock-alert'],
    Unknown: ['Not checked yet', 'neutral', 'circle-help']
  };

  // Only these provenance states get a line of their own; each says in words what the state means.
  var PROVENANCE_NOTE = {
    PublisherClaimed: 'claimed by the source, not confirmed',
    Unverified: 'not confirmed',
    Conflicting: 'sources disagree'
  };

  // ui.hashAgreement(downloads) -> [sentence, is a warning, icon]. Any other value ("unknown") shows no line.
  var AGREEMENT = {
    'claimed-same': ['Sources state the same SHA-256 (not checked by Sideload).', false, 'info'],
    'claimed-differ': ['Sources state different hashes. These may be different files.', true, 'triangle-alert'],
    'observed-same': ['Identical file: Sideload computed the same SHA-256 for these links.', false, 'circle-check'],
    'observed-differ': ['Sideload computed different hashes. These are different files.', true, 'triangle-alert']
  };

  function own(map, key) {
    return Object.prototype.hasOwnProperty.call(map, key);
  }

  /** "1 source", "3 sources"; the number is formatted for the locale. */
  function counted(n, noun) {
    return fmt.number(n) + ' ' + noun + (n === 1 ? '' : 's');
  }

  function sourceHref(sourceId) {
    return '/source/' + encodeURIComponent(String(sourceId));
  }

  /* ---------- header ---------- */

  /** "K of V variants from a publisher-verified source", only when every variant says which of its sources are verified
      and at least one is: "0 of 1" beside "1 publisher-verified source" would read as a contradiction. */
  function variantsSummary(a) {
    var variants = a.variants;
    if (!variants.length || !variants.every(function (v) { return Array.isArray(v.verifiedSourceIds); })) return null;
    var verified = variants.filter(function (v) { return v.verifiedSourceIds.length > 0; }).length;
    if (!verified) return null;
    return el('span', { cls: 'appx-summary-variants' }, [
      ui.verifiedBadge('build'),
      el('span', { text: fmt.number(verified) + ' of ' + counted(variants.length, 'variant') + ' from a publisher-verified source' })
    ]);
  }

  /** Fills the header's source summary once the sources are known; rows null (loading or failed) or empty shows nothing. */
  function renderSourcesSummary(rows) {
    if (!summarySlot) return;
    $(summarySlot).empty();
    if (!rows || !rows.length) return;
    var verified = rows.filter(function (s) { return s.trust === 'PublisherVerified'; }).length;
    var link = el('a', {
      cls: 'appx-summary-link',
      attrs: { id: 'app-sources-summary' },
      text: 'Listed by ' + counted(rows.length, 'source') + (verified > 0 ? ' · ' + counted(verified, 'publisher-verified source') : '')
    });
    // A fixed in-page target, not API data. ui.el would resolve it against the site origin and lose the page path.
    link.setAttribute('href', '#provenance-title');
    link.addEventListener('click', function () {
      // The address still changes to the heading; focus follows in browsers that leave it on the link.
      var heading = document.getElementById('provenance-title');
      if (heading) heading.focus();
    });
    summarySlot.appendChild(link);
  }

  function renderHeader(a) {
    document.title = a.name + ' · Sideload';
    var $h = $('#app-header').empty();
    ui.busy('#app-header', false);
    summarySlot = el('span', { cls: 'appx-summary-sources' });
    $h.append(
      ui.appIcon(a.iconUrl, 96),
      el('div', { cls: 'app-header-body appx-header-body' }, [
        el('h1', { cls: 'app-title', text: a.name }),
        a.subtitle ? el('p', { cls: 'lead mb-1', text: a.subtitle }) : null,
        el('p', { cls: 'text-body-secondary mb-2', text: a.developer ? 'By ' + a.developer : 'Developer unknown' }),
        el('ul', { cls: 'app-meta appx-meta' }, [
          el('li', {}, [el('a', { attrs: { href: '/explore?category=' + encodeURIComponent(ui.categorySlug(a.category)) }, text: fmt.category(a.category) })]),
          el('li', {}, [el('span', { cls: 'visually-hidden', text: 'Bundle ID: ' }), el('code', { cls: 'bundle-id', text: a.bundleId })]),
          el('li', {}, [ui.time(a.updatedAt, 'Updated')])
        ]),
        el('div', { cls: 'appx-summary' }, [summarySlot, variantsSummary(a)]),
        a.tags && a.tags.length ? el('ul', { cls: 'tag-list', attrs: { 'aria-label': 'Tags' } }, a.tags.map(function (t) {
          return el('li', {}, [el('span', { cls: 'tag', attrs: { 'data-tag-name': t }, text: t })]);
        })) : null
      ])
    );
    linkTags();
    var reportBtn = el('button', { cls: 'btn btn-outline-secondary btn-sm appx-action', attrs: { type: 'button' } }, [ui.icon('flag', 'icon-inline'), ' Report a problem']);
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

  /* ---------- variants ---------- */

  /**
   * Display label per variant id. Two variants with one label are told apart by their build type, and by the channel
   * a source stated: a beta listed next to the regular build has the same name and the same build type. A variant
   * without a stated channel gets no channel word: nothing is said about a channel no source stated.
   */
  function variantLabels(variants) {
    var seen = Object.create(null), map = {};
    variants.forEach(function (v) { seen[v.label] = (seen[v.label] || 0) + 1; });
    variants.forEach(function (v) {
      var channel = ui.channelLabel(v.channel);
      map[String(v.id)] = seen[v.label] > 1 ? v.label + ' (' + ui.modificationLabel(v.modification) + (channel ? ', ' + channel : '') + ')' : v.label;
    });
    return map;
  }

  /**
   * The variant to show: the one named by ?variant= when the app has it, otherwise the default from ui.pickVariant.
   * A value that names no variant of this app is removed from the address (replace, so Back does not return to it).
   */
  function resolveVariant() {
    var raw = ui.params().get('variant');
    var wanted = raw !== null && /^\d{1,18}$/.test(raw) ? Number(raw) : null;
    var picked = ui.pickVariant(app.variants, wanted);
    var pickedId = picked ? picked.id : null;
    if (raw !== null && (wanted === null || String(pickedId) !== String(wanted))) ui.setParams({}, false);
    return pickedId;
  }

  function markPressed() {
    $('#variants .variant-option').each(function () {
      this.setAttribute('aria-pressed', this.getAttribute('data-variant') === String(variantId) ? 'true' : 'false');
    });
    var note = document.getElementById('versions-variant');
    if (!note) return;
    var label = variantId !== null && app && app.variants.length > 1 ? labels[String(variantId)] : '';
    note.textContent = label ? 'Variant shown: ' + label : '';
    note.classList.toggle('d-none', !label);
  }

  /** Shows another variant's versions. The buttons are updated in place, so keyboard focus stays where it is. */
  function showVariant(next) {
    variantId = next;
    markPressed();
    if (variantId !== null) loadVersions(true);
  }

  function variantChips(v) {
    var texts = [ui.modificationLabel(v.modification)];
    var channel = ui.channelLabel(v.channel);
    if (channel !== null && channel !== undefined && channel !== '') texts.push(channel);
    if (Array.isArray(v.sourceIds) && v.sourceIds.length) texts.push(counted(v.sourceIds.length, 'source'));
    var nodes = [];
    texts.forEach(function (text, i) {
      if (i) nodes.push(ui.srOnly(', ')); // read as a list; the gap between the chips is visual only
      nodes.push(el('span', { cls: 'appx-chip', text: text }));
    });
    return el('span', { cls: 'appx-chips' }, nodes);
  }

  function variantProvenance(v) {
    if (v.verified) return ui.verifiedBadge('build');
    if (!own(PROVENANCE_NOTE, v.provenance)) return null;
    return el('span', { cls: 'variant-meta appx-variant-note' }, [
      v.provenance === 'Conflicting' ? ui.icon('triangle-alert', 'icon-inline') : null,
      v.provenance === 'Conflicting' ? ' ' : null,
      'Provenance: ' + fmt.words(v.provenance) + ' (' + PROVENANCE_NOTE[v.provenance] + ')'
    ]);
  }

  function variantButton(a, v) {
    var ownBundle = v.bundleId && v.bundleId !== a.bundleId;
    var btn = el('button', {
      cls: 'variant-option appx-variant',
      attrs: { type: 'button', 'aria-pressed': String(v.id) === String(variantId) ? 'true' : 'false', 'data-variant': v.id }
    }, [
      el('span', { cls: 'variant-label appx-variant-label', text: labels[String(v.id)] }),
      variantChips(v),
      ownBundle ? el('span', { cls: 'variant-meta appx-variant-bundle' }, ['Bundle ID: ', el('code', { cls: 'bundle-id', text: v.bundleId })]) : null,
      el('span', { cls: 'variant-meta', text: (v.latestVersion ? 'v' + v.latestVersion : 'no version') + ' · ' + counted(v.versionCount, 'version') }),
      variantProvenance(v)
    ]);
    btn.addEventListener('click', function () {
      if (String(variantId) !== String(v.id)) {
        ui.setParams({ variant: v.id }, true);
        showVariant(v.id);
      }
      btn.focus(); // some browsers do not focus a button on click; the pressed button keeps focus either way
    });
    return btn;
  }

  function renderVariants(a) {
    var $v = $('#variants').empty();
    if (!a.variants.length) {
      ui.emptyState('#variants', 'No published variants', null);
      return;
    }
    a.variants.forEach(function (v) { $v.append(variantButton(a, v)); });
    markPressed();
    ui.icons();
  }

  /* ---------- sources listing this app ---------- */

  function isVerifiedSource(s) {
    return s.trust === 'PublisherVerified';
  }

  /** Publisher-verified sources first, then by name. */
  function bySource(a, b) {
    var rank = (isVerifiedSource(a) ? 0 : 1) - (isVerifiedSource(b) ? 0 : 1);
    if (rank) return rank;
    return String(a.sourceName || '').localeCompare(String(b.sourceName || ''), undefined, { sensitivity: 'base' }) || a.sourceId - b.sourceId;
  }

  /** "Lists: Original, Beta" from the source's variant ids; null when the API did not say or names none of the variants. */
  function listsText(s) {
    if (!Array.isArray(s.variantIds) || !app) return null;
    var wanted = s.variantIds.map(String);
    var listed = app.variants.filter(function (v) { return wanted.indexOf(String(v.id)) >= 0; });
    if (!listed.length) return null;
    if (listed.length === app.variants.length) return 'Lists: all variants';
    return 'Lists: ' + listed.map(function (v) { return labels[String(v.id)]; }).join(', ');
  }

  function sourceRow(s) {
    var lists = listsText(s);
    return el('li', { cls: 'appx-source', attrs: { 'data-source-id': s.sourceId } }, [
      el('div', { cls: 'appx-source-body' }, [
        el('div', { cls: 'appx-source-head' }, [
          el('a', { cls: 'appx-source-link', attrs: { href: sourceHref(s.sourceId) } }, [s.sourceName, ui.srOnly(', source page')]),
          s.status ? ui.statusBadge(s.status) : null,
          isVerifiedSource(s) ? ui.verifiedBadge('source') : ui.trustBadge(s.trust),
          s.absent ? ui.badge('No longer listed by this source', 'warning', 'circle-minus') : null
        ]),
        lists ? el('p', { cls: 'small mb-0', text: lists }) : null,
        el('p', { cls: 'small text-body-secondary mb-0' }, [
          counted(s.versionCount, 'version') + ' · first seen ' + fmt.date(s.firstSeenAt) + ' · last seen ' + fmt.date(s.lastSeenAt)
        ])
      ]),
      el('div', { cls: 'appx-source-actions' }, [
        ui.feeds.quick({
          filters: { sources: [s.sourceId] },
          scope: 'published apps from ' + s.sourceName,
          name: s.sourceName,
          idPrefix: 'as-' + s.sourceId,
          direct: false
        })
      ])
    ]);
  }

  /** Independent of the variants and versions: a failure here shows its own error with a retry and nothing else changes. */
  function loadProvenance() {
    ui.skeletonLines('#provenance', 3);
    renderSourcesSummary(null);
    IH.api.get('/apps/' + id + '/sources').then(function (rows) {
      rows = Array.isArray(rows) ? rows : [];
      var $p = $('#provenance').empty();
      ui.busy('#provenance', false);
      renderSourcesSummary(rows);
      if (!rows.length) {
        ui.emptyState('#provenance', 'No sources listed', null);
        return;
      }
      $p.append(
        el('p', { cls: 'small appx-feed-note', text: "Add feed adds that source's Sideload feed to your installer. It does not download this app." }),
        el('ul', { cls: 'provenance-list' }, rows.slice().sort(bySource).map(sourceRow))
      );
      ui.icons();
    }, function (err) {
      renderSourcesSummary(null);
      ui.errorState('#provenance', err, loadProvenance);
    });
  }

  /* ---------- versions and downloads ---------- */

  function hashBlock(d) {
    if (!d.sha256) return el('p', { cls: 'dl-hash text-body-secondary', text: 'SHA-256: not provided' });
    return el('details', { cls: 'appx-hash' }, [
      el('summary', { text: d.sha256Observed ? 'SHA-256 (observed by Sideload)' : 'SHA-256 (claimed by source, not checked)' }),
      el('code', { cls: 'appx-hash-value', text: d.sha256 })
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

  function downloadItem(d, preferred) {
    var state = LINK_STATE[d.state] || LINK_STATE.Unknown;
    var host = ui.hostOf(d.url);
    var href = ui.safeUrl(d.url);
    var chosen = null;
    if (preferred) {
      chosen = ui.badge("Preferred by Sideload's feeds", 'info', 'list-check');
      chosen.classList.add('dl-preferred');
    }
    return el('li', { cls: 'download appx-download', attrs: { 'data-source-id': d.sourceId } }, [
      el('div', { cls: 'download-main appx-download-main' }, [
        el('div', { cls: 'appx-download-info' }, [
          el('div', { cls: 'appx-download-head' }, [
            el('a', { cls: 'appx-source-link', attrs: { href: sourceHref(d.sourceId) }, text: d.sourceName }),
            d.sourceTrust === 'PublisherVerified' ? ui.verifiedBadge('source') : null,
            chosen
          ]),
          el('p', { cls: 'small text-body-secondary mb-0' }, [
            'Size: ' + fmt.bytes(d.sizeBytes) + ' · ',
            ui.badge(state[0], state[1], state[2]),
            d.lastCheckedAt ? ' ' : '',
            d.lastCheckedAt ? ui.time(d.lastCheckedAt, 'checked') : null
          ])
        ]),
        href
          ? el('a', { cls: 'btn btn-primary btn-sm appx-download-btn', attrs: { href: href, target: '_blank', rel: 'noopener noreferrer nofollow' } }, [
            ui.icon('download', 'icon-inline'), ' Download from ' + (host || 'the source'), ui.srOnly(' for ' + d.sourceName + ' (opens in a new tab)')
          ])
          : el('span', { cls: 'text-body-secondary small', text: 'Link not available' })
      ]),
      hashBlock(d),
      reportLinkButton(d)
    ]);
  }

  function downloadList(label, downloads, preferredFirst) {
    return el('ul', { cls: 'download-list', attrs: { 'aria-label': label } }, downloads.map(function (d, i) {
      return downloadItem(d, preferredFirst && i === 0);
    }));
  }

  /** "2 other sources list this version": the links besides the preferred one, counted by source. */
  function othersSummary(first, others) {
    var seen = {}, sources = 0;
    others.forEach(function (d) {
      var key = String(d.sourceId);
      if (key === String(first.sourceId) || own(seen, key)) return;
      seen[key] = true;
      sources++;
    });
    if (!sources) return counted(others.length, 'more link') + ' from this source';
    return counted(sources, 'other source') + (sources === 1 ? ' lists' : ' list') + ' this version';
  }

  /**
   * The links of one version in the API's order. Only a link the API marks preferred gets the label, and then the
   * other links are folded away; without such a mark (an older API answer) every link is listed as before.
   */
  function downloadBlocks(title, downloads) {
    if (!downloads.length) return [el('p', { cls: 'text-body-secondary small', text: 'No download links are currently listed for this version.' })];
    var at = -1;
    downloads.some(function (d, i) {
      if (d.preferred !== true) return false;
      at = i;
      return true;
    });
    if (at < 0) return [downloadList('Downloads for ' + title, downloads, false)];
    var others = downloads.filter(function (d, i) { return i !== at; });
    return [
      downloadList('Downloads for ' + title, [downloads[at]], true),
      others.length ? el('details', { cls: 'appx-others' }, [
        el('summary', { text: othersSummary(downloads[at], others) }),
        downloadList('Other downloads for ' + title, others, false)
      ]) : null
    ];
  }

  /** One line per version on whether its links' hashes agree; a disagreement is a warning with an icon and text. */
  function agreementLine(downloads) {
    var key = ui.hashAgreement(downloads);
    if (typeof key !== 'string' || !own(AGREEMENT, key)) return null;
    var entry = AGREEMENT[key];
    return el('p', { cls: 'appx-agreement' + (entry[1] ? ' appx-agreement-warning' : ''), attrs: { 'data-agreement': key } }, [
      ui.icon(entry[2], 'icon-inline appx-agreement-icon'),
      el('span', { text: entry[0] })
    ]);
  }

  function versionItem(v) {
    var title = 'Version ' + v.version + (v.build ? ' (build ' + v.build + ')' : '');
    var downloads = (Array.isArray(v.downloads) ? v.downloads : []).filter(Boolean);
    return el('li', { cls: 'version' }, [
      el('h3', { cls: 'version-title', text: title }),
      el('ul', { cls: 'app-meta' }, [
        el('li', { text: v.releaseDate ? 'Released ' + fmt.date(v.releaseDate) : 'Release date unknown' }),
        el('li', {}, [ui.time(v.firstSeenAt, 'First seen')]),
        el('li', { text: 'Minimum iOS: ' + (v.minOS || 'unknown') })
      ]),
      v.changelog ? el('details', { cls: 'changelog' }, [el('summary', { text: 'What’s new' }), el('p', { cls: 'description', text: v.changelog })]) : null
    ].concat(downloadBlocks(title, downloads), [agreementLine(downloads)]));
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

  /* ---------- page ---------- */

  /** A merged application's old address answers with the target: adopt its id and put it in the address, query kept. */
  function adoptId(a) {
    if (a.id === undefined || a.id === null || String(a.id) === id) return;
    id = String(a.id);
    window.history.replaceState(null, '', '/app/' + encodeURIComponent(id) + window.location.search);
  }

  function load() {
    ui.skeletonCards('#app-header', 1);
    IH.api.get('/apps/' + id).then(function (a) {
      a.variants = Array.isArray(a.variants) ? a.variants : [];
      app = a;
      adoptId(a);
      labels = variantLabels(a.variants);
      $('#app-content').removeClass('d-none');
      renderHeader(a);
      renderAbout(a);
      variantId = resolveVariant();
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
      el('a', { cls: 'btn btn-primary btn-sm appx-action', attrs: { href: '/explore' }, text: 'Explore the catalog' }));
  }

  $(function () {
    if (!id) { notFound(); return; }
    load();
    $('#versions-more').on('click', function () { loadVersions(false); });
    // Back and Forward between variants. The same event follows the header's in-page link, where nothing changes.
    window.addEventListener('popstate', function () {
      if (!app) return;
      var next = resolveVariant();
      if (String(next) !== String(variantId)) showVariant(next);
    });
  });
})(window, document, window.jQuery);
