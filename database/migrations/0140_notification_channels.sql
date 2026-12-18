-- Notification channels managed from the admin API. The channel secret (Telegram bot token or Discord webhook URL) is
-- stored in the database encrypted with ASP.NET Core Data Protection (purpose Sideload.NotificationChannelSecret.v1,
-- key ring {Storage:Root}/keys); SecretRef, the configuration key used until now, becomes an optional fallback.
-- SecretHint is the last four characters of the secret, shown to admins to tell secrets apart; never the full value.
ALTER TABLE NotificationChannels
  MODIFY COLUMN SecretRef VARCHAR(200) NULL,
  ADD COLUMN SecretCiphertext VARBINARY(2048) NULL AFTER SecretRef,
  ADD COLUMN SecretHint VARCHAR(16) NULL AFTER SecretCiphertext,
  ADD COLUMN SecretUpdatedAt DATETIME(6) NULL AFTER SecretHint,
  ADD COLUMN UpdatedAt DATETIME(6) NULL,
  ADD CONSTRAINT CK_NotificationChannels_Secret CHECK (SecretRef IS NOT NULL OR SecretCiphertext IS NOT NULL)
;;
-- Subscriptions become one row per channel and event. Rows written by hand may repeat a pair: the oldest row is kept.
-- Only enabled rows ever delivered anything, so only they decide the kept row: it is enabled when any of them was, and
-- takes their filter when they all had the same one, or no filter when they disagreed (delivery sends when any enabled
-- row matches, and no filter is the only single filter that covers every such union, so a channel never stops
-- receiving an alert it received before; a disabled row's filter is never allowed to widen or narrow it). When none of
-- the duplicates was enabled, the oldest row is kept as it is.
UPDATE Subscriptions s
JOIN (
  SELECT ChannelId, EventType, MIN(Id) AS KeepId, MAX(IsEnabled = 1) AS AnyEnabled,
         COUNT(DISTINCT IF(IsEnabled = 1, COALESCE(CAST(FilterJson AS CHAR), ''), NULL)) AS EnabledFilters,
         MIN(IF(IsEnabled = 1, COALESCE(CAST(FilterJson AS CHAR), ''), NULL)) AS EnabledFilter
  FROM Subscriptions
  GROUP BY ChannelId, EventType
  HAVING COUNT(*) > 1
) d ON s.Id = d.KeepId
SET s.FilterJson = CASE WHEN d.AnyEnabled = 0 THEN s.FilterJson WHEN d.EnabledFilters > 1 THEN NULL ELSE CAST(NULLIF(d.EnabledFilter, '') AS JSON) END,
    s.IsEnabled = IF(d.AnyEnabled = 1, 1, s.IsEnabled)
;;
DELETE s FROM Subscriptions s
JOIN (
  SELECT ChannelId, EventType, MIN(Id) AS KeepId
  FROM Subscriptions
  GROUP BY ChannelId, EventType
  HAVING COUNT(*) > 1
) d ON s.ChannelId = d.ChannelId AND s.EventType = d.EventType AND s.Id <> d.KeepId
;;
-- Subscriptions had no foreign key: drop rows whose channel is gone before adding it.
DELETE s FROM Subscriptions s LEFT JOIN NotificationChannels ch ON ch.Id = s.ChannelId WHERE ch.Id IS NULL
;;
ALTER TABLE Subscriptions
  ADD UNIQUE KEY UX_Subscriptions_ChannelEvent (ChannelId, EventType),
  ADD CONSTRAINT FK_Subscriptions_Channel FOREIGN KEY (ChannelId) REFERENCES NotificationChannels (Id) ON DELETE CASCADE
