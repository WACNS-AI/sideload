# 1. Access: signing in, roles, your account and two-factor sign-in

This section covers how you get into the Sideload admin area and what happens to your session once you are in:

- the sign-in form, including the two-factor code step and the "choose a new password" flow;
- the four roles and a permissions matrix of every admin page and action, with the matching API key scopes;
- the parts of the admin shell that appear on every page (navigation, user menu, theme);
- the **Your account** page (change your password);
- the **Two-factor sign-in** page (set up, turn on, turn off);
- signing out, how long sessions last and what ends them;
- lockouts, and the `--unlock-user` recovery from the server.

All admin pages live under `/admin/` on the site (for example `/admin/account.html`). Every page works the same way:
it first checks your session ("Checking your session…"), then either shows the page, the sign-in form, or "You do not
have access to this page".

---

## 1.1 Signing in

### Where the form appears

There is no separate sign-in page. When you open any admin page without a valid session, the page content is replaced
by a card titled **Sign in to Sideload admin**. After a successful sign-in you land on the page you opened.

If the session check itself fails for another reason (server error, network problem), the page shows the error and a
**Try again** button that repeats the check.

### Controls on the sign-in form

| Control | What it does | Notes and pitfalls |
|---|---|---|
| **User name** | The account name. Leading and trailing spaces are removed. | The first account created by the system is always named `owner`. More than 100 characters is refused ("Invalid sign-in request"). |
| **Password** | The account password. | It is cleared after every attempt. More than 256 characters is refused ("Invalid sign-in request"). There is no "forgot password" link and no "remember me" option. |
| **Authentication code (only if two-factor sign-in is on)** | Always shown, and optional. Help text: "The current 6-digit code from your authenticator app. Leave it empty if two-factor sign-in is off for your account. If it is on and sign-in failed from this network, enter the code together with your password." | Spaces are removed before sending; an empty field sends no code. You may type the code on the first attempt together with the password; that saves the second step below and is **required** from a network the account is restricted on (see 1.9). An account without two-factor sign-in ignores a code. Each code can be used only once (see 1.7). The field is cleared after every attempt. |
| **Sign in** | Sends the user name, password and the code if one was typed. | Disabled while the request is running. |

The status line above the fields can show **"Your session has ended. Sign in again to continue."** (your session was
ended, see 1.8) or **"You have signed out."** (after **Sign out**).

### The two-factor step

The quickest way is to fill in **User name**, **Password** and **Authentication code** together and choose **Sign in**
once. If you leave the code empty:

1. Enter **User name** and **Password** and choose **Sign in**.
2. If the account has two-factor sign-in, the server answers that a code is needed. The form shows the blue message
   "Two-factor sign-in is on for this account. Enter the code from your authenticator app." and puts the cursor in
   the **Authentication code** field. This step does **not** count as a failed sign-in.
3. Type the current 6-digit code from your authenticator app and choose **Sign in** again. The password is sent again
   with the code, so leave it filled in. (The form clears the password field only after a failure that is not this
   step.)

After that answer, if you leave the code field empty the form says "Enter the code from your authenticator app."
without contacting the server. Before it, an empty code field is simply not sent.

From a network that recently had failed sign-ins while the account is restricted (1.9) the server never answers that a
code is needed: it says "Sign-in failed" to a password alone, even the right one. There you must enter the password
**and** the code in one attempt.

### Messages you can see

| Message | Meaning | What to do |
|---|---|---|
| Enter your user name and password. | A field is empty. Nothing was sent. | Fill both fields. |
| Sign-in failed. Check your user name and password. If two-factor sign-in is on for your account, enter the current code from your authenticator app together with your password. | Any of: unknown user name, wrong password, the account is disabled, your network is locked out of this account, or the account is restricted and this network needs a two-factor code sent with the password (see 1.9). The server gives the same answer for all of these on purpose. | Check the user name and password. If your account has two-factor sign-in, enter the password and a fresh code together. If you are sure they are right, read 1.9. |
| Two-factor sign-in is on for this account. Enter the code from your authenticator app. | Password correct, code needed. | Enter the code. |
| That code was not accepted. Wait for the next code and try again. | The code was wrong, too old, or already used. This counts as a failed sign-in. | Wait for your app to show a new code. |
| Too many requests (sometimes with "Try again in N seconds.") | The sign-in rate limit was reached (see below). | Wait. |
| Invalid sign-in request | The user name or password is far too long, or the user name is blank. | Correct the input. |
| HTTPS required | The page was opened over plain HTTP. Sign-in only works over HTTPS. | Use the `https://` address. |
| The server could not be reached / Check your connection and try again. | Network problem. | Retry. |

### Rate limit

