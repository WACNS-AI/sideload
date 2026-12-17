-- Security module (spec §12, §14): TOTP MFA state on users.
-- TotpSecret / TotpPendingSecret hold the shared secret encrypted with ASP.NET Data Protection (never plaintext).
-- TotpLastStep is the last accepted 30-second time step, so a code is never accepted twice (replay protection).

ALTER TABLE Users
  ADD COLUMN MfaEnabled TINYINT(1) NOT NULL DEFAULT 0,
  ADD COLUMN TotpSecret VARCHAR(1000) NULL,
  ADD COLUMN TotpPendingSecret VARCHAR(1000) NULL,
  ADD COLUMN TotpLastStep BIGINT NULL,
  ADD COLUMN PasswordChangedAt DATETIME(6) NULL
;;
CREATE INDEX IX_UserRoles_Role ON UserRoles (Role)
