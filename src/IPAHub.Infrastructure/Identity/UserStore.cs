using System.Data;
using Dapper;
using IPAHub.Domain;
using IPAHub.Infrastructure.Persistence;
using MySqlConnector;

namespace IPAHub.Infrastructure.Identity;

/// <summary>Dapper/MySQL store for Users and UserRoles. Roles are stored as <see cref="Role"/> names.</summary>
public sealed class UserStore(Db db) : IUserStore
{
    private const string Columns = """
        Id, UserName, PasswordHash, SecurityStamp, IsDisabled, FailedLogins, LockedUntil, LastLoginAt, CreatedAt,
        MfaEnabled, TotpSecret, TotpPendingSecret, TotpLastStep, MustChangePassword
        """;

    private const string OwnerRole = nameof(Role.Owner);

    public static string NewSecurityStamp() => Guid.NewGuid().ToString("N");

    public async Task<UserRecord?> FindByIdAsync(long id, CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        var row = await c.QuerySingleOrDefaultAsync<UserRow>(new CommandDefinition(
            $"SELECT {Columns} FROM Users WHERE Id = @id", new { id }, cancellationToken: ct));
        return row is null ? null : (await WithRolesAsync(c, [row], null, ct))[0];
    }

    public async Task<UserRecord?> FindByNameAsync(string userName, CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        var row = await c.QuerySingleOrDefaultAsync<UserRow>(new CommandDefinition(
            $"SELECT {Columns} FROM Users WHERE UserName = @userName", new { userName }, cancellationToken: ct));
        return row is null ? null : (await WithRolesAsync(c, [row], null, ct))[0];
    }

    public async Task<IReadOnlyList<UserRecord>> ListAsync(CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        var rows = (await c.QueryAsync<UserRow>(new CommandDefinition($"SELECT {Columns} FROM Users ORDER BY UserName, Id", cancellationToken: ct)))
            .ToList();
        return await WithRolesAsync(c, rows, null, ct);
    }

    public async Task<long?> CreateAsync(string userName, string passwordHash, IReadOnlyCollection<Role> roles, DateTimeOffset now, CancellationToken ct,
        bool mustChangePassword = false)
    {
        try
        {
            return await db.InTransactionAsync(async (c, tx) =>
            {
                var id = await c.ExecuteScalarAsync<long>(new CommandDefinition("""
                    INSERT INTO Users (UserName, PasswordHash, SecurityStamp, IsDisabled, FailedLogins, CreatedAt, PasswordChangedAt, MustChangePassword)
                    VALUES (@userName, @passwordHash, @stamp, 0, 0, @now, @now, @mustChangePassword);
                    SELECT LAST_INSERT_ID();
                    """, new { userName, passwordHash, stamp = NewSecurityStamp(), now = now.UtcDateTime, mustChangePassword }, tx, cancellationToken: ct));
                await InsertRolesAsync(c, tx, id, roles, ct);
                return (long?)id;
            }, ct);
        }
        catch (MySqlException ex) when (ex.ErrorCode == MySqlErrorCode.DuplicateKeyEntry)
        {
            return null;
        }
    }

    public async Task<bool> AnyOwnerAsync(CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        return await c.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT EXISTS (SELECT 1 FROM UserRoles WHERE Role = @OwnerRole)", new { OwnerRole }, cancellationToken: ct)) == 1;
    }

    public async Task<LoginThrottle> GetLoginThrottleAsync(long id, string network, CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        var row = await c.QuerySingleOrDefaultAsync<ThrottleRow>(new CommandDefinition("""
            SELECT FailedLogins, LockedUntil, LastFailureAt, LastSuccessAt FROM LoginThrottles WHERE UserId = @id AND Network = @network
            """, new { id, network }, cancellationToken: ct));
        return row?.ToRecord() ?? LoginThrottle.None;
    }

