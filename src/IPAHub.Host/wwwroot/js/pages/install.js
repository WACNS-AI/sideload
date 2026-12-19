/* Install instructions (/install): fills each installer section with the matching published repository URL
   (from /api/v1/repositories), a copy button and how many apps it lists. A repository that lists no apps (a fresh
   install publishes an empty one) says so, so nobody adds it expecting apps. The steps are static and generic. */
(function (window, document, $) {
  'use strict';
  var IH = window.IPAHub, ui = IH.ui, fmt = IH.fmt, el = ui.el;

  function pathOf(url) {
    var s = ui.safeUrl(url);
    return s ? new URL(s).pathname : '';
  }

  /** Installer-specific edition first (/repo.{key}.json), then the default /repo.json. */
  function pick(repos, key) {
    var specific = repos.filter(function (r) { return r.key === key || pathOf(r.url) === '/repo.' + key + '.json'; })[0];
    if (specific) return specific;
    return repos.filter(function (r) { return pathOf(r.url) === '/repo.json'; })[0] || null;
  }

  /** "Lists 1,234 app entries.", or a warning for an empty repository. Nothing is shown when the count is not a number. */
  function entriesNote(entries) {
    if (typeof entries !== 'number' || !isFinite(entries)) return null;
    if (entries === 0) {
      return el('p', { cls: 'alert alert-warning small py-2 px-3 mt-2 mb-0 repo-empty-note' }, [
        ui.icon('info', 'icon-inline'),
        ' This repository currently lists no apps: the catalog has not been populated yet. You can add it now and your installer will show apps after its next refresh once some are published, or check the Status page first.'
      ]);
    }
    return el('p', { cls: 'text-body-secondary small mt-2 mb-0' }, ['Lists ' + fmt.number(entries) + ' app entr' + (entries === 1 ? 'y' : 'ies') + '.']);
  }

  function fill(repos) {
    $('[data-installer]').each(function () {
      var key = this.getAttribute('data-installer');
      var $slot = $(this).find('.repo-url-slot').empty();
      ui.busy($slot, false);
      var repo = pick(repos, key);
      var url = repo ? ui.safeUrl(repo.url) : null;
      if (!url) {
        $slot.append(el('p', { cls: 'text-body-secondary small mb-0', text: 'No repository has been published yet. Check the Status page.' }));
        return;
      }
      $slot.append(ui.copyField('repo-' + key, (this.getAttribute('data-label') || key) + ' repository URL', url));
      var add = ui.repositoryAddLink(key, url);
      if (add) $slot.append(el('div', { cls: 'mt-2' }, [add]));
      $slot.append(entriesNote(repo.entries));
    });
    ui.icons();
  }

  function load() {
    $('.repo-url-slot').each(function () { ui.skeletonLines(this, 1); });
    IH.api.get('/repositories').then(fill, function (err) {
      $('.repo-url-slot').each(function () { ui.errorState(this, err, load); });
    });
  }

  $(load);
})(window, document, window.jQuery);
