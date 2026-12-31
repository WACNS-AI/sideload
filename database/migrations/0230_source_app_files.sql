-- Every app file found in the releases of a GitHub or GitLab source (ADR 0017), listed or not: what is inside it, what
-- became of it and why. ReadDone = 0: not opened yet, or it could not be reached and is tried again.
CREATE TABLE SourceAppFiles (
  Id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
  SourceId BIGINT NOT NULL,
  FileKey CHAR(64) NOT NULL,
  FileName VARCHAR(300) NOT NULL,
  Url VARCHAR(2048) NOT NULL,
  ReleaseTag VARCHAR(100) NOT NULL,
  SizeBytes BIGINT NULL,
  PublishedAt DATETIME(6) NULL,
  BundleId VARCHAR(255) NULL,
  AppKey VARCHAR(512) NULL,
  AppName VARCHAR(200) NULL,
  AppVersion VARCHAR(200) NULL,
  IconHash CHAR(64) NULL,
  Doubt VARCHAR(300) NULL,
  Attempts INT NOT NULL DEFAULT 0,
  ReadDone TINYINT(1) NOT NULL DEFAULT 0,
  State VARCHAR(32) NOT NULL,
  Reason VARCHAR(500) NULL,
  InList TINYINT(1) NOT NULL DEFAULT 1,
  FirstSeenAt DATETIME(6) NOT NULL,
  UpdatedAt DATETIME(6) NOT NULL,
  UNIQUE KEY UX_SourceAppFiles_Source_File (SourceId, FileKey),
  KEY IX_SourceAppFiles_State (State, Id),
  CONSTRAINT FK_SourceAppFiles_Source FOREIGN KEY (SourceId) REFERENCES Sources (Id) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci
;;
-- What is known about each app of a source other than its own: the result of the automatic checks, and the decision of an
-- administrator, which always wins. AppKey: the app ID, with the name for an edition that shares the ID of the own app.
CREATE TABLE SourceApps (
  SourceId BIGINT NOT NULL,
  AppKey VARCHAR(512) NOT NULL,
  Verdict VARCHAR(32) NOT NULL,
  Reason VARCHAR(500) NULL,
  Attempts INT NOT NULL DEFAULT 0,
  CheckedAt DATETIME(6) NOT NULL,
  Decision VARCHAR(32) NULL,
  DecisionReason VARCHAR(1000) NULL,
  DecidedBy VARCHAR(200) NULL,
  DecidedAt DATETIME(6) NULL,
  PRIMARY KEY (SourceId, AppKey),
  CONSTRAINT FK_SourceApps_Source FOREIGN KEY (SourceId) REFERENCES Sources (Id) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci
;;
-- The sources of one project are found by the beginning of their address.
ALTER TABLE Sources ADD KEY IX_Sources_CanonicalUrl (CanonicalUrl(191))