    public Task<LoginFailureCounts> RecordLoginFailureAsync(long id, string network, DateTimeOffset now, CancellationToken ct) =>
        db.InTransactionAsync(async (c, tx) =>
        {
            var args = new
            {
                id,
                network,
                now = now.UtcDateTime,
                windowStart = (now - LockoutPolicy.FailureWindow).UtcDateTime,
                retentionStart = (now - LockoutPolicy.KnownNetworkRetention).UtcDateTime,
            };
            // Users first, then LoginThrottles: the same order as RecordSuccessfulLoginAsync, so the two never deadlock.
            // MySQL evaluates single-table UPDATE assignments left to right, so FailedLogins reads the old LastFailedLoginAt.
            await c.ExecuteAsync(new CommandDefinition("""
                UPDATE Users
                SET FailedLogins = CASE WHEN LastFailedLoginAt IS NULL OR LastFailedLoginAt < @windowStart THEN 1 ELSE FailedLogins + 1 END,
                    LastFailedLoginAt = @now
                WHERE Id = @id
                """, args, tx, cancellationToken: ct));
            await c.ExecuteAsync(new CommandDefinition("""
                INSERT INTO LoginThrottles (UserId, Network, FailedLogins, LastFailureAt) VALUES (@id, @network, 1, @now)
                ON DUPLICATE KEY UPDATE
                    FailedLogins = CASE WHEN LastFailureAt IS NULL OR LastFailureAt < @windowStart THEN 1 ELSE FailedLogins + 1 END,
                    LastFailureAt = @now
                """, args, tx, cancellationToken: ct));
            await PruneThrottlesAsync(c, tx, args, ct);
            var counts = await c.QuerySingleAsync<(int Network, int Account)>(new CommandDefinition("""
                SELECT t.FailedLogins, u.FailedLogins FROM LoginThrottles t JOIN Users u ON u.Id = t.UserId
                WHERE t.UserId = @id AND t.Network = @network
                """, args, tx, cancellationToken: ct));
            return new LoginFailureCounts(counts.Network, counts.Account);
        }, ct);

    public async Task LockNetworkAsync(long id, string network, DateTimeOffset until, CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        await c.ExecuteAsync(new CommandDefinition("UPDATE LoginThrottles SET LockedUntil = @until WHERE UserId = @id AND Network = @network",
            new { id, network, until = until.UtcDateTime }, cancellationToken: ct));
    }

    public async Task LockAsync(long id, DateTimeOffset until, CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        await c.ExecuteAsync(new CommandDefinition("UPDATE Users SET LockedUntil = @until WHERE Id = @id",
            new { id, until = until.UtcDateTime }, cancellationToken: ct));
    }

    public Task RecordSuccessfulLoginAsync(long id, string network, DateTimeOffset now, string? newPasswordHash, CancellationToken ct) =>
        db.InTransactionAsync(async (c, tx) =>
        {
            var args = new
            {
                id,
                network,
                now = now.UtcDateTime,
                newPasswordHash,
                retentionStart = (now - LockoutPolicy.KnownNetworkRetention).UtcDateTime,
            };
            await c.ExecuteAsync(new CommandDefinition("""
                UPDATE Users
                SET FailedLogins = 0, LockedUntil = NULL, LastLoginAt = @now,
                    PasswordHash = COALESCE(@newPasswordHash, PasswordHash)
                WHERE Id = @id
                """, args, tx, cancellationToken: ct));
            await c.ExecuteAsync(new CommandDefinition("""
                INSERT INTO LoginThrottles (UserId, Network, FailedLogins, LastSuccessAt) VALUES (@id, @network, 0, @now)
                ON DUPLICATE KEY UPDATE FailedLogins = 0, LockedUntil = NULL, LastSuccessAt = @now
                """, args, tx, cancellationToken: ct));
            await PruneThrottlesAsync(c, tx, args, ct);
            return 0;
        }, ct);

    /// <summary>Deletes the user's throttle rows with no activity within the retention period and no lock in force.</summary>
    private static Task PruneThrottlesAsync(MySqlConnection c, MySqlTransaction tx, object args, CancellationToken ct) =>
        c.ExecuteAsync(new CommandDefinition("""
            DELETE FROM LoginThrottles
            WHERE UserId = @id AND Network <> @network
              AND (LastFailureAt IS NULL OR LastFailureAt < @retentionStart)
              AND (LastSuccessAt IS NULL OR LastSuccessAt < @retentionStart)
              AND (LockedUntil IS NULL OR LockedUntil <= @now)
            """, args, tx, cancellationToken: ct));

    public async Task<bool> TryConsumeTotpStepAsync(long id, long step, CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        // UseAffectedRows=false: the count is rows matched by WHERE, which is exactly "step was newer".
        var n = await c.ExecuteAsync(new CommandDefinition("""
            UPDATE Users SET TotpLastStep = @step
            WHERE Id = @id AND (TotpLastStep IS NULL OR TotpLastStep < @step)
            """, new { id, step }, cancellationToken: ct));
        return n == 1;
    }

