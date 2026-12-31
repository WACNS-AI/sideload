-- Files opened before platforms were read, or refused for an underscore in the app ID, are opened again: those of apps other
-- than the source's own, and the unreadable ones.
UPDATE SourceAppFiles SET ReadDone = 0, Attempts = 0 WHERE ReadDone = 1 AND (AppKey IS NOT NULL OR State = 'Unreadable')
