-- The posts of a channel are looked up again a part at a time. Posts up to RecheckedId are done in the pass that is under way; 0: none is.
ALTER TABLE TelegramChannels ADD COLUMN RecheckedId INT NOT NULL DEFAULT 0;
;;
-- What Sideload has learned about the account's limits and used today (TelegramPace), kept for the next start: one row.
CREATE TABLE TelegramPace (
  Id TINYINT NOT NULL PRIMARY KEY,
  State JSON NOT NULL,
  RestUntil DATETIME(6) NULL,
  UpdatedAt DATETIME(6) NOT NULL
) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci
