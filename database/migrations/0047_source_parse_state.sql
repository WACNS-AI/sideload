-- Which adapter (format/version) and adapter settings produced each source's current data. Ingestion re-parses an
-- unchanged upstream document when this fingerprint no longer matches, so adapter fixes and settings edits reach
-- dormant sources (spec §6, §11: explicit adapter versions).

CREATE TABLE SourceParseState (
  SourceId BIGINT NOT NULL PRIMARY KEY,
  ParseFingerprint CHAR(64) NOT NULL,
  AdapterVersion VARCHAR(64) NOT NULL,
  UpdatedAt DATETIME(6) NOT NULL,
  CONSTRAINT FK_SourceParseState_Source FOREIGN KEY (SourceId) REFERENCES Sources (Id) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
