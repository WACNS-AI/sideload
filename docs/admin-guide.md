# Sideload admin guide

How to run Sideload by WACNS from its admin panel at `https://sideload.wacns.com/admin`: every page, every button and field, who can use it, what it changes, and how to undo it. Written from the code as deployed on 2026-12-18.

| Section | Pages | Read it when you want to |
|---|---|---|
| [1. Access](admin-guide/01-access.md) | Sign-in, Your account, Two-factor sign-in, roles and permissions matrix | Sign in, change your password, turn on two-factor sign-in, understand what each role can do, recover from a lockout |
| [2. Sources](admin-guide/02-sources.md) | Overview, Sources, Discovery queue | Add or approve a source, set its rights and trust, read the overview tiles, handle a source that shrank or went offline |
| [3. Catalog](admin-guide/03-catalog.md) | Catalog, Reports, Download health | Correct an app, merge or split apps, exclude or take down a listing, handle a report, check broken download links |
| [4. Operations](admin-guide/04-operations.md) | Publications, Jobs, Incidents, Backups | Publish now, roll back the public files, retry or cancel a job, resolve an incident, check backups |
| [5. Settings](admin-guide/05-settings.md) | Settings | Change how Sideload behaves (polling, limits, retention, publication, alerts), and see which values stay in environment variables and why |
| [6. People and alerts](admin-guide/06-people-and-alerts.md) | Notifications, Users and API keys, Audit log | Set up Telegram or Discord alerts, add an admin, create an API key, find who changed what |

## The rule that decides what is public

A listing appears in the public files and API only when its source is **approved** (status Active, Degraded or Offline, the last for at most 30 days), its **trust** is not Quarantined or Blocked, and its **rights** are **Permitted**. Takedowns and exclusions always win, also over a rollback. Section 2 explains each state.

## First steps for a new owner

1. Sign in as `owner`, then change your password under **Your account** and turn on two-factor sign-in ([section 1](admin-guide/01-access.md)).
2. Add sources from the researched list in [docs/candidate-sources.md](candidate-sources.md) under **Sources → Add a source**, and set **Rights: Permitted** only after checking the evidence ([section 2](admin-guide/02-sources.md)).
3. Set up a notification channel under **Notifications** and send a test message ([section 6](admin-guide/06-people-and-alerts.md)).

## Known gaps the guide points out

These are product issues found while writing the guide; each is also flagged in its section.

- Two-factor accounts cannot finish signing in through the page from a network flagged as restricted after many failed attempts: the code field never appears (section 1).
- The **admin.publish** API key scope help text says it includes Operator rights; the server grants only publication rights plus read (sections 1, 4, 6).
- The Approve dialog offers Quarantined and Blocked trust, which the server refuses (section 2).
- Accepting a suspicious source shrink has no button; it is an Owner-only API call (sections 2, 6).
- The notification channel name box accepts 200 characters, the server 100 (section 6).
- There is no side-by-side compare of two publications in the panel; compare their file hashes instead (section 4).

Operational procedures (restore, rotation of secrets, emergencies) are in [docs/runbooks.md](runbooks.md).
