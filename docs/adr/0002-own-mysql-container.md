# ADR 0002: Own MySQL container, not shared with kingshot

- Status: accepted
- Date: 2026-12-17

## Context

The server already runs MySQL 8.0 for the owner's live site (compose project `kingshot`, 5 GB limit, 2 GB buffer
pool). Adding an `ipahub` database to it would save memory (about 768 MiB) but couples the two: a migration, a lock,
a runaway query, a restore or a MySQL restart on one side affects the live site; credentials and backups would mix;
and Sideload's deploy would need rights on the other project's container.

## Decision

Sideload runs its own `mysql:8.0.44` container (`db` in `deploy/compose.yml`) with data in `/var/lib/sideload-mysql`,
sized small: `innodb_buffer_pool_size=256M`, `max_connections=60`, `performance_schema=OFF`, `mem_limit 768m`,
`cpu_shares 256`. No published port; only the `sideload` network and `docker compose -p sideload exec` reach it.

## Consequences

- Full isolation: Sideload can be stopped, restored, upgraded or removed without touching the live site.
- About 768 MiB more memory and one more image on the server (docs/operations.md).
- The small buffer pool is a guess, not a measurement; raise it after observing the working set.
- Same major version and syntax as the rest of the owner's stack (MySQL 8.0, utf8mb4).
