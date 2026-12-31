using System.Security.Cryptography;
using System.Text.Json;
using Dapper;
using IPAHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using MySqlConnector;

namespace IPAHub.Infrastructure.Telegram;

/// <summary>The signed-in Telegram account. <see cref="Session"/> gives full access to it. <see cref="Phone"/> is null for an
/// account stored before Sideload kept it, until the next connection.</summary>
public sealed record TelegramAccount(int ApiId, string ApiHash, long UserId, string DisplayName, byte[] Session, string? Phone = null)
{
    /// <summary>Never prints the secrets.</summary>
    public override string ToString() => "TelegramAccount";
}

/// <summary>The private channel of the account in which copies are kept. The access hash is of use only to that account.</summary>
public sealed record TelegramStorage(long UserId, long ChannelId, long AccessHash);

/// <summary><see cref="Value"/> is null when the row can no longer be decrypted (lost key ring).</summary>
public sealed record StoredSecret<T>(T? Value, string Revision, DateTimeOffset UpdatedAt) where T : class;

/// <summary>The IntegrationSecrets table: one encrypted JSON value per integration.</summary>
public sealed class IntegrationSecretStore(Db db, IDataProtectionProvider dataProtection)
{
    public const string Purpose = "Sideload.Integration.v1";
    public const string Telegram = "telegram";
    public const string Storage = "telegram-storage";
    public const string Cloud = "telegram-cloud";

    private readonly IDataProtector _protector = dataProtection.CreateProtector(Purpose);

    private sealed class Row
    {
        public byte[] Ciphertext { get; set; } = [];
        public string Revision { get; set; } = "";
        public DateTime UpdatedAt { get; set; }
    }

    public async Task<StoredSecret<T>?> GetAsync<T>(string name, CancellationToken ct) where T : class
    {
        await using var c = await db.OpenAsync(ct);
        var row = await c.QuerySingleOrDefaultAsync<Row>(new CommandDefinition(
            "SELECT Ciphertext, Revision, UpdatedAt FROM IntegrationSecrets WHERE Name = @name", new { name }, cancellationToken: ct));
        return row is null ? null : new StoredSecret<T>(Unprotect<T>(row.Ciphertext), row.Revision, new DateTimeOffset(DateTime.SpecifyKind(row.UpdatedAt, DateTimeKind.Utc)));
    }

    public Task SetAsync<T>(MySqlConnection c, MySqlTransaction tx, string name, T value, DateTimeOffset now, CancellationToken ct) where T : class =>
        c.ExecuteAsync(new CommandDefinition("""
            INSERT INTO IntegrationSecrets (Name, Ciphertext, Revision, UpdatedAt) VALUES (@name, @cipher, @revision, @now)
            ON DUPLICATE KEY UPDATE Ciphertext = @cipher, Revision = @revision, UpdatedAt = @now
            """, new { name, cipher = Protect(value), revision = Guid.NewGuid().ToString("N"), now = now.UtcDateTime }, tx, cancellationToken: ct));

    public static Task<int> DeleteAsync(MySqlConnection c, MySqlTransaction tx, string name, CancellationToken ct) =>
        c.ExecuteAsync(new CommandDefinition("DELETE FROM IntegrationSecrets WHERE Name = @name", new { name }, tx, cancellationToken: ct));

    /// <summary>Replaces the value only while it is still the one read as <paramref name="revision"/>: a session saved after a
    /// sync must not bring back an account that was signed out meanwhile.</summary>
    public async Task ReplaceAsync<T>(string name, string revision, T value, CancellationToken ct) where T : class
    {
        await using var c = await db.OpenAsync(ct);
        await c.ExecuteAsync(new CommandDefinition("UPDATE IntegrationSecrets SET Ciphertext = @cipher WHERE Name = @name AND Revision = @revision",
            new { name, revision, cipher = Protect(value) }, cancellationToken: ct));
    }

    private byte[] Protect<T>(T value) => _protector.Protect(JsonSerializer.SerializeToUtf8Bytes(value));

    private T? Unprotect<T>(byte[] ciphertext) where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(_protector.Unprotect(ciphertext));
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or FormatException)
        {
            return null;
        }
    }
}
