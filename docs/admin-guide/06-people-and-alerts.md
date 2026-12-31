# 6. People and alerts: Notifications, Users and API keys, Audit log

This section covers three admin pages:

| Page (sidebar label) | Address | Who can open it |
|---|---|---|
| Notifications | `/admin/notifications.html` | Every admin role can view. Only an Owner can change anything. |
| Users and API keys | `/admin/users.html` | Owner only. |
| Audit log | `/admin/audit.html` | Every admin role (read-only page). |

The roles are Owner, Operator, Moderator and Auditor. An Owner can do everything. Sections 1 and 5 explain roles,
signing in and the Settings page in full.

Some rules hold on all three pages:

- **Every change asks for a reason.** Each dialog that changes something has a **Reason** box (at least 3 characters,
  at most 1000). The reason is stored in the audit log for good. Write something a colleague will understand later,
  such as "New ops chat after team change". Never type a password, token or other secret into it.
- **The server checks permissions, not only the page.** Hiding a button is a convenience. The server refuses the
  action anyway when your role does not allow it.
- **Dialogs keep you safe from double clicks.** While a request is running, its button shows a spinner and cannot be
  pressed again. If the server refuses, the reason appears at the top of the dialog and the dialog stays open.

---

## 6.1 Notifications

### What the page is for

Sideload watches its own health and opens *incidents* (for example, a source that keeps failing, an old publication,
a full disk, dead jobs, a missing backup). The Notifications page decides **who hears about them**. Each row is a
*channel*: one Telegram chat or one Discord channel that receives alerts.

The page lead says it plainly: a channel's secret (the Telegram bot token or the Discord webhook URL) is stored
encrypted and is **never shown again** after it is saved. You can only replace it.

