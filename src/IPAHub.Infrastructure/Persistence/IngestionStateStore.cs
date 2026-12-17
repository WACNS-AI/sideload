using Dapper;
using IPAHub.Application.Ingestion;
using IPAHub.Domain;

namespace IPAHub.Infrastructure.Persistence;

/// <summary>MySQL implementation of <see cref="IIngestionStateStore"/>: the <c>SourceParseState</c> table, the fetch
/// history, and the administrator's shrink acknowledgement in <c>SystemSettings</c>.</summary>
public sealed class IngestionStateStore(Db db) : IIngestionStateStore
{
    public const string ShrinkErrorCode = "suspicious_shrink";

    public async Task<string?> GetParseFingerprintAsync(long sourceId, CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        return await c.ExecuteScalarAsync<string?>(new CommandDefinition(
            "SELECT ParseFingerprint FROM SourceParseState WHERE SourceId = @sourceId", new { sourceId }, cancellationToken: ct));
    }

    public async Task SaveParseFingerprintAsync(long sourceId, string fingerprint, string adapterVersion, DateTimeOffset now, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fingerprint);
        if (fingerprint.Length != 64) throw new ArgumentException("The parse fingerprint must be a 64-character hash.", nameof(fingerprint));
        await using var c = await db.OpenAsync(ct);
        await c.ExecuteAsync(new CommandDefinition("""
            INSERT INTO SourceParseState (SourceId, ParseFingerprint, AdapterVersion, UpdatedAt) VALUES (@sourceId, @fingerprint, @adapterVersion, @now)
            ON DUPLICATE KEY UPDATE ParseFingerprint = @fingerprint, AdapterVersion = @adapterVersion, UpdatedAt = @now
            """, new
        {
            sourceId,
            fingerprint,
            adapterVersion = adapterVersion.Length <= 64 ? adapterVersion : adapterVersion[..64],
            now = now.UtcDateTime,
        }, cancellationToken: ct));
    }

    public async Task<ShrinkStreak> GetShrinkStreakAsync(long sourceId, string contentHash, CancellationToken ct)
    {
        // The run ends at the newest fetch that got a document (or a 304) other than this exact shrunken one. Fetches
        // without a document (transient/permanent failures) neither extend nor break it.
        await using var c = await db.OpenAsync(ct);
        var row = await c.QuerySingleAsync<(long Count, DateTime? FirstSeen)>(new CommandDefinition("""
            SELECT COUNT(*), MIN(h.StartedAt)
            FROM SourceFetchHistory h
            WHERE h.SourceId = @sourceId AND h.ErrorCode = @code AND h.ContentHash = @contentHash
              AND h.StartedAt > COALESCE((
                    SELECT MAX(b.StartedAt) FROM SourceFetchHistory b
                    WHERE b.SourceId = @sourceId
                      AND b.Result NOT IN (@transient, @permanent)
                      AND NOT (b.ErrorCode <=> @code AND b.ContentHash <=> @contentHash)), @epoch)
            """, new
        {
            sourceId,
            contentHash,
            code = ShrinkErrorCode,
            transient = nameof(FetchOutcome.TransientFailure),
            permanent = nameof(FetchOutcome.PermanentFailure),
            epoch = new DateTime(1000, 1, 1, 0, 0, 0, DateTimeKind.Utc),
        }, cancellationToken: ct));
        return row.Count == 0 ? ShrinkStreak.None : new ShrinkStreak((int)row.Count, SourceRepository.Utc(row.FirstSeen));
    }

    public async Task<string?> GetShrinkAcceptanceAsync(long sourceId, CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        return await c.ExecuteScalarAsync<string?>(new CommandDefinition(
            "SELECT Value FROM SystemSettings WHERE `Key` = @key", new { key = IIngestionStateStore.AcceptShrinkKey(sourceId) }, cancellationToken: ct));
    }
}
