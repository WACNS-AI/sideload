-- IPAHub initial schema (spec §7). UTC DATETIME(6), utf8mb4, BIGINT ids, enums stored as names.
-- Statements are separated by a line holding only ";;" so the runner can split without parsing SQL.

CREATE TABLE Sources (
  Id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
  Name VARCHAR(200) NOT NULL,
  CanonicalUrl VARCHAR(2048) NOT NULL,
  UrlHash CHAR(64) NOT NULL,
  Format VARCHAR(32) NOT NULL DEFAULT 'Unknown',
  Status VARCHAR(32) NOT NULL DEFAULT 'PendingApproval',
  TrustState VARCHAR(32) NOT NULL DEFAULT 'Unreviewed',
  RightsState VARCHAR(32) NOT NULL DEFAULT 'Unknown',
  RightsEvidence VARCHAR(2000) NULL,
  Description VARCHAR(4000) NULL,
  IconUrl VARCHAR(2048) NULL,
  Website VARCHAR(2048) NULL,
  ParentSourceId BIGINT NULL,
  DiscoveredFrom VARCHAR(2048) NULL,
  ActivityTier VARCHAR(32) NOT NULL DEFAULT 'Normal',
  PollOverrideMinutes INT NULL,
  NextRunAt DATETIME(6) NULL,
  LastFetchAt DATETIME(6) NULL,
  LastSuccessAt DATETIME(6) NULL,
  LastChangedAt DATETIME(6) NULL,
  ConsecutiveFailures INT NOT NULL DEFAULT 0,
  ETag VARCHAR(512) NULL,
  LastModified VARCHAR(128) NULL,
  LastContentHash CHAR(64) NULL,
  LastSchemaVersion VARCHAR(32) NULL,
  EntryCount INT NOT NULL DEFAULT 0,
  QualityScore DECIMAL(5,1) NULL,
  QualitySamples INT NOT NULL DEFAULT 0,
  SettingsJson JSON NULL,
  CreatedAt DATETIME(6) NOT NULL,
  UpdatedAt DATETIME(6) NOT NULL,
  RowVersion INT NOT NULL DEFAULT 0,
  UNIQUE KEY UX_Sources_UrlHash (UrlHash),
  KEY IX_Sources_Status_NextRunAt (Status, NextRunAt),
  CONSTRAINT FK_Sources_Parent FOREIGN KEY (ParentSourceId) REFERENCES Sources (Id) ON DELETE SET NULL
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
;;
CREATE TABLE SourceAliases (
  Id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
  SourceId BIGINT NOT NULL,
  Url VARCHAR(2048) NOT NULL,
  UrlHash CHAR(64) NOT NULL,
  CreatedAt DATETIME(6) NOT NULL,
  UNIQUE KEY UX_SourceAliases_UrlHash (UrlHash),
  CONSTRAINT FK_SourceAliases_Source FOREIGN KEY (SourceId) REFERENCES Sources (Id) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
;;
CREATE TABLE DiscoveryCandidates (
  Id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
  Url VARCHAR(2048) NOT NULL,
  UrlHash CHAR(64) NOT NULL,
  DiscoveredFrom VARCHAR(2048) NULL,
  DiscoveredFromSourceId BIGINT NULL,
  SubmittedBy VARCHAR(200) NULL,
  State VARCHAR(32) NOT NULL DEFAULT 'Discovered',
  DetectedFormat VARCHAR(32) NULL,
  DetectedName VARCHAR(200) NULL,
  DetectedEntryCount INT NULL,
  Evidence VARCHAR(4000) NULL,
  ReviewNote VARCHAR(2000) NULL,
  ReviewedBy BIGINT NULL,
  ReviewedAt DATETIME(6) NULL,
  ApprovedSourceId BIGINT NULL,
  FirstSeenAt DATETIME(6) NOT NULL,
  LastSeenAt DATETIME(6) NOT NULL,
  UNIQUE KEY UX_DiscoveryCandidates_UrlHash (UrlHash),
  KEY IX_DiscoveryCandidates_State (State, FirstSeenAt)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
;;
CREATE TABLE SourceFetchHistory (
  Id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
  SourceId BIGINT NOT NULL,
  StartedAt DATETIME(6) NOT NULL,
  DurationMs INT NOT NULL,
  HttpStatus INT NULL,
  Result VARCHAR(32) NOT NULL,
  Bytes BIGINT NULL,
  ErrorCode VARCHAR(64) NULL,
  ErrorMessage VARCHAR(1000) NULL,
  ContentHash CHAR(64) NULL,
  EntryCount INT NULL,
  CorrelationId VARCHAR(64) NULL,
  KEY IX_SourceFetchHistory_Source_Started (SourceId, StartedAt),
  CONSTRAINT FK_SourceFetchHistory_Source FOREIGN KEY (SourceId) REFERENCES Sources (Id) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
;;
CREATE TABLE SourceSnapshots (
  Id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
  SourceId BIGINT NOT NULL,
  ContentHash CHAR(64) NOT NULL,
  StorageKey VARCHAR(512) NOT NULL,
  SizeBytes BIGINT NOT NULL,
  SchemaVersion VARCHAR(32) NULL,
  CreatedAt DATETIME(6) NOT NULL,
  UNIQUE KEY UX_SourceSnapshots_Source_Hash (SourceId, ContentHash),
  CONSTRAINT FK_SourceSnapshots_Source FOREIGN KEY (SourceId) REFERENCES Sources (Id) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
;;
CREATE TABLE Developers (
  Id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
  Name VARCHAR(200) NOT NULL,
  NameKey VARCHAR(200) NOT NULL,
  PublisherIdentity VARCHAR(200) NULL,
  CreatedAt DATETIME(6) NOT NULL,
  UNIQUE KEY UX_Developers_NameKey (NameKey)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
;;
CREATE TABLE Categories (
  Id INT NOT NULL AUTO_INCREMENT PRIMARY KEY,
  Slug VARCHAR(64) NOT NULL,
  Name VARCHAR(100) NOT NULL,
  SortOrder INT NOT NULL DEFAULT 0,
  UNIQUE KEY UX_Categories_Slug (Slug)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
;;
INSERT INTO Categories (Slug, Name, SortOrder) VALUES
  ('unknown', 'Uncategorized', 99), ('games', 'Games', 1), ('apps', 'Apps', 2), ('emulators', 'Emulators', 3),
  ('utilities', 'Utilities', 4), ('developer-tools', 'Developer tools', 5);
;;
CREATE TABLE Applications (
  Id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
  CanonicalBundleId VARCHAR(255) NOT NULL,
  DeveloperId BIGINT NULL,
  Name VARCHAR(200) NOT NULL,
  Subtitle VARCHAR(300) NULL,
  Description TEXT NULL,
  IconUrl VARCHAR(2048) NULL,
  Category VARCHAR(32) NOT NULL DEFAULT 'Unknown',
  CategoryLocked TINYINT(1) NOT NULL DEFAULT 0,
  LatestVersionRaw VARCHAR(100) NULL,
  LatestReleaseDate DATETIME(6) NULL,
  IsPublished TINYINT(1) NOT NULL DEFAULT 0,
  MergedIntoId BIGINT NULL,
  CreatedAt DATETIME(6) NOT NULL,
  UpdatedAt DATETIME(6) NOT NULL,
  KEY IX_Applications_Bundle (CanonicalBundleId),
  KEY IX_Applications_Category_Updated (Category, LatestReleaseDate),
  KEY IX_Applications_Updated (UpdatedAt),
  FULLTEXT KEY FT_Applications_Search (Name, CanonicalBundleId, Description),
  CONSTRAINT FK_Applications_Developer FOREIGN KEY (DeveloperId) REFERENCES Developers (Id) ON DELETE SET NULL,
  CONSTRAINT FK_Applications_MergedInto FOREIGN KEY (MergedIntoId) REFERENCES Applications (Id) ON DELETE SET NULL
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
;;
CREATE TABLE ApplicationAliases (
  Id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
  ApplicationId BIGINT NOT NULL,
  AliasType VARCHAR(32) NOT NULL,
  Value VARCHAR(512) NOT NULL,
  SourceId BIGINT NULL,
  CreatedAt DATETIME(6) NOT NULL,
  UNIQUE KEY UX_ApplicationAliases (ApplicationId, AliasType, Value(191)),
  CONSTRAINT FK_ApplicationAliases_App FOREIGN KEY (ApplicationId) REFERENCES Applications (Id) ON DELETE CASCADE,
  CONSTRAINT FK_ApplicationAliases_Source FOREIGN KEY (SourceId) REFERENCES Sources (Id) ON DELETE SET NULL
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
;;
CREATE TABLE Variants (
  Id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
  ApplicationId BIGINT NOT NULL,
  VariantKey VARCHAR(191) NOT NULL,
  Label VARCHAR(200) NOT NULL,
  ModificationType VARCHAR(32) NOT NULL DEFAULT 'Unknown',
  ProvenanceState VARCHAR(32) NOT NULL DEFAULT 'Unverified',
  CreatedAt DATETIME(6) NOT NULL,
  UpdatedAt DATETIME(6) NOT NULL,
  UNIQUE KEY UX_Variants_App_Key (ApplicationId, VariantKey),
  CONSTRAINT FK_Variants_App FOREIGN KEY (ApplicationId) REFERENCES Applications (Id) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
;;
CREATE TABLE Versions (
  Id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
  VariantId BIGINT NOT NULL,
  VersionRaw VARCHAR(100) NOT NULL,
  BuildRaw VARCHAR(100) NOT NULL DEFAULT '',
  ReleaseDate DATETIME(6) NULL,
  MinOS VARCHAR(32) NULL,
  Changelog TEXT NULL,
  MetadataHash CHAR(64) NULL,
  FirstSeenAt DATETIME(6) NOT NULL,
  LastSeenAt DATETIME(6) NOT NULL,
  UNIQUE KEY UX_Versions_Variant_Version_Build (VariantId, VersionRaw, BuildRaw),
  KEY IX_Versions_Variant_Release (VariantId, ReleaseDate),
  KEY IX_Versions_FirstSeen (FirstSeenAt),
  CONSTRAINT FK_Versions_Variant FOREIGN KEY (VariantId) REFERENCES Variants (Id) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
;;
CREATE TABLE VersionSources (
  VersionId BIGINT NOT NULL,
  SourceId BIGINT NOT NULL,
  ExternalEntryId VARCHAR(191) NOT NULL DEFAULT '',
  FirstSeenAt DATETIME(6) NOT NULL,
  LastSeenAt DATETIME(6) NOT NULL,
  AbsentSince DATETIME(6) NULL,
  Eligibility VARCHAR(32) NOT NULL DEFAULT 'PendingReview',
  RawMetadata JSON NULL,
  PRIMARY KEY (VersionId, SourceId, ExternalEntryId),
  KEY IX_VersionSources_Source (SourceId, LastSeenAt),
  CONSTRAINT FK_VersionSources_Version FOREIGN KEY (VersionId) REFERENCES Versions (Id) ON DELETE CASCADE,
  CONSTRAINT FK_VersionSources_Source FOREIGN KEY (SourceId) REFERENCES Sources (Id) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
;;
CREATE TABLE DownloadLinks (
  Id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
  VersionId BIGINT NOT NULL,
  SourceId BIGINT NOT NULL,
  Url VARCHAR(2048) NOT NULL,
  UrlHash CHAR(64) NOT NULL,
  SizeBytes BIGINT NULL,
  Sha256Claimed CHAR(64) NULL,
  Sha256Observed CHAR(64) NULL,
  State VARCHAR(32) NOT NULL DEFAULT 'Unknown',
  RightsState VARCHAR(32) NOT NULL DEFAULT 'Unknown',
  LastCheckedAt DATETIME(6) NULL,
  NextCheckAt DATETIME(6) NULL,
  ConsecutiveFailures INT NOT NULL DEFAULT 0,
  FirstSeenAt DATETIME(6) NOT NULL,
  LastSeenAt DATETIME(6) NOT NULL,
  UNIQUE KEY UX_DownloadLinks_Version_Source_Url (VersionId, SourceId, UrlHash),
  KEY IX_DownloadLinks_Version_State (VersionId, State),
  KEY IX_DownloadLinks_NextCheck (NextCheckAt),
  CONSTRAINT FK_DownloadLinks_Version FOREIGN KEY (VersionId) REFERENCES Versions (Id) ON DELETE CASCADE,
  CONSTRAINT FK_DownloadLinks_Source FOREIGN KEY (SourceId) REFERENCES Sources (Id) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
;;
CREATE TABLE DownloadChecks (
  Id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
  DownloadId BIGINT NOT NULL,
  CheckedAt DATETIME(6) NOT NULL,
  Method VARCHAR(16) NOT NULL,
  HttpStatus INT NULL,
  Result VARCHAR(32) NOT NULL,
  LatencyMs INT NULL,
  KEY IX_DownloadChecks_Download (DownloadId, CheckedAt),
  CONSTRAINT FK_DownloadChecks_Download FOREIGN KEY (DownloadId) REFERENCES DownloadLinks (Id) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
;;
CREATE TABLE Screenshots (
  Id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
  ApplicationId BIGINT NOT NULL,
  Url VARCHAR(2048) NOT NULL,
  SortOrder INT NOT NULL DEFAULT 0,
  SourceId BIGINT NULL,
  KEY IX_Screenshots_App (ApplicationId, SortOrder),
  CONSTRAINT FK_Screenshots_App FOREIGN KEY (ApplicationId) REFERENCES Applications (Id) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
;;
CREATE TABLE Tags (
  Id INT NOT NULL AUTO_INCREMENT PRIMARY KEY,
  Slug VARCHAR(64) NOT NULL,
  Name VARCHAR(100) NOT NULL,
  UNIQUE KEY UX_Tags_Slug (Slug)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
;;
CREATE TABLE ApplicationTags (
  ApplicationId BIGINT NOT NULL,
  TagId INT NOT NULL,
  PRIMARY KEY (ApplicationId, TagId),
  KEY IX_ApplicationTags_Tag (TagId),
  CONSTRAINT FK_ApplicationTags_App FOREIGN KEY (ApplicationId) REFERENCES Applications (Id) ON DELETE CASCADE,
  CONSTRAINT FK_ApplicationTags_Tag FOREIGN KEY (TagId) REFERENCES Tags (Id) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
;;
CREATE TABLE CatalogState (
  Id TINYINT NOT NULL PRIMARY KEY,
  Revision BIGINT NOT NULL,
  DirtySince DATETIME(6) NULL,
  UpdatedAt DATETIME(6) NOT NULL
) ENGINE=InnoDB;
;;
INSERT INTO CatalogState (Id, Revision, DirtySince, UpdatedAt) VALUES (1, 0, NULL, UTC_TIMESTAMP(6));
;;
CREATE TABLE Publications (
  Id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
  CatalogRevision BIGINT NOT NULL,
  State VARCHAR(32) NOT NULL,
  Generation VARCHAR(64) NOT NULL,
  ManifestHash CHAR(64) NULL,
  PreviousId BIGINT NULL,
  EntryCount INT NOT NULL DEFAULT 0,
  TotalBytes BIGINT NOT NULL DEFAULT 0,
  DurationMs INT NULL,
  Error VARCHAR(2000) NULL,
  CreatedAt DATETIME(6) NOT NULL,
  CompletedAt DATETIME(6) NULL,
  UNIQUE KEY UX_Publications_Generation (Generation),
  KEY IX_Publications_State_Created (State, CreatedAt)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
;;
CREATE TABLE PublicationFiles (
  Id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
  PublicationId BIGINT NOT NULL,
  Path VARCHAR(255) NOT NULL,
  Format VARCHAR(32) NOT NULL,
  FilterKey VARCHAR(64) NOT NULL,
  SizeBytes BIGINT NOT NULL,
  Sha256 CHAR(64) NOT NULL,
  EntryCount INT NOT NULL,
  UNIQUE KEY UX_PublicationFiles_Pub_Path (PublicationId, Path),
  CONSTRAINT FK_PublicationFiles_Pub FOREIGN KEY (PublicationId) REFERENCES Publications (Id) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
;;
CREATE TABLE ScheduledJobs (
  Id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
  JobType VARCHAR(32) NOT NULL,
  EntityId BIGINT NULL,
  IdempotencyKey VARCHAR(191) NOT NULL,
  State VARCHAR(32) NOT NULL DEFAULT 'Pending',
  Priority INT NOT NULL DEFAULT 100,
  DueAt DATETIME(6) NOT NULL,
  LeaseOwner VARCHAR(100) NULL,
  LeaseExpiresAt DATETIME(6) NULL,
  Attempts INT NOT NULL DEFAULT 0,
  MaxAttempts INT NOT NULL DEFAULT 5,
  PayloadJson JSON NULL,
  LastError VARCHAR(2000) NULL,
  CorrelationId VARCHAR(64) NULL,
  CreatedAt DATETIME(6) NOT NULL,
  UpdatedAt DATETIME(6) NOT NULL,
  UNIQUE KEY UX_ScheduledJobs_Idempotency (IdempotencyKey),
  KEY IX_ScheduledJobs_State_Due (State, DueAt, Priority),
  KEY IX_ScheduledJobs_Lease (State, LeaseExpiresAt)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
;;
CREATE TABLE JobExecutions (
  Id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
  JobId BIGINT NOT NULL,
  JobType VARCHAR(32) NOT NULL,
  EntityId BIGINT NULL,
  Attempt INT NOT NULL,
  StartedAt DATETIME(6) NOT NULL,
  FinishedAt DATETIME(6) NULL,
  Outcome VARCHAR(32) NULL,
  Error VARCHAR(2000) NULL,
  WorkerId VARCHAR(100) NOT NULL,
  CorrelationId VARCHAR(64) NULL,
  KEY IX_JobExecutions_Job (JobId, StartedAt),
  KEY IX_JobExecutions_Started (StartedAt)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
;;
CREATE TABLE Users (
  Id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
  UserName VARCHAR(100) NOT NULL,
  PasswordHash VARCHAR(500) NOT NULL,
  SecurityStamp CHAR(32) NOT NULL,
  IsDisabled TINYINT(1) NOT NULL DEFAULT 0,
  FailedLogins INT NOT NULL DEFAULT 0,
  LockedUntil DATETIME(6) NULL,
  LastLoginAt DATETIME(6) NULL,
  CreatedAt DATETIME(6) NOT NULL,
  UNIQUE KEY UX_Users_UserName (UserName)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
;;
CREATE TABLE UserRoles (
  UserId BIGINT NOT NULL,
  Role VARCHAR(32) NOT NULL,
  PRIMARY KEY (UserId, Role),
  CONSTRAINT FK_UserRoles_User FOREIGN KEY (UserId) REFERENCES Users (Id) ON DELETE CASCADE
) ENGINE=InnoDB;
;;
CREATE TABLE ApiKeys (
  Id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
  Name VARCHAR(100) NOT NULL,
  Prefix CHAR(8) NOT NULL,
  KeyHash CHAR(64) NOT NULL,
  Scopes VARCHAR(500) NOT NULL,
  OwnerUserId BIGINT NULL,
  ExpiresAt DATETIME(6) NULL,
  RevokedAt DATETIME(6) NULL,
  LastUsedAt DATETIME(6) NULL,
  CreatedAt DATETIME(6) NOT NULL,
  UNIQUE KEY UX_ApiKeys_Hash (KeyHash),
  KEY IX_ApiKeys_Prefix (Prefix),
  CONSTRAINT FK_ApiKeys_User FOREIGN KEY (OwnerUserId) REFERENCES Users (Id) ON DELETE SET NULL
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
;;
CREATE TABLE Subscriptions (
  Id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
  ChannelId BIGINT NOT NULL,
  EventType VARCHAR(64) NOT NULL,
  FilterJson JSON NULL,
  IsEnabled TINYINT(1) NOT NULL DEFAULT 1,
  CreatedAt DATETIME(6) NOT NULL,
  KEY IX_Subscriptions_Event (EventType, IsEnabled)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
;;
CREATE TABLE NotificationChannels (
  Id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
  Kind VARCHAR(32) NOT NULL,
  Name VARCHAR(100) NOT NULL,
  SecretRef VARCHAR(200) NOT NULL,
  Target VARCHAR(200) NULL,
  IsEnabled TINYINT(1) NOT NULL DEFAULT 1,
  CreatedAt DATETIME(6) NOT NULL
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
;;
CREATE TABLE NotificationOutbox (
  Id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
  ChannelId BIGINT NOT NULL,
  DedupKey VARCHAR(191) NOT NULL,
  EventType VARCHAR(64) NOT NULL,
  Title VARCHAR(300) NOT NULL,
  Body VARCHAR(4000) NOT NULL,
  State VARCHAR(32) NOT NULL DEFAULT 'Pending',
  Attempts INT NOT NULL DEFAULT 0,
  NextAttemptAt DATETIME(6) NOT NULL,
  LastError VARCHAR(1000) NULL,
  CreatedAt DATETIME(6) NOT NULL,
  SentAt DATETIME(6) NULL,
  UNIQUE KEY UX_NotificationOutbox_Dedup (ChannelId, DedupKey),
  KEY IX_NotificationOutbox_State (State, NextAttemptAt),
  CONSTRAINT FK_NotificationOutbox_Channel FOREIGN KEY (ChannelId) REFERENCES NotificationChannels (Id) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
;;
CREATE TABLE AuditLogs (
  Id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
  At DATETIME(6) NOT NULL,
  ActorUserId BIGINT NULL,
  ActorName VARCHAR(100) NOT NULL,
  Action VARCHAR(100) NOT NULL,
  TargetType VARCHAR(64) NOT NULL,
  TargetId VARCHAR(64) NULL,
  Reason VARCHAR(1000) NULL,
  BeforeJson JSON NULL,
  AfterJson JSON NULL,
  CorrelationId VARCHAR(64) NULL,
  KEY IX_AuditLogs_At (At),
  KEY IX_AuditLogs_Target (TargetType, TargetId)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
;;
CREATE TABLE ModerationActions (
  Id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
  At DATETIME(6) NOT NULL,
  ActorUserId BIGINT NULL,
  Action VARCHAR(64) NOT NULL,
  TargetType VARCHAR(64) NOT NULL,
  TargetId BIGINT NOT NULL,
  Reason VARCHAR(2000) NOT NULL,
  ReportId BIGINT NULL,
  ReversedAt DATETIME(6) NULL,
  KEY IX_ModerationActions_Target (TargetType, TargetId)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
;;
CREATE TABLE Reports (
  Id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
  Kind VARCHAR(32) NOT NULL,
  TargetType VARCHAR(64) NOT NULL,
  TargetId BIGINT NULL,
  Message VARCHAR(4000) NOT NULL,
  Contact VARCHAR(200) NULL,
  State VARCHAR(32) NOT NULL DEFAULT 'Open',
  ReporterHash CHAR(64) NULL,
  CreatedAt DATETIME(6) NOT NULL,
  ResolvedAt DATETIME(6) NULL,
  Resolution VARCHAR(2000) NULL,
  KEY IX_Reports_State (State, CreatedAt)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
;;
CREATE TABLE SystemSettings (
  `Key` VARCHAR(100) NOT NULL PRIMARY KEY,
  Value VARCHAR(4000) NOT NULL,
  Version INT NOT NULL DEFAULT 1,
  UpdatedAt DATETIME(6) NOT NULL,
  UpdatedBy VARCHAR(100) NULL
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
;;
CREATE TABLE Incidents (
  Id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
  Kind VARCHAR(64) NOT NULL,
  DedupKey VARCHAR(191) NOT NULL,
  Severity VARCHAR(16) NOT NULL,
  State VARCHAR(16) NOT NULL DEFAULT 'Open',
  Title VARCHAR(300) NOT NULL,
  Evidence VARCHAR(4000) NULL,
  OpenedAt DATETIME(6) NOT NULL,
  LastSeenAt DATETIME(6) NOT NULL,
  ResolvedAt DATETIME(6) NULL,
  KEY IX_Incidents_State (State, OpenedAt),
  KEY IX_Incidents_Dedup (DedupKey, State)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
;;
CREATE TABLE BackupHistory (
  Id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
  StartedAt DATETIME(6) NOT NULL,
  FinishedAt DATETIME(6) NULL,
  State VARCHAR(16) NOT NULL,
  StorageKey VARCHAR(512) NULL,
  SizeBytes BIGINT NULL,
  Sha256 CHAR(64) NULL,
  RestoreTestedAt DATETIME(6) NULL,
  RestoreStatus VARCHAR(32) NULL,
  Note VARCHAR(1000) NULL,
  KEY IX_BackupHistory_Started (StartedAt)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
