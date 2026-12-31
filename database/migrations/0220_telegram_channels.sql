-- Telegram channels as sources (ADR 0016).
-- IntegrationSecrets holds the Telegram sign-in ('telegram'), its private storage channel ('telegram-storage') and the
-- Cloudflare bucket with its keys ('telegram-cloud') as JSON encrypted with
-- ASP.NET Core Data Protection (purpose Sideload.Integration.v1, key ring {Storage:Root}/keys). Revision guards a write
-- against a change made in between.
CREATE TABLE IntegrationSecrets (
  Name VARCHAR(32) NOT NULL PRIMARY KEY,
  Ciphertext MEDIUMBLOB NOT NULL,
  Revision CHAR(32) NOT NULL,
  UpdatedAt DATETIME(6) NOT NULL
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci
;;
-- ChannelId: a name can pass to another channel, which must not inherit the approval. Storage: where this channel's files are
-- kept (Telegram, Cloudflare, Both), NULL to follow the setting Telegram:Storage. How far a channel has been read: posts OldestId to NewestId are known; Complete: its first post has been reached.
CREATE TABLE TelegramChannels (
  SourceId BIGINT NOT NULL PRIMARY KEY,
  ChannelId BIGINT NULL,
  Title VARCHAR(200) NULL,
  About VARCHAR(1000) NULL,
  Storage VARCHAR(16) NULL,
  NewestId INT NOT NULL DEFAULT 0,
  OldestId INT NOT NULL DEFAULT 0,
  Complete TINYINT(1) NOT NULL DEFAULT 0,
  ScannedAt DATETIME(6) NULL,
  RecheckedAt DATETIME(6) NULL,
  TriedAt DATETIME(6) NULL,
  ErrorCode VARCHAR(64) NULL,
  ErrorMessage VARCHAR(500) NULL,
  CONSTRAINT FK_TelegramChannels_Source FOREIGN KEY (SourceId) REFERENCES Sources (Id) ON DELETE CASCADE
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci
;;
-- App files found in posts: uploaded to Telegram (TelegramFileId) or linked (LinkUrl). ReadState: Found, Read, Unreadable.
-- Copies: post StorageMessageId of the storage channel, and object telegram/{FileKey} in Cloudflare (CloudState: None, Copying,
-- Copied). FileKey is the public address /files/{FileKey} and never changes, wherever the copies are. RemovedAt: the publisher replaced the file, or deleted it before it was copied. No foreign key to Sources on
-- purpose: the row of a deleted source is what tells the sync which stored copy to delete.
CREATE TABLE TelegramFiles (
  Id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
  SourceId BIGINT NOT NULL,
  MessageId INT NOT NULL,
  ItemKey CHAR(64) NOT NULL,
  TelegramFileId BIGINT NULL,
  LinkUrl VARCHAR(2048) NULL,
  FileName VARCHAR(255) NOT NULL,
  SizeBytes BIGINT NULL,
  PostText TEXT NULL,
  PostedAt DATETIME(6) NOT NULL,
  RemovedAt DATETIME(6) NULL,
  ReadState VARCHAR(16) NOT NULL DEFAULT 'Found',
  Attempts INT NOT NULL DEFAULT 0,
  RetryAt DATETIME(6) NULL,
  Error VARCHAR(300) NULL,
  BundleId VARCHAR(255) NULL,
  AppName VARCHAR(200) NULL,
  Version VARCHAR(100) NULL,
  Build VARCHAR(100) NULL,
  MinOS VARCHAR(32) NULL,
  IconHash CHAR(64) NULL,
  FileKey VARCHAR(255) CHARACTER SET ascii COLLATE ascii_bin NULL,
  StorageMessageId INT NULL,
  CloudState VARCHAR(16) NOT NULL DEFAULT 'None',
  CreatedAt DATETIME(6) NOT NULL,
  UNIQUE KEY UX_TelegramFiles_FileKey (FileKey),
  UNIQUE KEY UX_TelegramFiles_Item (SourceId, MessageId, ItemKey),
  KEY IX_TelegramFiles_ReadState (ReadState, RetryAt)
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci
