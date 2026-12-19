# API contract

DTOs: `src/IPAHub.Contracts/PublicContracts.cs` and `AdminContracts.cs`. JSON camelCase, UTC ISO 8601, enums as strings.
Errors are RFC 9457 problem details (`application/problem+json`). Every response carries `X-Correlation-Id`.
List endpoints return `Page<T>`: `?cursor=&limit=` (default 50, max 200), stable order with id tie-break.

## Public (`/api/v1`, anonymous, cacheable, rate-limited `public-read` unless noted)

| Method | Route | Returns | Notes |
|---|---|---|---|
| GET | /apps | Page&lt;AppSummary&gt; | `q, category, tag, source, modification, minOS, updatedWithin (days), minScore, verified, sort (updated\|name\|score\|created), order (asc\|desc)`; a non-empty `q` runs a full-text search and counts against the search budget, not the read budget (see Rate limits) |
| GET | /apps/{id} | AppDetail | 404 if not published |
| GET | /apps/{id}/variants | VariantDto[] | |
| GET | /apps/{id}/versions | Page&lt;VersionDto&gt; | `variant` filter |
| GET | /apps/{id}/sources | AppSourceDto[] | provenance |
| GET | /search | Page&lt;AppSummary&gt; | `q` required (FULLTEXT + exact bundle ID match first); every request counts against the search budget |
| GET | /categories | CategoryDto[] | |
| GET | /tags | TagDto[] | top 200 |
| GET | /sources | Page&lt;SourceSummary&gt; | only approved sources; `status, q, trust, sort` (`Name` by default, `EntriesDesc`, `EntriesAsc`) |
| GET | /sources/{id} | SourceDetail | |
| GET | /sources/{id}/health | SourceHealthDto | last 50 fetches, 7-day availability |
| GET | /sources/{id}/apps | Page&lt;AppSummary&gt; | the `/apps` filters except `source`; a non-empty `q` counts against the search budget |
| GET | /updates | Page&lt;UpdateDto&gt; | newest first; `category, days` |
| GET | /statistics | StatisticsDto | |
| GET | /status | StatusDto | also served as `/status.json`; `Cache-Control: public, max-age=60`. `StatusDto.commit` is the running build's commit (`APP_COMMIT`, null when unset; also in `/health/ready`). 503 problem details with `status: "down"`, `database: "down"`, `generatedAt` and `commit` when the database is unreachable (no stale figures) |
| GET | /publications | PublicationDto[] | last 20 |
| GET | /repositories | RepositoryLinkDto[] | every file of the current publication with its URL |
| POST | /sources/submit | 202 SubmitSourceResponse | policy `submit`; creates a DiscoveryCandidate (never a source). See "Source submissions" |
| POST | /reports | ReportResponse | policy `submit` |
| GET | /custom/{installer}.json | installer JSON | `categories, limit (≤1000), updatedWithin, minScore, sources, verified`; policy `custom-repo` |

Only published listings are visible (same eligibility as exports: `PublicationPolicy`).

### Source submissions (POST /sources/submit)

SubmitSourceRequest `{ url, note?, contact?, rightsConfirmed }`; `url` must be an absolute https URL to a public host,
`rightsConfirmed` must be true (400 problem details otherwise).

- **202** SubmitSourceResponse `{ candidateId, state, message }` for a new URL **and** for a repeated submission of the
  same URL (the existing candidate's id is returned; nothing is queued twice). `state` is always `Received` and
  `message` is always the same sentence, whatever happened to an earlier submission: the candidate's internal review
  state (approved, rejected, duplicate) is never revealed. The URL of a source that is not public (pending,
  quarantined, blocked, retired) is answered the same way.
- **409** problem details ("Already listed") only when the URL, or an alias of it, is a source the public `/sources`
  directory already lists.
- 429 after 5 submissions per hour per client network (policy `submit`).

### AppSummary and AppDetail times

`updatedAt` is the newest release time among the application's **published** listings: per version the upstream
release date, or the time the version was first seen when the source gives none (`Versions.UpdateKey`). It is the key
of `sort=updated` and of the `updatedWithin` filter, so the three always agree, and it never moves because of a listing
that is not published (an unapproved source, an excluded or taken-down listing). It is not the time the catalog row was
last written. In AppSummary, `latestVersion` and `latestReleaseDate` belong to the published version that gives
`updatedAt` (`latestReleaseDate` is null when the upstream gave no date). `createdAt` (AppDetail) is when the
application first entered the catalog.

### Rate limits

Fixed one-minute windows unless noted, per client: an API key with the `quota.high` scope gets its own, larger bucket;
everyone else is counted by client network, the address cloudflared reports (`ForwardedHeaders:KnownNetworks`): an
IPv4 address on its own, an IPv6 address by its **/64**, so rotating addresses inside one IPv6 assignment does not buy
fresh buckets (`RateLimits.ClientNetwork`). An exceeded limit is a 429 problem details response with `Retry-After`.

| Budget | Requests per client | `quota.high` key | Used by |
|---|---|---|---|
| read (`public-read`) | 300 / min | 3000 / min | every public GET without a full-text search |
| search (`public-read` with a full-text query) | 60 / min | 600 / min | `/search`, and `/apps` and `/sources/{id}/apps` with a non-empty `q`: one shared budget |
| `custom-repo` | 30 / min | 300 / min | `/custom/{installer}.json` |
| `submit` | 5 / hour | 5 / hour | `POST /sources/submit`, `POST /reports` |
| `login` | 10 / 15 min | 10 / 15 min | `POST /auth/login`, `POST /auth/password`: one shared budget |

Sign-in lockout is separate from the `login` rate limit and is counted per account **and client network**, with
coarser networks than the rate limits: IPv4 /24, IPv6 /64 (`LoginNetwork`, `LockoutPolicy`). After 5 consecutive
failures from one network, that network is locked out of that account for 15 minutes, doubling per further failure up
to 24 hours; other networks can still sign in. 20 failures across all networks within 24 hours restrict the account:
a network that failed recently and has not signed in within 90 days then needs the password and a TOTP code in the
same request (it never gets `mfa_required`, which would confirm the password; the admin sign-in form therefore always
shows an optional code field and sends `totpCode` only when one was typed). A locked
or restricted attempt gets the same `401 invalid_credentials` as a wrong password. A successful sign-in clears the
account counter and its own network's counter. A wrong current password at `POST /auth/password` counts as a failed
sign-in, and a locked network cannot change the password either. Out of band: `--unlock-user <name>` (docs/runbooks.md).

## Auth (`/api/v1/auth`)

All auth DTOs are in `AdminContracts.cs` (namespace `IPAHub.Contracts.Admin`). Responses carry `Cache-Control: no-store`.

| Method | Route | Body → returns | Notes |
|---|---|---|---|
| GET | /auth/csrf | → CsrfTokenDto `{ token }` | also sets the antiforgery cookie; 400 over plain HTTP when that cookie is configured HTTPS-only |
| POST | /auth/login | LoginRequest `{ userName, password, totpCode? }` → LoginResponse `{ success, mfaRequired, error, mustChangePassword }` | **200** with `success: true` and the session cookie (`mustChangePassword: true` when the account must choose a new password first, see below); **401** with `success: false` and `error` from LoginErrors on any refused sign-in; 400 problem details for a malformed body; 429 when rate-limited (policy `login`); lockout after repeated failures |
| POST | /auth/logout | → 204 | ends the session server-side: rotates the user's security stamp, so every session of that user, including a copied cookie, is refused at its next re-validation (`Security:RevalidateSeconds`, default 60 s). Signs the user out everywhere. 204 also for API keys and anonymous callers (nothing rotated). Cookie sessions also end `Security:MaxSessionHours` (default 24) after sign-in however actively they are used |
| GET | /auth/me | → MeDto `{ id, userName, roles, mfaEnabled, csrfToken, scopes, mustChangePassword }` | 401 when signed out; for API keys `id` is 0, `roles` is empty, `scopes` lists the key's scopes, `csrfToken` is empty and `mustChangePassword` is false; for users `scopes` is empty |
| POST | /auth/password | ChangePasswordRequest `{ currentPassword, newPassword, totpCode? }` → **200** MeDto (with a fresh `csrfToken`) | any role, **cookie sessions only** (API keys: 403); CSRF-protected; rate limit `login`. The current password is checked like a sign-in: a wrong one is **400** `code: invalid_current_password` and counts toward the sign-in lockout (a locked network gets the same answer even with the right password). The account-wide soft limit applies too: while the account is restricted after a distributed guessing attack, a network that failed recently and is not known gets that answer without the password being evaluated unless MFA is on and a code is sent (a wrong code then gets the same answer), so a stolen session cookie gives no more guesses than the sign-in form. With MFA on, `totpCode` is required and single-use like at sign-in: missing, wrong or replayed is **400** `code: invalid_code`. A new password that breaks the policy is **400** `code: weak_password` with the reason in `detail` (checked after the current password, so a wrong current password always counts, but before the code, so the same code can be sent again with a corrected password; while the account is restricted it is checked after the code). On success: the hash is replaced, the security stamp rotated (**every other session** of the user ends at its next re-validation), `mustChangePassword` and the sign-in counters and locks cleared, and the caller's own cookie re-issued with the new stamp, so the caller stays signed in. **401** (and the cookie is cleared) when the session was already revoked but not yet re-validated (its security stamp was rotated by a sign-out, an owner reset or disable, an MFA change or reset, or another password change), including when that happens while the request runs: such a session can neither change the password nor take over the new stamp. Audited `user.password_changed` (actor = the user, no password) |
| POST | /auth/mfa/setup | MfaSetupRequest `{ password }` → MfaSetupDto `{ secret, otpAuthUri }` | signed-in users only; 409 when MFA is already on; 400 when the password is missing or wrong (a wrong password counts toward the sign-in lockout); audited `auth.mfa.setup` (no secret). Issuer: `Security:TotpIssuer` (default "Sideload by WACNS") |
| POST | /auth/mfa/enable | MfaEnableWithPasswordRequest `{ password, code }` → 204 | 409 when MFA is already on or no setup is in progress; 400 when the password or code is missing, the password is wrong (counts toward the lockout) or the code is wrong; other sessions of the user end |
| POST | /auth/mfa/disable | MfaDisableRequest `{ password, code }` → 204 | 400 when the password or code is wrong, 409 when MFA is off |

### Must change password at next sign-in

`Users.MustChangePassword` is set when an owner creates a user or resets **another** user's password, and cleared by the
user's own `POST /auth/password`. The bootstrap `owner` account (created or re-armed from `Admin:InitialPassword`) never
gets it: whoever set that secret already knows the password. Sign-in still succeeds (`LoginResponse.mustChangePassword`
is true), but while the flag is set a **cookie session** may only call `GET /auth/me`, `GET /auth/csrf`,
`POST /auth/password` and `POST /auth/logout`. Every other `/api/v1/admin/*` and `/api/v1/auth/*` call, MFA setup
included, answers **403** problem details with `code: password_change_required` (`PasswordChangeGate`, server-side; the
session carries the flag as a claim issued at sign-in and refreshed at every re-validation). API keys are not affected.
The admin UI sends such a session to `/admin/account.html`.

## Admin (`/api/v1/admin`, cookie or API key with admin scope; mutations need `X-CSRF-Token` for cookie auth and a `reason`)

| Method | Route | Policy | Body / returns |
|---|---|---|---|
| GET | /admin/overview | admin.read | AdminOverviewDto |
| GET | /admin/sources | admin.read | Page&lt;AdminSourceDto&gt; `q, status, trust, rights` |
| POST | /admin/sources | admin.operate | CreateSourceRequest → 201 AdminSourceDto (always PendingApproval, rights Unknown; optional `settingsJson`) |
| GET | /admin/sources/{id} | admin.read | AdminSourceDto (includes `settingsJson`) |
| PATCH | /admin/sources/{id} | admin.operate | UpdateSourceRequest → AdminSourceDto (null fields unchanged; `settingsJson: ""` or `"{}"` clears) |
| POST | /admin/sources/bulk | admin.operate | BulkSourceRequest → BulkResultDto (action: SourceBulkActions) |
| POST | /admin/sources/{id}/refresh | admin.operate | ReasonRequest → 202 QueuedView |
| GET | /admin/sources/{id}/history | admin.read | AdminFetchSampleDto[] `limit` (1–500, default 100), newest first: the public FetchSampleDto fields plus `contentHash` (64 lowercase hex characters of the document received, null when none or unknown). On a `suspicious_shrink` row `entryCount` is the listing count of the rejected document. The public source health API never carries the hash |
| POST | /admin/sources/{id}/accept-shrink | admin.owner | AcceptShrinkRequest `{ contentHash, reason }` → ShrinkAcceptanceDto `{ sourceId, contentHash, fetchQueued }`. Accepts the suspicious shrink of exactly the document with that hash (from the history row): its next fetch is applied. `fetchQueued` is true when a fetch was queued at once (approved, polled sources); otherwise it applies at the next fetch. 400 for a malformed hash or reason, 404 for an unknown source. Audited as `source.accept_shrink` |
| GET | /admin/candidates | admin.read | Page&lt;CandidateDto&gt; `state` |
| POST | /admin/candidates/{id}/approve | admin.operate | ApproveCandidateRequest → AdminSourceDto (trust: ApprovalTrustStates, empty means Unreviewed; Quarantined and Blocked are refused) |
| POST | /admin/candidates/{id}/reject | admin.operate | RejectCandidateRequest |
| GET | /admin/catalog/apps/{id} | admin.read | AdminCatalogAppDto: any application, published or not, with every variant, eligibility counts and sources |
| POST | /admin/catalog/moderate | admin.moderate | ModerationRequest → ModerationResultView (targetType: ModerationTargetTypes, action: ModerationActions) |
| POST | /admin/catalog/merge | admin.moderate | MergeApplicationsRequest → AdminApplicationView (the merged application) |
| POST | /admin/catalog/unmerge | admin.moderate | UnmergeApplicationRequest `{ applicationId, reason }` → AdminApplicationView; `applicationId` is the application that was merged away; 409 if it is not merged |
| POST | /admin/catalog/split | admin.moderate | SplitApplicationRequest → AdminApplicationView (the new application) |
| PATCH | /admin/catalog/apps/{id} | admin.moderate | CorrectApplicationRequest → AdminApplicationView |
| PATCH | /admin/catalog/variants/{id} | admin.moderate | UpdateVariantRequest → AdminVariantView |
| GET | /admin/reports | admin.read | Page&lt;ReportDto&gt; `state` (ReportStates), `kind` (ReportKinds) |
| POST | /admin/reports/{id}/resolve | admin.moderate | ResolveReportRequest (state: ReportStates.Closed) → ReportDto; 409 if not Open |
| GET | /admin/downloads | admin.read | Page&lt;DownloadHealthDto&gt; `state` |
| GET | /admin/publications | admin.read | PublicationDto[] |
| GET | /admin/publications/{id}/files | admin.read | PublicationFileDto[] |
| GET | /admin/publications/pin | admin.read | PublicationPinDto `{ pinned, publicationId, generation, pinnedAt, pinnedBy }`: the rollback pin; when not pinned only `pinned` (false) is set, the rest null |
| POST | /admin/publications/generate | admin.publish | ReasonRequest → 202 QueuedView. Marks the catalog dirty and queues a publication even when nothing changed; also **ends a rollback pin** (audited `publication.generate` with the pinned id): fix forward, then generate |
| POST | /admin/publications/{id}/rollback | admin.publish | ReasonRequest → RollbackView `{ publication, republishQueued, pin }`: restores that generation and **pins** it (`pin` is the PublicationPinDto of the new pin); `republishQueued` is always false (a rollback never queues a publication). 404 unknown publication; 409 problem details when the rollback is refused (see "Publication rollback and pin") |
| POST | /admin/publications/unpin | admin.publish | ReasonRequest → 202 QueuedView: removes the rollback pin, marks the catalog dirty and queues a publication now, so the live catalog is published again. Audited `publication.unpin` (before: pinned id, time, actor). 400 without a reason; 409 when publication is not pinned |
| GET | /admin/jobs | admin.read | Page&lt;JobDto&gt; `state, type` |
| POST | /admin/jobs/{id}/retry, /admin/jobs/{id}/cancel | admin.operate | ReasonRequest |
| GET | /admin/audit | admin.read | Page&lt;AuditDto&gt; `actor` (exact), `action` (prefix: `catalog.` lists every catalog action), `targetType` (exact), `targetId` (exact), `from`, `to` (UTC ISO 8601) |
| GET | /admin/incidents | admin.read | IncidentDto[] `state` (IncidentStates), `limit` (1–500, default 200); open first |
| POST | /admin/incidents/{id}/resolve | admin.operate | ReasonRequest |
| GET | /admin/settings | admin.read | SettingDto[] |
| PATCH | /admin/settings | admin.owner | UpdateSettingRequest → SettingDto. `expectedVersion` must equal the stored version (409 otherwise); `expectedVersion: 0` **creates** a key that does not exist yet (409 if it does). No keys are seeded |
| GET/POST/PATCH | /admin/users, /admin/users/{id} | admin.owner | UserDto (`mustChangePassword`: a change is pending), CreateUserRequest, UpdateUserRequest. Passwords follow the password policy (400 `code: weak_password`). **Creating** a user, and **resetting another user's password** (`newPassword`), set `mustChangePassword`; a reset also rotates their stamp (all their sessions end). An owner resetting their **own** password here is not asked to change it again |
| POST | /admin/users/{id}/mfa/reset | admin.owner | ReasonRequest → 204: turns the user's MFA off, clears the active and pending TOTP secrets and rotates their security stamp (all their sessions end); for a lost authenticator or a lost Data Protection key ring. Audited `user.mfa.reset`. 400 without a reason, 404 unknown user, 409 for your own account (use /auth/mfa/disable) |
| GET/POST | /admin/apikeys; POST /admin/apikeys/{id}/revoke | admin.owner | ApiKeyDto, CreateApiKeyRequest (scopes: ApiKeyScopeNames) → 201 CreatedApiKeyDto (secret shown once). A key authenticates only while its creator is enabled and still an Owner; it carries no roles and is authorized by its scopes alone |
| GET | /admin/notifications | admin.read | NotificationChannelDto[] |
| GET | /admin/backups | admin.read | BackupDto[] |

Status codes: 400 invalid input/filter, 401, 403, 404, 409 conflict, 429, 503.

Filters on admin lists are case-insensitive; an unknown filter value is a 400, never an empty list.

## Enum-like values

Every value below is a constant in `AdminContracts.cs`, mirrored in `wwwroot/admin/js/contract.js`. A unit test
(`AdminContractParityTests`) fails when the two, or the server-side source of a value, drift apart. Domain enums
(source status, trust, rights, format, modification, provenance, category, link, job, candidate and publication
states) are serialized by their C# names (`src/IPAHub.Domain/Enums.cs`).

| Constant class | Used in | Values |
|---|---|---|
| ModerationTargetTypes | ModerationRequest.TargetType | `observation` (a download link id: that version-source pair), `version`, `variant`, `application`, `source` (every listing of the source) |
| ModerationActions | ModerationRequest.Action | `exclude`, `include` (lifts exclude), `takedown` (queues a publication at once), `restore` (lifts takedown) |
| SourceBulkActions | BulkSourceRequest.Action | `enable`, `disable`, `quarantine`, `retire`, `refresh` |
| ReportStates | ReportDto.State, `state` filter | `Open`, `Resolved`, `Dismissed`, `Duplicate`; ResolveReportRequest.State is one of the last three (ReportStates.Closed) |
| ReportKinds | ReportDto.Kind, `kind` filter | `abuse`, `correction`, `takedown`, `broken_link`, `other` |
| ReportTargetTypes | ReportDto.TargetType | `application`, `variant`, `version`, `source`, `download`; the moderation target is the same name, except `download` → `observation` |
| IncidentStates | IncidentDto.State, `state` filter | `Open`, `Resolved` |
| IncidentSeverities | IncidentDto.Severity | `Warning`, `Major`, `Critical` |
| BackupStates | BackupDto.State (deploy/backup.sh) | `Succeeded`, `Failed` |
| RestoreStatuses | BackupDto.RestoreStatus (deploy/restore-drill.sh) | `Passed`, `Failed`; null = never restore-tested |
| ApiKeyScopeNames | CreateApiKeyRequest.Scopes, ApiKeyDto.Scopes | `quota.high` (public rate limits only), `admin.read`, `admin.operate`, `admin.moderate`, `admin.publish`; every admin scope allows read, the other three each only their own policy (no scope includes another); keys carry no roles and never satisfy owner |
| NotificationChannelKinds | NotificationChannelDto.Kind | `Telegram`, `Discord` (stored names match case-insensitively and are reported in this spelling) |
| LoginErrors | LoginResponse.Error | `invalid_credentials`, `mfa_required` (send `totpCode`), `invalid_code` |
| AuthErrors | `code` extension of problem details | `invalid_current_password`, `invalid_code`, `weak_password` (POST /auth/password; `weak_password` also from the user admin routes), `password_change_required` (403 from the must-change gate) |
| PasswordRules | every new password | 12–256 characters, not blank, not the user name (case-insensitive); for POST /auth/password also not the current password |
| ListingEligibilities | AdminCatalogVariantDto.Eligibility / AdminCatalogSourceDto.Eligibility keys | `PendingReview`, `Eligible`, `Excluded`, `Absent`, `TakenDown` (every key present, zero included) |
| SourceSettingsKeys | keys of `settingsJson` | `bundleId`, `name`, `developer`, `iconUrl`, `category`, `modification`, `includePrereleases`, `assetPattern` |
| SettingValues | SettingDto.Value | `(hidden)` for secret-looking keys (containing secret, token, password, apikey, api_key, webhook, or ending in `key`) |

Incident kinds are produced by the operations checks and are informational: `source_failing`, `publication_stale`,
`disk_usage`, `dead_jobs`, `backup_stale`.

### Publication rollback and pin

A rollback switches the live pointer back to an earlier generation and pins it, so the scheduler does not rebuild the
catalog that produced the bad export a minute later (`PublicationService.RollbackAsync`, `MySqlPublicationControl`).

- **The pin field.** `GET /admin/publications/pin` and `RollbackView.pin` report it as PublicationPinDto: `pinned`,
  and while pinned the `publicationId`, its `generation`, `pinnedAt` and `pinnedBy` (the admin who rolled back). It is
  stored as the system setting `Publication:PinnedGeneration` (value: the pinned publication id; also listed by
  `GET /admin/settings`). While it exists, the pinned publication is the `Current` one in `GET /admin/publications`, newer generations stay `Superseded`
  or `RolledBack`, and automatic publishing is held. A hand-edited value that is not a publication id pins nothing and
  is removed.
- **Ending the pin.** `POST /admin/publications/unpin` or `POST /admin/publications/generate` (both queue a
  publication). The pin is also released automatically when a takedown, an exclusion or a source revocation (rights
  revoked or restricted, quarantine, block) is recorded after the pinned generation was built (the scheduler then
  publishes the live catalog at once), or when the pinned publication is no longer current or its files are gone.
- **Rollback 409 cases** (problem details, nothing changes):
  - a takedown, an exclusion or a source revocation was recorded after the requested generation was built: an
    emergency takedown overrides rollback eligibility; restore a newer generation or fix forward;
  - a publication is being generated (the rollback waits up to 15 s for the publication lock): retry when it has finished;
  - the publication was never current (state `Building`, `Validated` or `Failed`) or its generation folder has been pruned;
  - no publication control is configured (never in the shipped host).

### Limits (AdminLimits)

Reason 3–1000 characters on every mutation; names at most 200; poll override 5–1440 minutes; setting values at most
4000 characters; page size default 50, max 200.

### Source settings (`settingsJson`)

The adapter settings of a source (`Sources.SettingsJson`, docs/formats/source-formats.md), sent and returned as a JSON
string. The admin API accepts only:

- a JSON object of at most 4096 UTF-8 bytes, each key at most once, keys exactly as in SourceSettingsKeys (case-sensitive);
- `bundleId`: a reverse-DNS bundle identifier; `iconUrl`: an absolute https URL; `category`: an `AppCategory` name;
  `modification`: a `ModificationType` name; `name`, `developer`, `assetPattern`: non-empty text of at most 200
  characters without control characters; `includePrereleases`: `true` or `false`. A null value is rejected (omit the key).

The stored form is normalized (keys in the order above, canonical enum spellings, canonical icon URL) and audited with
the icon URL redacted. `null` leaves the settings unchanged; `""` or `{}` clears them. The server does not require any
key; the admin UI requires `bundleId` and `name` when the format is `GitHubReleases`, because that adapter needs them.

### AdminCatalogAppDto (GET /admin/catalog/apps/{id})

`mergedIntoId` is set when this application was merged into another (unmerge it with its own id); `mergedFromIds` lists
the applications merged into this one. Each variant counts its version-source observations by eligibility and reports
`publishableObservations` (Eligible observations on sources that pass PublicationPolicy's source rule). `publishable` is
true when the application is not merged away and at least one observation is publishable; download-link state is not
considered, so it is an indication, not a statement about the current publication files. Source URLs are redacted.

