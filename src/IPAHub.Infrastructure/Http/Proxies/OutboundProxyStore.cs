using System.Security.Cryptography;
using System.Text;
using Dapper;
using IPAHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
using MySqlConnector;

namespace IPAHub.Infrastructure.Http.Proxies;

/// <summary>One stored proxy with its last check. <see cref="Proxy"/> is null when it has a login that can no longer be
/// decrypted (lost key ring): it is listed so it can be removed, and never used.</summary>
public sealed record StoredProxy(long Id, string Label, bool HasLogin, OutboundProxy? Proxy, ProxyCheck? Check, DateTimeOffset CreatedAt)
{
    /// <summary>Never prints the login.</summary>
    public override string ToString() => $"StoredProxy {{ Id = {Id}, Label = {Label} }}";
}

/// <summary>What one check through a proxy said. The message never holds the proxy's login.</summary>
public sealed record ProxyCheck(bool Ok, string Message, int? LatencyMs, DateTimeOffset At);

public interface IOutboundProxyStore
{
    /// <summary>Changes with every write of this process, so readers know when to reload.</summary>
    long Version { get; }

    Task<IReadOnlyList<StoredProxy>> ListAsync(CancellationToken ct);
}

/// <summary>The OutboundProxies table. Logins are encrypted with Data Protection under their own purpose.</summary>
public sealed class OutboundProxyStore(Db db, IDataProtectionProvider dataProtection) : IOutboundProxyStore
{
    public const string Purpose = "Sideload.OutboundProxy.v1";

    private readonly IDataProtector _protector = dataProtection.CreateProtector(Purpose);
    private long _version;

    private sealed class Row
    {
        public long Id { get; set; }
        public string Scheme { get; set; } = "";
        public string Host { get; set; } = "";
        public int Port { get; set; }
        public byte[]? LoginCiphertext { get; set; }
        public bool? CheckOk { get; set; }
        public string? CheckMessage { get; set; }
        public int? CheckLatencyMs { get; set; }
        public DateTime? CheckedAt { get; set; }
        public DateTime CreatedAt { get; set; }
    }

    public long Version => Interlocked.Read(ref _version);

    /// <summary>Call after a write has committed.</summary>
    public void Changed() => Interlocked.Increment(ref _version);

    public async Task<IReadOnlyList<StoredProxy>> ListAsync(CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        return await ListAsync(c, null, ct);
    }

    /// <summary>Inside a transaction the rows are locked, so two writers cannot both add the last free place.</summary>
    public async Task<IReadOnlyList<StoredProxy>> ListAsync(MySqlConnection c, MySqlTransaction? tx, CancellationToken ct)
    {
        var rows = await c.QueryAsync<Row>(new CommandDefinition("""
            SELECT Id, Scheme, Host, Port, LoginCiphertext, CheckOk, CheckMessage, CheckLatencyMs, CheckedAt, CreatedAt
            FROM OutboundProxies ORDER BY Id
            """ + (tx is null ? "" : " FOR UPDATE"), transaction: tx, cancellationToken: ct));
        return rows.Select(ToStored).ToList();
    }

    public static Task InsertAsync(MySqlConnection c, MySqlTransaction tx, OutboundProxy p, byte[]? login, ProxyCheck check, DateTimeOffset now,
        CancellationToken ct) =>
        c.ExecuteAsync(new CommandDefinition("""
            INSERT INTO OutboundProxies (Scheme, Host, Port, LoginCiphertext, CheckOk, CheckMessage, CheckLatencyMs, CheckedAt, CreatedAt)
            VALUES (@Scheme, @Host, @Port, @login, @Ok, @Message, @LatencyMs, @at, @now)
            """, new { p.Scheme, p.Host, p.Port, login, check.Ok, check.Message, check.LatencyMs, at = check.At.UtcDateTime, now = now.UtcDateTime }, tx,
            cancellationToken: ct));

    public static Task SaveCheckAsync(MySqlConnection c, MySqlTransaction tx, long id, ProxyCheck check, CancellationToken ct) =>
        c.ExecuteAsync(new CommandDefinition("""
            UPDATE OutboundProxies SET CheckOk = @Ok, CheckMessage = @Message, CheckLatencyMs = @LatencyMs, CheckedAt = @at WHERE Id = @id
            """, new { id, check.Ok, check.Message, check.LatencyMs, at = check.At.UtcDateTime }, tx, cancellationToken: ct));

    public static Task<int> DeleteAsync(MySqlConnection c, MySqlTransaction tx, long id, CancellationToken ct) =>
        c.ExecuteAsync(new CommandDefinition("DELETE FROM OutboundProxies WHERE Id = @id", new { id }, tx, cancellationToken: ct));

    /// <summary>The encrypted login of a proxy, or null when it has none.</summary>
    public byte[]? ProtectLogin(OutboundProxy p) => p.User is null ? null : _protector.Protect(Encoding.UTF8.GetBytes(p.Canonical));

    private StoredProxy ToStored(Row r)
    {
        var plain = new OutboundProxy(r.Scheme, r.Host, r.Port, null, null);
        var check = r.CheckOk is { } ok && r.CheckedAt is { } at ? new ProxyCheck(ok, r.CheckMessage ?? "", r.CheckLatencyMs, Utc(at)) : null;
        return new StoredProxy(r.Id, plain.Label, r.LoginCiphertext is not null, r.LoginCiphertext is { } cipher ? Unprotect(cipher) : plain, check,
            Utc(r.CreatedAt));
    }

    private OutboundProxy? Unprotect(byte[] ciphertext)
    {
        try
        {
            return OutboundProxy.TryParse(Encoding.UTF8.GetString(_protector.Unprotect(ciphertext)), out var p) ? p : null;
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            return null;
        }
    }

    private static DateTimeOffset Utc(DateTime d) => new(DateTime.SpecifyKind(d, DateTimeKind.Utc));
}
