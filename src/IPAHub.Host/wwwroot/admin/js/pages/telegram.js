/* Admin Telegram page (C.telegramRoutes.telegram): the account Sideload reads channels with, where files are kept
   (for all channels, and per channel) and the channels. The sign-in values and the Cloudflare keys are write-only: their
   fields are emptied when a dialog closes. Every admin role sees the page; the account and the storage are Owner only (the server enforces it regardless). */
(function (IH, $) {
  'use strict';
  var h = IH.h;
  var C = IH.C;
  var path = C.telegramRoutes.telegram;

  var states = {
    waiting: ['secondary', 'Waiting to be read'], unreadable: ['danger', 'Not readable'], linked: ['success', 'Linked'], stored: ['success', 'Stored'],
    'to-copy': ['info', 'To be copied'], 'not-copied': ['secondary', 'Not copied'], 'too-large': ['warning', 'Too large'],
    'storage-full': ['warning', 'Cloudflare limit reached']
  };
  var places = {
    Telegram: ['Telegram', 'Sideload streams the files from your private Telegram channel. Needs nothing else, and uses this server\u2019s traffic.', 'streamed by Sideload'],
    Cloudflare: ['Cloudflare', 'Downloads come straight from your Cloudflare bucket.', 'straight from your bucket'],
    Both: ['Both', 'Downloads come from Cloudflare. If a copy there cannot be reached, Sideload streams the one in Telegram.', 'Cloudflare first, Telegram as the reserve']
  };

  function statusBadge(kind, text) { return h('span', { 'class': 'badge ih-badge ih-badge-' + kind, text: text }); }

  function matches(pattern, message) {
    var re = new RegExp(pattern);
    return function (v) { return re.test(v) ? null : message; };
  }

  function secretField(name, label, more) {
    var f = { name: name, label: label, type: 'password', required: true, autocomplete: 'new-password', spellcheck: false, mono: true, maxLength: C.telegramSecretMaxLength };
    Object.keys(more || {}).forEach(function (k) { f[k] = more[k]; });
    return f;
  }

  function wipe(names) {
    return function (ctx) { names.forEach(function (n) { ctx.field(n).control.value = ''; }); };
  }

  IH.page({
    id: 'telegram',
    policy: 'read',
    init: function () {
      var isOwner = IH.can('owner');
      var canOperate = IH.can('operate');
      var shownFiles = null;
      var page = null;
      IH.byId('btn-add').hidden = !canOperate;
      IH.byId('btn-private').hidden = !isOwner;
      IH.byId('btn-join').hidden = !isOwner;
      IH.byId('btn-sync').hidden = !canOperate;
      if (!isOwner) {
        IH.replace(IH.byId('telegram-note'), h('p', { 'class': 'alert alert-info', role: 'note', text: 'Only owners can change the Telegram account and where files are kept. You can view them.' }));
      }

      var channels = IH.listView({
        container: IH.byId('telegram-channels'),
        emptyText: 'No Telegram channels yet.',
        fetch: function () { return IH.api('GET', path).then(function (r) { page = r; show(r); return r.channels; }); },
        render: function (items) {
          return IH.dataTable({
            caption: 'Telegram channels',
            columns: [
              { header: 'Channel', rowHeader: true, className: 'ih-cell-wrap', render: function (c) {
                return h('div', null, c.title || c.url, h('div', { 'class': 'small ih-muted', text: c.url }));
              } },
              { header: 'Status', render: function (c) {
                return h('div', null, IH.badge(c.status), c.mayCopy ? null : h('div', { 'class': 'small ih-muted', text: 'Files are not copied' }));
              } },
              { header: 'Files', render: function (c) { return h('div', null, c.files + ' found', h('div', { 'class': 'small ih-muted', text: c.stored + ' stored' })); } },
              { header: 'Kept in', render: function (c) {
                return h('div', null, places[c.storage || page.storage][0], h('div', { 'class': 'small ih-muted', text: c.storage ? 'Only this channel' : 'As all channels' }));
              } },
              { header: 'Last read', className: 'ih-cell-wrap', render: function (c) {
                return h('div', null, c.scannedAt ? IH.fmtDate(c.scannedAt) : 'Not yet',
                  c.scannedAt && !c.complete ? h('div', { 'class': 'small ih-muted', text: 'Older posts are still being read' }) : null,
                  !c.scannedAt && !c.errorMessage ? h('div', { 'class': 'small ih-muted', text: 'Its turn comes by itself' }) : null,
                  c.errorMessage ? h('div', { 'class': 'small text-danger', text: c.errorMessage }) : null);
              } },
              { header: 'Actions', className: 'ih-col-actions', render: function (c) {
                var name = c.title || c.url;
                return h('div', { 'class': 'ih-row-actions' },
                  IH.button('Files', { icon: 'List', ariaLabel: 'Files of ' + name, onClick: function () { showFiles(c); } }),
                  isOwner ? IH.button('Storage\u2026', { icon: 'HardDrive', ariaLabel: 'Choose where the files of ' + name + ' are kept', onClick: function () { choosePlace(c); } }) : null,
                  h('a', { 'class': 'btn btn-outline-secondary btn-sm', href: '/admin/sources.html?q=' + encodeURIComponent(c.url), 'aria-label': 'Open the source ' + name, text: 'Source' }));
              } }
            ],
            rows: items
          });
        }
      });

      var files = IH.listView({
        container: IH.byId('telegram-files'),
        emptyText: 'No app files found in this channel.',
        fetch: function () { return IH.api('GET', path + '/channels/' + encodeURIComponent(String(shownFiles.sourceId)) + '/files'); },
        render: function (items) {
          return IH.dataTable({
            caption: 'App files in the channel, newest first',
            columns: [
              { header: 'File', rowHeader: true, className: 'ih-cell-wrap', render: function (f) {
                return h('div', null, f.fileName, h('div', { 'class': 'small ih-muted' }, 'Post ' + f.messageId + ', ', IH.fmtDate(f.postedAt)));
              } },
              { header: 'App', className: 'ih-cell-wrap', render: function (f) {
                return f.appName ? h('div', null, f.appName + ' ' + (f.version || ''), h('div', { 'class': 'small ih-muted' }, h('code', { text: f.bundleId }))) : IH.none();
              } },
              { header: 'Size', render: function (f) { return f.sizeBytes === null ? IH.none() : IH.fmtBytes(f.sizeBytes); } },
              { header: 'State', className: 'ih-cell-wrap', render: function (f) {
                var s = states[f.state] || ['secondary', f.state];
                return h('div', null, statusBadge(s[0], s[1]),
                  f.state === 'stored' ? h('div', { 'class': 'small ih-muted', text: f.inTelegram && f.inCloudflare ? 'Telegram and Cloudflare' : f.inTelegram ? 'Telegram' : 'Cloudflare' }) : null,
                  f.error ? h('div', { 'class': 'small ih-muted', text: f.error }) : null);
              } }
            ],
            rows: items
          });
        }
      });

      function showFiles(c) {
        shownFiles = c;
        IH.byId('files-section').hidden = false;
        IH.byId('h-files').textContent = 'Files in ' + (c.title || c.url);
        files.reload();
        IH.byId('files-section').focus();
      }

      function show(r) {
        var a = r.account;
        IH.replace(IH.byId('telegram-account'),
          a ? h('div', null,
            h('p', { 'class': 'mb-1' }, statusBadge(!a.readable || (a.problem && !a.waiting) ? 'danger' : a.waiting ? 'info' : 'success', a.readable ? (a.waiting ? 'Waiting' : a.problem ? 'Problem' : 'Signed in') : 'Not readable'),
              a.readable ? ' ' + a.displayName + ', since ' : ' Sign in again. Stored ', IH.fmtDate(a.signedInAt)),
            a.phoneHint ? phoneLine(a.phoneHint) : null,
            a.waiting ? h('p', { 'class': 'mb-1' }, 'Telegram asked for a break, which is normal with many files. Sideload continues by itself at ', IH.fmtDate(a.pausedUntil), '.')
              : a.problem ? h('p', { 'class': 'mb-1 text-danger' }, a.problem + ' Next try: ', IH.fmtDate(a.pausedUntil)) : null)
            : h('p', { 'class': 'mb-1', text: 'No account. Channels are not read until one is signed in.' }),
          isOwner ? h('div', { 'class': 'ih-row-actions' },
            IH.button(a ? 'Sign in again…' : 'Sign in…', { icon: 'LogIn', onClick: signIn }),
            a ? IH.button('Sign out…', { icon: 'LogOut', variant: 'btn-outline-danger', onClick: signOut }) : null) : null);

        IH.replace(IH.byId('telegram-rest'), r.restUntil ? h('div', { 'class': 'alert alert-warning', role: 'status' },
          h('p', { 'class': 'mb-2' }, h('strong', { text: 'Resting to protect the account. ' }), 'Telegram asked for several waits in a short time. Reading and copying go on by themselves at ',
            IH.fmtDate(r.restUntil), '. Downloads work as usual.'),
          isOwner ? IH.button('Continue now\u2026', { icon: 'Play', onClick: resume }) : null) : null);

        var cloud = r.cloud;
        function ofMost(n, most) { return n.toLocaleString('en-US') + (most > 0 ? ' of at most ' + most.toLocaleString('en-US') : ''); }
        function amount(n, bytes) { return [n + (n === 1 ? ' file, ' : ' files, '), IH.fmtBytes(bytes)]; }
        IH.replace(IH.byId('telegram-storage'),
          h('p', { 'class': 'mb-1' }, h('strong', { text: 'All channels: ' + places[r.storage][0] + '. ' }), places[r.storage][1]),
          r.storage !== 'Telegram' && !(cloud && cloud.readable) ? h('p', { 'class': 'mb-1 text-danger', text: 'Cloudflare is not set up, so files are kept in Telegram.' }) : null,
          h('p', { 'class': 'mb-1' }, 'In Telegram: ', amount(r.telegramFiles, r.telegramBytes), '. Downloads now: ' + r.activeDownloads + ' of at most ' + r.maxDownloads + '.'),
          h('p', { 'class': 'mb-1' }, 'Speed: ' + r.pace + ', ' + (r.pauseSeconds > 0 ? 'now ' + Math.round(r.pauseSeconds * 10) / 10 + ' s between two steps' : 'no pause') + '. Waits Telegram asked for in the last 24 hours: ' + r.waits + '. '
            + (r.safePauseSeconds ? 'Smart stays at ' + Math.round(r.safePauseSeconds * 10) / 10 + ' s or more, because Telegram asked to wait at a shorter pause. ' : ''),
            h('a', { href: '/admin/settings.html', text: 'Change in Settings' })),
          h('p', { 'class': 'mb-1', text: 'Today: ' + ofMost(r.readsToday, r.maxReadsPerDay) + ' reading steps, ' + ofMost(r.copiesToday, r.maxCopiesPerDay) + ' files copied. A new day starts at midnight UTC.' }),
          h('p', { 'class': 'mb-1' }, 'In Cloudflare: ',
            !cloud ? 'not set up.' : !cloud.readable ? [statusBadge('danger', 'Not readable'), ' Enter the keys again.']
              : [amount(r.cloudFiles, r.cloudBytes), ' of at most ', IH.fmtBytes(r.maxCloudBytes), '. Bucket ', h('code', { text: cloud.bucket }), ' at ', h('code', { text: cloud.publicBaseUrl }), '.']),
          isOwner ? h('div', { 'class': 'ih-row-actions' },
            IH.button('Choose for all channels\u2026', { icon: 'HardDrive', onClick: function () { choosePlace(null); } }),
            IH.button(cloud ? 'Change Cloudflare\u2026' : 'Set up Cloudflare\u2026', { icon: 'Cloud', onClick: function () { setUp(cloud); } }),
            cloud ? IH.button('Remove Cloudflare\u2026', { icon: 'Trash2', variant: 'btn-outline-danger', onClick: removeCloud }) : null) : null);
      }

      // ------------------------------------------------ account

      /** The number stays partly hidden, also in screenshots, until an owner asks for it; a reload hides it again. */
      function phoneLine(hint) {
        var number = h('span', { 'class': 'ih-num', text: hint });
        var shown = false;
        var toggle = isOwner ? IH.button('Show', { ariaLabel: 'Show the full phone number', onClick: function () {
          if (shown) { set(hint, false); return; }
          IH.api('GET', path + '/account/phone').then(function (r) { set(r.phone, true); },
            function (err) { IH.flash(err.message || 'The number could not be read.', 'danger'); });
        } }) : null;
        function set(text, full) {
          shown = full;
          number.textContent = text;
          toggle.textContent = full ? 'Hide' : 'Show';
          toggle.setAttribute('aria-label', full ? 'Hide the phone number' : 'Show the full phone number');
        }
        return h('p', { 'class': 'mb-1' }, 'Phone number: ', number, ' ', toggle);
      }

      function signIn() {
        IH.formDialog({
          title: 'Sign in to Telegram',
          intro: 'Use a separate account. The values are sent only to Telegram and stored encrypted, and only owners can see the full phone number.',
          fields: [
            { name: 'apiId', label: 'API ID', required: true, inputMode: 'numeric', maxLength: 10, validate: matches('^[1-9][0-9]{0,9}$', 'Enter the number shown at my.telegram.org.') },
            secretField('apiHash', 'API hash', { validate: matches(C.telegramApiHashPattern, 'The API hash has 32 characters, 0 to 9 and a to f.') }),
            { name: 'phone', label: 'Phone number of the account', type: 'tel', required: true, maxLength: 25, placeholder: '+973 …', help: 'With the country code.' }
          ],
          submitLabel: 'Send code',
          onHidden: wipe(['apiHash', 'phone']),
          onSubmit: function (v) { return IH.api('POST', path + '/sign-in', { body: { apiId: Number(v.apiId), apiHash: v.apiHash, phone: v.phone, reason: v.reason } }); }
        }).then(function (r) { if (r) nextStep(r.next, null); });
      }

      function nextStep(step, previous) {
        if (step === 'done') { IH.flash('Signed in to Telegram.'); channels.reload(); return; }
        var isCode = step === 'code';
        IH.formDialog({
          title: isCode ? 'Enter the code' : 'Enter the password',
          intro: (step === previous ? 'That was not right. ' : '') + (isCode
            ? 'Telegram sent a code to the account, usually as a message in its Telegram app.'
            : 'This account has two-step verification. Enter its password.'),
          fields: [secretField('value', isCode ? 'Code' : 'Password', isCode ? { type: 'text', inputMode: 'numeric', autocomplete: 'one-time-code' } : {})],
          requireReason: false,
          submitLabel: 'Continue',
          onHidden: wipe(['value']),
          onSubmit: function (v) { return IH.api('POST', path + '/sign-in/continue', { body: { value: v.value } }); }
        }).then(function (r) {
          if (r) nextStep(r.next, step);
          else IH.api('DELETE', path + '/sign-in').catch(function () { /* It also ends by itself. */ });
        });
      }

      function resume() {
        IH.confirmAction({
          title: 'Continue now',
          what: 'Sideload ends the rest and goes on reading and copying.',
          consequence: 'If Telegram still minds, it can limit the account for longer.',
          confirmLabel: 'Continue',
          onConfirm: function (v) { return IH.api('POST', path + '/resume', { body: { reason: v.reason } }).then(function () { return true; }); }
        }).then(function (r) { if (r) { IH.flash('Sideload goes on.'); channels.reload(); } });
      }

      function signOut() {
        IH.confirmAction({
          title: 'Sign out of Telegram',
          what: 'Sideload forgets the account and ends its session.',
          consequence: 'Channels are no longer read. What is listed and stored stays.',
          confirmLabel: 'Sign out',
          onConfirm: function (v) { return IH.api('DELETE', path + '/account', { query: { reason: v.reason } }); }
        }).then(function (r) {
          if (!r) return;
          if (r.endedAtTelegram) IH.flash('Signed out of Telegram.');
          else IH.flash('Sideload forgot the account, but Telegram could not be reached. End the session "Sideload" in the Telegram app under Settings, Devices.', 'warning');
          channels.reload();
        });
      }

      // ------------------------------------------------ where files are kept

      /** For one channel, or for all channels when c is null. That one is an ordinary setting (C.telegramStorageSetting). */
      function choosePlace(c) {
        var ready = !!(page.cloud && page.cloud.readable);
        var options = C.telegramStorageModes.filter(function (m) { return ready || m === 'Telegram'; })
          .map(function (m) { return { value: m, label: places[m][0] + ': ' + places[m][2] }; });
        if (c) options.unshift({ value: 'all', label: 'As all channels (' + places[page.storage][0] + ')' });
        IH.formDialog({
          title: c ? 'Where to keep the files of ' + (c.title || c.url) : 'Where to keep files',
          intro: (ready ? '' : 'Set up Cloudflare first to have more choices. ') + 'Download links stay the same, and an old copy is deleted only after the new one is there.',
          fields: [{ name: 'storage', label: 'Keep files in', type: 'select', required: true, options: options, value: c ? c.storage || 'all' : ready ? page.storage : 'Telegram' }],
          submitLabel: 'Save',
          onSubmit: function (v) {
            if (c) {
              return IH.api('PUT', path + '/channels/' + encodeURIComponent(String(c.sourceId)) + '/storage', { body: { storage: v.storage === 'all' ? null : v.storage, reason: v.reason } })
                .then(function () { return true; });
            }
            return IH.api('GET', C.settings.page).then(function (r) {
              var version = r.settings.filter(function (x) { return x.key === C.telegramStorageSetting; })[0].version;
              return IH.api('PUT', C.settings.save, { body: { key: C.telegramStorageSetting, value: v.storage, expectedVersion: version, reason: v.reason } });
            });
          }
        }).then(function (r) {
          if (!r) return;
          IH.flash(c ? 'Saved. Files move at the next look at the channels.' : 'Saved. It applies within a minute, then files move.');
          channels.reload();
        });
      }

      function setUp(s) {
        IH.formDialog({
          title: 'Cloudflare R2 storage',
          size: 'lg',
          intro: 'A small test file is stored, read from the public address and deleted before anything is saved.',
          fields: [
            { name: 'accountId', label: 'Cloudflare account ID', required: true, mono: true, spellcheck: false, maxLength: 32, value: s && s.accountId, validate: matches(C.telegramAccountIdPattern, 'The account ID has 32 characters, 0 to 9 and a to f.') },
            { name: 'bucket', label: 'Bucket', required: true, mono: true, spellcheck: false, maxLength: 63, value: s && s.bucket, validate: matches(C.telegramBucketPattern, 'Use the name of the bucket: small letters, digits and hyphens.') },
            { name: 'publicBaseUrl', label: 'Public address', type: 'url', required: true, mono: true, spellcheck: false, maxLength: 300, value: s && s.publicBaseUrl, placeholder: 'https://files.example.com', help: 'The custom domain connected to the bucket.', validate: matches('^https://[^/]+/?$', 'Enter an https address without a path.') },
            secretField('accessKeyId', 'Access key ID', { validate: matches(C.telegramKeyPattern, 'This does not look like an access key ID.') }),
            secretField('secretAccessKey', 'Secret access key', { help: 'Stored encrypted and never shown again.', validate: matches(C.telegramKeyPattern, 'This does not look like a secret access key.') })
          ],
          submitLabel: 'Test and save',
          onHidden: wipe(['accessKeyId', 'secretAccessKey']),
          onSubmit: function (v) {
            return IH.api('PUT', path + '/cloud', { body: { accountId: v.accountId, bucket: v.bucket, accessKeyId: v.accessKeyId, secretAccessKey: v.secretAccessKey, publicBaseUrl: v.publicBaseUrl, reason: v.reason } });
          }
        }).then(function (r) { if (r) { IH.flash('Cloudflare saved. Now choose which channels use it.'); channels.reload(); } });
      }

      function removeCloud() {
        IH.confirmAction({
          title: 'Remove Cloudflare',
          what: 'Sideload forgets the bucket and its keys. This works only while no files are kept in it.',
          confirmLabel: 'Remove Cloudflare',
          onConfirm: function (v) { return IH.api('DELETE', path + '/cloud', { query: { reason: v.reason } }).then(function () { return true; }); }
        }).then(function (r) { if (r) { IH.flash('Cloudflare removed.'); channels.reload(); } });
      }

      // ------------------------------------------------ channels

      function add() {
        IH.formDialog({
          title: 'Add a Telegram channel',
          intro: 'The channel waits for approval. Its files are found first, so you can look at them before you approve it on the Sources page.',
          fields: [
            { name: 'url', label: 'Channel address', type: 'url', required: true, mono: true, spellcheck: false, maxLength: 200, placeholder: 'https://t.me/name', help: 'For public channels. Use Add private channel for the others.',
              validate: matches('^https://(www\\.)?(t|telegram)\\.me/', 'Enter an address that starts with https://t.me/.') },
            { name: 'name', label: 'Name', maxLength: 200 }
          ],
          submitLabel: 'Add channel',
          onSubmit: function (v) { return IH.api('POST', '/admin/sources', { body: { url: v.url, name: v.name || null, format: 'Telegram', reason: v.reason } }); }
        }).then(function (r) { if (r) { IH.flash(r.name + ' added. It waits for approval.'); channels.reload(); } });
      }

      /** The private channels the account has joined; one is picked. picked: the address to preselect. */
      function addPrivate(picked) {
        IH.api('GET', path + '/private-channels').then(function (list) {
          var open = list.filter(function (c) { return c.sourceId === null; });
          if (!open.length) { join(list.length ? 'Every private channel the account has joined is a source already. ' : 'The account has not joined a private channel yet. '); return; }
          IH.formDialog({
            title: 'Add a private channel',
            intro: 'Once you approve it, its files are public on this site. Make sure its owner agrees.',
            fields: [
              { name: 'url', label: 'Channel', type: 'select', required: true, value: picked || open[0].url,
                options: open.map(function (c) { return { value: c.url, label: c.title + (c.protected ? ' (does not allow saving files)' : '') }; }),
                help: 'The private channels this account has joined, without those that are sources already. Files of a channel that does not allow saving are skipped.' }
            ],
            submitLabel: 'Add channel',
            onSubmit: function (v) {
              var title = open.filter(function (c) { return c.url === v.url; })[0].title;
              return IH.api('POST', '/admin/sources', { body: { url: v.url, name: title || null, format: 'Telegram', reason: v.reason } });
            }
          }).then(function (r) {
            if (!r) return;
            IH.flash(r.name + ' added. It waits for approval.');
            channels.reload();
          });
        }, function (err) { IH.flash(err.message || 'The private channels could not be read.', 'danger'); });
      }

      function join(note) {
        IH.formDialog({
          title: 'Join a private channel',
          intro: note + 'The account joins with the link you paste. You can also join in the Telegram app, with the same account.',
          fields: [
            { name: 'link', label: 'Invitation link', required: true, mono: true, spellcheck: false, maxLength: C.telegramSecretMaxLength, placeholder: 'https://t.me/+\u2026',
              help: 'It is not stored. Telegram limits accounts that join many channels.',
              validate: matches('^\\s*(https://)?(www\\.)?(t|telegram)\\.me/(\\+|joinchat/)', 'Enter an invitation link. It starts with https://t.me/+.') }
          ],
          submitLabel: 'Join',
          onHidden: wipe(['link']),
          onSubmit: function (v) { return IH.api('POST', path + '/private-channels/join', { body: { link: v.link, reason: v.reason } }); }
        }).then(function (r) {
          if (!r) return;
          if (r.result === 'requested') {
            IH.flash('Asked to join ' + r.title + '. Its admins must accept the account first. Then the channel is in the list under Add private channel.', 'warning');
          } else if (r.channel.sourceId !== null) {
            IH.flash((r.result === 'joined' ? 'Joined ' + r.title + '. ' : '') + 'It is a source already.');
          } else {
            IH.flash(r.result === 'joined' ? 'Joined ' + r.title + '.' : 'The account is already in ' + r.title + '.');
            addPrivate(r.channel.url);
          }
        });
      }

      function syncNow() {
        IH.api('POST', path + '/sync', { body: {} }).then(function () { IH.flash('Sideload is looking at every channel. Reload in a minute.'); },
          function (err) { IH.flash(err.message || 'The channels could not be read.', 'danger'); });
      }

      $('#btn-add').on('click', add);
      $('#btn-private').on('click', function () { addPrivate(null); });
      $('#btn-join').on('click', function () { join(''); });
      $('#btn-sync').on('click', syncNow);
      $('#btn-refresh').on('click', function () { channels.reload(); if (shownFiles) files.reload(); });
      channels.reload();
    }
  });
})(window.IH, window.jQuery);
