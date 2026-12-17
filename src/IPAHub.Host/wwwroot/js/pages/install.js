/* Install instructions (/install): fills each installer section with the matching published repository URL
   (from /api/v1/repositories) and a copy button. The steps themselves are static and generic. */
(function (window, document, $) {
  'use strict';
  var IH = window.IPAHub, ui = IH.ui, el = ui.el;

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
