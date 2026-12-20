-- Unlisted sources (spec §10): a source that is ingested and approved like any other but never appears on a public
-- surface; its listings are exported only through a secret per-source feed URL.
--
-- Additive only: every new column has a default (or is nullable), so the existing sources stay Listed and the previous
-- application image keeps running against this schema (deploy migrates before the new image serves).
--
-- Visibility is stored as the name of SourceVisibility. The column default is 'Listed'; code that reads a missing or
-- unknown value gets Unlisted (the enum's zero value), so a forgotten column hides the source instead of publishing it.
--
-- The private feed token itself is never stored: FeedTokenHash is the lower-case hex SHA-256 of the token (the feed route
-- looks a presented token up by this hash, one indexed equality), FeedTokenPrefix its first few characters for display in
-- the admin pages, FeedTokenCreatedAt when it was created or last rotated. One active token per source; NULL: none. The
-- unique index allows any number of NULLs.
ALTER TABLE Sources
  ADD COLUMN Visibility VARCHAR(32) NOT NULL DEFAULT 'Listed',
  ADD COLUMN FeedTokenHash CHAR(64) NULL,
  ADD COLUMN FeedTokenPrefix VARCHAR(16) NULL,
  ADD COLUMN FeedTokenCreatedAt DATETIME(6) NULL,
  ADD UNIQUE KEY UX_Sources_FeedTokenHash (FeedTokenHash)
;;
-- Applications, Variants and Versions rows are shared between sources. UnlistedOnly = 1 marks a row an Unlisted source
-- created and no Listed source has observed yet: a placeholder that holds nothing the source stated (the application's
-- name is its bundle id, the variant's label is empty, the version has no date, minimum OS or changelog). The first
-- Listed source that observes it writes its own values, as it would for a new row, and clears the flag.
ALTER TABLE Applications
  ADD COLUMN UnlistedOnly TINYINT(1) NOT NULL DEFAULT 0
;;
ALTER TABLE Variants
  ADD COLUMN UnlistedOnly TINYINT(1) NOT NULL DEFAULT 0
;;
ALTER TABLE Versions
  ADD COLUMN UnlistedOnly TINYINT(1) NOT NULL DEFAULT 0
;;
-- What an Unlisted source itself states about a version it lists, kept with its own provenance row and never written to
-- the shared Versions row. Written only while the observing source is Unlisted; NULL for every Listed source.
ALTER TABLE VersionSources
  ADD COLUMN StatedReleaseDate DATETIME(6) NULL,
  ADD COLUMN StatedMinOS VARCHAR(32) NULL,
  ADD COLUMN StatedChangelog TEXT NULL
;;
-- What an Unlisted source itself states about a listing (one variant of an application), kept per source and never
-- written to the shared Applications, Variants, Developers, Tags or Screenshots rows. ScreenshotsJson is a JSON array of
-- URL strings in order, TagsJson a JSON array of tag strings as stated. Written only while the source is Unlisted and
-- deleted when it becomes Listed. Read by the private feed only.
CREATE TABLE SourceListingMetadata (
  SourceId BIGINT NOT NULL,
  VariantId BIGINT NOT NULL,
  Name VARCHAR(200) NOT NULL,
  VariantLabel VARCHAR(200) NOT NULL,
  Developer VARCHAR(200) NULL,
  Subtitle VARCHAR(300) NULL,
  Description TEXT NULL,
  IconUrl VARCHAR(2048) NULL,
  Category VARCHAR(32) NOT NULL DEFAULT 'Unknown',
  ModificationType VARCHAR(32) NOT NULL DEFAULT 'Unknown',
  ScreenshotsJson JSON NULL,
  TagsJson JSON NULL,
  UpdatedAt DATETIME(6) NOT NULL,
  PRIMARY KEY (SourceId, VariantId),
  KEY IX_SourceListingMetadata_Variant (VariantId),
  CONSTRAINT FK_SourceListingMetadata_Source FOREIGN KEY (SourceId) REFERENCES Sources (Id) ON DELETE CASCADE,
  CONSTRAINT FK_SourceListingMetadata_Variant FOREIGN KEY (VariantId) REFERENCES Variants (Id) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
