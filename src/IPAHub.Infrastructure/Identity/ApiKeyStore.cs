using Dapper;
using IPAHub.Domain;
using IPAHub.Infrastructure.Persistence;

namespace IPAHub.Infrastructure.Identity;

/// <summary>Dapper/MySQL store for API keys. Scopes are stored space-separated; only the key hash is stored.</summary>
public sealed class ApiKeyStore(Db db) : IApiKeyStore
{
    private const string Columns = "Id, Name, Prefix, Scopes, OwnerUserId, ExpiresAt, RevokedAt, LastUsedAt, CreatedAt";

    public async Task<long> CreateAsync(string name, string prefix, string keyHash, IReadOnlyList<string> scopes, long? ownerUserId,
        DateTimeOffset? expiresAt, DateTimeOffset now, CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        return await c.ExecuteScalarAsync<long>(new CommandDefinition("""
            INSERT INTO ApiKeys (Name, Prefix, KeyHash, Scopes, OwnerUserId, ExpiresAt, CreatedAt)
            VALUES (@name, @prefix, @keyHash, @scopes, @ownerUserId, @expiresAt, @now);
            SELECT LAST_INSERT_ID();
            """, new
        {
            name,
            prefix,
            keyHash,
            scopes = ApiKeyScopes.Join(scopes),
            ownerUserId,
            expiresAt = expiresAt?.UtcDateTime,
            now = now.UtcDateTime,
        }, cancellationToken: ct));
    }

    public async Task<IReadOnlyList<ApiKeyRecord>> ListAsync(CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        var rows = await c.QueryAsync<KeyRow>(new CommandDefinition($"SELECT {Columns} FROM ApiKeys ORDER BY CreatedAt DESC, Id DESC",
            cancellationToken: ct));
        return rows.Select(r => r.ToRecord()).ToList();
    }

    public async Task<ApiKeyRecord?> GetAsync(long id, CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        var row = await c.QuerySingleOrDefaultAsync<KeyRow>(new CommandDefinition($"SELECT {Columns} FROM ApiKeys WHERE Id = @id", new { id },
            cancellationToken: ct));
        return row?.ToRecord();
    }

    public async Task<ApiKeyMatch?> FindByHashAsync(string keyHash, CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        // Keys are created by owners and act on their authority, so they stop working while the creator is disabled or
        // no longer holds Owner (checked live, so re-promotion restores them). Keys without a creator are unaffected.
        var row = await c.QuerySingleOrDefaultAsync<KeyRow>(new CommandDefinition("""
            SELECT k.Id, k.Name, k.Prefix, k.Scopes, k.OwnerUserId, k.ExpiresAt, k.RevokedAt, k.LastUsedAt, k.CreatedAt,
                   CAST(CASE
                       WHEN k.OwnerUserId IS NULL THEN 0
                       WHEN u.Id IS NULL OR u.IsDisabled = 1 THEN 1
                       WHEN NOT EXISTS (SELECT 1 FROM UserRoles r WHERE r.UserId = k.OwnerUserId AND r.Role = @ownerRole) THEN 1
                       ELSE 0 END AS SIGNED) AS CreatorDisabledOrDemoted
            FROM ApiKeys k LEFT JOIN Users u ON u.Id = k.OwnerUserId
            WHERE k.KeyHash = @keyHash
            """, new { keyHash, ownerRole = EnumText.Of(Role.Owner) }, cancellationToken: ct));
        return row is null ? null : new ApiKeyMatch(row.ToRecord(), row.CreatorDisabledOrDemoted != 0);
    }

    public async Task<bool> RevokeAsync(long id, DateTimeOffset now, CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        return await c.ExecuteAsync(new CommandDefinition("UPDATE ApiKeys SET RevokedAt = @now WHERE Id = @id AND RevokedAt IS NULL",
            new { id, now = now.UtcDateTime }, cancellationToken: ct)) == 1;
    }

    public async Task TouchAsync(long id, DateTimeOffset now, TimeSpan minInterval, CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        await c.ExecuteAsync(new CommandDefinition("""
            UPDATE ApiKeys SET LastUsedAt = @now WHERE Id = @id AND (LastUsedAt IS NULL OR LastUsedAt < @threshold)
            """, new { id, now = now.UtcDateTime, threshold = (now - minInterval).UtcDateTime }, cancellationToken: ct));
    }

    private sealed class KeyRow
    {
        public long Id { get; set; }
        public string Name { get; set; } = "";
        public string Prefix { get; set; } = "";
        public string Scopes { get; set; } = "";
        public long? OwnerUserId { get; set; }
        public DateTimeOffset? ExpiresAt { get; set; }
        public DateTimeOffset? RevokedAt { get; set; }
        public DateTimeOffset? LastUsedAt { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
        public long CreatorDisabledOrDemoted { get; set; }

        public ApiKeyRecord ToRecord() =>
            new(Id, Name, Prefix, ApiKeyScopes.Split(Scopes), OwnerUserId, ExpiresAt, RevokedAt, LastUsedAt, CreatedAt);
    }
}
