/* Applies the saved theme before first paint (loaded synchronously in <head>; CSP forbids inline scripts).
   Preference: "light" | "dark" | "system" in localStorage "ih-theme". Sets data-theme (tokens.css) and data-bs-theme (Bootstrap). */
(function (window, document) {
  'use strict';
  var KEY = 'ih-theme';
  var mq = window.matchMedia ? window.matchMedia('(prefers-color-scheme: dark)') : null;

  function read() {
    try {
      var v = window.localStorage.getItem(KEY);
      return v === 'light' || v === 'dark' ? v : 'system';
    } catch (e) {
      return 'system';
    }
  }

  function save(pref) {
    try {
      window.localStorage.setItem(KEY, pref);
    } catch (e) {
      /* storage disabled: the choice lasts for this page only */
    }
  }

  function apply(pref) {
    var root = document.documentElement;
    var effective = pref === 'system' ? (mq && mq.matches ? 'dark' : 'light') : pref;
    if (pref === 'system') root.removeAttribute('data-theme');
    else root.setAttribute('data-theme', pref);
    root.setAttribute('data-bs-theme', effective);
    root.setAttribute('data-theme-pref', pref);
  }

  apply(read());
  if (mq && mq.addEventListener) {
    mq.addEventListener('change', function () {
      if (read() === 'system') apply('system');
    });
  }

  window.IPAHubTheme = { read: read, save: save, apply: apply };
})(window, document);