    public async Task SetPendingTotpAsync(long id, string protectedSecret, CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        await c.ExecuteAsync(new CommandDefinition("UPDATE Users SET TotpPendingSecret = @protectedSecret WHERE Id = @id",
            new { id, protectedSecret }, cancellationToken: ct));
    }

    public async Task EnableTotpAsync(long id, string protectedSecret, long usedStep, string newSecurityStamp, CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        await c.ExecuteAsync(new CommandDefinition("""
            UPDATE Users
            SET MfaEnabled = 1, TotpSecret = @protectedSecret, TotpPendingSecret = NULL, TotpLastStep = @usedStep, SecurityStamp = @newSecurityStamp
            WHERE Id = @id
            """, new { id, protectedSecret, usedStep, newSecurityStamp }, cancellationToken: ct));
    }

    public async Task DisableTotpAsync(long id, string newSecurityStamp, CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        await c.ExecuteAsync(new CommandDefinition("""
            UPDATE Users
            SET MfaEnabled = 0, TotpSecret = NULL, TotpPendingSecret = NULL, TotpLastStep = NULL, SecurityStamp = @newSecurityStamp
            WHERE Id = @id
            """, new { id, newSecurityStamp }, cancellationToken: ct));
    }

    public async Task<bool> RotateSecurityStampAsync(long id, string expectedStamp, string newSecurityStamp, CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        return await c.ExecuteAsync(new CommandDefinition("""
            UPDATE Users SET SecurityStamp = @newSecurityStamp WHERE Id = @id AND SecurityStamp = @expectedStamp
            """, new { id, expectedStamp, newSecurityStamp }, cancellationToken: ct)) == 1;
    }

    public Task<bool> ChangeOwnPasswordAsync(long id, string expectedPasswordHash, string expectedSecurityStamp, string newPasswordHash,
        string newSecurityStamp, DateTimeOffset now, CancellationToken ct) =>
        db.InTransactionAsync(async (c, tx) =>
        {
            var changed = await c.ExecuteAsync(new CommandDefinition("""
                UPDATE Users
                SET PasswordHash = @newPasswordHash, PasswordChangedAt = @now, SecurityStamp = @newSecurityStamp, MustChangePassword = 0,
                    FailedLogins = 0, LockedUntil = NULL, LastFailedLoginAt = NULL
                WHERE Id = @id AND PasswordHash = @expectedPasswordHash AND SecurityStamp = @expectedSecurityStamp AND IsDisabled = 0
                """, new { id, expectedPasswordHash, expectedSecurityStamp, newPasswordHash, newSecurityStamp, now = now.UtcDateTime }, tx,
                cancellationToken: ct)) == 1;
            if (changed)
                await c.ExecuteAsync(new CommandDefinition("UPDATE LoginThrottles SET FailedLogins = 0, LockedUntil = NULL WHERE UserId = @id",
                    new { id }, tx, cancellationToken: ct));
            return changed;
        }, ct);

    public Task<UserUpdateResult> UpdateAsync(long id, UserChange change, long? actingUserId, DateTimeOffset now, CancellationToken ct) =>
        db.InTransactionAsync(async (c, tx) =>
        {
            // Lock every Owner row first (stable order) so two concurrent demotions cannot both pass the last-owner check.
            var ownerIds = (await c.QueryAsync<(long Id, bool IsDisabled)>(new CommandDefinition("""
                SELECT u.Id, u.IsDisabled FROM Users u JOIN UserRoles r ON r.UserId = u.Id AND r.Role = @OwnerRole
                ORDER BY u.Id FOR UPDATE
                """, new { OwnerRole }, tx, cancellationToken: ct))).Where(o => !o.IsDisabled).Select(o => o.Id).ToList();

            var row = await c.QuerySingleOrDefaultAsync<UserRow>(new CommandDefinition(
                $"SELECT {Columns} FROM Users WHERE Id = @id FOR UPDATE", new { id }, tx, cancellationToken: ct));
            if (row is null) return new UserUpdateResult(UserUpdateStatus.NotFound, null, null);
            var before = (await WithRolesAsync(c, [row], tx, ct))[0];

            var status = UserAdminRules.Check(before, ownerIds, change, actingUserId);
            if (status != UserUpdateStatus.Updated) return new UserUpdateResult(status, before, before);

            var rotate = change.NewPasswordHash is not null || (change.Disabled == true && !before.IsDisabled);
            await c.ExecuteAsync(new CommandDefinition("""
                UPDATE Users
                SET IsDisabled = COALESCE(@disabled, IsDisabled),
                    PasswordHash = COALESCE(@hash, PasswordHash),
                    PasswordChangedAt = CASE WHEN @hash IS NULL THEN PasswordChangedAt ELSE @now END,
                    LastFailedLoginAt = CASE WHEN @hash IS NULL THEN LastFailedLoginAt ELSE NULL END,
                    FailedLogins = CASE WHEN @hash IS NULL THEN FailedLogins ELSE 0 END,
                    LockedUntil = CASE WHEN @hash IS NULL THEN LockedUntil ELSE NULL END,
                    MustChangePassword = CASE WHEN @hash IS NULL THEN MustChangePassword ELSE @mustChange END,
                    SecurityStamp = CASE WHEN @rotate THEN @stamp ELSE SecurityStamp END
                WHERE Id = @id
                """, new
            {
                id,
                disabled = change.Disabled,
                hash = change.NewPasswordHash,
                mustChange = change.MustChangePassword,
                now = now.UtcDateTime,
                rotate,
                stamp = NewSecurityStamp(),
            }, tx, cancellationToken: ct));

            if (change.NewPasswordHash is not null)
                await c.ExecuteAsync(new CommandDefinition("UPDATE LoginThrottles SET FailedLogins = 0, LockedUntil = NULL WHERE UserId = @id",
                    new { id }, tx, cancellationToken: ct));

            if (change.Roles is not null)
            {
                await c.ExecuteAsync(new CommandDefinition("DELETE FROM UserRoles WHERE UserId = @id", new { id }, tx, cancellationToken: ct));
                await InsertRolesAsync(c, tx, id, change.Roles, ct);
            }

            var afterRow = await c.QuerySingleAsync<UserRow>(new CommandDefinition(
                $"SELECT {Columns} FROM Users WHERE Id = @id", new { id }, tx, cancellationToken: ct));
            var after = (await WithRolesAsync(c, [afterRow], tx, ct))[0];
            return new UserUpdateResult(UserUpdateStatus.Updated, before, after);
        }, ct);

    public async Task<bool> BootstrapOwnerAsync(string userName, string passwordHash, DateTimeOffset now, CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        var got = await c.ExecuteScalarAsync<int?>(new CommandDefinition("SELECT GET_LOCK('ipahub_owner_bootstrap', 30)", cancellationToken: ct));
        if (got != 1) throw new InvalidOperationException("Could not take the owner bootstrap lock within 30 s.");
        try
        {
            await using var tx = await c.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            var anyOwner = await c.ExecuteScalarAsync<int>(new CommandDefinition(
                "SELECT EXISTS (SELECT 1 FROM UserRoles WHERE Role = @OwnerRole)", new { OwnerRole }, tx, cancellationToken: ct)) == 1;
            if (anyOwner)
            {
                await tx.RollbackAsync(ct);
                return false;
            }

            var existing = await c.ExecuteScalarAsync<long?>(new CommandDefinition(
                "SELECT Id FROM Users WHERE UserName = @userName FOR UPDATE", new { userName }, tx, cancellationToken: ct));
            long id;
            if (existing is { } found)
            {
                // Recovery: no Owner exists at all, so the configured initial password re-arms the "owner" account. MFA is
                // turned off too: a lost authenticator or Data Protection key ring would otherwise keep it locked.
                id = found;
                await c.ExecuteAsync(new CommandDefinition("""
                    UPDATE Users SET PasswordHash = @passwordHash, SecurityStamp = @stamp, IsDisabled = 0, FailedLogins = 0, LockedUntil = NULL,
                        LastFailedLoginAt = NULL, PasswordChangedAt = @now, MustChangePassword = 0,
                        MfaEnabled = 0, TotpSecret = NULL, TotpPendingSecret = NULL, TotpLastStep = NULL
                    WHERE Id = @id
                    """, new { id, passwordHash, stamp = NewSecurityStamp(), now = now.UtcDateTime }, tx, cancellationToken: ct));
                await c.ExecuteAsync(new CommandDefinition("UPDATE LoginThrottles SET FailedLogins = 0, LockedUntil = NULL WHERE UserId = @id",
                    new { id }, tx, cancellationToken: ct));
            }
            else
            {
                id = await c.ExecuteScalarAsync<long>(new CommandDefinition("""
                    INSERT INTO Users (UserName, PasswordHash, SecurityStamp, IsDisabled, FailedLogins, CreatedAt, PasswordChangedAt)
                    VALUES (@userName, @passwordHash, @stamp, 0, 0, @now, @now);
                    SELECT LAST_INSERT_ID();
                    """, new { userName, passwordHash, stamp = NewSecurityStamp(), now = now.UtcDateTime }, tx, cancellationToken: ct));
            }

            await c.ExecuteAsync(new CommandDefinition("INSERT IGNORE INTO UserRoles (UserId, Role) VALUES (@id, @OwnerRole)",
                new { id, OwnerRole }, tx, cancellationToken: ct));
            await tx.CommitAsync(ct);
            return true;
        }
        finally
        {
            await c.ExecuteAsync(new CommandDefinition("SELECT RELEASE_LOCK('ipahub_owner_bootstrap')", cancellationToken: CancellationToken.None));
        }
    }

    private static async Task InsertRolesAsync(MySqlConnection c, MySqlTransaction tx, long userId, IEnumerable<Role> roles, CancellationToken ct)
    {
        foreach (var role in roles.Distinct())
            await c.ExecuteAsync(new CommandDefinition("INSERT INTO UserRoles (UserId, Role) VALUES (@userId, @role)",
                new { userId, role = EnumText.Of(role) }, tx, cancellationToken: ct));
    }

    private static async Task<IReadOnlyList<UserRecord>> WithRolesAsync(MySqlConnection c, IReadOnlyList<UserRow> rows, MySqlTransaction? tx,
        CancellationToken ct)
    {
        if (rows.Count == 0) return [];
        var ids = rows.Select(r => r.Id).ToArray();
        var roles = (await c.QueryAsync<(long UserId, string Role)>(new CommandDefinition(
                "SELECT UserId, Role FROM UserRoles WHERE UserId IN @ids", new { ids }, tx, cancellationToken: ct)))
            .Where(r => Enum.TryParse<Role>(r.Role, ignoreCase: false, out _))
            .ToLookup(r => r.UserId, r => Enum.Parse<Role>(r.Role));
        return rows.Select(r => r.ToRecord(roles[r.Id].Distinct().Order().ToList())).ToList();
    }

    private sealed class ThrottleRow
    {
        public int FailedLogins { get; set; }
        public DateTimeOffset? LockedUntil { get; set; }
        public DateTimeOffset? LastFailureAt { get; set; }
        public DateTimeOffset? LastSuccessAt { get; set; }

        public LoginThrottle ToRecord() => new(FailedLogins, LockedUntil, LastFailureAt, LastSuccessAt);
    }

    private sealed class UserRow
    {
        public long Id { get; set; }
        public string UserName { get; set; } = "";
        public string PasswordHash { get; set; } = "";
        public string SecurityStamp { get; set; } = "";
        public bool IsDisabled { get; set; }
        public int FailedLogins { get; set; }
        public DateTimeOffset? LockedUntil { get; set; }
        public DateTimeOffset? LastLoginAt { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
        public bool MfaEnabled { get; set; }
        public string? TotpSecret { get; set; }
        public string? TotpPendingSecret { get; set; }
        public long? TotpLastStep { get; set; }
        public bool MustChangePassword { get; set; }

        public UserRecord ToRecord(IReadOnlyList<Role> roles) => new()
        {
            Id = Id,
            UserName = UserName,
            PasswordHash = PasswordHash,
            SecurityStamp = SecurityStamp,
            IsDisabled = IsDisabled,
            FailedLogins = FailedLogins,
            LockedUntil = LockedUntil,
            LastLoginAt = LastLoginAt,
            CreatedAt = CreatedAt,
            MfaEnabled = MfaEnabled,
            TotpSecret = TotpSecret,
            TotpPendingSecret = TotpPendingSecret,
            TotpLastStep = TotpLastStep,
            MustChangePassword = MustChangePassword,
            Roles = roles,
        };
    }
}
