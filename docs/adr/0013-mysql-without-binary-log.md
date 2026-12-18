# ADR 0013: MySQL runs without a binary log; recovery relies on dumps

- Status: accepted
- Date: 2026-12-18

## Context

MySQL 8 enables the binary log by default: row format, full before and after row images, kept for 30 days
(`binlog_expire_logs_seconds=2592000`). Sideload's MySQL ([ADR 0002](0002-own-mysql-container.md)) has no replica.
Backups are `mysqldump --single-transaction` files (daily at 03:30 UTC, and before every deploy's migrations;
`deploy/backup.sh`). Ingestion rewrites the version rows of a source each time its document changes. With full row
images, that is roughly 10-20 KB of binary log per version per changed fetch. At a few hundred sources this comes to
gigabytes a day, kept for a month in `/var/lib/sideload-mysql`, on the server's one disk (96 GB), which the owner's other
projects share.

## Decision

The db service runs with `--skip-log-bin` (`deploy/compose.yml`), and so does the restore drill's throwaway server
(`deploy/restore-drill.sh`). `scripts/lint-deploy.sh` refuses a compose file or drill without it.

## Consequences

- No binary log growth. Disk use is the data and the dumps.
- **No point-in-time recovery.** A restore returns to the newest usable dump: RPO 24 hours (the spec's target), or
  less when a deploy took a pre-deploy dump since. Catalog data ingested after that dump is fetched again from the
  sources by the normal schedule. Admin changes made after it (takedowns, moderation, settings, users) are lost, and
  so are their audit rows and the reports that asked for them: the audit log and the report form write to the same
  database that is restored. They must be re-applied from records kept outside it (the operator's notes and
  correspondence, and a copy of the publication generations on disk taken before the app starts again). Takedowns come first: the app
  publishes from the restored catalog on its own, so one made after the dump is public again until it is re-applied
  (docs/runbooks.md, "Database failure / restore", step 4).
- No replication is possible without turning the log back on.
- Binary log files written before the change are not removed by MySQL once the log is off. They are deleted once by
  hand right after the first deploy with the change (docs/deploy.md, "Database settings"; the commands are step 1 of
  docs/runbooks.md, "Disk pressure").
- If point-in-time recovery is ever required, enable the log with a short retention
  (`--binlog-expire-logs-seconds=172800 --binlog-row-image=MINIMAL`), back the log files up off-site, and record that
  in a new ADR.
