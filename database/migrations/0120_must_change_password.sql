-- Must change password at next sign-in. Set when an owner creates a user or resets another user's password
-- (PATCH /api/v1/admin/users/{id} with newPassword); cleared when the user chooses a new password with
-- POST /api/v1/auth/password. While it is set, a cookie session may only read /auth/me and /auth/csrf, change the
-- password and sign out (PasswordChangeGate). Existing accounts and the bootstrap "owner" start without it.
ALTER TABLE Users
  ADD COLUMN MustChangePassword TINYINT(1) NOT NULL DEFAULT 0
