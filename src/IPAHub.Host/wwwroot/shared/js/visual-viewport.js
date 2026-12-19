/*
 * Keeps open dialogs and side panels inside the visible part of the screen while an on-screen keyboard is open.
 * Chrome on Android resizes the page itself (interactive-widget=resizes-content in every page's viewport tag).
 * iOS Safari only shrinks the visual viewport and leaves fixed elements sized to the whole screen, so the footer of a
 * full-screen dialog (Save, Confirm) would sit behind the keyboard. While the visual viewport is smaller than the
 * layout viewport this sets --ih-vvh and --ih-vvt on <html> and the class ih-vv-shrunk, which shared/css/dialogs.css
 * uses to size .modal and side panels, and keeps the focused field of a dialog in view.
 * A separate file because the Content-Security-Policy allows no inline scripts.
 */
(function () {
  'use strict';
  var vv = window.visualViewport;
  if (!vv || !document.documentElement) return;
  var root = document.documentElement;
  var pending = false;

  function apply() {
    pending = false;
    var shrunk = vv.scale < 1.01 && (window.innerHeight - vv.height > 1 || vv.offsetTop > 0.5);
    if (shrunk) {
      root.style.setProperty('--ih-vvh', Math.round(vv.height) + 'px');
      root.style.setProperty('--ih-vvt', Math.round(vv.offsetTop) + 'px');
      root.classList.add('ih-vv-shrunk');
    } else if (root.classList.contains('ih-vv-shrunk')) {
      root.style.removeProperty('--ih-vvh');
      root.style.removeProperty('--ih-vvt');
      root.classList.remove('ih-vv-shrunk');
    }
    var f = document.activeElement;
    if (f && f.closest && /^(INPUT|TEXTAREA|SELECT)$/.test(f.tagName) && f.closest('.modal.show, .offcanvas.show')) {
      f.scrollIntoView({ block: 'nearest' });
    }
  }

  function schedule() {
    if (pending) return;
    pending = true;
    window.requestAnimationFrame(apply);
  }

  vv.addEventListener('resize', schedule);
  vv.addEventListener('scroll', schedule);
})();
