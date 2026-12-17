/* IPAHub admin: theme preference (system | light | dark). Loaded in <head> so the page never flashes the wrong theme.
   tokens.css reads data-theme on <html>; Bootstrap reads data-bs-theme. "system" follows prefers-color-scheme. */
(function () {
  'use strict';
  var KEY = 'ih-theme';
  var root = document.documentElement;
  var media = window.matchMedia ? window.matchMedia('(prefers-color-scheme: dark)') : null;

  function read() {
    var v = null;
    try { v = window.localStorage.getItem(KEY); } catch (e) { v = null; }
    return v === 'light' || v === 'dark' ? v : 'system';
  }

  function apply(pref) {
    root.setAttribute('data-theme', pref);
    var dark = pref === 'dark' || (pref === 'system' && media !== null && media.matches);
    root.setAttribute('data-bs-theme', dark ? 'dark' : 'light');
  }

  function set(pref) {
    var value = pref === 'light' || pref === 'dark' ? pref : 'system';
    try { window.localStorage.setItem(KEY, value); } catch (e) { /* storage unavailable: still apply for this page */ }
    apply(value);
  }

  apply(read());
  if (media !== null && typeof media.addEventListener === 'function') {
    media.addEventListener('change', function () { if (read() === 'system') apply('system'); });
  }

  window.IHTheme = Object.freeze({ get: read, set: set });
})();
