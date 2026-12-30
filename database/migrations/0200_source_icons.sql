-- Icons read from app files (ADR 0015): per source, the file last looked at (SHA-256 of its address, size and digest) and
-- the icon found in it ({Storage:Root}/icons, by SHA-256). Done = 0: the file could not be reached and is tried again.
CREATE TABLE SourceIcons (
  SourceId BIGINT NOT NULL PRIMARY KEY,
  FileKey CHAR(64) NOT NULL,
  IconHash CHAR(64) NULL,
  Attempts INT NOT NULL,
  Done TINYINT(1) NOT NULL,
  CheckedAt DATETIME(6) NOT NULL,
  CONSTRAINT FK_SourceIcons_Source FOREIGN KEY (SourceId) REFERENCES Sources (Id) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci
;;
-- Until now a GitHub releases source without an icon setting showed the picture of the repository's owner, which says
-- nothing about the app. Those pictures go: a stored icon is otherwise kept when its source states none. A picture set in a
-- source's settings comes back with its next fetch.
UPDATE Applications a JOIN Sources s ON s.Id = COALESCE(a.IconSourceId, a.DisplaySourceId)
SET a.IconUrl = NULL, a.IconSourceId = NULL
WHERE s.Format = 'GitHubReleases' AND a.IconUrl REGEXP '^https://github[.]com/[A-Za-z0-9_-]+[.]png$'
;;
UPDATE SourceListingMetadata m JOIN Sources s ON s.Id = m.SourceId
SET m.IconUrl = NULL
WHERE s.Format = 'GitHubReleases' AND m.IconUrl REGEXP '^https://github[.]com/[A-Za-z0-9_-]+[.]png$'
;;
-- The same for the sources themselves, which are also fetched within three hours, spread out, instead of when they are
-- next due (up to a day): that fetch reads the icon.
UPDATE Sources
SET IconUrl = CASE WHEN IconUrl REGEXP '^https://github[.]com/[A-Za-z0-9_-]+[.]png$' THEN NULL ELSE IconUrl END,
    NextRunAt = LEAST(COALESCE(NextRunAt, UTC_TIMESTAMP(6)), UTC_TIMESTAMP(6) + INTERVAL (Id % 180) MINUTE)
WHERE Format = 'GitHubReleases' AND Status IN ('Active', 'Degraded')
