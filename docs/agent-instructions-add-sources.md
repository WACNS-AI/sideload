# Instructions for an AI agent: add and approve the researched sources through the Sideload admin API

You are an automated agent working for the owner of Sideload (https://sideload.wacns.com). The owner has reviewed the source list in `docs/candidate-sources.md` and asked you to add each source below and approve it. Use **only** the HTTP API described here; do not sign in through the web UI.

## Credentials

- The owner gives you an API key in the environment variable `SIDELOAD_API_KEY` (format `ihk_…`), created under **Admin → Users and API keys** with scopes `admin.read` and `admin.operate` and a short expiry.
- Send it as `Authorization: Bearer $SIDELOAD_API_KEY` (or `X-Api-Key: …`). API-key requests need no CSRF token.
- **Never print, log, echo or store the key**, never put it in a URL, never send it to any host other than `https://sideload.wacns.com`. When you are done, tell the owner to revoke it (**Users and API keys → Revoke**).

## API

Base URL: `https://sideload.wacns.com/api/v1/admin`. JSON, camelCase. Errors are RFC 9457 problem details. Every change needs a `reason` of 3 to 1000 characters; every change is audited under the key's name.

| Call | Body | Result |
|---|---|---|
| `GET /sources?q=<text>` | none | `{ "items": [AdminSourceDto…], "nextCursor": …, "total": … }` — use it to find a source that already exists |
| `POST /sources` | `{ "url": "<source JSON URL>", "name": null, "format": null, "reason": "<why>" }`; optional `"visibility": "Listed"` or `"Unlisted"` (left out: `Listed`) | `201` with `AdminSourceDto` (`id`, `status` = `PendingApproval`, `rights` = `Unknown`, `visibility`). `409` means the URL (or an alias) already exists: look it up with `GET /sources?q=` and continue with that id |
| `PATCH /sources/{id}` | `{ "status": "Active", "rights": "Permitted", "rightsEvidence": "<evidence URL and one-line summary>", "trust": "<PublisherVerified or CommunityReviewed>", "reason": "<why>" }` — any field you leave out or set to null is unchanged, including the optional `visibility` (`Listed` or `Unlisted`) | `200` with the updated `AdminSourceDto`. Setting `Active` queues the first fetch at once |
| `GET /sources/{id}/history` | none | recent fetches: `result` (`Changed`, `NotModified`, `TransientFailure`, `PermanentFailure`, `Rejected`), `errorCode`, `entryCount` |

`format: null` lets Sideload detect the format. Leave `visibility` out: every source in this list is a public,
**Listed** source (the default). `Unlisted` is only for a source the owner explicitly wants kept off the public site
(docs/design/unlisted-sources.md); an unknown value is a `400` "Unknown visibility.". Private feed tokens of unlisted
sources (`POST /sources/{id}/feed-token`) are **Owner-only and cannot be created with an API key**: that call answers
`403` to any key, so do not try it. Status values are case-sensitive as shown. Rate limits apply: on `429`, wait for the `Retry-After` seconds, then retry once.

## Step 0: preflight check (run this BEFORE adding anything, and again after any 401/403)

Run one read-only request and record the status code, the `Content-Type`, `cf-mitigated` and `X-Correlation-Id` headers, and the first 300 characters of the body. Never print the key itself.

```powershell
$r = Invoke-WebRequest -Uri 'https://sideload.wacns.com/api/v1/admin/sources?limit=1' -Headers @{ Authorization = "Bearer $env:SIDELOAD_API_KEY" } -SkipHttpErrorCheck
"status=$($r.StatusCode) type=$($r.Headers['Content-Type']) cf=$($r.Headers['cf-mitigated']) corr=$($r.Headers['X-Correlation-Id'])"
$r.Content.Substring(0, [Math]::Min(300, $r.Content.Length))
```

(With curl: `curl -sS -o body.txt -D - -H "Authorization: Bearer $SIDELOAD_API_KEY" "https://sideload.wacns.com/api/v1/admin/sources?limit=1"`, then show the headers and `head -c 300 body.txt`.)

Diagnose with this table, then STOP and report the row that matched; do not try to work around a block.

| Result | Meaning | What the owner must do |
|---|---|---|
| `200` and JSON | Key works and can read. Continue with the procedure. A later `403` on `POST`/`PATCH` then means the key lacks the `admin.operate` scope | Create a new key with scopes `admin.read` **and** `admin.operate`, revoke the old one |
| `401`, `application/problem+json`, `X-Correlation-Id` present | Sideload did not accept the key: missing or mistyped variable, key revoked or expired, or its creator is no longer an enabled Owner | Check the variable is set; create a fresh key while signed in as an Owner |
| `403`, `application/problem+json`, `X-Correlation-Id` present | Sideload accepted the key but it lacks the needed scope (`admin.read` for reading) | New key with `admin.read` and `admin.operate` |
| `403` (or `503`) with `text/html` (a "blocked", "Attention Required" or challenge page), or `cf-mitigated: challenge`, and **no** `X-Correlation-Id` | Cloudflare blocked the request before it reached Sideload (bot protection against data-center IP addresses, typical for cloud environments) | In Cloudflare for wacns.com: Security → WAF → Custom rules → add a **Skip** rule for hostname `sideload.wacns.com` and URI path starting with `/api/v1/admin/` (skip Bot Fight Mode / managed challenges), or run this agent from the owner's own computer |
| `429` | Rate limit | Wait the `Retry-After` seconds and retry once |
| Connection error or timeout | No route to the site from this environment | Allow outbound HTTPS to `sideload.wacns.com` in the environment's network settings |

Rules for this check: it is read-only; do not create keys, change Cloudflare or sign in yourself; report findings to the owner and wait.

## Procedure, for each source in the table

1. `POST /sources` with the URL and `reason`: "Approved by the owner from docs/candidate-sources.md". On `409`, find the existing id with `GET /sources?q=<host part of the URL>`.
2. `PATCH /sources/{id}` with `status: "Active"`, `rights: "Permitted"`, `trust` from the table, `rightsEvidence` = the evidence URL plus "official publisher source; see docs/candidate-sources.md", and the same reason.
3. After all sources are done, wait about 2 minutes, then `GET /sources/{id}/history` for each. Report any source whose latest result is not `Changed` or `NotModified`, with its `errorCode`. Do not retry failures in a loop and do not change anything else.
4. Do not change any other source, setting, user, key or catalog entry. If any call fails with `401` or `403`, stop, run the Step 0 check, and report the matching row of its table.

## Sources

| # | Name | URL | trust |
|---|---|---|---|
| 1 | AltStore (official AltStore Classic source) | `https://cdn.altstore.io/file/altstore/apps.json` | `PublisherVerified` |
| 2 | UTM Repository | `https://alt.getutm.app` | `PublisherVerified` |
| 3 | SideStore Official | `https://apps.sidestore.io` | `PublisherVerified` |
| 4 | LiveContainer | `https://github.com/LiveContainer/LiveContainer/releases/download/1.0/apps.json` | `PublisherVerified` |
| 5 | StikDebug Source | `https://stikdebug.xyz/index.json` | `PublisherVerified` |
| 6 | OatmealDome's AltStore Source (DolphiniOS) | `https://altstore.oatmealdome.me` | `PublisherVerified` |
| 7 | Provenance Emulator | `https://provenance-emu.com/apps.json` | `PublisherVerified` |
| 8 | iSH | `https://ish.app/altstore.json` | `PublisherVerified` |
| 9 | iTorrent Source | `https://xitrix.github.io/iTorrent/AltStore.json` | `PublisherVerified` |
| 10 | qBitControl (Michael-128) | `https://raw.githubusercontent.com/Michael-128/qBitControl-releases/main/source-classic.json` | `PublisherVerified` |
| 11 | crystall1ne.dev (PojavLauncher iOS / Amethyst) | `https://alt.crystall1ne.dev` | `CommunityReviewed` |
| 12 | Libretro (RetroArch) | `https://buildbot.libretro.com/stable/altstore.json` | `CommunityReviewed` |
| 13 | Feather Repository | `https://raw.githubusercontent.com/claration/Feather/refs/heads/main/app-repo.json` | `PublisherVerified` |

Evidence URLs for `rightsEvidence`:

1. AltStore (official AltStore Classic source): https://github.com/rileytestut/AltStore
2. UTM Repository: https://docs.getutm.app/installation/ios/
3. SideStore Official: https://github.com/SideStore/apps.json
4. LiveContainer: https://github.com/LiveContainer/LiveContainer
5. StikDebug Source: https://github.com/StikDebug/StikDebug
6. OatmealDome's AltStore Source (DolphiniOS): https://dolphinios.oatmealdome.me/download/
7. Provenance Emulator: https://provenance-emu.com/install/
8. iSH: https://ish.app/altstore
9. iTorrent Source: https://github.com/XITRIX/iTorrent
10. qBitControl (Michael-128): https://github.com/Michael-128/qBitControl
11. crystall1ne.dev (PojavLauncher iOS / Amethyst): https://faq.altstore.io/altstore-classic/trusted-sources
12. Libretro (RetroArch): https://www.retroarch.com/?page=platforms
13. Feather Repository: https://github.com/claration/Feather

## Example (PowerShell 7)

```powershell
$h = @{ Authorization = "Bearer $env:SIDELOAD_API_KEY" }
$base = 'https://sideload.wacns.com/api/v1/admin'
$created = Invoke-RestMethod -Method Post -Uri "$base/sources" -Headers $h -ContentType 'application/json' -Body (@{
  url = 'https://alt.getutm.app'; name = $null; format = $null; reason = 'Approved by the owner from docs/candidate-sources.md' } | ConvertTo-Json)
Invoke-RestMethod -Method Patch -Uri "$base/sources/$($created.id)" -Headers $h -ContentType 'application/json' -Body (@{
  status = 'Active'; rights = 'Permitted'; trust = 'PublisherVerified'
  rightsEvidence = 'https://docs.getutm.app/installation/ios/ - official publisher source; see docs/candidate-sources.md'
  reason = 'Approved by the owner from docs/candidate-sources.md' } | ConvertTo-Json)
```

## After the run

Report: each source's id, final status, rights, trust and latest fetch result; anything that failed; and the reminder to revoke the API key. The apps appear on the public site after the next automatic publication (about a minute after the first successful fetch).
