# API contract

DTOs: `src/IPAHub.Contracts/PublicContracts.cs` and `AdminContracts.cs`. JSON camelCase, UTC ISO 8601, enums as strings.
Errors are RFC 9457 problem details (`application/problem+json`). Every response carries `X-Correlation-Id`.
List endpoints return `Page<T>`: `?cursor=&limit=` (default 50, max 200), stable order with id tie-break.

## Public (`/api/v1`, anonymous, cacheable, rate-limited `public-read` unless noted)

| Method | Route | Returns | Notes |
|---|---|---|---|
| GET | /apps | Page&lt;AppSummary&gt; | `q, category, tag, source, modification, minOS, updatedWithin (days), minScore, verified, sort (updated\|name\|score\|created), order (asc\|desc)` |
| GET | /apps/{id} | AppDetail | 404 if not published |
| GET | /apps/{id}/variants | VariantDto[] | |
| GET | /apps/{id}/versions | Page&lt;VersionDto&gt; | `variant` filter |
| GET | /apps/{id}/sources | AppSourceDto[] | provenance |
| GET | /search | Page&lt;AppSummary&gt; | `q` required (FULLTEXT + exact bundle ID match first); policy `search` |
| GET | /categories | CategoryDto[] | |
| GET | /tags | TagDto[] | top 200 |
| GET | /sources | Page&lt;SourceSummary&gt; | only approved sources; `status, q` |
| GET | /sources/{id} | SourceDetail | |
| GET | /sources/{id}/health | SourceHealthDto | last 50 fetches, 7-day availability |
| GET | /sources/{id}/apps | Page&lt;AppSummary&gt; | |
| GET | /updates | Page&lt;UpdateDto&gt; | newest first; `category, days` |
| GET | /statistics | StatisticsDto | |
| GET | /status | StatusDto | also served as `/status.json` |
| GET | /publications | PublicationDto[] | last 20 |
| GET | /repositories | RepositoryLinkDto[] | every file of the current publication with its URL |
| POST | /sources/submit | SubmitSourceResponse | policy `submit`; creates a DiscoveryCandidate (never a source) |
| POST | /reports | ReportResponse | policy `submit` |
| GET | /custom/{installer}.json | installer JSON | `categories, limit (≤1000), updatedWithin, minScore, sources, verified`; policy `custom-repo` |

Only published listings are visible (same eligibility as exports: `PublicationPolicy`).

## Auth (`/api/v1/auth`)

| Method | Route | Notes |
|---|---|---|
| GET | /auth/csrf | `{ token }`; also sets the antiforgery cookie |
| POST | /auth/login | LoginRequest → LoginResponse; policy `login`; lockout after repeated failures |
| POST | /auth/logout | |
| GET | /auth/me | MeDto, 401 when signed out |
| POST | /auth/mfa/setup, /auth/mfa/enable, /auth/mfa/disable | TOTP |

## Admin (`/api/v1/admin`, cookie or API key with admin scope; mutations need `X-CSRF-Token` for cookie auth and a `reason`)

| Method | Route | Policy | Body / returns |
|---|---|---|---|
| GET | /admin/overview | admin.read | AdminOverviewDto |
| GET | /admin/sources | admin.read | Page&lt;AdminSourceDto&gt; `q, status, trust, rights` |
| POST | /admin/sources | admin.operate | CreateSourceRequest → AdminSourceDto |
| GET | /admin/sources/{id} | admin.read | AdminSourceDto |
| PATCH | /admin/sources/{id} | admin.operate | UpdateSourceRequest → AdminSourceDto |
| POST | /admin/sources/bulk | admin.operate | BulkSourceRequest → BulkResultDto (`enable, disable, quarantine, retire, refresh`) |
| POST | /admin/sources/{id}/refresh | admin.operate | ReasonRequest → 202 |
| GET | /admin/sources/{id}/history | admin.read | FetchSampleDto[] |
| GET | /admin/candidates | admin.read | Page&lt;CandidateDto&gt; `state` |
| POST | /admin/candidates/{id}/approve | admin.operate | ApproveCandidateRequest → AdminSourceDto |
| POST | /admin/candidates/{id}/reject | admin.operate | RejectCandidateRequest |
| POST | /admin/catalog/moderate | admin.moderate | ModerationRequest |
| POST | /admin/catalog/merge | admin.moderate | MergeApplicationsRequest |
| POST | /admin/catalog/split | admin.moderate | SplitApplicationRequest |
| PATCH | /admin/catalog/apps/{id} | admin.moderate | CorrectApplicationRequest |
| PATCH | /admin/catalog/variants/{id} | admin.moderate | UpdateVariantRequest |
| GET | /admin/reports | admin.read | Page&lt;ReportDto&gt; |
| POST | /admin/reports/{id}/resolve | admin.moderate | ResolveReportRequest |
| GET | /admin/downloads | admin.read | Page&lt;DownloadHealthDto&gt; `state` |
| GET | /admin/publications | admin.read | PublicationDto[] |
| GET | /admin/publications/{id}/files | admin.read | PublicationFileDto[] |
| POST | /admin/publications/generate | admin.publish | ReasonRequest → 202 |
| POST | /admin/publications/{id}/rollback | admin.publish | ReasonRequest |
| GET | /admin/jobs | admin.read | Page&lt;JobDto&gt; `state, type` |
| POST | /admin/jobs/{id}/retry, /admin/jobs/{id}/cancel | admin.operate | ReasonRequest |
| GET | /admin/audit | admin.read | Page&lt;AuditDto&gt; |
| GET | /admin/incidents | admin.read | IncidentDto[] |
| POST | /admin/incidents/{id}/resolve | admin.operate | ReasonRequest |
| GET | /admin/settings | admin.read | SettingDto[] |
| PATCH | /admin/settings | admin.owner | UpdateSettingRequest (409 on version conflict) |
| GET/POST/PATCH | /admin/users, /admin/users/{id} | admin.owner | UserDto, CreateUserRequest, UpdateUserRequest |
| GET/POST | /admin/apikeys; POST /admin/apikeys/{id}/revoke | admin.owner | ApiKeyDto, CreateApiKeyRequest → CreatedApiKeyDto |
| GET | /admin/notifications | admin.read | NotificationChannelDto[] |
| GET | /admin/backups | admin.read | BackupDto[] |

Status codes: 400 invalid input/filter, 401, 403, 404, 409 conflict, 429, 503.
