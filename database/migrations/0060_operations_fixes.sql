-- Operations review fixes.
-- Daily absent-listing sweep (RetentionService): WHERE Eligibility IN ('Eligible','PendingReview') AND AbsentSince < @cutoff.
-- Eligibility leads because swept rows keep AbsentSince after they become 'Absent'; an index led by AbsentSince would
-- range over that ever-growing set on every batch.
ALTER TABLE VersionSources ADD KEY IX_VersionSources_Eligibility_Absent (Eligibility, AbsentSince);
;;
-- Incident hysteresis (spec §15): consecutive bad evaluations of a condition that has no open incident yet, and
-- consecutive good evaluations of an open incident whose condition has cleared. Kept in the database so several
-- evaluators (and restarts) share one count. A row exists only while a streak is in progress.
CREATE TABLE IncidentStreaks (
  DedupKey VARCHAR(191) NOT NULL PRIMARY KEY,
  Kind VARCHAR(64) NOT NULL,
  BadCount INT NOT NULL DEFAULT 0,
  GoodCount INT NOT NULL DEFAULT 0,
  UpdatedAt DATETIME(6) NOT NULL,
  KEY IX_IncidentStreaks_Kind (Kind)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
