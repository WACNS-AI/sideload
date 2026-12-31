using System.Security.Cryptography;
using System.Text;
using Dapper;
using IPAHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using MySqlConnector;

namespace IPAHub.Infrastructure.Http.Proxies;

/// <summary>One stored GitHub token. <see cref="Token"/> is null when it can no longer be decrypted (lost key ring): it is
/// listed so it can be removed, and never used.</summary>
public sealed record StoredGitHubToken(long Id, string Name, string Hint, string? Token, TokenCheck Check, DateTimeOffset CreatedAt)
{
    /// <summary>Never prints the token.</summary>
    public override string ToString() => $"StoredGitHubToken {{ Id = {Id}, Name = {Name} }}";
}

/// <summary>What GitHub said about a token. The message never holds the token.</summary>
public sealed record TokenCheck(bool Ok, string Message, DateTimeOffset At);

public interface IGitHubTokenStore
{
    /// <summary>Changes with every write of this process, so readers know when to reload.</summary>
    long Version { get; }

    Task<IReadOnlyList<StoredGitHubToken>> ListAsync(CancellationToken ct);
}

/// <summary>The GitHubTokens table. Tokens are encrypted with Data Protection under their own purpose.</summary>
public sealed class GitHubTokenStore(Db db, IDataProtectionProvider dataProtection) : IGitHubTokenStore
{
    public const string Purpose = "Sideload.GitHubToken.v1";

    private readonly IDataProtector _protector = dataProtection.CreateProtector(Purpose);
    private long _version;

    private sealed class Row
    {
        public long Id { get; set; }
        public string Name { get; set; } = "";
        public byte[] TokenCiphertext { get; set; } = [];
        public string Hint { get; set; } = "";
        public bool CheckOk { get; set; }
        public string CheckMessage { get; set; } = "";
        public DateTime CheckedAt { get; set; }
        public DateTime CreatedAt { get; set; }
    }

    public long Version => Interlocked.Read(ref _version);

    /// <summary>Call after a write has committed.</summary>
    public void Changed() => Interlocked.Increment(ref _version);

    public async Task<IReadOnlyList<StoredGitHubToken>> ListAsync(CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        return await ListAsync(c, null, ct);
    }

    /// <summary>Inside a transaction the rows are locked, so two writers cannot both add the last free place.</summary>
    public async Task<IReadOnlyList<StoredGitHubToken>> ListAsync(MySqlConnection c, MySqlTransaction? tx, CancellationToken ct)
    {
        var rows = await c.QueryAsync<Row>(new CommandDefinition(
            "SELECT Id, Name, TokenCiphertext, Hint, CheckOk, CheckMessage, CheckedAt, CreatedAt FROM GitHubTokens ORDER BY Id"
            + (tx is null ? "" : " FOR UPDATE"), transaction: tx, cancellationToken: ct));
        return rows.Select(r => new StoredGitHubToken(r.Id, r.Name, r.Hint, Unprotect(r.TokenCiphertext),
            new TokenCheck(r.CheckOk, r.CheckMessage, Utc(r.CheckedAt)), Utc(r.CreatedAt))).ToList();
    }

    public Task<long> InsertAsync(MySqlConnection c, MySqlTransaction tx, string name, string token, TokenCheck check, DateTimeOffset now, CancellationToken ct) =>
        c.ExecuteScalarAsync<long>(new CommandDefinition("""
            INSERT INTO GitHubTokens (Name, TokenCiphertext, Hint, CheckOk, CheckMessage, CheckedAt, CreatedAt)
            VALUES (@name, @cipher, @hint, @Ok, @Message, @at, @now);
            SELECT LAST_INSERT_ID();
            """, new
        {
            name, cipher = _protector.Protect(Encoding.UTF8.GetBytes(token)), hint = "…" + token[^4..], check.Ok, check.Message,
            at = check.At.UtcDateTime, now = now.UtcDateTime,
        }, tx, cancellationToken: ct));

    public static Task SaveCheckAsync(MySqlConnection c, MySqlTransaction tx, long id, TokenCheck check, CancellationToken ct) =>
        c.ExecuteAsync(new CommandDefinition("UPDATE GitHubTokens SET CheckOk = @Ok, CheckMessage = @Message, CheckedAt = @at WHERE Id = @id",
            new { id, check.Ok, check.Message, at = check.At.UtcDateTime }, tx, cancellationToken: ct));

    public static Task DeleteAsync(MySqlConnection c, MySqlTransaction tx, long id, CancellationToken ct) =>
        c.ExecuteAsync(new CommandDefinition("DELETE FROM GitHubTokens WHERE Id = @id", new { id }, tx, cancellationToken: ct));

    private string? Unprotect(byte[] ciphertext)
    {
        try
        {
            return Encoding.UTF8.GetString(_protector.Unprotect(ciphertext));
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            return null;
        }
    }

    private static DateTimeOffset Utc(DateTime d) => new(DateTime.SpecifyKind(d, DateTimeKind.Utc));
}
