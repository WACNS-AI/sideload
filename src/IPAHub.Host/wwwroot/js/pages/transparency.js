/* Transparency page: the contact form turns a pasted app or source page address into a report about that item
   (reports always name their target so moderators can act on them). */
(function (window, document, $) {
  'use strict';
  var IH = window.IPAHub, ui = IH.ui;

  /** { type: 'application' | 'source', id } from "/app/12", "https://host/source/3?x" etc.; null otherwise. */
  function parseTarget(text) {
    var raw = String(text || '').trim();
    if (!raw) return null;
    var path;
    try {
      path = new URL(raw, window.location.origin).pathname;
    } catch (e) {
      return null;
    }
    var m = /^\/(app|source)\/(\d{1,18})\/?$/.exec(path);
    if (!m) return null;
    return { type: m[1] === 'app' ? 'application' : 'source', id: m[2] };
  }

  $(function () {
    var form = document.getElementById('contact-form');
    var input = document.getElementById('contact-target');
    var dialogs = {};
    $(form).on('submit', function (e) {
      e.preventDefault();
      var target = parseTarget(input.value);
      input.classList.toggle('is-invalid', !target);
      input.setAttribute('aria-invalid', target ? 'false' : 'true');
      if (!target) { input.focus(); return; }
      var label = (target.type === 'application' ? 'App #' : 'Source #') + target.id;
      var key = target.type + ':' + target.id;
      dialogs[key] = dialogs[key] || ui.reportDialog(target.type, target.id, label);
      dialogs[key].show();
    });
  });
})(window, document, window.jQuery);
