-- Operations module (spec §15): at most one open incident per dedup key, enforced by the database so several
-- schedulers can evaluate health at once. The generated column is NULL for resolved incidents (NULLs never collide).
ALTER TABLE Incidents
  ADD COLUMN OpenDedupKey VARCHAR(191) GENERATED ALWAYS AS (CASE WHEN State = 'Open' THEN DedupKey ELSE NULL END) STORED,
  ADD UNIQUE KEY UX_Incidents_OpenDedup (OpenDedupKey);
;;
-- Download checks: hourly rate budget and retention both filter on CheckedAt alone.
ALTER TABLE DownloadChecks ADD KEY IX_DownloadChecks_CheckedAt (CheckedAt);
;;
-- Retention of finished jobs filters on State + UpdatedAt.
ALTER TABLE ScheduledJobs ADD KEY IX_ScheduledJobs_State_Updated (State, UpdatedAt);
;;
-- Outbox retention filters on State + CreatedAt.
ALTER TABLE NotificationOutbox ADD KEY IX_NotificationOutbox_State_Created (State, CreatedAt);
