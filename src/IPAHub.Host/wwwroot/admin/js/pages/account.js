/* Your account, for every signed-in user: change your own password and reach two-factor sign-in.
   Shape (AdminContracts.cs): POST C.auth.password <- ChangePasswordRequest { currentPassword, newPassword, totpCode } -> MeDto
   (with a fresh csrfToken). Errors are problem details whose "code" is one of C.authErrors. The checks below mirror the
   server's password policy (C.passwordMinLength..C.passwordMaxLength, not blank, not your user name, not your current
   password) so mistakes show before sending; the server decides. Passwords stay in the form fields only and are cleared
   after every attempt; nothing is stored or logged.
   When MeDto.mustChangePassword is true (an owner created the account or reset its password), every other admin page
   sends you here, the navigation is hidden and the server refuses everything else until the password is changed. */
(function (IH, $) {
  'use strict';
  var h = IH.h;
  var C = IH.C;

  /** Client-side mirror of PasswordService.Validate: a message for the first rule broken, or null. */
  function passwordProblem(password, userName, current) {
    if (!password || password.length < C.passwordMinLength) return 'Use at least ' + C.passwordMinLength + ' characters.';
    if (password.length > C.passwordMaxLength) return 'Use at most ' + C.passwordMaxLength + ' characters.';
    if (!password.trim()) return 'The password must not be only spaces.';
    if (userName && password.trim().toLowerCase() === String(userName).trim().toLowerCase()) return 'The password must not be your user name.';
    if (current && password === current) return 'The new password must be different from your current password.';
    return null;
  }

  /** A labelled input with help text and an inline error (aria-describedby, aria-invalid). */
  function field(id, label, attrs, help) {
    var helpId = help ? id + '-help' : null;
    var errId = id + '-err';
    var props = { 'class': 'form-control', id: id, name: id, 'aria-describedby': [helpId, errId].filter(Boolean).join(' ') };
    Object.keys(attrs).forEach(function (k) { props[k] = attrs[k]; });
    var input = h('input', props);
    var err = h('div', { 'class': 'invalid-feedback', id: errId });
    var wrap = h('div', { 'class': 'mb-3' }, h('label', { 'class': 'form-label', 'for': id, text: label }), input,
      help ? h('div', { 'class': 'form-text', id: helpId, text: help }) : null, err);
    function setError(msg) {
      err.textContent = msg || '';
      if (msg) { input.classList.add('is-invalid'); input.setAttribute('aria-invalid', 'true'); } else { input.classList.remove('is-invalid'); input.removeAttribute('aria-invalid'); }
    }
    return { input: input, wrap: wrap, setError: setError };
  }

  IH.page({
    id: 'account',
    policy: 'signedIn',
    init: function () {
      var banner = IH.byId('account-banner');
      var view = IH.byId('account-view');

      function renderBanner() {
        if (!IH.mustChangePassword()) { IH.clear(banner); return; }
        IH.replace(banner, h('div', { 'class': 'alert alert-warning', role: 'alert' },
          h('p', { 'class': 'fw-semibold mb-1', text: 'Choose a new password to continue' }),
          h('p', { 'class': 'mb-0', text: 'An owner set your current password. Replace it with one only you know; until then the rest of the admin area is unavailable.' })));
      }

      function summaryCard() {
        var me = IH.me();
        var mfa = IH.mustChangePassword()
          ? h('p', { 'class': 'mb-0 ih-muted', text: 'Two-factor sign-in can be set up after you change your password.' })
          : h('p', { 'class': 'mb-0' }, h('a', { href: '/admin/mfa.html' }, IH.icon('ShieldCheck'), ' ', me.mfaEnabled ? 'Manage two-factor sign-in' : 'Set up two-factor sign-in'));
        return h('section', { 'class': 'ih-card mb-3', 'aria-labelledby': 'account-summary-title' },
          h('h2', { 'class': 'h6', id: 'account-summary-title', text: 'Sign-in details' }),
          IH.definitionList([
            ['User name', me.userName],
            ['Roles', (me.roles || []).join(', ') || 'none'],
            ['Two-factor sign-in', me.mfaEnabled ? 'On' : 'Off']
          ]),
          mfa);
      }

      function passwordCard() {
        var me = IH.me();
        var status = h('div', { role: 'status', 'aria-live': 'polite' });
        var problem = h('div');
        var current = field('account-current', 'Current password', { type: 'password', autocomplete: 'current-password', required: true });
        var next = field('account-new', 'New password', { type: 'password', autocomplete: 'new-password', required: true, maxlength: String(C.passwordMaxLength) },
          'At least ' + C.passwordMinLength + ' characters, not your user name and not your current password. A long passphrase is best.');
        var confirm = field('account-confirm', 'Repeat the new password', { type: 'password', autocomplete: 'new-password', required: true, maxlength: String(C.passwordMaxLength) });
        var totp = me.mfaEnabled
          ? field('account-totp', 'Code from your authenticator app', { autocomplete: 'one-time-code', inputmode: 'numeric', maxlength: '10', required: true },
            'Two-factor sign-in is on, so a current 6-digit code is needed too.')
          : null;
        var fields = [current, next, confirm].concat(totp ? [totp] : []);
        var submit = h('button', { type: 'submit', 'class': 'btn btn-primary', text: 'Change password' });
        var form = h('form', { novalidate: true, 'aria-labelledby': 'account-password-title' },
          problem,
          fields.map(function (f) { return f.wrap; }),
          h('div', { 'class': 'ih-actions' }, submit));

        function clearPasswords() {
          current.input.value = '';
          next.input.value = '';
          confirm.input.value = '';
          if (totp) totp.input.value = '';
        }

        /** Client-side checks; returns the first field with a problem, or null. */
        function check() {
          fields.forEach(function (f) { f.setError(null); });
          var cur = String(current.input.value);
          var pw = String(next.input.value);
          var bad = null;
          function fail(f, msg) { f.setError(msg); if (!bad) bad = f; }
          if (!cur) fail(current, 'Enter your current password.');
          var weak = passwordProblem(pw, me.userName, cur);
          if (weak) fail(next, weak);
          if (String(confirm.input.value) !== pw) fail(confirm, 'The passwords do not match.');
          if (totp && !/^\d{6,8}$/.test(String(totp.input.value).replace(/\s+/g, ''))) fail(totp, 'Enter the 6-digit code shown in your app.');
          return bad;
        }

        $(form).on('submit', function (ev) {
          ev.preventDefault();
          IH.clear(status);
          IH.clear(problem);
          var bad = check();
          if (bad) { bad.input.focus(); return; }
          var body = {
            currentPassword: String(current.input.value),
            newPassword: String(next.input.value),
            totpCode: totp ? String(totp.input.value).replace(/\s+/g, '') : null
          };
          submit.disabled = true;
          // No allow401: a session that ended meanwhile (revoked, expired, disabled) goes to the sign-in form like on
          // every other page.
          IH.api('POST', C.auth.password, { body: body }).then(function (updated) {
            body = null;
            clearPasswords();
            if (updated && typeof updated === 'object' && updated.csrfToken !== undefined) IH.setMe(updated);
            render();
            IH.flash('Password changed. Other sessions are signed out.');
            // The form (and the focused button) was rebuilt: keep keyboard and screen-reader users in the page.
            focusMain();
          }, function (err) {
            body = null;
            submit.disabled = false;
            var code = err && err.body && typeof err.body === 'object' ? err.body.code : null;
            if (code === 'invalid_current_password') {
              current.input.value = '';
              current.setError(C.authErrorMessages.invalid_current_password);
              current.input.focus();
            } else if (code === 'invalid_code' && totp) {
              totp.input.value = '';
              totp.setError(C.authErrorMessages.invalid_code);
              totp.input.focus();
            } else if (code === 'weak_password') {
              // The server checks the policy before the code, so the code in the form was not used up and can be resent.
              next.setError(err.detail || C.authErrorMessages.weak_password);
              next.input.focus();
            } else {
              IH.replace(problem, IH.problemNode(err));
            }
          });
        });

        return { node: h('section', { 'class': 'ih-card', 'aria-labelledby': 'account-password-title' },
          h('h2', { 'class': 'h6', id: 'account-password-title', text: 'Change password' }),
          h('p', { text: 'Changing your password signs you out everywhere else; this session stays signed in.' }),
          status, form), focus: function () { current.input.focus(); } };
      }

      function focusMain() {
        var main = IH.byId('main');
        if (main) main.focus();
      }

      function render() {
        renderBanner();
        var pw = passwordCard();
        IH.replace(view, summaryCard(), pw.node);
        if (IH.mustChangePassword()) pw.focus();
      }

      render();
    }
  });
})(window.IH, window.jQuery);
