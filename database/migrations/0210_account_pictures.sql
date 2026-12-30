-- GitHub account pictures are no app icons, whichever source states them (ADR 0015; 0200 removed only those of GitHub
-- releases sources). The sources of the affected apps are parsed again at their next fetch even when their document did
-- not change, so one that knows the real icon fills it in.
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
