-- Login throttling per (account, client network) (spec §14 "login throttling"). See LockoutPolicy for the design.
-- Network is the client's IPv4 /24 or IPv6 /64 in prefix notation (never the full address), or 'unknown'.
-- Users.FailedLogins / Users.LockedUntil now hold the account-wide soft limit (failures across all networks within
-- LockoutPolicy.FailureWindow); LastFailedLoginAt lets those counters decay.
ALTER TABLE Users
  ADD COLUMN LastFailedLoginAt DATETIME(6) NULL
;;
CREATE TABLE LoginThrottles (
  UserId BIGINT NOT NULL,
  Network VARCHAR(64) CHARACTER SET ascii COLLATE ascii_bin NOT NULL,
  FailedLogins INT NOT NULL DEFAULT 0,
  LockedUntil DATETIME(6) NULL,
  LastFailureAt DATETIME(6) NULL,
  LastSuccessAt DATETIME(6) NULL,
  PRIMARY KEY (UserId, Network),
  CONSTRAINT FK_LoginThrottles_User FOREIGN KEY (UserId) REFERENCES Users (Id) ON DELETE CASCADE
) ENGINE=InnoDB

;;
-- Users.FailedLogins / LockedUntil were a hard per-account lock until now; start the new counters from zero so an
-- old lock is not read as an account-wide restriction.
UPDATE Users SET FailedLogins = 0, LockedUntil = NULL
