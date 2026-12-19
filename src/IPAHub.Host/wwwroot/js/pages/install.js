/* Install instructions (/install): fills each installer section with Sideload's full catalog feed for that installer
   (from /api/v1/repositories): the feed URL in a copy field, the "Add to {Installer}" link where the installer has
   one, and how many apps the feed lists. A feed that lists no apps (a fresh install publishes an empty one) says so,
   so nobody adds it expecting apps. The steps are static text in the page.
   The section of the installer named by ?installer=, else of the installer remembered on this device
   (ui.installers), is shown first. Only the remembered one is marked "Your installer"; a URL parameter never changes
   what is remembered. Using Copy or the Add link in a section remembers that installer, and from then on that choice
   decides the order instead of the URL parameter. The section then moves to the top while the control that was used
   stays where it is on screen. */
(function (window, document, $) {
  'use strict';
  var IH = window.IPAHub, ui = IH.ui, fmt = IH.fmt, el = ui.el;

  var list = null;       // the element that holds the installer sections and nothing else
  var sections = [];     // the sections in the order the page was served in
  var urlKey = null;     // a valid ?installer= value, until an installer is chosen or forgotten on this page
  var marker = null;     // span.ins-yours, placed in the heading of the remembered installer
  var markerGap = null;  // the space before it, so the heading reads "SideStore Your installer"
  var changeButton = null;
  var pressed = null;    // the link or button in the list that the reader's last click on this page was on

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
      var label = this.getAttribute('data-label') || key;
      var $slot = $(this).find('.repo-url-slot').empty();
      ui.busy($slot, false);
      var repo = pick(repos, key);
      var url = repo ? ui.safeUrl(repo.url) : null;
      if (!url) {
        $slot.append(el('p', { cls: 'text-body-secondary small mb-0', text: 'No repository has been published yet. Check the Status page.' }));
        return;
      }
      var field = ui.copyField('repo-' + key, label + ' feed URL', url);
      // Copying a feed URL is how an installer without an add link gets chosen (the Add link remembers by itself).
      $(field).find('button').on('click', function () { ui.installers.remember(key); });
      $slot.append(field);
      var add = ui.feeds.addLink(key, url, { scope: "Sideload's full catalog feed" });
      if (add) {
        $slot.append(el('div', { cls: 'ins-add' }, [add]));
      } else if ((ui.installers.get(key) || {}).scheme) {
        // The steps name the button, so say when this URL cannot have one (Feather and KSign need an HTTPS URL).
        $slot.append(el('p', { cls: 'text-body-secondary small mt-2 mb-0', text: 'The Add to ' + label + ' button is not available for this URL. Copy the URL and add it in ' + label + '.' }));
      }
      $slot.append(entriesNote(repo.entries));
    });
    ui.icons();
  }

  /** onRetry of a slot's error state passes its click event: focus returns to that slot when the answer arrives. */
  function load(retry) {
    var from = retry && retry.currentTarget ? $(retry.currentTarget).closest('.repo-url-slot')[0] : null;
    $('.repo-url-slot').each(function () { ui.skeletonLines(this, 1); });
    IH.api.get('/repositories').then(fill, function (err) {
      $('.repo-url-slot').each(function () { ui.errorState(this, err, load); });
    }).then(function () {
      // "Try again" was replaced by the skeleton, which dropped focus to <body>; leave focus alone if it has moved on.
      if (from && (!document.activeElement || document.activeElement === document.body)) ui.focusInto(from);
    });
  }

  /* ---------- the reader's installer first ---------- */

  function sectionFor(key) {
    if (!key) return null;
    return sections.filter(function (s) { return s.getAttribute('data-installer') === key; })[0] || null;
  }

  function labelOf(section) {
    return ui.installers.label(section.getAttribute('data-installer')) || section.getAttribute('data-label') || '';
  }

  /** ?installer= without regard to case; anything that is not one of the sections is ignored. */
  function keyFromUrl() {
    var raw = ui.params().get('installer');
    var key = typeof raw === 'string' ? raw.trim().toLowerCase() : '';
    return sectionFor(key) ? key : null;
  }

  /**
   * Records the link or button a click is on, or nothing for a click outside the list. Capture phase on the document:
   * it runs before the Copy and Add handlers, which remember the installer and so move the section.
   */
  function notePressed(e) {
    var target = e.target;
    var control = target && target.closest ? target.closest('a, button') : null;
    pressed = control && list.contains(control) ? control : null;
  }

  /** Scrolls at once. Bootstrap sets scroll-behavior: smooth on the page, and a scroll without options follows it. */
  function scrollNow(top) {
    try {
      window.scrollBy({ top: top, left: 0, behavior: 'instant' });
    } catch (e) {
      window.scrollBy(0, top); // an older engine that does not take 'instant'
    }
  }

  /**
   * Runs change() without losing the reader's place: the control that was just used inside a section that moves (the
   * Copy button or Add link) stays where it is on screen. That control is the one the last click was on, not the
   * focused one: Safari does not focus a button or link that is tapped or clicked, so on an iPhone nothing has focus.
   * Without a click (a page restored from the back-forward cache) the focused control is held instead. Moving a
   * section drops keyboard focus inside it; a control that had focus gets it back, one that did not is left alone.
   */
  function keepPlace(change) {
    var active = document.activeElement;
    var focused = active && active !== list && list.contains(active) ? active : null;
    var held = pressed && list.contains(pressed) ? pressed : focused;
    var before = held ? held.getBoundingClientRect().top : 0;
    change();
    if (focused && document.activeElement !== focused) focused.focus({ preventScroll: true });
    if (!held) return;
    var shift = held.getBoundingClientRect().top - before;
    if (shift) scrollNow(shift);
  }

  function placeMarker(section) {
    var heading = section ? section.querySelector('h2') : null;
    if (marker.parentNode === heading) return;
    if (marker.parentNode) {
      marker.parentNode.removeChild(markerGap);
      marker.parentNode.removeChild(marker);
    }
    if (heading) {
      heading.appendChild(markerGap);
      heading.appendChild(marker);
    }
  }

  /** The status line above the list and its "Change" button, or nothing when no remembered installer is shown first. */
  function renderNote(section) {
    var note = document.getElementById('your-installer-note');
    if (!note) return;
    var text = section ? 'Showing ' + labelOf(section) + ' first because you chose it on this device.' : '';
    if (note.textContent !== text) note.textContent = text;
    var box = note.parentNode;
    box.classList.toggle('ins-note-on', !!section);
    if (section && changeButton.parentNode !== box) box.appendChild(changeButton);
    if (!section && changeButton.parentNode) changeButton.parentNode.removeChild(changeButton);
  }

  /**
   * Puts the section of ?installer=, else of the remembered installer, first; every other section keeps the served
   * order. Safe to call any number of times: it only touches what differs. Returns whether a section is shown first.
   */
  function applyOrder() {
    if (!list) return false;
    var stored = ui.installers.preferred();
    var first = sectionFor(urlKey) || sectionFor(stored);
    var yours = !!first && first.getAttribute('data-installer') === stored;
    var order = first ? [first].concat(sections.filter(function (s) { return s !== first; })) : sections;
    keepPlace(function () {
      order.forEach(function (s, i) {
        if (list.children[i] !== s) list.insertBefore(s, list.children[i] || null);
      });
      sections.forEach(function (s) {
        s.classList.toggle('is-preferred', s === first);
        s.classList.toggle('ins-preferred', s === first);
      });
      placeMarker(yours ? first : null);
      renderNote(yours ? first : null);
    });
    return !!first;
  }

  /** "Change": forgets the installer, puts the sections back in the served order and says so. */
  function forgetInstaller() {
    urlKey = null; // a ?installer= naming the same installer must not keep it first
    ui.installers.forget(); // dispatches ih:installer, which re-applies the order
    applyOrder();
    if (changeButton.parentNode) {
      ui.toast('Your installer choice could not be removed in this browser.', 'error');
      return;
    }
    ui.announce('Installer choice removed. The installers are in their usual order. Use Add or Copy in a section to choose one.');
    ui.focusInto(document.getElementById('installer-toc')) || ui.focusInto(list);
  }

  /** A section that moved after the browser scrolled to #install-{key} is brought back into view. */
  function scrollToHashTarget() {
    var id = (window.location.hash || '').slice(1);
    var target = id ? sections.filter(function (s) { return s.id === id; })[0] : null;
    if (!target) return;
    try {
      target.scrollIntoView({ behavior: 'instant', block: 'start' }); // not animated, for the same reason as scrollNow
    } catch (e) {
      target.scrollIntoView();
    }
  }

  function initOrder() {
    list = document.getElementById('installer-list');
    if (!list) return;
    sections = Array.prototype.slice.call(list.children).filter(function (s) { return s.hasAttribute('data-installer'); });
    urlKey = keyFromUrl();
    marker = el('span', { cls: 'ins-yours', text: 'Your installer' });
    markerGap = document.createTextNode(' ');
    changeButton = el('button', { cls: 'btn btn-outline-primary btn-sm ins-change', attrs: { type: 'button', id: 'forget-installer' } }, ['Change', ui.srOnly(' installer')]);
    changeButton.addEventListener('click', forgetInstaller);
    if (applyOrder()) scrollToHashTarget();
    document.addEventListener('click', notePressed, true);
    document.addEventListener('ih:installer', function (e) {
      // An installer chosen on this page (Copy or Add) takes over from ?installer=, which only sets the first view.
      if (e && e.detail && e.detail.key) urlKey = null;
      applyOrder();
    });
    // A page restored from the back-forward cache may be showing a choice that was changed on another page. A click
    // from before the reader left says nothing about where they are now.
    window.addEventListener('pageshow', function (e) {
      if (!e.persisted) return;
      pressed = null;
      applyOrder();
    });
  }

  $(function () {
    initOrder(); // before the request, so the order does not depend on /repositories answering
    load();
  });
})(window, document, window.jQuery);
