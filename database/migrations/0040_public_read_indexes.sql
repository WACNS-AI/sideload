-- Indexes for the public read API (spec §12 allowlisted sorts, keyset pagination with id tie-break).
-- InnoDB secondary indexes carry the primary key, so (Name) serves ORDER BY Name, Id.

CREATE INDEX IX_Applications_Name ON Applications (Name);
;;
CREATE INDEX IX_Applications_Created ON Applications (CreatedAt);
;;
CREATE INDEX IX_Sources_Name ON Sources (Name);
