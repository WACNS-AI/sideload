# Privacy and rights

The policy Sideload by WACNS operates under, and the notice the public site should show (spec §10, §14). Where this document
says "the operator", it means **WACNS**, which runs the instance at https://sideload.wacns.com. The operator is reached
through the site's report form at https://sideload.wacns.com/transparency; there is no contact email address.

## What Sideload is

Sideload is an index of iOS app repository **metadata** published by third-party sources (names, versions, descriptions,
icons and screenshots by URL, and download links). It neither hosts nor proxies app files
([ADR 0004](adr/0004-no-binary-hosting.md)) except files uploaded to Telegram channels an administrator approved, which it
keeps in its own storage at Telegram or Cloudflare and serves ([ADR 0016](adr/0016-telegram-channels.md)). Every other
download link points to the source's own server. Sideload does not check, scan or certify apps, and does not claim that any app is safe, legal in your country, or compatible with any installer or
device ([ADR 0007](adr/0007-installer-compatibility-untested.md)).

## Rights policy

1. **Availability is not permission.** A file being reachable upstream does not mean it may be listed. Each source has
   a rights state: `Unknown`, `Permitted`, `Restricted` or `Revoked` (`src/IPAHub.Domain/Enums.cs`).
2. **Only reviewed sources are published.** New and discovered sources start in review/quarantine. A listing appears
   in public output only when its source is approved (Active, Degraded or Offline), not quarantined or blocked, has
   rights state `Permitted`, is **listed** (not unlisted, see below), and the listing itself is eligible
   (`src/IPAHub.Domain/PublicationPolicy.cs`). An unlisted source that meets the same rights conditions exports only
   through its private address.
   `Permitted` is set by an administrator on evidence: the publisher runs the source, the apps are open source under a
   licence that allows distribution, or the publisher states that redistribution through its source is authorised.
   The evidence is recorded with the source (`Sources.RightsEvidence`).
3. **Modified apps** are listed only from sources with the same rights review; Sideload never infers that a build is
   original, open source or modified from its name, and keeps distinct variants separate.
4. **No circumvention.** Sideload does not bypass licence checks, authentication, paywalls, rate limits or download
   restrictions, and does not expose signed URLs' tokens beyond what the source itself published.
5. **Repeat abuse.** A source that repeatedly lists content without permission is blocked (`Revoked`), and new sources
   from the same publisher are reviewed with that history.

## Unlisted sources

Some approved sources are **unlisted**. They exist, are fetched, reviewed and moderated like every other source, and
are held to the same rights rule: nothing from an unlisted source is exported unless the source is approved (Active,
Degraded or Offline), not quarantined or blocked, with rights `Permitted`, and the listing is eligible. Unlisted
sources are not shown on the site, in the API or in the public repository files and feeds (`/repo*.json`,
`/sources.json`, `/custom`, `/g/`). Their apps are exported only through a private address that the operator gives
out directly (`/private/<token>/<installer>.json`; design:
[docs/design/unlisted-sources.md](design/unlisted-sources.md)). Anyone who has that address can use it and pass it
on; the operator can replace or withdraw it at any time.

Takedowns, corrections and appeals apply to unlisted sources exactly as to any other source: a takedown removes the
entry from the private address at its next request.

## Takedown and correction requests

Anyone may report an entry: use the **Report** button on an app or source page, the report form at
https://sideload.wacns.com/transparency, or `POST /api/v1/reports`. Include the entry (URL or bundle id), who you are
(rights holder, publisher, or on their behalf), what should change, and a way to reach you if you want an answer.

What happens:

1. Requests from rights holders or publishers about their own works are acted on promptly: the entry (or the whole
   source) is taken down and a new publication is generated, so it disappears from every export. Takedowns override
   grace periods and publication rollback ([runbooks.md, Emergency takedown](runbooks.md#emergency-takedown)).
2. Corrections (wrong name, category, developer, version data) are reviewed and applied by a moderator; the original
   upstream values are kept for provenance.
3. Every moderation action is recorded with its reason (`ModerationActions`, audit log).
4. Appeals: a publisher who believes a takedown was mistaken can reply with evidence of permission; the entry is
   restored only after review.

A takedown removes the link from Sideload and deletes Sideload's own copy, if it has one (Telegram channels). It does not
remove the file from the upstream server. Requests about the file itself go to the source's operator, whose address Sideload shows on the
source page when the source publishes one.

## Privacy notice

**Visitors and installers.** Sideload has no visitor accounts, no advertising and no third-party analytics. Requests
reach Sideload through Cloudflare, which processes visitors' IP addresses to deliver the site
(Cloudflare's own privacy policy applies). Sideload uses the client IP address in memory for rate limiting; its request
logs record method, path, status and duration with a correlation id, without query strings. In the path of a private
feed address the secret part is replaced by `[redacted]` before anything is logged. Container logs are kept on
a size-bounded rolling basis (3 files of 10 MB per container) and are overwritten as new entries arrive.

**Browser storage.** The site keeps a few values in the browser's own storage, so that a choice survives a reload or a
return to a page. They stay in that browser: the site sets no cookie for them and does not upload them as stored
values. Clearing the site's data in the browser removes them.

| Store | Key | What it holds |
|---|---|---|
| Local storage (kept until cleared) | `ih-theme` | the chosen colour theme: light, dark or system |
| Local storage (kept until cleared) | `ih-installer` | the installer last chosen for Add links, for example `sidestore`; the Install page has a button that removes it |
| Session storage (ends with the tab) | `ih-sources-return` | the address of the Sources list with its filters, for the back link of a source page |
| Session storage (ends with the tab) | `ih-sources-view` | the Sources list's filters, the number of loaded rows and the scroll position, restored on return |
| Session storage (ends with the tab) | `ih-source-selection` | the ids of the sources selected for the Repository Builder |

What these values describe does reach the server as part of the addresses the browser requests when a page uses
them:

- The installer you chose and the filters of a feed are in the path of that feed's address, for example
  `/custom/sidestore/limit=1000_sources=12.json`. A page that shows the "Add to installer" block requests that address
  once on its own, without a tap, to say how many app entries the feed contains. The path is recorded in the request
  log described above.
- The sources you selected are in the builder address the selection bar links to, for example
  `/builder?sources=12,15`, and the Sources filters, including the search text, are in the page and API addresses of
  the list. These are in the query string, which the request log does not record.

When the browser refuses storage, the site works without these values.

**Reports and source submissions.** A report stores the message you write, an optional contact address you choose to
give, and a one-way hash used to detect repeated abuse (`Reports.ReporterHash`), not the raw IP address. A source
submission stores the submitted URL and, when given, the submitter's name. These are used only to process the report
or submission.

**Administrators.** Admin accounts store a user name, a password hash, login timestamps, failed-login counters and
role memberships; admin actions are written to the audit log with the actor's name.

**Upstream data.** Sideload stores what sources publish about apps and developers (developer names as published). It
does not collect personal data from upstream sources beyond that.

**Retention.** Database content stays while it is needed for the catalog; reports and audit entries are kept for
accountability. Database backups are kept for up to about a month (7 daily + 4 weekly) and are readable only by the
server's root user (optionally encrypted). Deploy and backup logs on the server rotate weekly and are kept for 8 weeks.

**Your requests.** To access or delete personal data you gave Sideload (for example a contact address in a report),
send a request through the report form at https://sideload.wacns.com/transparency: the form is tied to an app or
source page, so paste the address of the page your earlier report or submission was about, choose the kind "Something
else", say what you want accessed or deleted, and give a way to reach you. Data still present in backups ages out with
the backups.

**Operator:** WACNS. **Contact:** the report form at https://sideload.wacns.com/transparency (no email address).

## Not covered

This document does not grant any licence to the listed apps, does not describe any app's own privacy practices, and is
not legal advice.