All channels live in the database, together with their encrypted secrets and their event subscriptions. Older channels that were set up before this page could edit them may also name a
secret held in the server configuration; see [Legacy channels from server configuration](#legacy-channels-from-server-configuration).

### Who can see and use it

| Who | What they get |
|---|---|
| Owner | The full page: **Add channel**, and the row actions **Send test message…**, **Edit…**, **Replace secret…**, **Disable…** / **Enable…**, **Delete…**. |
| Operator, Moderator, Auditor | The channel list only, with the note "Only owners can add, change, test or delete notification channels. You can view them." The **Add channel** button and the **Actions** column are not shown. |
| API key with any `admin.*` scope | Can read the channel list through the API. No key can change a channel or send a test (keys never act as Owner). |

Nobody, including an Owner, can ever read a stored secret back through the page or the API.

### Page header buttons

| Control | What it does | Changes in the system | Undo |
|---|---|---|---|
| **Add channel** (Owner only) | Opens the "Add a notification channel" dialog. | Nothing until you submit. | — |
| **Reload** | Fetches the channel list again. | Nothing (read only). | — |

### The Channels table

| Column | What it shows | Notes |
|---|---|---|
| **Channel** | The name you gave it, its number (for example `#3`) and "Added" with the date it was created. | The number is the channel's id. The audit log uses it as the Target ID. |
| **Kind** | `Telegram` or `Discord`. | The kind cannot be changed after creation. |
| **Chat id** | For Telegram, the chat id or `@name`. For Discord, "Set by the webhook". | A Telegram row with no chat id shows "No chat id" and cannot deliver. |
| **Secret** | A green **Set** badge, the last four characters of the secret after "…" (for example `…x9Qz`), and "updated" with the date the secret was last stored. | The four characters only help you tell two secrets apart. They are not enough to use the secret. |
|  | A yellow **Not set** badge with "Replace the secret before this channel can deliver." | Shown when there is no stored secret and no configuration reference. |
|  | "From server configuration (read-only):" followed by a key name such as `Notifications:TelegramBotToken`. | Only on legacy channels. See below. |
| **Events** | The events the channel receives, one per line. "No events: this channel receives nothing" when it has none. | See [Events](#events-what-a-channel-receives). |
| **Status** | **Enabled** or **Disabled** badge. | A disabled channel receives no alerts at all. |
| **Actions** (Owner only) | **Send test message…**, **Edit…**, **Replace secret…**, **Disable…** or **Enable…**, **Delete…**. | Each one is described below. |

When there are no channels the page says "No notification channels yet." (Owners also see: Use "Add channel" to
send incident alerts to Telegram or Discord.)

### Events: what a channel receives

There are two event types:

| Event | Sent when |
|---|---|
| `incident.opened` | An incident is opened, or an open incident becomes more severe. |
| `incident.resolved` | An incident is resolved. |

Some points that matter:

- **Only incidents produce alerts.** Nothing else in Sideload (new apps, failed fetches on their own, settings changes)
  sends a message. A failing source only alerts when its failures open an incident.
- **Database outage alerts follow `incident.opened`.** A channel must be enabled and subscribed to `incident.opened`
  to receive the "database is down" messages and their "recovered" follow-up. A channel subscribed only to
  `incident.resolved` gets no database outage messages at all.
- **Older subscriptions.** A channel set up before this page existed may have had a hand-written wildcard
  subscription (`*` for every event, `incident.*` for every incident event). The list shows those as the concrete
  events they cover. If you edit the events of such a channel and save, the wildcard rows are replaced by the events
  you ticked. If an event name appears that this version does not know, the dialog marks it "Not an event type this
  version sends. Untick it to remove it."
- **Hidden filters are kept.** A subscription written by hand may carry a filter (for example, only Major or worse).
  The page does not show or edit filters. When you change a channel's events, Sideload keeps the widest filter that
  still delivers every alert the channel received before.

### What an alert looks like

Incident messages are plain text. They contain only the incident's severity, state, kind, title and time in UTC:
no addresses, no tokens, no private data. Incident alerts start with `[IPAHub]`. Test messages start with
`[Sideload] Test notification:`. Discord mentions are switched off, so an alert never pings `@everyone`.

### Dialog: Add a notification channel (Owner only)

Opened with **Add channel**. The intro reads: "The channel receives the events you choose as soon as it is saved.
Send a test message afterwards to check it."

| Field | What to enter | Rules and checks |
|---|---|---|
| **Kind** | `Telegram` or `Discord`. | Changing it switches the labels and help below it. |
| **Name** | A label for this admin only, for example "Ops Telegram group". | Required. At most 100 characters: the box stops there, and the server enforces the same limit. |
| **Chat id** (Telegram only) | A numeric chat id such as `-1001234567890`, or the `@name` of a public channel or group. | Required for Telegram; hidden for Discord. A number (optionally starting with `-`, up to 20 digits), or `@` followed by 5 to 32 letters, digits or `_`, starting with a letter. The bot must be a member of that chat. |
| **Bot token** (Telegram) or **Webhook URL** (Discord) | The secret. A password-style box: what you type is hidden. | Required. Telegram: digits, a colon, then 30 to 64 letters, digits, `-` or `_`. Discord: a URL that starts with `https://discord.com/api/webhooks/` (or `discordapp.com`) followed by the webhook number and token, with nothing after the token. At most 512 characters. |
| **Events** | Tick the events to receive. Both are ticked by default. | The dialog needs at least one. |
| **Reason** | Why you add it. | Required. Must not contain the secret: "Do not paste the secret into the reason." The server also refuses a secret pasted into the name or chat id. |

Press **Add channel** to save. What happens:

- The channel is created **enabled** and starts receiving the chosen events at once.
- The secret is encrypted before it reaches the database. Only the last four characters are kept in readable form,
  as the hint.
- One audit entry is written: action `notification.channel.create`. It records the kind, name, chat id, enabled
  state, events and "secret changed: true", never the secret or its hint.
- The database-outage alerter picks up the new channel at its next database check (it keeps its own copy of the
  channel list).
- The page shows "Channel *name* added. The secret is stored encrypted and will not be shown again."

The secret box is emptied when the dialog closes, whether you saved or cancelled.

**Undo:** delete the channel (see **Delete…**), or disable it.

**Pitfalls**

- The bot must already be in the Telegram chat, or every message fails. Use **Send test message…** right after
  adding.
- If you paste a webhook URL that has `?wait=true` or anything else after the token, it is refused. Copy the URL
  exactly as Discord gives it.

### Row action: Send test message… (Owner only)

Opens "Send a test message to *name*". The intro reads: "Sends a short fixed test message to this channel now. The
result is shown here." Enter a **Reason** and press **Send test message**.

- The message goes out **immediately**, directly to Telegram or Discord. It does not wait in the delivery queue.
- It uses the same secret real alerts would use: the stored secret first, then the legacy configuration value.
- It **also works on a disabled channel**, so you can check a channel before you enable it.
- The result appears inside the dialog:
  - **Delivered.** "Check the Telegram chat or Discord channel for the test message."
  - **Not delivered.** A plain-language explanation and a short error code (see the table below).
- The dialog stays open. The button changes to **Send again**, so you can fix the problem elsewhere and retry. Press
  **Close** when you are done.
- **Every send** writes one audit entry, `notification.channel.test`, with whether it was delivered, the error code,
  and where the secret came from (stored or configuration). Never the secret.

| Error code | Meaning | What to do |
|---|---|---|
| `secret_missing` | No secret is set for this channel. | **Replace secret…** |
| `secret_undecryptable` | A secret is stored, but the server can no longer decrypt it (for example, its encryption keys were lost or replaced). | **Replace secret…** with the same token or URL. |
| `secret_invalid` | The secret does not have the expected format. | **Replace secret…** |
| `secret_ref_not_allowed` | A legacy configuration reference points outside the allowed `Notifications:` keys. | **Replace secret…** to store a secret on the channel. |
| `target_invalid` | The Telegram chat id is not valid. | **Edit…** and correct the chat id. |
| `destination_not_allowed` | The destination is not an allowed Telegram or Discord address. | Check the webhook URL; **Replace secret…** |
| `rate_limited` | Telegram or Discord is rate limiting this channel. | Wait a minute and try again. |
| `timeout` | Telegram or Discord did not answer in time. | Try again later. |
| `channel_disabled` | The channel is disabled. | Enable it. (Real alerts only; tests ignore this.) |
| `unsupported_channel_kind` | The channel's kind is not Telegram or Discord. | Delete it and add a new one. |
| `http_400`, `http_401`, `http_403`, `http_404` | Telegram or Discord refused the message. | Usually a wrong or revoked token, a wrong chat id, a deleted webhook, or a bot that is not in the chat. |
| other `http_…` | Telegram or Discord had an error. | Try again later. |
| `network_…` | The server could not reach Telegram or Discord. | Check the server's internet access. |

### Row action: Edit… (Owner only)

Opens "Edit *name*". The intro states the kind and that it "cannot be changed; delete the channel and add a new one
instead."

| Field | Behaviour |
|---|---|
| **Name** | Prefilled. Required. At most 100 characters, the same limit as when adding. |
| **Chat id** | Telegram only. Prefilled. Same rules as when adding. |
| **Events** | Prefilled with the current events. If the channel already has events, at least one must stay ticked. If it has none, the help says: "This channel has no events and receives nothing. Leave them all unticked to keep it that way; ticking an event starts sending those alerts to it." |
| **Replace secret** | Always starts empty. **Leave it empty to keep the current secret.** Whatever you type replaces the stored secret, and the old one cannot be recovered. |
| **Reason** | Required. |

Press **Save**. Only the fields you actually changed are sent. If nothing changed, the dialog says "Nothing
changed" and "Change a field or enter a new secret, or cancel."

What changes: the channel row, and its subscriptions if the events changed. One audit entry,
`notification.channel.update`, records the before and after values (name, chat id, enabled, events, whether a secret
is stored, when it was last updated, the legacy reference) and whether the secret changed. Never the secret. The
outage alerter refreshes its copy at its next database check.

**Undo:** edit again with the old values. A replaced secret cannot be restored from Sideload; you need the original
token or URL from Telegram or Discord.

### Row action: Replace secret… (Owner only)

Opens "Replace the secret of *name*". It asks for one field, **New bot token** or **New webhook URL**, plus a
**Reason**.

- If a secret is stored, the intro warns: the new one "replaces the stored one at once. The old one cannot be
  recovered."
- If none is stored yet: "The channel has no stored secret yet. The value you enter is stored encrypted and used from
  now on."

After **Replace secret**, the next delivery attempt uses the new secret. That includes alerts that are already
waiting to be retried. Audit action: `notification.channel.update` with "secret changed: true". The page shows "The
secret of *name* was replaced. It is stored encrypted and will not be shown again."

Use this after you revoke a bot token in BotFather, after you regenerate a Discord webhook, or when a test reports
`secret_undecryptable`.

### Row action: Disable… / Enable… (Owner only)

- **Disable…** opens "Disable *name*": "*name* stops receiving alerts until it is enabled again." and "Its secret and
  events are kept." Press **Disable channel**.
- **Enable…** opens "Enable *name*": "*name* receives its events again from now on." Press **Enable channel**.

Both need a reason and write `notification.channel.update` (enabled before and after).

**Pitfalls**

- **Alerts are not saved up while a channel is disabled.** New incidents are not queued for it. Alerts that were
  already waiting to be sent to it are marked failed (`channel_disabled`) at the next delivery run. Enabling the
  channel again does not resend anything; it only receives events from that moment on.
- A disabled channel also gets no database outage messages.

### Row action: Delete… (Owner only)

Opens "Delete *name*": "The *kind* channel *name* is deleted together with its stored secret, and it receives no more
alerts." and "Notifications still waiting to be sent to it are dropped. This cannot be undone; to pause alerts,
disable the channel instead." Press **Delete channel**.

What changes: the channel, its subscriptions and its waiting notifications are removed from the database. Audit
action `notification.channel.delete` records what the channel looked like before (never the secret).

**Undo:** none. Add a new channel; you will need the token or webhook URL again.

### Where to get the details (help panel on the page)

The page has two folding help panels under **Where to get the details**. In short:

**Telegram: bot token and chat id**

1. In Telegram, open a chat with **@BotFather** (the official bot with the blue check mark). Send `/newbot`. Choose a
   display name and a user name that ends in "bot".
2. BotFather replies with the **bot token** (digits, a colon, then about 35 letters, digits, `-` and `_`). This is the
   channel's secret. Anyone who has it can send messages as your bot. Paste it only into the secret field.
3. Add the bot to the group that should receive alerts. For a Telegram *channel*, add the bot as an administrator that
   may post messages.
4. Find the **chat id**:
   - A public channel or group can use its user name, for example `@your_alerts`.
   - For a private group, send a command addressed to the bot in the group, such as `/start@your_bot_name`. (A new bot
     has privacy mode on and only sees commands meant for it.) Then open
     `https://api.telegram.org/bot<token>/getUpdates` in a **private** browser window, with your token in place of
     `<token>`. Read the number after `"chat":{"id":` in the `message` or `my_chat_member` entry. Group and channel ids
     are negative, for example `-1001234567890`.
   - If the result is empty, remove the bot from the group, add it again, and reload. getUpdates returns an error while
     a webhook is set on the bot.
   - Close the private window afterwards: its address contains the token.

**Discord: webhook URL**

1. In Discord, open the server settings (you need the "Manage Webhooks" permission), then **Integrations** ›
   **Webhooks** › **New Webhook**.
2. Name the webhook, choose the text channel that should receive alerts, and save.
3. Select **Copy Webhook URL**. It looks like `https://discord.com/api/webhooks/1234567890/…` and is the channel's
   secret: anyone who has it can post to that Discord channel. Discord channels need no chat id.

The page ends with: After saving a channel, use "Send test message" to check that the token, chat id or webhook
works.

### How real alerts are delivered

- When an incident opens, becomes more severe, or resolves, Sideload puts one message per matching channel into a
  delivery queue in the database. Only **enabled** channels with a matching event get one.
- At every health check (every 60 seconds by default, Settings: **Health check interval**), if messages are waiting,
  Sideload queues a `NotificationDelivery` job that sends them. These runs appear on the **Jobs** page, but not the
  result of each message. A failed message is
  retried with growing gaps, up to the **Delivery attempts** limit (8 by default), and is then marked failed. The
  limits are on the Settings page, group **Notifications**: **Delivery attempts**, **Notifications per run** and
  **Send time limit**. The retention of sent and failed notifications is **Sent notifications (days)**.
- The channel and its secret are read at send time. If you fix a secret or chat id while a message is waiting for a
  retry, the next attempt uses the fix.
- **No page shows the individual queued messages or whether a real alert reached its chat.** Failures are written to
  the application logs (with the error code, never the secret). Use **Send test message…** to check a channel.

### Database outage alerts

If the database itself stops answering, Sideload cannot read its channel list or queue messages. A separate
mechanism handles this:

- The app checks the database every 30 seconds. After 3 failed checks in a row (about 90 seconds) it declares an
  outage. After 2 good checks in a row it declares recovery.
- It sends a "Database unreachable since …" message, a reminder every 6 hours while the outage lasts, and a message
  when the database recovers. These go **directly** to the chat, not through the queue.
- At most one message per channel every 5 minutes, so a database that flaps up and down does not flood the chat.
- **Recipients:** every enabled channel from this page that subscribes to `incident.opened`. Sideload keeps a copy of
  these channels, with their secrets already decrypted, **in memory only**, so it can still send while the database
  is down. By default the copy is refreshed every 5 minutes, and at the next database check after any change on this
  page.
- Additional recipients can be listed in the server configuration (`Health:DatabaseAlerts:Channels`). The current
  production setup lists none.
- After recovery, the outage is recorded as a resolved incident (`database_unavailable`, Critical) so it shows up in
  the Incidents history.
- These timings are server configuration defaults. They are not on the Settings page.

**Pitfalls**

- **The in-memory copy is empty right after a restart until the database has answered once.** If the app starts while
  the database is already down, it can only alert channels listed in the server configuration. Because production
  lists none, **a database that is down when the app starts alerts nobody**. The outage is then visible only as a
  failing health check and in the logs.
- A channel added **while** the database is down cannot be added at all (the page needs the database).

### Legacy channels from server configuration

Before this page could edit channels, a channel's secret was not stored in the database. Instead the channel named a
server configuration key that held the token or URL. Two keys exist:

| Key shown on the page | Server environment variable | Deployment secret that fills it |
|---|---|---|
| `Notifications:TelegramBotToken` | `Notifications__TelegramBotToken` | `TELEGRAM_BOT_TOKEN` (optional) |
| `Notifications:DiscordWebhookUrl` | `Notifications__DiscordWebhookUrl` | `DISCORD_WEBHOOK_URL` (optional) |

How this shows on the page and how it behaves:

- The **Secret** column shows "From server configuration (read-only):" and the key name. The page never shows the
  value, and you cannot change or remove the key name from the admin.
- **A stored secret wins.** If the channel also has a stored (encrypted) secret, deliveries use the stored one. The
  configuration value is used only when no stored secret exists or it cannot be decrypted. For database outage
  messages, Sideload also falls back to the configuration value once if sending with the stored secret fails.
- To store the secret in the database for a legacy channel, use **Replace secret…** and paste the same token or URL.
  From then on the stored secret is used. The configuration reference stays on the channel as a fallback and is still
  shown; it cannot be removed from the admin.
- Only keys that start with `Notifications:` are accepted. A channel that names any other key fails with
  `secret_ref_not_allowed`, so a channel can never be pointed at an unrelated server secret.
- If the deployment secret is not set, the variable is empty, and a legacy channel without a stored secret fails with
  `secret_missing`.

### Common tasks

**Send incident alerts to a new Telegram group**

1. Create the bot with @BotFather and copy the token (see the help panel).
2. Add the bot to the group. Send `/start@your_bot_name` in the group if it is private, and read the chat id.
3. On **Notifications**, press **Add channel**.
4. **Kind**: `Telegram`. **Name**: for example "Ops Telegram". **Chat id**: the id. **Bot token**: the token.
   Keep both events ticked. Enter a reason. Press **Add channel**.
5. On the new row, press **Send test message…**, enter a reason, press **Send test message**, and check the chat.

**Send incident alerts to Discord**

1. In Discord: server settings › **Integrations** › **Webhooks** › **New Webhook**, pick the channel, **Copy Webhook
   URL**.
2. **Add channel**, **Kind** `Discord`, a name, paste the URL into **Webhook URL**, a reason, **Add channel**.
3. **Send test message…** to check.

**A bot token leaked or was revoked**

1. In BotFather, revoke the old token and get a new one.
2. On the channel row, press **Replace secret…**, paste the new token, give a reason, press **Replace secret**.
3. **Send test message…** to confirm.

**Pause alerts during planned maintenance**

1. Press **Disable…** on the channel, give a reason, **Disable channel**.
2. After the work, press **Enable…**. Remember that alerts raised during the pause are not resent.

**A test says `secret_undecryptable`**

The server's encryption keys changed (for example after a restore without the key files). Press **Replace
secret…** on each affected channel and paste the original token or URL again.

---

## 6.2 Users and API keys

### What the page is for

This is where an Owner manages who can sign in to the admin, with which roles, and which programs may call the admin
API with an API key. The page lead reads: "Owner only. Every change requires a reason and is recorded in the audit
log."

### Who can see and use it

- **Owner only.** The page is not in the sidebar for other roles. If someone else opens its address, they see "You do
  not have access to this page" with their roles listed, and a button to go to a page they can use.
- API keys can never use these functions, whatever their scopes. Only a signed-in Owner can.

### The roles you can grant

| Role | Help text in the dialog | What it allows |
|---|---|---|
| **Owner** | Everything, including users, API keys, settings, notification channels, proxies, GitHub tokens, Telegram and restarts. | Every page and action. |
| **Operator** | Sources, discovery, jobs, incidents and publications, plus catalog moderation and reports. Not the Owner-only areas. | Everything except the Owner-only areas. |
| **Moderator** | Catalog moderation and reports, plus read-only access to the other admin pages except Users and API keys. | Catalog moderation and reports, plus viewing the other pages their role includes. |
| **Auditor** | Read-only access to the admin pages, except Catalog and Users and API keys. | Looking only, on the pages their role includes (not Catalog, not Users and API keys). |

A user can hold several roles. Each role can open only the pages it includes; section 1 lists which role sees which
page. For example, an Auditor cannot open **Catalog**, and only an Owner can open **Users and API keys**.

### Users section

**Create user** opens the create dialog (see below). The table lists every user. There is no search, no paging and no
way to delete a user: you disable users instead.

| Column | What it shows |
|---|---|
| **User** | The user name. Your own row says "(you)". |
| **Roles** | The user's roles, or "No roles". |
| **Status** | **Enabled** or **Disabled**. A yellow **Must change password** badge means the user has to choose a new password at the next sign-in. |
| **Two-factor** | **On** or **Off**. |
| **Last sign-in** | Date and time of the last successful sign-in. |
| **Created** | When the account was created. |
| **Actions** | **Roles…**, **Reset password…**, **Reset two-factor…** (only for other users who have two-factor on), and **Disable…** or **Enable…**. On your own row **Disable…** is greyed out. |

The table does not show whether a user is currently locked out after failed sign-ins.

#### Dialog: Create a user

Intro: "The new user must replace the initial password with their own at their first sign-in."

| Field | Rules |
|---|---|
| **User name** | Required. 3 to 100 characters: letters, digits, `.`, `_` or `-`, starting with a letter or digit. The dialog does not check this; the server answers "User name must be 3–100 characters…" if it is wrong, and "User name is taken" if it exists. |
| **Initial password** | Required. At least 12 characters (at most 256), not only spaces, and not the same as the user name. Help: "a long passphrase is best." |
| **Repeat the password** | Must match. |
| **Roles** | Tick at least one. Each role shows its help text. |
| **Reason** | Required. |

Press **Create user**. What happens:

- The account is created, enabled, with two-factor off, and marked **Must change password**.
- The password is stored only as a one-way hash.
- Audit entry `user.create` records the user name, roles, disabled state and the must-change flag. Never the
  password.
- The page shows "User *name* created."

**Undo:** there is no delete. Use **Disable…** to stop the account from being used.

**Give the initial password to the person through a private channel**, never in a ticket or group chat.

#### What "must change password" means for the user

When this user signs in, the admin sends them to the **Your account** page (section 1). Until they choose a new
password there, every other admin page and action is refused with "Choose a new password to continue." They can
still sign out. They cannot set up two-factor sign-in before changing the password either. Once they change it, the
badge disappears. API keys are never affected by this flag.

#### Roles… (dialog "Roles of *name*")

Tick the roles the user should have, give a reason, press **Save roles**. At least one role must be ticked.

- The new roles apply to the user's open sessions within about a minute by default (when their session is next
  re-checked).
  The user is not signed out.
- Audit entry `user.update` records the roles before and after.
- Editing your own roles shows a warning: "You are editing your own roles. Removing Owner ends your access to this
  page."

**Last-owner protection.** There must always be at least one **enabled** user with the Owner role. Removing Owner from
the last one is refused with "At least one enabled Owner must remain" and "Grant Owner to another enabled user
first."

**Undo:** open **Roles…** again and restore the old roles.

**Pitfall:** API keys act on the authority of the Owner who created them. If you remove Owner from a user, every API
key they created **stops working** until they are an Owner again. See [API keys](#api-keys-section).

#### Reset password… (dialog "Reset the password of *name*")

Enter **New password** and **Repeat the password** (same rules as above), a reason, and press **Reset password**.

| When you reset… | What happens |
|---|---|
| **another user's** password | Their password is replaced, **all their sessions are signed out**, and they are marked **Must change password**: they have to pick their own password at their next sign-in. Any sign-in lockout on the account is cleared. |
| **your own** password | Your password is replaced and all your sessions, including this one, are signed out. You sign in again with the new password. You are not asked to change it again. To change your own password without a reason, use **Your account** instead. |

Sessions end at their next re-check, which is within about a minute by default. Audit entry `user.update` records "password
changed: true" and the must-change flag. Never the password.

**Undo:** not possible; the old password is gone. Reset again if needed.

**Pitfall:** the dialog stores the reason in the audit log forever. Do not write the temporary password in the
reason.

#### Reset two-factor… (dialog "Reset two-factor sign-in of *name*")

Only shown for **other** users who have two-factor sign-in on. Use it when someone lost their authenticator app.

The dialog says: "*name*'s authenticator app is removed and their two-factor sign-in is turned off." and "Until they
set it up again, only their password protects the account. Confirm who is asking through a channel you trust before
you do this." Press **Reset two-factor**.

- Two-factor is turned off and the authenticator secret (and any unfinished setup) is deleted.
- **All the user's sessions are signed out** (at their next re-check). The dialog does not say this.
- Audit entry `user.mfa.reset` records two-factor on/off and setup-pending before and after. Never the secret.
- The page shows a yellow note asking you to tell them to set it up again on the **Two-factor sign-in** page.

You cannot reset your own two-factor here. Turn it off yourself on the **Two-factor sign-in** page, which asks for
your password and a current code.

**Undo:** the user sets up two-factor again themselves.

#### Disable… / Enable…

- **Disable…** ("Disable *name*"): "*name* can no longer sign in or use the admin API." Press **Disable user**.
  All their sessions are signed out (at their next re-check). Every API key they created stops working.
- **Enable…** ("Enable *name*"): "*name* can sign in again with their existing password." Press **Enable user**.
  Their password, roles and two-factor are unchanged, and their API keys work again (unless revoked or expired).

You cannot disable yourself (the button is greyed out, and the server refuses "You cannot disable your own
account"). Disabling the last enabled Owner is refused by the last-owner protection.

Audit entry: `user.update` with the disabled state before and after.

**Undo:** the opposite button.

### API keys section

API keys let a program call Sideload's API without a person signing in. **Create API key** opens the create dialog.
The table lists every key, including revoked ones.

| Column | What it shows |
|---|---|
| **Key** | The name, and "Prefix" with a short code. The prefix identifies the key in lists and in the audit log. It is **not** the key. |
| **Scopes** | The scopes the key carries. |
| **Status** | **Active**, **Expired** (past its expiry date) or **Revoked**. |
| **Expires** | The expiry date, or "Never". |
| **Last used** | When the key was last used. By default this is updated at most every 5 minutes, so it can lag a little. |
| **Created** | When the key was created. |
| **Actions** | **Revoke…**, or "Revoked" with the date. |

#### Scopes

A key has no roles and never gets Owner-only actions, so no key can manage users, keys or notification
channels, accept a shrink or restart Sideload. Each admin scope grants **its own area plus read-only access to the admin views**, and nothing more.

| Scope | Help text in the dialog | What the server allows |
|---|---|---|
| `quota.high` | Higher rate limits on the public API. No admin access. | Higher public API rate limits only. |
| `admin.read` | Read-only admin access. No changes. | Read-only admin API. |
| `admin.operate` | Sources, discovery, jobs and incidents, plus read-only admin access. | Read, plus the operate actions for sources, discovery, jobs and incidents. |
| `admin.moderate` | Catalog moderation and reports, plus read-only admin access. | Read, plus catalog moderation and reports. |
| `admin.publish` | Generate, roll back and resume publications, plus read-only admin access. | Read, plus generating, rolling back and unpinning (resuming) publications. It does not include `admin.operate`. |
| `admin.settings` | Change settings, except those for sign-in, API keys and the shrink check, plus read-only admin access. | Read, plus saving and resetting settings, except those marked **Not by API key** on the Settings page. No restart. |

**Points to know**

- Scopes do not include one another. A key with only `admin.publish` cannot refresh sources or retry jobs. Tick
  `admin.operate` as well if the program needs both.
- A key with `admin.operate` cannot do moderation, even though a user with the Operator role can. To give a key
  everything an Operator can do, tick `admin.operate`, `admin.moderate` and `admin.publish`.
- The scopes of a key cannot be changed later. To add one, create a new key and revoke the old one.
- A key works only while the Owner who created it is **enabled and still an Owner**. It starts working again if that
  changes back.

#### Dialog: Create an API key

Intro: "The key is shown once, right after it is created. Only a hash is stored."

| Field | Rules |
|---|---|
| **Name** | Required, up to 100 characters. Who or what uses the key, for example "status dashboard". |
| **Scopes** | Tick at least one. Help: "Grant the fewest scopes that work. Scopes do not include one another. A key has no roles and can never do Owner-only actions (users, API keys, settings, notification channels, restarts)." |
| **Expires after (days)** | 1 to 3650, or leave empty for a key that does not expire. |
| **Reason** | Required. |

Press **Create key**. Then a second window opens, titled `API key "name" created`:

- A warning: **This is the only time this key is shown.** Sideload stores only a hash of it.
- The key itself in a box, with a **Copy** button.
- The key prefix, with the note that the prefix is not the key.
- A tick box **I have stored this key somewhere safe.** The **Close** button stays greyed out until you tick it. The
  window cannot be closed with Escape or by clicking outside.

When you close the window, the key is wiped from the page. Nobody can show it again. If it is lost, revoke it and
create a new one.

Audit entry `apikey.create` records the name, prefix, scopes and expiry date. Never the key.

**How a program uses the key:** it sends the key in the `X-Api-Key` request header, or as `Authorization: Bearer`
followed by the key. Keys start with `ihk_`.

#### Revoke… (dialog "Revoke API key *name*")

"Requests using the key with prefix *prefix* are rejected from now on." and "This cannot be undone; create a new key if
access is needed again." Press **Revoke key**.

The key stops working immediately and stays in the list as **Revoked** with the date. Audit entry `apikey.revoke`.

**Undo:** none. Create a new key and give it to the program.

You can also revoke a key that has already expired; that makes its status clear in the list. Expiry cannot be
extended: create a new key instead.

### Common tasks

**Add a new admin**

1. **Create user**. Enter a user name, a temporary password (twice), tick the role(s), give a reason.
2. Send the user name and password to the person privately.
3. They sign in and must choose their own password. Ask them to turn on two-factor sign-in afterwards.

**Someone lost their authenticator app**

1. Confirm the request through a channel you trust (a call, or in person).
2. Press **Reset two-factor…** on their row, give a reason, confirm.
3. Ask them to sign in with their password and set up two-factor again.

**Someone forgot their password, or is locked out after failed sign-ins**

1. Press **Reset password…** on their row and set a temporary password. This also clears the lockout.
2. Send it to them privately. They must change it at their next sign-in.

**Someone leaves the team**

1. Press **Disable…** on their row. Their sessions end within about a minute.
2. If they were an Owner, check the **API keys** list: keys they created stop working while they are disabled. Create
   replacement keys under another Owner's account before you disable them, if programs still need access.

**Give a monitoring tool read-only access**

1. **Create API key**, name it after the tool, tick only `admin.read`, choose an expiry such as 365 days.
2. Copy the key into the tool's secret store, tick **I have stored this key somewhere safe**, press **Close**.

**Rotate an API key**

1. Create a new key with the same scopes.
2. Put the new key into the program and check it works (**Last used** updates within about 5 minutes).
3. **Revoke…** the old key.

---

## 6.3 Audit log

### What the page is for

"Every administrative change, newest first." The audit log is the permanent record of who changed what, when and
why. Sideload only ever adds to it: no page, action or clean-up job edits or deletes audit entries, and the retention
settings do not apply to it.

### Who can see and use it

Every admin role (Owner, Operator, Moderator, Auditor) can open it. API keys with any `admin.*` scope can read it
through the API. Nobody can change it from the admin.

### Controls

| Control | What it does |
|---|---|
| **Reload** | Fetches the current page of entries again, with the current filters. On page 2 or later it reloads that same page; new entries appear on page 1, so press **Filter** or **Clear** to go back to the start. |
| **Actor** | Shows only entries by this actor. Exact match on the whole value (upper/lower case does not matter). |
| **Action (prefix, e.g. catalog.)** | Shows actions that **start with** what you type. `user.` lists every user action; `notification.channel.test` lists only test sends. |
| **Target type** | Exact match on the kind of thing changed. Type the raw name **without spaces**, for example `ApiKey`, `NotificationChannel`, `User`, `Setting`, `Source`. The table shows these with spaces ("Api Key", "Notification Channel"), but typing the spaced form finds nothing. |
| **Target ID** | Exact match on the id of the thing changed, for example a channel number, a user number, or a setting key. |
| **From (date)** | Entries from the start of this day. |
| **To (date, inclusive)** | Entries up to the end of this day. |
| **Filter** | Applies the filters and goes back to page 1. |
| **Clear** | Empties every filter and reloads from page 1. |
| **Previous** / **Next** | Move between pages of 50 entries. "Page *n*" shows where you are. |

The small text under the filters sums it up: "Actor, target type and target ID match exactly; action matches by
prefix. Dates are whole days in your time zone. Filters run on the server over the whole log."

"From" must not be after "To", or the server refuses the search. Filters can also be given in the page address, for
example `?action=user.&from=2026-12-01`; the boxes are filled from it when the page opens.

### Columns

| Column | What it shows |
|---|---|
| **When** | Date and time of the change, in your browser's time zone. Hover over it to see the exact time in UTC. |
| **Actor** | Who did it (see below). |
| **Action** | The action name, for example `user.update`. |
| **Target** | The kind of thing changed and its id, for example "Notification Channel #3". |
| **Reason** | The reason typed in the dialog. |
| **Change** | A folding **Before and after** panel with the recorded values before and after the change, when there are any. |

Actors are recorded as:

| Actor value | Meaning |
|---|---|
| a user name | A signed-in admin. |
| `apikey:` followed by a prefix | A program using an API key. Match the prefix with the **Key** column on **Users and API keys**. |
| `system` | Sideload itself, for example when discovery approves a source automatically. |
| `cli` | A command run on the server, such as unlocking a user from the command line. |

### What is recorded

| Action prefix | Examples | Written by |
|---|---|---|
| `notification.channel.` | `create`, `update`, `delete`, `test` | Notifications page |
| `user.` | `user.create`, `user.update` (roles, password reset, disable/enable), `user.mfa.reset` | Users and API keys page |
| `user.password_changed` | A user changed their own password | Your account page |
| `auth.mfa.` | `setup`, `enable`, `disable` | Two-factor sign-in page |
| `user.unlock` | A lockout cleared from the server command line | Server command line |
| `apikey.` | `create`, `revoke` | Users and API keys page |
| `settings.` and `system.restart` | `settings.update`, `settings.reset`, a restart requested from Settings | Settings page |
| `source.`, `candidate.`, `discovery.auto_approve` | Source create, update, refresh, bulk actions (`source.bulk.…`); approving or rejecting discovery candidates; `source.accept_shrink` (an Owner pressing "Accept the smaller document…" in a source panel, or the same admin API call) | Sources and Discovery queue pages, the admin API, and automatic approval |
| `catalog.`, `report.resolve` | Moderation actions, merges, splits, corrections | Catalog and Reports pages |
| `publication.` | `generate`, `rollback`, `unpin` | Publications page |
| `job.` | `retry`, `cancel` | Jobs page |
| `incident.resolve` | An incident resolved by hand | Incidents page |

**Not recorded:** signing in, failed sign-ins and signing out. Reading pages is not recorded either.

### What is never recorded

Sideload never writes these into the audit log (or the application logs):

- **Passwords.** A password reset shows only "password changed: true".
- **Two-factor secrets.** A two-factor reset shows only on/off flags.
- **API keys.** Only the name, prefix, scopes and expiry are kept.
- **Notification secrets.** A channel change shows only whether a secret is stored, when it was last updated and
  "secret changed". Not the token, the URL, its encrypted form or even its four-character hint.
- **Sensitive settings.** Their values are shown as hidden.

The one thing that can leak is text **you** type: the **Reason** is stored as written, and kept for good. The
notification dialogs refuse a reason that contains the secret you are entering, but no other dialog checks this.
Never put a password or token in a reason.

Very large before/after values are replaced by a note that they were too large to store.

### Common tasks

**Who changed this notification channel?**

1. Note the channel number on **Notifications** (for example `#3`).
2. On **Audit log**, set **Target type** to `NotificationChannel` and **Target ID** to `3`. Press **Filter**.

**Everything one person did last week**

1. Type their user name in **Actor**. Choose **From (date)** and **To (date, inclusive)**. Press **Filter**.

**All user and API key changes**

1. Type `user.` in **Action** and press **Filter**. Then type `apikey.` and press **Filter** again.

**What did an API key do?**

1. Find the key's prefix on **Users and API keys**.
2. On **Audit log**, type `apikey:` followed by the prefix in **Actor**. Press **Filter**.
