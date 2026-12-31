/* Admin users, roles and API keys (owner only). Passwords are never shown; a new API key's secret is shown once. */
(function (IH, $) {
  'use strict';
  var h = IH.h;
  var C = IH.C;

  var roleOptions = C.roles.map(function (r) { return { value: r, label: r, help: C.roleHelp[r] }; });

  /** passwordFields(label, name): name is the user's name, or null when it is typed into the same form (field userName). */
  function passwordFields(label, name) {
    function userName(all) { return String(name || (all && all.userName) || '').trim(); }
    return [
      { name: 'password', label: label, type: 'password', required: true, autocomplete: 'new-password', trim: false, maxLength: C.passwordMaxLength,
        help: 'At least ' + C.passwordMinLength + ' characters and not the user name; a long passphrase is best.',
        validate: function (v, all) {
          if (v.length < C.passwordMinLength) return 'Use at least ' + C.passwordMinLength + ' characters.';
          if (!v.trim()) return 'The password must not be only spaces.';
          if (userName(all) && v.trim().toLowerCase() === userName(all).toLowerCase()) return 'The password must not be the user name.';
          return null;
        } },
      { name: 'confirm', label: 'Repeat the password', type: 'password', required: true, autocomplete: 'new-password', trim: false,
        validate: function (v, all) { return v !== all.password ? 'The passwords do not match.' : null; } }
    ];
  }

  IH.page({
    id: 'users',
    policy: 'owner',
    init: function () {
      var me = IH.me();

      // ------------------------------------------------ users
      var users = IH.listView({
        container: IH.byId('user-list'),
        emptyText: 'No users.',
        fetch: function () { return IH.api('GET', '/admin/users'); },
        render: function (items) {
          return IH.dataTable({
            caption: 'Users',
            columns: [
              { header: 'User', rowHeader: true, render: function (u) { return h('div', null, h('span', { 'class': 'fw-semibold', text: u.userName }), u.id === me.id ? h('span', { 'class': 'small ih-muted', text: ' (you)' }) : null); } },
              { header: 'Roles', render: function (u) { return u.roles && u.roles.length ? u.roles.join(', ') : IH.none('No roles'); } },
              { header: 'Status', render: function (u) {
                return h('div', null, IH.badge(u.disabled ? 'Disabled' : 'Enabled'),
                  u.mustChangePassword ? [' ', h('span', { 'class': 'badge ih-badge ih-badge-warning', title: 'Has to choose a new password at the next sign-in', text: 'Must change password' })] : null);
              } },
              { header: 'Two-factor', render: function (u) { return u.mfaEnabled ? 'On' : 'Off'; } },
              { header: 'Last sign-in', render: function (u) { return IH.fmtDate(u.lastLoginAt); } },
              { header: 'Created', render: function (u) { return IH.fmtDate(u.createdAt); } },
              { header: 'Actions', className: 'ih-col-actions', render: function (u) {
                var self = u.id === me.id;
                return h('div', { 'class': 'ih-row-actions' },
                  IH.button('Roles…', { icon: 'Users', ariaLabel: 'Change roles of ' + u.userName, onClick: function () { editRoles(u); } }),
                  IH.button('Reset password…', { icon: 'KeyRound', ariaLabel: 'Reset the password of ' + u.userName, onClick: function () { resetPassword(u); } }),
                  u.mfaEnabled && !self
                    ? IH.button('Reset two-factor…', { icon: 'ShieldOff', variant: 'btn-outline-danger', ariaLabel: 'Reset two-factor sign-in of ' + u.userName, onClick: function () { resetMfa(u); } })
                    : null,
                  u.disabled
                    ? IH.button('Enable…', { icon: 'Power', ariaLabel: 'Enable ' + u.userName, onClick: function () { setDisabled(u, false); } })
                    : IH.button('Disable…', { icon: 'PowerOff', variant: 'btn-outline-danger', disabled: self, ariaLabel: self ? 'You cannot disable yourself' : 'Disable ' + u.userName, onClick: function () { setDisabled(u, true); } }));
              } }
            ],
            rows: items
          });
        }
      });

      function patchUser(u, body) {
        return IH.api('PATCH', '/admin/users/' + u.id, { body: body });
      }

      $('#btn-add-user').on('click', function () {
        IH.formDialog({
          title: 'Create a user',
          size: 'lg',
          intro: 'The new user must replace the initial password with their own at their first sign-in.',
          fields: [
            { name: 'userName', label: 'User name', required: true, maxLength: 100, autocomplete: 'off', spellcheck: false }
          ].concat(passwordFields('Initial password'), [
            { name: 'roles', label: 'Roles', type: 'checkboxes', required: true, options: roleOptions }
          ]),
          submitLabel: 'Create user',
          onSubmit: function (v) {
            return IH.api('POST', '/admin/users', { body: { userName: v.userName, password: v.password, roles: v.roles, reason: v.reason } });
          }
        }).then(function (u) { if (u) { IH.flash(u.userName ? 'User ' + u.userName + ' created.' : 'User created.'); users.reload(); } });
      });

      function editRoles(u) {
        var self = u.id === me.id;
        IH.formDialog({
          title: 'Roles of ' + u.userName,
          intro: self ? 'You are editing your own roles. Removing Owner ends your access to this page.' : null,
          fields: [{ name: 'roles', label: 'Roles', type: 'checkboxes', required: true, options: roleOptions, value: u.roles || [] }],
          submitLabel: 'Save roles',
          onSubmit: function (v) { return patchUser(u, { roles: v.roles, disabled: null, newPassword: null, reason: v.reason }); }
        }).then(function (r) { if (r) { IH.flash('Roles of ' + u.userName + ' saved.'); users.reload(); } });
      }

      /**
       * PATCH /admin/users/{id} with newPassword: ends all of the user's sessions. For another user the server also sets
       * mustChangePassword, so they have to choose their own password at their next sign-in. Your own reset does not.
       */
      function resetPassword(u) {
        var self = u.id === me.id;
        IH.confirmAction({
          title: 'Reset the password of ' + u.userName,
          what: u.userName + '\'s password is replaced with the one you enter, and all of their sessions are signed out.',
          consequence: self
            ? 'You are resetting your own password: you will need to sign in again with it. To change it without a reason or reset, use Your account.'
            : u.userName + ' must choose a new password at their next sign-in, before they can do anything else. Give them this temporary password through a private channel, never in a ticket or chat log.',
          fields: passwordFields('New password', u.userName),
          confirmLabel: 'Reset password',
          onConfirm: function (v) { return patchUser(u, { roles: null, disabled: null, newPassword: v.password, reason: v.reason }); }
        }).then(function (r) {
          if (!r) return;
          IH.flash(self ? 'Your password was reset.' : 'Password of ' + u.userName + ' reset. They must choose a new one at their next sign-in.');
          users.reload();
        });
      }

      /**
       * POST /admin/users/{id}/mfa/reset with ReasonRequest { reason } (204): turns off another user's two-factor sign-in,
       * for example after they lost their authenticator. Your own is turned off on the two-factor page with a current code.
       */
      function resetMfa(u) {
        IH.confirmAction({
          title: 'Reset two-factor sign-in of ' + u.userName,
          what: u.userName + '\'s authenticator app is removed and their two-factor sign-in is turned off.',
          consequence: 'Until they set it up again, only their password protects the account. Confirm who is asking through a channel you trust before you do this.',
          confirmLabel: 'Reset two-factor',
          onConfirm: function (v) { return IH.api('POST', '/admin/users/' + u.id + '/mfa/reset', { body: { reason: v.reason } }); }
        }).then(function (r) {
          if (!r) return;
          IH.flash('Two-factor sign-in of ' + u.userName + ' was reset. Ask them to set it up again on the two-factor page.', 'warning');
          users.reload();
        });
      }

      function setDisabled(u, disabled) {
        IH.confirmAction({
          title: (disabled ? 'Disable ' : 'Enable ') + u.userName,
          what: disabled ? u.userName + ' can no longer sign in or use the admin API.' : u.userName + ' can sign in again with their existing password.',
          confirmLabel: disabled ? 'Disable user' : 'Enable user',
          danger: disabled,
          onConfirm: function (v) { return patchUser(u, { roles: null, disabled: disabled, newPassword: null, reason: v.reason }); }
        }).then(function (r) { if (r) { IH.flash(u.userName + (disabled ? ' disabled.' : ' enabled.')); users.reload(); } });
      }

      // ------------------------------------------------ API keys
      var keys = IH.listView({
        container: IH.byId('key-list'),
        emptyText: 'No API keys.',
        fetch: function () { return IH.api('GET', '/admin/apikeys'); },
        render: function (items) {
          return IH.dataTable({
            caption: 'API keys',
            columns: [
              { header: 'Key', rowHeader: true, render: function (k) { return h('div', null, h('span', { 'class': 'fw-semibold', text: k.name }), h('div', { 'class': 'small ih-muted' }, 'Prefix ', h('code', { text: k.prefix }))); } },
              { header: 'Scopes', render: function (k) { return k.scopes && k.scopes.length ? k.scopes.join(', ') : IH.none('No scopes'); } },
              { header: 'Status', render: function (k) { return IH.badge(k.revokedAt ? 'Revoked' : (k.expiresAt && new Date(k.expiresAt) < new Date() ? 'Expired' : 'Active')); } },
              { header: 'Expires', render: function (k) { return k.expiresAt ? IH.fmtDate(k.expiresAt) : 'Never'; } },
              { header: 'Last used', render: function (k) { return IH.fmtDate(k.lastUsedAt); } },
              { header: 'Created', render: function (k) { return IH.fmtDate(k.createdAt); } },
              { header: 'Actions', className: 'ih-col-actions', render: function (k) {
                if (k.revokedAt) return h('span', { 'class': 'small ih-muted' }, 'Revoked ', IH.fmtDate(k.revokedAt));
                return IH.button('Revoke…', { icon: 'Ban', variant: 'btn-outline-danger', ariaLabel: 'Revoke API key ' + k.name, onClick: function () { revoke(k); } });
              } }
            ],
            rows: items
          });
        }
      });

      $('#btn-add-key').on('click', function () {
        IH.formDialog({
          title: 'Create an API key',
          intro: 'The key is shown once, right after it is created. Only a hash is stored.',
          fields: [
            { name: 'name', label: 'Name', required: true, maxLength: 100, help: 'Who or what uses this key, e.g. "status dashboard".' },
            { name: 'scopes', label: 'Scopes', type: 'checkboxes', required: true, help: 'Grant the fewest scopes that work. Scopes do not include one another. A key has no roles and can never do Owner-only actions (users, API keys, notification channels, stored secrets, restarts).',
              options: C.apiKeyScopes.map(function (s) { return { value: s, label: s, help: C.apiKeyScopeHelp[s] }; }) },
            { name: 'expiresInDays', label: 'Expires after (days)', type: 'number', min: 1, max: 3650, inputMode: 'numeric', help: 'Leave empty for a key that does not expire.' }
          ],
          submitLabel: 'Create key',
          onSubmit: function (v) {
            return IH.api('POST', '/admin/apikeys', { body: { name: v.name, scopes: v.scopes, expiresInDays: v.expiresInDays, reason: v.reason } });
          }
        }).then(function (created) {
          if (!created) return;
          keys.reload();
          if (typeof created !== 'object' || !created.key) {
            IH.flash('The key was created, but the server did not return it. Revoke it and create a new one.', 'danger');
            return;
          }
          var secret = created.secret;
          created.secret = null;
          if (secret) {
            IH.showSecretOnce({ title: 'API key "' + created.key.name + '" created', description: 'Key prefix: ' + created.key.prefix + '. The prefix identifies the key in this list; it is not the key.', secret: secret })
              .then(function () { IH.byId('btn-add-key').focus(); });
            secret = null;
          }
        });
      });

      function revoke(k) {
        IH.confirmAction({
          title: 'Revoke API key ' + k.name,
          what: 'Requests using the key with prefix ' + k.prefix + ' are rejected from now on.',
          consequence: 'This cannot be undone; create a new key if access is needed again.',
          confirmLabel: 'Revoke key',
          onConfirm: function (v) { return IH.api('POST', '/admin/apikeys/' + k.id + '/revoke', { body: { reason: v.reason } }); }
        }).then(function (r) { if (r) { IH.flash('API key ' + k.name + ' revoked.'); keys.reload(); } });
      }

      users.reload();
      keys.reload();
    }
  });
})(window.IH, window.jQuery);
