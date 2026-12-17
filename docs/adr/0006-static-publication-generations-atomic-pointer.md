# ADR 0006: Static publication generations with an atomic pointer switch

- Status: accepted
- Date: 2026-12-17

## Context

Installers fetch repository JSON often and expect it to be complete and consistent. Generating it per request would
load the database; writing files in place could expose a half-written file; and a bad export needs a fast rollback
(spec §11, §15: under 1 minute).

## Decision

The publisher builds every export of one catalog revision into a staging folder, validates and hashes it, writes
`.br`/`.gz` siblings, then seals it as an immutable generation and switches a one-line pointer file by `rename(2)` on
the same filesystem (`src/IPAHub.Infrastructure/Storage/FilePublicationStore.cs`):

```
/data/publications/staging/{gen}/      being written
/data/publications/generations/{gen}/  sealed, immutable
/data/publications/current             names the live generation (atomic rename)
/data/publications/previous            the last switch: replaced generation, new generation, time
```

`PublicationEndpoints` serves the current generation at `/repo*.json` and versioned copies at `/g/{gen}/...`. Only the
current generation and, for `Publication:PreviousGenerationGraceSeconds` (300) after a switch, the one it replaced are
served there, and never a generation created before the latest revocation: an unreversed listing takedown or
exclusion, or a source whose rights were revoked or that was quarantined, blocked, disabled or retired (spec §10, §11). The
store records each switch in `/data/publications/previous`. `/g/` responses are `immutable` but their max-age never
outlives that window. `Publication:KeepGenerations` (10) bounds how many stay on disk for rollback. A failed build never
moves the pointer, so the last good generation stays live.

## Consequences

- Rollback is a pointer switch (admin API), effectively instant.
- Requests cost a file read. ETags are the SHA-256 of the file content (from the generation's manifest, plus a
  `-br`/`-gz` suffix per content coding), so a 304 needs no read and a file unchanged by a new publication still
  revalidates.
- `/data` must be one filesystem (it is a single bind mount, `/opt/sideload/data`).
- Takedowns must regenerate rather than roll back past the takedown, and old generations may need deleting
  (runbooks, "Emergency takedown").
- The data folder is not backed up: generations are rebuilt from the database.
