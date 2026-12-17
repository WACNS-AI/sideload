/* Two-factor sign-in for the signed-in user: set up TOTP (otpauth URI and secret shown as text), enable, disable.
   The setup values belong to this user and are shown only on this page, only until it is left or reloaded.
   Shapes (AdminContracts.cs): setup -> MfaSetupDto { secret, otpAuthUri }; enable <- MfaEnableRequest { code } (204);
   disable <- MfaDisableRequest { password, code } (204). */
(function (IH, $) {
  'use strict';
  var h = IH.h;
  var C = IH.C;

  function copyRow(id, label, value) {
    var input = h('input', { 'class': 'form-control font-monospace', id: id, readonly: true, autocomplete: 'off', spellcheck: 'false' });
    input.value = value;
    var status = h('div', { 'class': 'form-text', role: 'status', 'aria-live': 'polite' });
    var copy = IH.button('Copy', { icon: 'Copy', variant: 'btn-outline-primary', ariaLabel: 'Copy ' + label.toLowerCase() });
    $(copy).on('click', function () {
      if (window.navigator.clipboard && window.navigator.clipboard.writeText) {
        window.navigator.clipboard.writeText(input.value).then(function () { status.textContent = 'Copied.'; }, function () { input.select(); status.textContent = 'Copy failed; the text is selected.'; });
      } else { input.select(); status.textContent = 'The text is selected; press Ctrl+C or Cmd+C.'; }
    });
    return h('div', { 'class': 'mb-3' }, h('label', { 'class': 'form-label', 'for': id, text: label }), h('div', { 'class': 'input-group' }, input, copy), status);
  }

  IH.page({
    id: 'mfa',
    policy: 'signedIn',
    init: function () {
      var view = IH.byId('mfa-view');

      function render() {
        var me = IH.me();
        if (me.mfaEnabled) {
          var off = IH.button('Turn off two-factor sign-in…', { icon: 'ShieldOff', variant: 'btn-outline-danger', onClick: disable });
          IH.replace(view, h('div', { 'class': 'ih-card' },
            h('p', null, IH.badge('Enabled', 'Two-factor sign-in'), ' '),
            h('p', { text: 'You are asked for a code from your authenticator app every time you sign in.' }),
            off));
        } else {
          var on = IH.button('Set up an authenticator app', { icon: 'ShieldCheck', variant: 'btn-primary', onClick: setup });
          IH.replace(view, h('div', { 'class': 'ih-card' },
            h('p', null, IH.badge('Off', 'Two-factor sign-in')),
            h('p', { text: 'Only your password protects this account. Admin accounts should use two-factor sign-in.' }),
            on));
        }
      }

      function setup() {
        IH.replace(view, IH.loadingNode('Creating a new authenticator secret…'));
        IH.api('POST', C.auth.mfaSetup, { body: {} }).then(function (r) {
          var uri = r && typeof r.otpAuthUri === 'string' ? r.otpAuthUri : null;
          var secret = r && typeof r.secret === 'string' ? r.secret : null;
          if (!uri || !secret) {
            IH.replace(view, IH.errorNode(new IH.ApiError(-1, { title: 'Unexpected response', detail: 'The server did not return an authenticator URI or secret.' }), render));
            return;
          }
          var code = h('input', { 'class': 'form-control', id: 'mfa-code', name: 'code', autocomplete: 'one-time-code', inputmode: 'numeric', maxlength: '10', required: true, 'aria-describedby': 'mfa-code-help' });
          var problem = h('div');
          var submit = h('button', { type: 'submit', 'class': 'btn btn-primary', text: 'Turn on two-factor sign-in' });
          var cancel = IH.button('Cancel', { onClick: function () { render(); } });
          var form = h('form', { novalidate: true, 'aria-labelledby': 'mfa-confirm-title' },
            h('h2', { 'class': 'h6', id: 'mfa-confirm-title', text: '2. Confirm with a code' }),
            problem,
            h('div', { 'class': 'mb-3' }, h('label', { 'class': 'form-label', 'for': 'mfa-code', text: 'Code from the app' }), code,
              h('div', { 'class': 'form-text', id: 'mfa-code-help', text: 'Enter the current 6-digit code to prove the app is set up.' })),
            h('div', { 'class': 'ih-actions' }, submit, cancel));
          IH.replace(view, h('div', { 'class': 'ih-card' },
            h('h2', { 'class': 'h6', text: '1. Add IPAHub to your authenticator app' }),
            h('p', { text: 'Open the otpauth link with your authenticator app, or type the secret into it manually. Keep these values private; anyone who has them can create your codes.' }),
            copyRow('mfa-uri', 'otpauth URI', uri),
            copyRow('mfa-secret', 'Secret', secret),
            form));
          code.focus();
          $(form).on('submit', function (ev) {
            ev.preventDefault();
            var v = String(code.value).replace(/\s+/g, '');
            if (!/^\d{6,8}$/.test(v)) {
              IH.replace(problem, h('div', { 'class': 'alert alert-danger', role: 'alert', text: 'Enter the 6-digit code shown in your app.' }));
              code.focus();
              return;
            }
            submit.disabled = true;
            IH.api('POST', C.auth.mfaEnable, { body: { code: v } }).then(function () {
              return IH.refreshMe();
            }).then(function () {
              IH.flash('Two-factor sign-in is on.');
              render();
            }, function (err) {
              submit.disabled = false;
              code.value = '';
              IH.replace(problem, IH.problemNode(err));
              code.focus();
            });
          });
        }, function (err) {
          IH.replace(view, IH.errorNode(err, render));
        });
      }

      function disable() {
        IH.formDialog({
          title: 'Turn off two-factor sign-in',
          intro: [h('p', { 'class': 'fw-semibold', text: 'After this, only your password protects this admin account.' }),
            h('p', { text: 'Enter your password and a current code from your authenticator app to confirm.' })],
          danger: true,
          requireReason: false,
          fields: [
            { name: 'password', label: 'Password', type: 'password', required: true, autocomplete: 'current-password', trim: false },
            { name: 'code', label: 'Code from the app', required: true, autocomplete: 'one-time-code', inputMode: 'numeric', maxLength: 10,
              validate: function (v) { return /^\d{6,8}$/.test(v.replace(/\s+/g, '')) ? null : 'Enter the 6-digit code shown in your app.'; } }
          ],
          submitLabel: 'Turn off',
          onSubmit: function (v) {
            return IH.api('POST', C.auth.mfaDisable, { body: { password: v.password, code: v.code.replace(/\s+/g, '') } }).then(function () { return IH.refreshMe(); });
          }
        }).then(function (r) { if (r) { IH.flash('Two-factor sign-in is off.', 'warning'); render(); } });
      }

      render();
    }
  });
})(window.IH, window.jQuery);
