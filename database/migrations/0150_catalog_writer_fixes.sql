-- Catalog writer fixes, round 2 (spec §8, §10).
--
-- The source that supplied each of the application's subtitle, description, icon, developer and category, when it is not
-- the display provider (Applications.DisplaySourceId). NULL: the value came from the display provider (or is a legacy
-- value or one an admin set, judged by the provider like before). A non-provider source fills gaps the provider leaves unknown; recording it lets the writer drop
-- such a value once its source is no longer publishable (quarantined, blocked, rights revoked, deleted) instead of
-- keeping it under the provider's name, and lets readers judge each field by its own source. No foreign key, for the
-- same reason as DisplaySourceId: the writer must not take locks on Sources rows an admin update holds, and a deleted
-- source simply reads as not publishable.
ALTER TABLE Applications
  ADD COLUMN SubtitleSourceId BIGINT NULL,
  ADD COLUMN DescriptionSourceId BIGINT NULL,
  ADD COLUMN IconSourceId BIGINT NULL,
  ADD COLUMN DeveloperSourceId BIGINT NULL,
  ADD COLUMN CategorySourceId BIGINT NULL
;;
-- Which source states which tag of an application. ApplicationTags stays the published set (readers are unchanged); the
-- writer keeps it equal to the tags of the sources that count for the application: those that list it now (not absent)
-- and are publishable, or, while no publishable source lists it, every source that lists it. Each observation replaces
-- the observing source's own tags of the applications it lists, so a tag removed upstream, or stated only by a source
-- that lost the right to publish, leaves ApplicationTags. Tags no source is recorded for (set by an admin split) are left
-- alone.
CREATE TABLE ApplicationTagSources (
  ApplicationId BIGINT NOT NULL,
  TagId INT NOT NULL,
  SourceId BIGINT NOT NULL,
  PRIMARY KEY (ApplicationId, TagId, SourceId),
  KEY IX_ApplicationTagSources_Source (SourceId),
  KEY IX_ApplicationTagSources_Tag (TagId),
  CONSTRAINT FK_ApplicationTagSources_App FOREIGN KEY (ApplicationId) REFERENCES Applications (Id) ON DELETE CASCADE,
  CONSTRAINT FK_ApplicationTagSources_Tag FOREIGN KEY (TagId) REFERENCES Tags (Id) ON DELETE CASCADE,
  CONSTRAINT FK_ApplicationTagSources_Source FOREIGN KEY (SourceId) REFERENCES Sources (Id) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
;;
-- Existing tags were recorded without their source: attribute each to every source that lists (or listed) the application,
-- so none disappears before its sources are observed again. Each source's next observation then replaces its own set; the
-- tags of a source that no longer lists the application leave at the application's next observation.
INSERT IGNORE INTO ApplicationTagSources (ApplicationId, TagId, SourceId)
SELECT DISTINCT at.ApplicationId, at.TagId, vs.SourceId
FROM ApplicationTags at
JOIN Variants v ON v.ApplicationId = at.ApplicationId
JOIN Versions ver ON ver.VariantId = v.Id
JOIN VersionSources vs ON vs.VersionId = ver.Id
;;
-- Release dates more than two days in the future were accepted from upstreams (up to two years) and pinned their builds
-- as the newest. They are upstream errors: unknown, as the source adapters now read them (JsonRead.MaxFutureSkew).
-- The cleanup changes what is published (dates, the order of /updates), so the catalog is marked dirty first, as
-- CatalogWriter.BumpRevisionAsync does: exports and the revision-keyed read-model cache are rebuilt. Only when there is
-- something to clean up: a fresh database stays at revision 0 and clean.
UPDATE CatalogState SET Revision = Revision + 1, DirtySince = COALESCE(DirtySince, UTC_TIMESTAMP(6)), UpdatedAt = UTC_TIMESTAMP(6)
WHERE Id = 1 AND EXISTS (SELECT 1 FROM Versions WHERE ReleaseDate > UTC_TIMESTAMP(6) + INTERVAL 2 DAY)
;;
UPDATE Versions SET ReleaseDate = NULL WHERE ReleaseDate > UTC_TIMESTAMP(6) + INTERVAL 2 DAY
;;
UPDATE Applications a SET LatestReleaseDate = (
  SELECT MAX(ver.ReleaseDate) FROM Versions ver JOIN Variants v ON v.Id = ver.VariantId WHERE v.ApplicationId = a.Id)
WHERE a.LatestReleaseDate > UTC_TIMESTAMP(6) + INTERVAL 2 DAY
