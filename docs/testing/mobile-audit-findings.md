# Phone layout audit: findings

Started 2026-12-18 after the owner reported that on their phone some dialogs hide their buttons. The first pass
(2026-12-18) was a static review of the CSS and dialog code. The second pass (2026-12-19) drove the app in a browser
and fixed what it confirmed.

## How the second pass was run

- The app ran locally (`dotnet run --project src/IPAHub.Host`, Development) on a throwaway MySQL database
  (`kingshot_test_ipahub_mobile_*`, dropped afterwards), never against production. It was seeded through the real
  catalog writer with long names: 6 sources (one name of 120 characters, one with an unbroken 70-letter word),
  48 apps (one with 20 versions), 6 reports, 6 incidents, 6 discovery candidates, a Discord notification channel and
  an API key.
- A Playwright script (Chromium, mobile emulation: `isMobile`, touch, device scale 2) visited all 20 public page
  routes (including two app and two source pages) and all 16 admin pages signed in as the test owner, at 320×568,
  360×640, 375×667, 390×844, 412×915, landscape 667×375 and 844×390, and tablet 768×1024. On each page it opened the
  menus and clicked every button in the page content (and, inside the source panel, every panel button), and for each
  dialog or panel that opened it checked:
  - every footer button is inside the visible area and is what the browser hits at its centre
    (`elementFromPoint`); if not, whether scrolling brings it into view;
  - the same with the **keyboard simulated two ways** while the Reason box (or the last text field) has focus:
    *overlay* (as iOS Safari: the page keeps its size and only `window.visualViewport` shrinks to 55 %; a stand-in
    `visualViewport` is installed before the page's scripts run) and *resize* (as Chrome on Android with
    `interactive-widget=resizes-content`: the viewport itself is cut to 55 %);
  - sideways overflow of the page and of dialog bodies, tables wider than the screen without a scroll wrapper, and tap
    targets under 44 px (and under 24 px, the WCAG 2.5.8 minimum).
- 38 dialogs were checked per viewport: the report dialog (app and download links, source), Add source, the source
  panel and its Edit source form, Refresh, Approve and Reject candidate, Resolve report, Resolve incident, Cancel job,
  Generate publication, Add / Edit / Send test / Replace secret / Disable / Delete notification channel, Create user,
  Roles, Reset password, Create API key, Revoke key, the one-time API key dialog and MFA setup.
- Before the fixes, 360×640: 35 of 35 dialogs failed the overlay-keyboard check, 5 public pages overflowed sideways.
  After the fixes: 0 failures at every phone size, portrait and landscape (details below). Screenshots of failures were
  kept in an untracked scratch folder.

## Findings

