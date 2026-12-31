# ADR 0004: No IPA binary hosting

- Status: accepted
- Date: 2026-12-17
- Amended by: [ADR 0015](0015-icons-from-app-files.md) (app icons are stored),
  [ADR 0016](0016-telegram-channels.md) (files of approved Telegram channels are stored and served)

## Context

Spec §9 compares direct links, a redirect resolver, a streaming proxy, a bounded cache and mirrors. Hosting binaries
needs explicit redistribution rights per app, and the numbers do not fit the server: 25,000 apps x 150 MB is about
3.75 TB against 96 GB of disk, and proxying 10,000 downloads x 150 MB is about 1.5 TB of egress.

## Decision

Sideload stores and serves **metadata only**. Every `downloadURL` in the exports and the API is the original upstream
URL, preserved byte for byte (signed query strings included, `src/IPAHub.Domain/UrlCanonicalizer.cs`). There is no
proxy, cache or mirror endpoint for IPA files, and link checks never download whole files (spec §9).

## Consequences

- 0 GB of binaries; no redistribution liability for files; egress stays small (JSON only).
- Availability of downloads depends on the upstreams; Sideload can only report link state and offer alternatives that
  are the same build.
- Download counts cannot be measured (the client downloads directly).
- A takedown removes the link from every export; there is no file of ours to delete.
- Revisiting this (resolver, selective mirror) needs a new ADR with explicit permissions and quotas.
