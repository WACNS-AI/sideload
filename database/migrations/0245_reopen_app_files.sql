-- Files opened before platforms were read, or refused for an underscore in the app ID, are opened again: those of apps other
-- than the source's own, and those no app ID could be read from (unreadable, or listed by their name).
UPDATE SourceAppFiles SET ReadDone = 0, Attempts = 0 WHERE ReadDone = 1 AND (AppKey IS NOT NULL OR BundleId IS NULL)
