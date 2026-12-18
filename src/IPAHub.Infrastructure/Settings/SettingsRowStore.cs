using Dapper;
using IPAHub.Infrastructure.Persistence;
using MySqlConnector;

namespace IPAHub.Infrastructure.Settings;

/// <summary>A SystemSettings row.</summary>
public sealed record SettingRowData(string Key, string Value, int Version, DateTime UpdatedAt, string? UpdatedBy);

/// <summary>Cheap change marker of the registry rows: any insert, update or delete changes at least one part.</summary>
public sealed record SettingsFingerprint(long Count, DateTime? LastUpdatedAt, long VersionSum);

/// <summary>Reads the SystemSettings rows of registry keys for <see cref="SystemSettingsConfigurationProvider"/>.
/// Synchronous for the start-up load (configuration providers load synchronously), asynchronous for the refresh loop.</summary>
public interface ISettingsRowStore
{
    SettingsFingerprint Fingerprint(IReadOnlyCollection<string> keys);
    IReadOnlyList<SettingRowData> Rows(IReadOnlyCollection<string> keys);
    Task<SettingsFingerprint> FingerprintAsync(IReadOnlyCollection<string> keys, CancellationToken ct);
    Task<IReadOnlyList<SettingRowData>> RowsAsync(IReadOnlyCollection<string> keys, CancellationToken ct);
}

/// <summary>
/// MySQL implementation with short timeouts, so an unreachable database delays start-up by seconds, not minutes.
/// Its own connection string copy (same server and credentials as <see cref="Db"/>) carries those timeouts and turns
/// pooling off: one short query every 15 seconds does not need a pool, and a second pool per process would keep idle
/// connections open for minutes.
/// </summary>
public sealed class MySqlSettingsRowStore : ISettingsRowStore
{
    public const int ConnectTimeoutSeconds = 5;
    public const int CommandTimeoutSeconds = 10;

    private const string FingerprintSql =
        "SELECT COUNT(*) AS Count, MAX(UpdatedAt) AS LastUpdatedAt, COALESCE(SUM(Version), 0) AS VersionSum FROM SystemSettings WHERE `Key` IN @keys";

    private const string RowsSql = "SELECT `Key`, Value, Version, UpdatedAt, UpdatedBy FROM SystemSettings WHERE `Key` IN @keys";

    private readonly string _cs;

    public MySqlSettingsRowStore(Db db)
    {
        _cs = new MySqlConnectionStringBuilder(db.ConnectionString)
        {
            ConnectionTimeout = ConnectTimeoutSeconds,
            DefaultCommandTimeout = CommandTimeoutSeconds,
            Pooling = false,
        }.ConnectionString;
    }

    public SettingsFingerprint Fingerprint(IReadOnlyCollection<string> keys)
    {
        using var c = new MySqlConnection(_cs);
        c.Open();
        return ToFingerprint(c.QuerySingle<FingerprintRow>(new CommandDefinition(FingerprintSql, new { keys })));
    }

    public IReadOnlyList<SettingRowData> Rows(IReadOnlyCollection<string> keys)
    {
        using var c = new MySqlConnection(_cs);
        c.Open();
        return c.Query<SettingRowData>(new CommandDefinition(RowsSql, new { keys })).ToList();
    }

    public async Task<SettingsFingerprint> FingerprintAsync(IReadOnlyCollection<string> keys, CancellationToken ct)
    {
        await using var c = new MySqlConnection(_cs);
        await c.OpenAsync(ct);
        return ToFingerprint(await c.QuerySingleAsync<FingerprintRow>(new CommandDefinition(FingerprintSql, new { keys }, cancellationToken: ct)));
    }

    public async Task<IReadOnlyList<SettingRowData>> RowsAsync(IReadOnlyCollection<string> keys, CancellationToken ct)
    {
        await using var c = new MySqlConnection(_cs);
        await c.OpenAsync(ct);
        return (await c.QueryAsync<SettingRowData>(new CommandDefinition(RowsSql, new { keys }, cancellationToken: ct))).ToList();
    }

    private static SettingsFingerprint ToFingerprint(FingerprintRow r) => new(r.Count, r.LastUpdatedAt, (long)r.VersionSum);

    private sealed class FingerprintRow
    {
        public long Count { get; set; }
        public DateTime? LastUpdatedAt { get; set; }
        public decimal VersionSum { get; set; }
    }
}