| # | Severity | Status | What was found | Fix |
|---|---|---|---|---|
| F1 | High (the reported problem) | **Confirmed, fixed** | With the keyboard over the page (iOS Safari, and Chrome's default), every admin dialog and the public report dialog kept its full-screen height: Save / Confirm / Cancel sat at 586–624 px while only 352 px were visible, so they were behind the keyboard and could not be scrolled into view (35 of 35 dialogs at 360×640). With a resizing keyboard the footers stayed visible. | `interactive-widget=resizes-content` in the viewport tag of all 34 pages (Chrome on Android resizes the page). New `shared/js/visual-viewport.js` (loaded on every page, no inline script) sets `--ih-vvh`/`--ih-vvt` and `.ih-vv-shrunk` on `<html>` while `visualViewport` is smaller than the page and keeps the focused field of a dialog in view; new `shared/css/dialogs.css` sizes `.modal` to `100dvh` (fallback `100%`) and, while shrunk, to the visible area, and does the same for side panels. Footers of full-screen dialogs get `env(safe-area-inset-bottom)` padding. After: 0 of 38 fail at 320, 360, 375, 390, 412 px and landscape 844×390, and 0 of 34 admin dialogs on a 768×1024 tablet. |
| F2 | Medium | **Confirmed, fixed** | The one-time API key dialog was `modal-lg` only: on a phone the whole modal scrolled and the "I have stored this key" box and Close sat at the bottom of the body. | `modal-dialog-scrollable modal-fullscreen-sm-down`; the confirmation checkbox moved into the footer next to Close, so both stay in view. |
| F3 | Medium | **Confirmed, fixed** | Public report dialog: not scrollable, and its `<form>` sat between `.modal-content` and the body, so even with `modal-dialog-scrollable` the body could not scroll. With the keyboard open Cancel and Send report were at 598–636 px with 352 px visible. A long source name in "Reporting: …" also widened the dialog to 471 px on a 360 px screen. | The form is now the `.modal-content` (header, body, footer inside it) and the dialog is `modal-dialog-scrollable`. Dialog and panel bodies use `overflow-wrap: break-word`. |
| F4 | Low | Fixed (not separately measurable in Chromium) | `100vh` page heights. | `min-height: 100dvh` after the `100vh` line in `site.css` and `admin.css`, also for the admin layout and sidebar heights. |
| F5 | Low | Left as is | The viewport tag has no `viewport-fit=cover`, so `env(safe-area-inset-bottom)` is 0. Harmless: without it the page never extends under the iPhone home indicator. | Not changed: adding `viewport-fit=cover` needs testing on a real iPhone (notch in landscape). The new footer padding already uses the inset if it is ever enabled. |
| F6 | To check | **Ruled out** | No admin or public table is wider than the screen without a scroll wrapper at 320–412 px; no admin page overflows sideways. | None needed. |
| F7 | Medium | **Confirmed, fixed** | The source panel's Edit source form ends about 1,400–2,400 px down the panel; Save changes is reachable only by scrolling, and with the keyboard open it was behind the keyboard. | Save changes sits in a sticky footer at the bottom of the panel while the form is in view (`.ih-form-actions-sticky`), and the panel shrinks with the keyboard (F1). With the Reason box focused and the keyboard open, Save is now visible at every phone size. Without focus it is still below the fold when the panel opens (by design: the details come first). |
| N1 | Medium | **New, fixed** | Long unbroken app or source names (a 70-letter word) widened the page sideways: app cards 811 px wide on a 360 px screen on Explore, the category pages and source pages; source cards 629 px on Sources; the app page title pushed the page (and the fixed bottom navigation) to 519 px. | Card grids use `minmax(0, 1fr)` columns; card titles, the app title and the app header use `overflow-wrap: anywhere`. |
| N2 | Low | **New, fixed** | At 320 px the Updates list (home and /updates) overflowed to 355 px. | `.update-list` column `minmax(0, 1fr)`, `.update-body` wraps. |
| N3 | Low | **New, fixed** | App page: "← Explore" (21 px high) and "Report this link" (23 px) were under the 24 px minimum tap size. | Breadcrumb links get a taller tap area (padding with a matching negative margin, so the layout does not move); Report this link uses normal small-button padding. |
| N4 | Low | New, open | Many controls are 24–43 px high: header links (30–38 px), admin `btn-sm` buttons (31 px), the admin menu button (42×35) and Close navigation (32×32). They meet WCAG 2.5.8 (24 px) but not the 44 px touch guideline. | Not changed in this pass: raising every small button to 44 px changes the admin visual density; decide with the owner. |
| N5 | Low | New, open | Landscape phone (667×375) with the keyboard open leaves 206 px: in the Refresh dialog of a source with a long, two-line name, Cancel sits 9 px below the visible area (reachable by scrolling the dialog; the main button is visible). | Smaller outer margins for short screens were added (`max-height: 500px`); a two-line title still takes the room. Could truncate titles on short screens. |

## Automated checks added

- `tests/IPAHub.EndToEnd/PhoneLayoutTests.cs`: at 360×640 with mobile emulation it opens the report dialog on an app
  page and the Add source, Create user, Create API key, Add channel and Generate publication dialogs, and asserts that
  every footer button is on screen and clickable as opened, with the overlay keyboard and with the resizing keyboard.
  It runs only when `SIDELOAD_E2E_BASE_URL` points at a local dev server; the admin test also needs
  `SIDELOAD_E2E_ADMIN_PASSWORD` (and `SIDELOAD_E2E_ADMIN_USER`, default `owner`) of a test account, and the dev server
  needs at least one published app. It blocks every request except GET/HEAD and the sign-in, and never submits a
  dialog. Verified: it fails on the code before these fixes and passes after.
- `StaticSiteTests.Every_page_keeps_dialogs_above_the_on_screen_keyboard`: every public and admin page has the
  `interactive-widget` viewport tag, `dialogs.css` and `visual-viewport.js`.

## Not done yet

1. A real iPhone (Safari) and a real Android phone (Chrome): the keyboard was simulated, not a real one. Check one
   admin dialog with the Reason box focused on each.
2. N4 (44 px touch targets in the admin) and N5 (landscape with keyboard) are open decisions, not bugs.
3. Admin dialogs that need data not seeded here were not opened: Correct metadata / Merge / Split / Moderate in the
   catalog (the app detail opens through a link), settings Save and Reset (Save is disabled until a value changes),
   Restart, Roll back and Resume publishing (no publication existed), Retry job.

Note for a rerun: the sign-in is rate limited per address. Several audit browsers signing in at once hit the limit
(429 for 15 minutes, extended by further attempts); restarting the local dev server clears it.
