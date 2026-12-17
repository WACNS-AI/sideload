using Dapper;
using IPAHub.Application.Ports;
using IPAHub.Domain;

namespace IPAHub.Infrastructure.Persistence;

public sealed class PublicationRepository(Db db) : IPublicationRepository
{
    private const string Cols = "Id, CatalogRevision, State, Generation, ManifestHash, PreviousId, EntryCount, TotalBytes, CreatedAt, CompletedAt, Error";

    private sealed class Row
    {
        public long Id { get; set; }
        public long CatalogRevision { get; set; }
        public string State { get; set; } = "";
        public string Generation { get; set; } = "";
        public string? ManifestHash { get; set; }
        public long? PreviousId { get; set; }
        public int EntryCount { get; set; }
        public long TotalBytes { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime? CompletedAt { get; set; }
        public string? Error { get; set; }

        public PublicationRecord ToRecord() => new(Id, CatalogRevision, EnumText.Parse<PublicationState>(State), Generation, ManifestHash, PreviousId,
            EntryCount, TotalBytes, SourceRepository.Utc(CreatedAt)!.Value, SourceRepository.Utc(CompletedAt), Error);
    }

    public async Task<long> CreateAsync(long revision, string generation, long? previousId, DateTimeOffset now, CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        return await c.ExecuteScalarAsync<long>(new CommandDefinition("""
            INSERT INTO Publications (CatalogRevision, State, Generation, PreviousId, CreatedAt) VALUES (@revision, 'Building', @generation, @previousId, @now);
            SELECT LAST_INSERT_ID();
            """, new { revision, generation, previousId, now = now.UtcDateTime }, cancellationToken: ct));
    }

    public async Task CompleteAsync(long id, PublicationState state, string? manifestHash, int entryCount, long totalBytes, int durationMs,
        IReadOnlyList<PublicationFileRecord> files, string? error, DateTimeOffset now, CancellationToken ct)
    {
        await db.InTransactionAsync(async (c, tx) =>
        {
            await c.ExecuteAsync(new CommandDefinition("""
                UPDATE Publications SET State = @State, ManifestHash = @manifestHash, EntryCount = @entryCount, TotalBytes = @totalBytes,
                  DurationMs = @durationMs, Error = @error, CompletedAt = @now
                WHERE Id = @id
                """, new { State = state.ToString(), manifestHash, entryCount, totalBytes, durationMs, error, now = now.UtcDateTime, id }, tx,
                cancellationToken: ct));
            foreach (var f in files)
                await c.ExecuteAsync(new CommandDefinition("""
                    INSERT INTO PublicationFiles (PublicationId, Path, Format, FilterKey, SizeBytes, Sha256, EntryCount)
                    VALUES (@id, @Path, @Format, @FilterKey, @SizeBytes, @Sha256, @EntryCount)
                    """, new { id, f.Path, f.Format, f.FilterKey, f.SizeBytes, f.Sha256, f.EntryCount }, tx, cancellationToken: ct));
            return 0;
        }, ct);
    }

    public async Task MarkCurrentAsync(long id, DateTimeOffset now, CancellationToken ct)
    {
        await db.InTransactionAsync(async (c, tx) =>
        {
            await c.ExecuteAsync(new CommandDefinition(
                "UPDATE Publications SET State = 'Superseded' WHERE State = 'Current' AND Id <> @id", new { id }, tx, cancellationToken: ct));
            await c.ExecuteAsync(new CommandDefinition(
                "UPDATE Publications SET State = 'Current', CompletedAt = COALESCE(CompletedAt, @now) WHERE Id = @id",
                new { id, now = now.UtcDateTime }, tx, cancellationToken: ct));
            return 0;
        }, ct);
    }

    public async Task<PublicationRecord?> GetCurrentAsync(CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        var r = await c.QuerySingleOrDefaultAsync<Row>(new CommandDefinition(
            $"SELECT {Cols} FROM Publications WHERE State = 'Current' ORDER BY Id DESC LIMIT 1", cancellationToken: ct));
        return r?.ToRecord();
    }

    public async Task<PublicationRecord?> GetAsync(long id, CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        var r = await c.QuerySingleOrDefaultAsync<Row>(new CommandDefinition($"SELECT {Cols} FROM Publications WHERE Id = @id", new { id },
            cancellationToken: ct));
        return r?.ToRecord();
    }

    public async Task<IReadOnlyList<PublicationRecord>> ListAsync(int limit, CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        var rows = await c.QueryAsync<Row>(new CommandDefinition($"SELECT {Cols} FROM Publications ORDER BY Id DESC LIMIT @limit",
            new { limit = Math.Clamp(limit, 1, 500) }, cancellationToken: ct));
        return rows.Select(r => r.ToRecord()).ToList();
    }
}
