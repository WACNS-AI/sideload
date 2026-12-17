-- Read-model support for the public API at catalog scale (spec §12, §17: 500k listings).
--
-- Versions.UpdateKey is the release time used by /updates and by every "newest first" ordering: the upstream release
-- date, or the first-seen time when the upstream gives none. It is a STORED generated column, so the writers do not
-- maintain it and it can be indexed: /updates walks IX_Versions_UpdateKey backwards and stops after one page.

ALTER TABLE Versions
  ADD COLUMN UpdateKey DATETIME(6) AS (COALESCE(ReleaseDate, FirstSeenAt)) STORED,
  ADD KEY IX_Versions_UpdateKey (UpdateKey),
  ADD KEY IX_Versions_Variant_UpdateKey (VariantId, UpdateKey);
;;
-- Per-application ordering keys computed from published listings only (PublishedFilter), refreshed by the API from
-- the read side when the catalog revision changes (PublicAppProjection). One row per application that was not merged
-- away at refresh time. Score is the best quality score among the sources publishing the app (-1: none or unknown);
-- PublishedUpdatedAt is the newest Versions.UpdateKey among its published listings ('1000-01-01': not published).
-- Used to order, seek and pre-filter (minScore, updatedWithin); every query still applies the live published predicate,
-- so a stale row can delay a re-ordering for one refresh but can never expose an unpublished application. Each index
-- also carries the other key, so the pre-filters are answered from the index being walked. No foreign key: the refresh must not take
-- locks on Applications rows that the ingestion writer holds.
CREATE TABLE PublicAppStats (
  ApplicationId BIGINT NOT NULL PRIMARY KEY,
  Score DECIMAL(5,1) NOT NULL,
  PublishedUpdatedAt DATETIME(6) NOT NULL,
  KEY IX_PublicAppStats_Score (Score, ApplicationId, PublishedUpdatedAt),
  KEY IX_PublicAppStats_Updated (PublishedUpdatedAt, ApplicationId, Score)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
;;
-- The catalog revision PublicAppStats reflects, and the highest application id it covers: applications created
-- after the refresh (Id > MaxApplicationId) are ordered with live keys until the next refresh.
CREATE TABLE PublicAppStatsState (
  Id TINYINT NOT NULL PRIMARY KEY,
  CatalogRevision BIGINT NOT NULL,
  MaxApplicationId BIGINT NOT NULL,
  RefreshedAt DATETIME(6) NULL
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
;;
INSERT INTO PublicAppStatsState (Id, CatalogRevision, MaxApplicationId, RefreshedAt) VALUES (1, -1, 0, NULL);