Sign-in requests are limited to **10 per 15 minutes** from one client address (one IPv4 address, or one IPv6 /64 block).
The same budget is shared with **Change password** on Your account. Pitfalls:

- With two-factor sign-in, a sign-in uses **two** requests when the code field is left empty at first (password, then
  password plus code), and one request when the code is entered together with the password.
- The rate limit is separate from the lockout in 1.9. It answers "Too many requests", not "Sign-in failed".
- `--unlock-user` (1.9) does not lift it. It clears itself when the 15-minute window ends.

### What happens after a successful sign-in

- A session cookie is issued (see 1.8 for how long it lasts). The sign-in is written to the application log. It is
  **not** written to the audit log.
- **Last sign-in** on the Users and API keys page is updated.
- The sign-in failure counters for your account and your current network are cleared (see 1.9).
- If an owner chose your current password, you are sent to **Your account** to choose a new one first (see 1.2).
- If your roles do not allow the page you opened, you see **"You do not have access to this page"** with your roles
  and a **Go to …** button that opens the first page you are allowed to see.

---

## 1.2 "Choose a new password to continue" (must change password)

An account is marked **Must change password** when:

- an owner creates it on **Users and API keys** (**Create user**), or
- an owner resets its password with **Reset password…** on **Users and API keys** (another user's password only).

It is **not** marked when:

- the start-up process creates or re-arms the built-in `owner` account (whoever set the initial password already knows
  it; change it anyway after the first sign-in), or
- an owner resets their **own** password with **Reset password…** on the users page.

The **Users and API keys** page shows the yellow badge **Must change password** next to such accounts (tooltip: "Has to
choose a new password at the next sign-in").

What the marked user experiences:

1. They sign in normally (with the two-factor code if they have two-factor sign-in on; a password reset does not turn
   it off).
2. They are taken straight to **Your account**. A yellow banner says **"Choose a new password to continue"** and "An
   owner set your current password. Replace it with one only you know; until then the rest of the admin area is
   unavailable."
3. The side navigation is hidden. The user menu shows only the **Roles: …** line and **Sign out**. Opening any other
   admin page sends them back to Your account.
4. The server enforces this too: every admin action and every account action except reading their own details,
   changing their password and signing out is refused with "Choose a new password to continue". Two-factor setup is
   blocked as well; the account card says "Two-factor sign-in can be set up after you change your password."
5. After **Change password** succeeds, the mark is cleared, the banner disappears and the navigation comes back without
   signing in again.

API keys are never affected by this mark.

---

## 1.3 Roles

Every admin user has zero or more of four roles. Roles are assigned by an owner on **Users and API keys** (**Create
user**, **Roles…**).

| Role | Intended for | Help text shown in the UI |
|---|---|---|
| **Owner** | The site owner. Can do everything, including users, API keys, settings, notification channels, proxies, GitHub tokens, Telegram and restarts. | "Everything, including users, API keys, settings, notification channels, proxies, GitHub tokens, Telegram and restarts." |
| **Operator** | Day-to-day running: sources, discovery, jobs, incidents, publications, and also catalog moderation and reports. | "Sources, discovery, jobs, incidents and publications, plus catalog moderation and reports. Not the Owner-only areas." |
| **Moderator** | Catalog moderation and reports only. Can read the other operational pages. | "Catalog moderation and reports, plus read-only access to the other admin pages except Users and API keys." |
| **Auditor** | Read-only. | "Read-only access to the admin pages, except Catalog and Users and API keys." |

Points to know:

- **Owner satisfies every permission.** An owner does not also need the other roles.
- A user can hold several roles; they get the union of what each allows.
- The admin pages require at least one role when you create a user or change roles. A user with no roles (possible
  only through the API) can still sign in, but sees only **Your account** and **Two-factor sign-in**.
- An Auditor cannot open the **Catalog** page or **Users and API keys** (see the matrix); the help text says so.
- At least one enabled Owner must always remain. The server refuses a role change or disable that would leave none
  ("At least one enabled Owner must remain").
- A role change does not sign the user out. It reaches their session within about a minute (1.8). Their navigation and
  user menu update the next time they load a page.

### How access is decided

There are two layers:

1. **Page visibility (the browser).** The side navigation shows a page only if your roles allow it. Opening a hidden
   page by its address shows "You do not have access to this page". Inside a page, buttons you may not use are not
   shown at all (for example a Moderator sees no **Approve…** button in the Discovery queue).
2. **The server.** Every action is checked again on the server, whatever the page shows. If something slips through,
   the server answers "Your role does not allow this" and the page shows "Ask an owner if you need this permission."

The server has six permission levels. The matrix below uses them:

| Permission | Who has it (users) | Which API key scope grants it |
|---|---|---|
| read | Owner, Operator, Moderator, Auditor | any admin scope: `admin.read`, `admin.operate`, `admin.moderate`, `admin.publish` or `admin.settings` |
| operate | Owner, Operator | `admin.operate` only |
| moderate | Owner, Operator, Moderator | `admin.moderate` only |
| publish | Owner, Operator | `admin.publish` only |
| settings | Owner | `admin.settings` only, and not for a setting marked **Not by API key** |
| owner | Owner | none: no API key can ever do owner actions |

### Permissions matrix: pages

"Yes" means the page appears in the navigation and opens. "No" means it is hidden and opening it shows "You do not
have access to this page".

| Page (navigation label) | Address | Owner | Operator | Moderator | Auditor |
|---|---|---|---|---|---|
| Overview | `/admin/index.html` | Yes | Yes | Yes | Yes |
| Sources | `/admin/sources.html` | Yes | Yes | Yes | Yes |
| Discovery queue | `/admin/discovery.html` | Yes | Yes | Yes | Yes |
| Catalog | `/admin/catalog.html` | Yes | Yes | Yes | **No** |
| Reports | `/admin/reports.html` | Yes | Yes | Yes | Yes |
| Download health | `/admin/downloads.html` | Yes | Yes | Yes | Yes |
| App files | `/admin/files.html` | Yes | Yes | Yes | Yes |
| Publications | `/admin/publications.html` | Yes | Yes | Yes | Yes |
| Jobs | `/admin/jobs.html` | Yes | Yes | Yes | Yes |
| Notifications | `/admin/notifications.html` | Yes | Yes | Yes | Yes |
| Proxies and tokens | `/admin/proxies.html` | Yes | Yes | Yes | Yes |
| Incidents | `/admin/incidents.html` | Yes | Yes | Yes | Yes |
| Audit log | `/admin/audit.html` | Yes | Yes | Yes | Yes |
| Backups | `/admin/backups.html` | Yes | Yes | Yes | Yes |
| Settings | `/admin/settings.html` | Yes | Yes | Yes | Yes |
| Users and API keys | `/admin/users.html` | Yes | **No** | **No** | **No** |
| Your account | `/admin/account.html` | Yes | Yes | Yes | Yes |
| Two-factor sign-in | `/admin/mfa.html` | Yes | Yes | Yes | Yes |

API keys cannot open any admin page: the admin pages work only with a signed-in session.

### Permissions matrix: actions

"View" means reading the page, its lists, filters, details and the **Reload** button. Each action button is shown only
to the roles marked "Yes"; the others do not see it.

| Page | Action (exact label) | Permission | Owner | Operator | Moderator | Auditor | API key scope |
|---|---|---|---|---|---|---|---|
| Overview | View | read | Yes | Yes | Yes | Yes | any admin scope |
| Sources | View list, details and history | read | Yes | Yes | Yes | Yes | any admin scope |
| Sources | **Add source** | operate | Yes | Yes | No | No | `admin.operate` |
| Sources | Row checkboxes, **Preview and apply…** (bulk Enable, Disable, Quarantine, Retire, Refresh now, Set rights, Set trust, Set visibility), **Clear selection** | operate | Yes | Yes | No | No | `admin.operate` |
| Sources | **Refresh now** (one source) | operate | Yes | Yes | No | No | `admin.operate` |
| Sources | **Accept the smaller document…** (source panel, after a suspicious shrink) | owner | Yes | No | No | No | none |
| Sources | Edit form of a source, **Save changes** | operate | Yes | Yes | No | No | `admin.operate` |
| Discovery queue | View | read | Yes | Yes | Yes | Yes | any admin scope |
| Discovery queue | **Approve…**, **Reject…** | operate | Yes | Yes | No | No | `admin.operate` |
| Catalog | Search, open an application | moderate (page) | Yes | Yes | Yes | No | any admin scope (reading an application through the API needs only read) |
| Catalog | **Correct metadata…**, **Merge into…**, **Unmerge…**, **Split variants…**, **Moderate…**, **Edit** (variant), **Moderate** (variant), **Moderate source**, the moderation form (**Review…**, **Apply**) | moderate | Yes | Yes | Yes | No | `admin.moderate` |
| Reports | View | read | Yes | Yes | Yes | Yes | any admin scope |
| Reports | **Resolve…**; the target link that opens the moderation form | moderate | Yes | Yes | Yes | No | `admin.moderate` |
| Download health | View | read | Yes | Yes | Yes | Yes | any admin scope |
| Publications | View, **Files** | read | Yes | Yes | Yes | Yes | any admin scope |
| Publications | **Generate now**, **Roll back…**, **Resume automatic publishing…** | publish | Yes | Yes | No | No | `admin.publish` |
| Jobs | View | read | Yes | Yes | Yes | Yes | any admin scope |
| Jobs | **Retry…**, **Cancel…** | operate | Yes | Yes | No | No | `admin.operate` |
| Notifications | View channels | read | Yes | Yes | Yes | Yes | any admin scope |
| Notifications | **Add channel**, **Send test message…**, **Edit…**, **Replace secret…**, **Disable…**, **Enable…**, **Delete…** | owner | Yes | No | No | No | none |
| Proxies and tokens | View | read | Yes | Yes | Yes | Yes | any admin scope |
| Proxies and tokens | **Add token**, **Check…**, **Add proxies**, **Check all**, **Remove not working**, **Stop**, **Remove all**, **Remove…** | owner | Yes | No | No | No | none |
| Incidents | View | read | Yes | Yes | Yes | Yes | any admin scope |
| Incidents | **Resolve…** | operate | Yes | Yes | No | No | `admin.operate` |
| Audit log | View, **Filter**, **Clear** | read | Yes | Yes | Yes | Yes | any admin scope |
| Backups | View | read | Yes | Yes | Yes | Yes | any admin scope |
| Settings | View, **Expand all**, **Collapse all** | read | Yes | Yes | Yes | Yes | any admin scope |
| Settings | **Save**, **Reset to default** | settings | Yes | No | No | No | `admin.settings`, except settings marked **Not by API key** |
| Settings | **Restart Sideload now** | owner | Yes | No | No | No | none |
| Users and API keys | Everything: view users and keys, **Create user**, **Roles…**, **Reset password…**, **Reset two-factor…**, **Enable…**, **Disable…**, **Create API key**, **Revoke…** | owner | Yes | No | No | No | none |
| Your account | View, **Change password** | signed-in user | Yes | Yes | Yes | Yes | none (keys are refused) |
| Two-factor sign-in | **Set up an authenticator app**, **Turn on two-factor sign-in**, **Turn off two-factor sign-in…** | signed-in user | Yes | Yes | Yes | Yes | none (keys are refused) |

One server action has no button in the admin pages and is available only through the API:

| API action | Permission | API key scope |
|---|---|---|
| Compare two publications (`GET /api/v1/admin/publications/compare`) | read | any admin scope |

Pages where a non-permitted user sees a hint instead of a button:

- **Publications**, pinned banner: "An owner or operator can resume automatic publishing."
- **Settings**, restart banner: "An owner can restart Sideload from this page."

### API key scopes

API keys are created by owners on **Users and API keys** (**Create API key**). A key is sent with each API request
(in the `X-Api-Key` header or as `Authorization: Bearer …`). Keys are authorized **only by their scopes**; they never
carry a role.

| Scope | What the server allows (the help text in the Create API key dialog says the same) |
|---|---|
| `quota.high` | Higher rate limits on the public API. **No admin access at all.** |
| `admin.read` | Read every admin endpoint that needs the read permission. Not users, API keys or anything Owner-only. |
| `admin.operate` | Read, plus the operate actions in the matrix (sources, discovery approval, jobs, incidents). **Not** moderation and **not** publishing. |
| `admin.moderate` | Read, plus the moderate actions (catalog moderation and corrections, resolving reports). |
| `admin.publish` | Read, plus the publish actions (generate, roll back, resume automatic publishing). **Not** the operate actions. |
| `admin.settings` | Read, plus saving and resetting settings. **Not** the settings marked **Not by API key** (sign-in, API keys and the shrink check), and **not** a restart. |

Points to know:

- Scopes never include one another. `admin.publish` allows only publishing plus read; a key that must also refresh
  sources or retry jobs needs `admin.operate` as well. The dialog help says each scope's own actions "plus read-only
  admin access", and nothing more.
- Unlike the Operator role, `admin.operate` does not include moderation or publishing. Give a key each scope it needs.
- No key can do anything that needs the Owner permission (notification channel changes, users and
  keys, proxies, GitHub tokens, the Telegram account, restart, accept-shrink).
- A key cannot change a password or manage two-factor sign-in (refused with "Only signed-in users can change their
  password" or "MFA is managed by signed-in users only").
- A key stops working at once if it is revoked or has expired, **or if the owner who created it is disabled, deleted
  or loses the Owner role**. Re-enabling that owner, or giving the role back, makes the key work again (unless it was
  revoked or has expired).
- Keys are not affected by sign-out, password changes or the "must change password" mark.

---

## 1.4 The admin shell (on every page)

| Control | What it does | Changes in the system | Pitfalls |
|---|---|---|---|
| **Skip to main content** (keyboard link) | Jumps to the page content. | None. | |
| **Open navigation** (menu button, small screens only) | Opens the side navigation. | None. | Hidden while you must change your password. |
| **Sideload admin** (brand link) | Opens **Overview**. | None. | A user without the read permission (no roles) gets "You do not have access to this page". |
| **Color theme** select: **System theme**, **Light theme**, **Dark theme** | Changes the colours of the admin pages. | Stored only in this browser. | Does not follow you to another browser or device. |
| Side navigation (**Admin sections**) | Links to the pages your roles allow (see the page matrix). | None. | Hidden completely while you must change your password. Built when the page loads, so a role change shows after you reload. |
| User menu button (shows your user name) | Opens the user menu. | None. | |
| **Roles: …** (menu text) | Shows your roles as of the last page load, or "none". | None. | Reload after an owner changes your roles. |
| **Your account** (menu) | Opens `/admin/account.html`. | None. | Hidden while you must change your password (you are already there). |
| **Two-factor sign-in (on)** / **(off)** (menu) | Opens `/admin/mfa.html`; shows whether two-factor sign-in is on. | None. | Hidden while you must change your password. |
| **Sign out** (menu) | Signs you out. | See 1.7: ends **all** your sessions. | |

Error boxes on any page may end with **Reference: …**. Quote that reference when reporting a problem; it lets the
server log entry be found.

---

## 1.5 Your account (`/admin/account.html`)

**Purpose:** see your own sign-in details and change your own password.

**Who can use it:** every signed-in user, whatever their roles (including a user with no roles). API keys cannot.

Page heading **Your account**, lead text "Your sign-in details: change your password and manage two-factor sign-in."

### Banner

Only while your account is marked **Must change password**: **"Choose a new password to continue"** (see 1.2). The
password form then gets the keyboard focus.

### Card "Sign-in details"

| Item | What it shows |
|---|---|
| **User name** | Your user name. You cannot change it. |
| **Roles** | Your roles, or "none". Read-only; only an owner can change roles. |
| **Two-factor sign-in** | **On** or **Off**. |
| Link **Set up two-factor sign-in** / **Manage two-factor sign-in** | Opens the Two-factor sign-in page. While you must change your password the card shows "Two-factor sign-in can be set up after you change your password." instead. |

### Card "Change password"

Text: "Changing your password signs you out everywhere else; this session stays signed in."

| Field or button | What it does | Checks and pitfalls |
|---|---|---|
| **Current password** | Proves it is you. | A wrong current password counts as a failed sign-in toward the lockout (1.9). The field is cleared and shows "Your current password is not correct." |
| **New password** | Your new password. Help: "At least 12 characters, not your user name and not your current password. A long passphrase is best." | Rules (the only rules): 12 to 256 characters; not only spaces; not your user name (ignoring case); not the same as your current password. There is no rule about digits or symbols. |
| **Repeat the new password** | Must match **New password**. | "The passwords do not match." |
| **Code from your authenticator app** | Shown only when two-factor sign-in is on. Help: "Two-factor sign-in is on, so a current 6-digit code is needed too." | Each code works once. If you just signed in with a code, wait for the next one. A wrong code counts toward the lockout. Error: "That code was not accepted. Enter a current code from your authenticator app; each code works once." |
| **Change password** | Sends the change. | Uses the same 10-per-15-minutes budget as sign-in. |

The form checks the rules in the browser first ("Enter your current password.", "Use at least 12 characters.",
"Use at most 256 characters.", "The password must not be only spaces.", "The password must not be your user name.",
"The new password must be different from your current password.", "Enter the 6-digit code shown in your app.").
Nothing is sent until these pass. The server checks again and decides.

If the server refuses the new password as too weak, the message appears under **New password**. In that case the
two-factor code was not used up, so you can fix the password and send the same code again while it is still valid.

**What a successful change does:**

- Replaces your password.
- Ends **every other session** of yours within about a minute (other browsers, other devices). This browser stays
  signed in; its session keeps its original 24-hour limit (1.8).
- Clears the **Must change password** mark.
- Clears your sign-in failure counters and network locks on every network (1.9).
- Writes the audit entry **`user.password_changed`** (no password is ever recorded).
- Shows "Password changed. Other sessions are signed out."

**Undo:** none. Change it again if needed.

**If your session was already ended** (for example an owner reset your password a moment ago, or you signed out in
another browser), the change is refused, this browser is signed out and the sign-in form appears.

---

## 1.6 Two-factor sign-in (`/admin/mfa.html`)

**Purpose:** protect your account with a time-based one-time code (TOTP) from an authenticator app, in addition to
your password.

**Who can use it:** every signed-in user, for their own account only. API keys cannot. While you must change your
password, this page cannot be used.

Page heading **Two-factor sign-in**, lead text "Protect your admin account with a time-based one-time code (TOTP) from
an authenticator app."

How the codes work: 6 digits, a new code every 30 seconds, standard TOTP (SHA-1). The code before and after the
current one is also accepted, to allow for a slightly wrong phone clock. A code is accepted only once: after a code
was used, only a newer code works. There is no QR code and there are no backup or recovery codes.

### When two-factor sign-in is off

The card shows the badge **Two-factor sign-in: Off** and "Only your password protects this account. Admin accounts
should use two-factor sign-in."

**Set up an authenticator app** opens a dialog:

| Dialog control | What it does |
|---|---|
| Title **Set up an authenticator app**; intro "Enter your current password. A new authenticator secret is created for this account and shown once on this page." | |
| **Current password** | Re-checks your password. A wrong password shows "Password is incorrect" and counts toward the lockout. |
| **Cancel** | Closes the dialog. Nothing changes. |
| **Continue** | Creates a new secret for your account and shows it (step 1 below). Writes the audit entry **`auth.mfa.setup`**. Two-factor sign-in is still **off** at this point. |

The card then shows two steps:

**1. Add Sideload to your authenticator app** — "Open the otpauth link with your authenticator app, or type the secret
into it manually. Keep these values private; anyone who has them can create your codes."

| Control | What it does |
|---|---|
| **otpauth URI** + **Copy** | The full setup link (includes the secret, the issuer name and your user name). Copy it into an app that accepts otpauth links. |
| **Secret** + **Copy** | The secret alone, for typing into the app by hand. |

The name your app shows for the entry is the **Authenticator app issuer** from the Settings page (default "Sideload by
WACNS"), followed by your user name. Changing that setting affects only new setups, and only after a restart.

**2. Confirm with a code**

| Control | What it does | Pitfalls |
|---|---|---|
| **Code from the app** | Help: "Enter the current 6-digit code to prove the app is set up." | The browser accepts 6 to 8 digits; anything else shows "Enter the 6-digit code shown in your app." |
| **Turn on two-factor sign-in** | Turns two-factor sign-in on with the secret shown above. | A wrong code shows "Invalid code" (this does not count toward the lockout). |
| **Cancel** | Leaves the setup and returns to the "Off" card. | Two-factor sign-in stays off. The secret you added to your app will not be used; delete that entry from your app. |

**What turning it on does:**

- From now on every sign-in asks for a code.
- Ends **every other session** of yours within about a minute. This browser stays signed in.
- Writes the audit entry **`auth.mfa.enable`**.
- Shows "Two-factor sign-in is on." and the user menu changes to **Two-factor sign-in (on)**.

Pitfalls during setup:

- The page keeps your password in memory only between **Continue** and **Turn on two-factor sign-in**. If you reload or
  leave the page in between, start again. Starting again creates a **new** secret and the old one stops being
  usable; remove the old entry from your app so you do not type codes from the wrong one.
- If an owner reset your two-factor sign-in while you were in the middle of setup, **Turn on** fails with "No MFA
  setup in progress". Start again.

### When two-factor sign-in is on

The card shows the badge **Two-factor sign-in: Enabled** and "You are asked for a code from your authenticator app
every time you sign in."

**Turn off two-factor sign-in…** opens a red dialog:

| Dialog control | What it does |
|---|---|
| Title **Turn off two-factor sign-in**; "After this, only your password protects this admin account." | |
| **Password** | Your current password. |
| **Code from the app** | A current code. Must be one you have not used yet. |
| **Cancel** | Nothing changes. |
| **Turn off** | Turns two-factor sign-in off. |

A wrong password or code shows "Password or code is incorrect" and counts toward the lockout.

**What turning it off does:** removes your authenticator secret, ends every other session of yours within about a
minute (this browser stays signed in), writes **`auth.mfa.disable`** to the audit log and shows "Two-factor sign-in is
off." **Undo:** set it up again (a new secret; the old app entry no longer works).

### Lost your authenticator?

You cannot turn two-factor sign-in off without a code. Another Owner can use **Reset two-factor…** on **Users and API
keys** (audited as `user.mfa.reset`; it ends all your sessions). An owner cannot reset their own two-factor sign-in
there. If no other Owner can sign in, follow "Lost authenticator or lost key ring" in `docs/runbooks.md`.

---

## 1.7 Signing out

**Sign out** in the user menu ends your session.

What it really does:

- This browser is signed out at once and shows the sign-in form with "You have signed out."
- **All your other sessions also end** (other browsers, other devices), each at its next request after up to about a
  minute. Sign out on your laptop and your phone session ends too.
- It is recorded in the application log, **not** in the audit log.
- API keys are not affected.

Pitfall: if the server cannot be reached, the page still shows "You have signed out." but the server may not have
ended anything. Reload the page to check.

---

## 1.8 Sessions: how long they last and what ends them

- The sign-in cookie is not stored as a persistent cookie, so it normally goes away when the browser is closed.
- A session ends after **about 8 hours without use**.
- A session ends **24 hours after sign-in** however actively it is used. Changing your password or turning two-factor
  sign-in on or off does not restart this clock.
- Each session is re-checked against the database **about once a minute** (at its next request after that). This is
  when changes made elsewhere reach it.

The 8-hour idle limit is fixed. The 24-hour limit and the one-minute re-check are set in the server configuration.
None of them is on the Settings page.

| Event | This browser | Your other sessions |
|---|---|---|
| You choose **Sign out** | Ends now | End within about a minute |
| You change your password on **Your account** | Stays signed in | End within about a minute |
| You turn two-factor sign-in on or off | Stays signed in | End within about a minute |
| You choose **Continue** in two-factor setup (not yet turned on) | No change | No change |
| An owner uses **Reset password…** on you | Ends within about a minute | End within about a minute |
| An owner resets their **own** password on the users page | Ends within about a minute (sign in again with the new password) | End within about a minute |
| An owner uses **Reset two-factor…** on you | Ends within about a minute | End within about a minute |
| An owner disables your account | Ends within about a minute | End within about a minute |
| An owner changes your roles | Stays signed in; new roles apply within about a minute; reload to update the navigation | Same |
| About 8 hours without use | Ends | Each on its own clock |
| 24 hours after that session's sign-in | Ends | Each on its own clock |

When a session ends while a page is open, the next action shows the sign-in form with "Your session has ended. Sign
in again to continue."

---

## 1.9 Lockouts and recovery

### How the lockout works

Failed attempts are counted **per account and per client network**. A network here is an IPv4 /24 (the first three
parts of the address) or an IPv6 /64. Only the network prefix is stored, never the full address.

1. **Network lock.** After **5 failures in a row** from one network, that network is locked out of that account for
   **15 minutes**. Each further failure after a lock ends doubles the lock (30 minutes, 1 hour, …), up to **24
   hours**. Other networks are not affected, so someone guessing your password from elsewhere locks out only their own
   network.
2. **Account-wide restriction.** If the account collects **20 failures across all networks within 24 hours**, it is
   restricted for 24 hours after the latest failure. While restricted, a network that has failed recently and has not
   signed in successfully in the last 90 days must give the password **and** a two-factor code. An account without
   two-factor sign-in cannot sign in from such a network until the restriction ends. Networks you signed in from in
   the last 90 days, and networks with no recent failures, are not affected.
   From such a network the server never answers "code needed" (that would tell an attacker the password was right):
   a password alone, even the right one, gets "Sign-in failed" and is not counted. On the sign-in form, enter the
   password **and** the current code in the **Authentication code** field together, then choose **Sign in**. A wrong
   code there also gets "Sign-in failed" and counts as a failure. Without two-factor sign-in, use a network you signed
   in from before, wait for the restriction to end, or use the recovery paths below.
3. **Decay.** A counter restarts when its previous failure is more than 24 hours old.

What counts as a failure:

- a wrong password or wrong code at sign-in;
- a wrong current password or wrong code on **Your account**;
- a wrong password in **Set up an authenticator app** or when turning two-factor sign-in on;
- a wrong password or code in **Turn off two-factor sign-in**.

What does not count: the "code needed" step at sign-in, a wrong code when turning two-factor sign-in **on**, and
attempts refused because of an existing lock.

What clears the counters:

- a successful sign-in clears the account-wide counter and the counter of the network you signed in from (not other
  networks);
- changing your own password, or an owner's **Reset password…**, clears the counters and locks on every network;
- `--unlock-user` (below).

Pitfalls:

- The sign-in form never says "locked". It says "Sign-in failed. Check your user name and password. …" for a locked
  network too, and for a restricted network when the code was not entered with the password.
- A locked network is also refused on **Your account** and the two-factor page: you see "Your current password is not
  correct", "Password is incorrect" or "Password or code is incorrect" even with the right password.
- An owner's **Reset two-factor…** does not clear locks.
- If the server does not see real visitor addresses (for example a reverse proxy that is not trusted in the server
  configuration), every visitor counts as the same network. Then one person's failures lock everyone out of that
  account.
- The "Too many requests" rate limit (1.1) is a separate mechanism.

### Getting back in

| Situation | What to do |
|---|---|
| You are locked out, another network is available | Sign in from another network (for example a phone hotspot), or wait for the lock to end. |
| Another Owner can sign in | They use **Reset password…** on **Users and API keys**. This clears your locks; you must then choose a new password (1.2). |
| You lost your password | Same: an Owner uses **Reset password…**. Confirm who is asking through a channel you trust. |
| You lost your authenticator | Another Owner uses **Reset two-factor…** (1.6). If your network was also locked, unlock it as below. |
| Nobody who could help can sign in (typically the only Owner is locked out) | Run `--unlock-user` on the server (below). |
| No Owner can sign in at all and the password or authenticator is lost | Follow "Lost authenticator or lost key ring", step 2, in `docs/runbooks.md` (the built-in `owner` account is re-armed from the configured initial password when no Owner exists; this also turns off its two-factor sign-in). |

### `--unlock-user` (server command line)

This is the out-of-band way back in when every administrator is locked out. Someone with shell access to the server
runs the application's migrate service with `--unlock-user <user name>` instead of its normal arguments. The exact
command is in `docs/runbooks.md`, section "Locked out of the admin UI". It works whether the web application is
running or not; it does not migrate anything or start a web server.

What it does, in one transaction:

- clears the account's failure counter and account-wide restriction;
- deletes all of the account's per-network records: every lock, every counter, and with them the "known network"
  marks (no network counts as known again until you next sign in successfully from it);
- writes the audit entry **`user.unlock`** with actor **`cli`** and the before and after counts.

What it does **not** do: it does not enable a disabled account, does not change the password, does not touch two-factor
sign-in, does not end or restore sessions, and does not lift the "Too many requests" rate limit.

Exit codes: **0** unlocked; **1** no user has that name (or the database could not be reached; see the log line);
**2** the user name is missing.

Afterwards, find out why it happened. If the failures were not yours, someone is guessing the password: change it,
turn on two-factor sign-in, and check the **Audit log**.

---

## 1.10 Common tasks

### Sign in for the first time as the built-in owner

1. Open `/admin/index.html` and sign in as `owner` with the initial password set during deployment.
2. Open **Your account** from the user menu. Change the password (the built-in account is not forced to, but should).
3. Open **Two-factor sign-in** and set it up (next task).
4. Create named accounts for everyone else on **Users and API keys** rather than sharing `owner`.

### Turn on two-factor sign-in

1. User menu → **Two-factor sign-in (off)**.
2. **Set up an authenticator app** → enter **Current password** → **Continue**.
3. In your authenticator app, add an entry from the **otpauth URI** or type the **Secret** (use **Copy**).
4. Type the current code from the app into **Code from the app** → **Turn on two-factor sign-in**.
5. Check that the badge reads **Two-factor sign-in: Enabled**. Your other sessions end within about a minute.

### Change your password

1. User menu → **Your account**.
2. Fill **Current password**, **New password**, **Repeat the new password** and, if shown, **Code from your
   authenticator app** (a fresh code, not the one you just signed in with).
3. **Change password**. Other devices will need to sign in again.

### Help a user who lost their password (Owner)

1. Confirm the request through a channel you trust.
2. **Users and API keys** → the user's **Reset password…** → enter a temporary password and a reason.
3. Give them the temporary password privately. At their next sign-in they must choose their own (1.2).
4. Check the **Audit log** for `user.update` (your reset) and later `user.password_changed` (their change).

### Give someone read-only access (Owner)

1. **Users and API keys** → **Create user** → choose only **Auditor**.
2. Give them the initial password privately. They must replace it at the first sign-in.
3. Remember that an Auditor cannot open **Catalog**.

### Create an API key for an automated tool (Owner)

1. Decide the smallest set of scopes (1.3). Remember `admin.publish` does not include `admin.operate`.
2. **Users and API keys** → **Create API key** → name, scopes, optional expiry, reason → **Create key**.
3. Copy the key from the dialog at once; it is shown only once.

### You think someone else is using your account

1. **Sign out**. This ends all your sessions everywhere within about a minute.
2. Sign in again and change your password on **Your account** (this also ends all other sessions).
3. Turn on two-factor sign-in if it is off.
4. Ask an owner to check the **Audit log** for actions under your name.

---

## 1.11 Audit entries from this section

| Action | Written when | Actor |
|---|---|---|
| `user.password_changed` | You change your own password on **Your account**. | you |
| `auth.mfa.setup` | You choose **Continue** in **Set up an authenticator app** (even if you never finish). | you |
| `auth.mfa.enable` | You turn two-factor sign-in on. | you |
| `auth.mfa.disable` | You turn two-factor sign-in off. | you |
| `user.mfa.reset` | An owner uses **Reset two-factor…** on a user. | the owner |
| `user.update` | An owner changes roles, resets a password, enables or disables a user. | the owner |
| `user.unlock` | Someone runs `--unlock-user` on the server. | `cli` |

Sign-in, failed sign-ins, lockouts and sign-out are written to the application log only (by user id, never with the
password or the client address). They do not appear in the **Audit log**.
