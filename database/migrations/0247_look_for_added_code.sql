-- Files that showed no sign of a copy are opened again, to look for added libraries, repacking marks and game data.
UPDATE SourceAppFiles SET ReadDone = 0, Attempts = 0 WHERE ReadDone = 1 AND InList = 1 AND BundleId IS NOT NULL AND Doubt IS NULL
