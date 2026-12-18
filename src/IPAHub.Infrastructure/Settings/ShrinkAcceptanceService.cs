using System.Globalization;
using Dapper;
using IPAHub.Application.Ingestion;
using IPAHub.Application.Ports;
using IPAHub.Contracts.Admin;
using IPAHub.Domain;
using IPAHub.Infrastructure.Admin;
using IPAHub.Infrastructure.Persistence;
using MySqlConnector;

namespace IPAHub.Infrastructure.Settings;

/// <summary>
/// The owner's manual acceptance of a suspicious shrink (spec §6): stores the content hash of the exact shrunken document
/// to accept in the internal SystemSettings row <see cref="IIngestionStateStore.AcceptShrinkKey"/>, which the ingestion
/// service reads on the next fetch, and queues that fetch for a polled source. The row is not a registry setting, so it
/// is never listed or editable on the settings page; this is its only write path.
/// </summary>
public sealed class ShrinkAcceptanceService(Db db, IAuditLog audit, TimeProvider clock)
{
    public const string AcceptAction = "source.accept_shrink";

    /// <summary>Length of a content hash: lowercase hexadecimal SHA-256 of the response body.</summary>
    public const int ContentHashLength = 64;

    private sealed class Row
    {
        public string Value { get; set; } = "";
        public int Version { get; set; }
    }

    public async Task<SettingsResult<ShrinkAcceptanceDto>> AcceptAsync(long sourceId, AcceptShrinkRequest? req, AdminActor actor, CancellationToken ct)
    {
        if (req is null) return SettingsResult<ShrinkAcceptanceDto>.Invalid("A request body is required.", "body");
        if (AdminValidation.CheckReason(req.Reason) is { } reasonError) return SettingsResult<ShrinkAcceptanceDto>.Invalid(reasonError, "reason");
        if (NormalizeContentHash(req.ContentHash) is not { } hash)
            return SettingsResult<ShrinkAcceptanceDto>.Invalid(
                $"contentHash must be the {ContentHashLength}-character hexadecimal content hash shown in the rejection message or the fetch history.",
                "contentHash");

        var key = IIngestionStateStore.AcceptShrinkKey(sourceId);
        var now = clock.GetUtcNow();
        try
        {
            var queued = await db.InTransactionAsync(async (c, tx) =>
            {
                var status = await c.QuerySingleOrDefaultAsync<string?>(new CommandDefinition(
                    "SELECT Status FROM Sources WHERE Id = @sourceId", new { sourceId }, tx, cancellationToken: ct));
                if (status is null) throw AdminRejection.NotFound($"Source {sourceId} not found.");

                var current = await c.QuerySingleOrDefaultAsync<Row?>(new CommandDefinition(
                    "SELECT Value, Version FROM SystemSettings WHERE `Key` = @key FOR UPDATE", new { key }, tx, cancellationToken: ct));
                if (current is null)
                    await c.ExecuteAsync(new CommandDefinition(
                        "INSERT INTO SystemSettings (`Key`, Value, Version, UpdatedAt, UpdatedBy) VALUES (@key, @hash, 1, @now, @by)",
                        new { key, hash, now = now.UtcDateTime, by = actor.Name }, tx, cancellationToken: ct));
                else
                    await c.ExecuteAsync(new CommandDefinition(
                        "UPDATE SystemSettings SET Value = @hash, Version = Version + 1, UpdatedAt = @now, UpdatedBy = @by WHERE `Key` = @key",
                        new { key, hash, now = now.UtcDateTime, by = actor.Name }, tx, cancellationToken: ct));

                // Apply it now rather than at the next scheduled poll; only approved, polled sources are fetched.
                var polled = Enum.TryParse<SourceStatus>(status, out var s) && SourceLifecycle.IsPolled(s);
                if (polled)
                    await AdminTransactional.EnqueueRequestAsync(c, tx, JobType.FetchSource, sourceId, AdminSourceService.FetchKey(sourceId), now,
                        AdminSourceService.RefreshPriority, AdminSourceService.FetchMaxAttempts, ct);

                await audit.AuditAsync(c, tx, actor, AcceptAction, "Source", sourceId.ToString(CultureInfo.InvariantCulture), req.Reason,
                    new { contentHash = current?.Value }, new { contentHash = hash, fetchQueued = polled }, now);
                return polled;
            }, ct);
            return SettingsResult<ShrinkAcceptanceDto>.Ok(new ShrinkAcceptanceDto(sourceId, hash, queued));
        }
        catch (AdminRejection r)
        {
            return r.Status == AdminStatus.NotFound
                ? SettingsResult<ShrinkAcceptanceDto>.NotFound(r.Message)
                : SettingsResult<ShrinkAcceptanceDto>.Conflict(r.Message);
        }
        catch (MySqlException ex) when (AdminSupport.IsDuplicateKey(ex))
        {
            return SettingsResult<ShrinkAcceptanceDto>.Conflict($"The shrink of source {sourceId} was accepted concurrently; reload and retry.");
        }
    }

    /// <summary>The trimmed, lowercase hash, or null when <paramref name="raw"/> is not 64 hexadecimal characters.</summary>
    public static string? NormalizeContentHash(string? raw)
    {
        var v = raw?.Trim();
        return v is { Length: ContentHashLength } && v.All(char.IsAsciiHexDigit) ? v.ToLowerInvariant() : null;
    }
}
