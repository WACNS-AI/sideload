-- Catalog writer fixes (spec §6, §8, §10).
--
-- One row per canonical bundle id the writer has ever ingested. The writer locks the rows of a batch's bundle ids
-- (SELECT ... FOR UPDATE, in index order) before it looks applications up, so two sources ingested at the same time
-- cannot both create an application for one bundle id. Applications.CanonicalBundleId itself stays non-unique: admins
-- may split one bundle id into several applications. Same collation as Applications.CanonicalBundleId, so the lock
-- identity is the lookup identity. Rows are never deleted; they carry no data.
CREATE TABLE ApplicationBundleLocks (
  CanonicalBundleId VARCHAR(255) NOT NULL PRIMARY KEY
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
;;
-- A download link its source no longer lists while it still lists the link's version (a re-upload, a CDN move, the
-- removal of a compromised build): set by the writer, cleared when the source lists the URL again. A retired link is
-- never published. Links of a version the source stopped listing altogether are not retired: the version's
-- VersionSources.AbsentSince grace period applies to them.
ALTER TABLE DownloadLinks
  ADD COLUMN RetiredAt DATETIME(6) NULL
;;
-- The source whose observation supplied Applications.Name, Subtitle, Description, IconUrl and the application's
-- screenshot set (Screenshots.SourceId of the current set). The writer takes display metadata from a publishable source
-- (approved, not quarantined/blocked, rights Permitted) whenever one lists the application; readers hide Subtitle,
-- Description and IconUrl when this source is no longer publishable. NULL: written before this column existed
-- (unknown provider, shown as is until a publishable source takes over). No foreign key on purpose: the writer must not
-- take locks on Sources rows an admin update holds, and a deleted source simply reads as not publishable.
ALTER TABLE Applications
  ADD COLUMN DisplaySourceId BIGINT NULL
