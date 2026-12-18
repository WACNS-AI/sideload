# Phone layout audit: findings (in progress)

Started 2026-12-18 after the owner reported that on their phone some dialogs hide their buttons. Usage was nearly exhausted, so this first pass is a **static review of the CSS and dialog code only**: no browser was driven at phone sizes yet. Every item below needs confirming in a real phone-sized browser before and after the fix. A scheduled local task continues this work (see the end).

## How dialogs are built

- **Admin action dialogs** (approve, reject, moderate, merge, rollback, settings save, user and key actions, and so on) all come from one helper in `src/IPAHub.Host/wwwroot/admin/js/admin.js` (around line 624). The `<form>` is the `.modal-content`, and the dialog uses `modal-dialog modal-dialog-scrollable modal-fullscreen-sm-down`. So below 576 px wide the dialog fills the screen, the body scrolls, and the footer with Cancel and Save is pinned at the bottom.
- **The one-time API key dialog** (`admin.js`, around line 746) uses only `modal-dialog modal-lg`: not scrollable, not full-screen on phones.
- **The public "Report a problem" dialog** (`src/IPAHub.Host/wwwroot/js/ui.js`, line 554) uses `modal-dialog modal-dialog-centered modal-fullscreen-sm-down`, without `modal-dialog-scrollable`.
- **Page panels** (the source panel on Sources) use Bootstrap offcanvas, width `min(42rem, 100vw)`.

## Findings

| # | Severity | Where | What happens on a phone | Suggested fix |
|---|---|---|---|---|
| F1 | High, most likely the reported problem | Every admin action dialog (`admin.js` dialog helper) and the public report dialog | Almost every admin dialog has a required **Reason** box. When it gets focus, the on-screen keyboard opens, but the full-screen dialog keeps its height (the fixed `.modal` is sized to the layout viewport, not the visible area). The footer with **Save** or **Confirm** sits behind the keyboard, and on iPhone Safari it can also sit behind the bottom toolbar. Nothing in the code reacts to the keyboard: there is no `dvh` unit, no `visualViewport` handling, and the viewport meta tag has no `interactive-widget`. | Size full-screen dialogs with `height: 100dvh` (falling back to `100%`). Add `interactive-widget=resizes-content` to the viewport meta on all 34 pages (Chrome Android). Add a small `visualViewport` resize handler that sets a CSS variable used for the dialog height (iOS Safari). Pad the footer with `env(safe-area-inset-bottom)`. Also consider placing the Reason box last and scrolling the focused field into view. |
| F2 | Medium | One-time API key dialog (`admin.js` ~746) | On a short or landscape phone the whole dialog is taller than the screen. **Close** stays disabled until "I have stored this key" is ticked, and both sit at the very bottom, reachable only by scrolling the whole modal. Easy to miss, and with the keyboard open (after selecting the key text) they can be hidden. | Use the same classes as the other dialogs (`modal-dialog-scrollable modal-fullscreen-sm-down`), keep the checkbox and Close together in the footer. |
| F3 | Medium | Public report dialog (`ui.js:554`) | Between 576 and 991 px wide (phones in landscape, small tablets), the dialog is centered and not scrollable. A long form can be taller than the 390 px high screen, so its buttons only appear by scrolling the page behind it, and the centering can push the top off-screen. | Add `modal-dialog-scrollable`. |
| F4 | Low | `css/site.css:36`, `admin/admin.css:41, 159, 167` | `min-height` and `height: calc(100vh - topbar)` use `100vh`. On mobile browsers with a collapsing toolbar, `100vh` is taller than the visible area, so the admin sidebar's last items and page bottoms can sit under the toolbar. | Use `100dvh` with a `100vh` fallback line before it. |
| F5 | Low | All 34 HTML pages | The CSS uses `env(safe-area-inset-bottom)` (public bottom navigation, toasts), but the viewport meta tag lacks `viewport-fit=cover`, so the value is always 0. Harmless today, because without `viewport-fit=cover` the page never extends under the iPhone home indicator. | Leave as is, or add `viewport-fit=cover` together with the F1 change and test on an iPhone. |
| F6 | To check | Admin tables (Sources, Jobs, Audit, Reports, Publications files) | Not reviewed yet: wide tables may overflow sideways on a 320–390 px screen if not wrapped in a horizontal scroll area. | Check each table at 360 px; wrap in `.table-responsive` or switch to a stacked layout below 576 px. |
| F7 | To check | Source panel (offcanvas) with the **Edit source** form | Not reviewed yet: a long edit form inside the panel, with the keyboard open, may hide the panel's Save button the same way as F1. | Same approach as F1 for the offcanvas body and footer. |

## Not done yet (for the scheduled continuation)

1. Run the app locally against a throwaway test database with realistic, long test data.
2. Drive every public and admin page, dialog, panel and menu with Playwright at 320×568, 360×640, 375×667, 390×844, 412×915, landscape 667×375 and 844×390, tablet 768×1024, and with the keyboard simulated (viewport height cut to about 55 % while a field has focus).
3. Confirm or rule out F1–F7, record anything new, fix, and add an automated phone-layout test that opens the dialogs at 360×640 and asserts every footer button is visible and clickable.
4. Update this file with the confirmed results and the fixes.
