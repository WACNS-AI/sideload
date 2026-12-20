-- Unlisted sources (spec §10), relisting: when a source last became Listed after being Unlisted. NULL: it has been Listed
-- since it was created (or has never been relisted). The public source answers do not show a date of the unlisted period:
-- CreatedAt is reported as ListedSince when it is earlier, and LastChangedAt, LastSuccessAt and LastFetchAt as unknown
-- while they are earlier than ListedSince. The admin views keep the stored values.
--
-- Additive only: nullable, no default needed, so the previous application image keeps running against this schema.
ALTER TABLE Sources
  ADD COLUMN ListedSince DATETIME(6) NULL
;;
