-- Apps found in a project were accepted when any list pointed to its files, even when the app belongs to another project. They
-- are checked again at the next fetch; decisions of administrators stay.
DELETE p FROM SourceParseState p JOIN SourceApps a ON a.SourceId = p.SourceId WHERE a.Decision IS NULL AND a.Verdict = 'Listed'
;;
DELETE FROM SourceApps WHERE Decision IS NULL AND Verdict = 'Listed'
