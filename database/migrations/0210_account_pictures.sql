-- GitHub account pictures are no app icons, whichever source states them (ADR 0015; 0200 removed only those of GitHub
-- releases sources). The sources of the affected apps are parsed again at their next fetch even when their document did
-- not change, so one that knows the real icon fills it in.
-- The icons are published, so the catalog is marked dirty first, as in 0150, and only when there is something to remove.
UPDATE CatalogState SET Revision = Revision + 1, DirtySince = COALESCE(DirtySince, UTC_TIMESTAMP(6)), UpdatedAt = UTC_TIMESTAMP(6)
WHERE Id = 1 AND (
  EXISTS (SELECT 1 FROM Applications WHERE IconUrl REGEXP '^https://((www[.])?github[.]com/[^/?#]+[.]png([?#]|$)|avatars[0-9]*[.]githubusercontent[.]com/)')
  OR EXISTS (SELECT 1 FROM SourceListingMetadata WHERE IconUrl REGEXP '^https://((www[.])?github[.]com/[^/?#]+[.]png([?#]|$)|avatars[0-9]*[.]githubusercontent[.]com/)'))
;;
DELETE p FROM SourceParseState p WHERE p.SourceId IN (
  SELECT vs.SourceId
  FROM Applications a
  JOIN Variants v ON v.ApplicationId = a.Id
  JOIN Versions ver ON ver.VariantId = v.Id
  JOIN VersionSources vs ON vs.VersionId = ver.Id
  WHERE a.IconUrl REGEXP '^https://((www[.])?github[.]com/[^/?#]+[.]png([?#]|$)|avatars[0-9]*[.]githubusercontent[.]com/)')
;;
UPDATE Applications SET IconUrl = NULL, IconSourceId = NULL
WHERE IconUrl REGEXP '^https://((www[.])?github[.]com/[^/?#]+[.]png([?#]|$)|avatars[0-9]*[.]githubusercontent[.]com/)'
;;
UPDATE SourceListingMetadata SET IconUrl = NULL
WHERE IconUrl REGEXP '^https://((www[.])?github[.]com/[^/?#]+[.]png([?#]|$)|avatars[0-9]*[.]githubusercontent[.]com/)'
