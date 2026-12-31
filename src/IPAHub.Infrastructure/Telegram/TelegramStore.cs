using System.Text.Json;
using Dapper;
using IPAHub.Application.Ports;
using IPAHub.Domain;
using IPAHub.Infrastructure.Persistence;

namespace IPAHub.Infrastructure.Telegram;

public static class TelegramReadStates
{
    public const string Found = "Found";
    public const string Read = "Read";
    public const string Unreadable = "Unreadable";
}

/// <summary>The copy in Cloudflare. Copying: an upload began, so there may be something to delete.</summary>
public static class TelegramCloudStates
{
    public const string None = "None";
    public const string Copying = "Copying";
    public const string Copied = "Copied";
}

public sealed class TelegramChannelRow
{
    public long SourceId { get; set; }
    public string CanonicalUrl { get; set; } = "";
    public SourceStatus Status { get; set; }
    public TrustState TrustState { get; set; }
    public RightsState RightsState { get; set; }
    public long? ChannelId { get; set; }
    public string? Title { get; set; }
    /// <summary>The channel's own <see cref="IPAHub.Contracts.Admin.TelegramStorageModes"/>, or null.</summary>
    public string? Storage { get; set; }
    public string? About { get; set; }
    public int NewestId { get; set; }
    public int OldestId { get; set; }
    /// <summary>New posts that a look did not finish: read are NewBefore to NewTop, not yet those between NewestId and NewBefore. 0: none.</summary>
    public int NewBefore { get; set; }
    public int NewTop { get; set; }
    public bool Complete { get; set; }
    public DateTime? ScannedAt { get; set; }
    public DateTime? RecheckedAt { get; set; }
    /// <summary>How far the pass over the known posts has come, or 0.</summary>
    public int RecheckedId { get; set; }
    public DateTime? TriedAt { get; set; }
    public string? ErrorCode { get; set; }
    public string? ErrorMessage { get; set; }

    /// <summary>Also a source waiting for approval, so its files can be judged first. Never one that was put away.</summary>
    public bool MayScan => TrustState is not (TrustState.Quarantined or TrustState.Blocked)
        && (SourceLifecycle.IsPolled(Status) || Status == SourceStatus.PendingApproval);

    public bool MayCopy => PublicationPolicy.SourceMeetsRightsRule(Status, TrustState, RightsState);
}

public sealed class TelegramFileRow
{
    public long Id { get; set; }
    public long SourceId { get; set; }
    public int MessageId { get; set; }
    public string ItemKey { get; set; } = "";
    public long? TelegramFileId { get; set; }
    public string? LinkUrl { get; set; }
    public string FileName { get; set; } = "";
    public long? SizeBytes { get; set; }
    public string? PostText { get; set; }
    public DateTime PostedAt { get; set; }
    public DateTime? RemovedAt { get; set; }
    public string ReadState { get; set; } = "";
    public int Attempts { get; set; }
    public DateTime? RetryAt { get; set; }
    public string? Error { get; set; }
    public string? BundleId { get; set; }
    public string? AppName { get; set; }
    public string? Version { get; set; }
    public string? Build { get; set; }
    public string? MinOS { get; set; }
    public string? IconHash { get; set; }
    public string? FileKey { get; set; }
    public int? StorageMessageId { get; set; }
    public string CloudState { get; set; } = "";

    public bool InTelegram => StorageMessageId is not null;
    public bool InCloud => CloudState == TelegramCloudStates.Copied;
    public bool HasCopy => InTelegram || CloudState != TelegramCloudStates.None;
}

/// <summary>Reads of TelegramChannels and TelegramFiles shared by the sync, the source document and the admin page.</summary>
public sealed class TelegramStore(Db db)
{
    public async Task<IReadOnlyList<TelegramChannelRow>> ChannelsAsync(CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        return (await c.QueryAsync<TelegramChannelRow>(new CommandDefinition("""
            SELECT s.Id AS SourceId, s.CanonicalUrl, s.Status, s.TrustState, s.RightsState, t.ChannelId, t.Title, t.Storage, t.About, COALESCE(t.NewestId, 0) AS NewestId,
              COALESCE(t.OldestId, 0) AS OldestId, COALESCE(t.Complete, 0) AS Complete, t.ScannedAt, t.RecheckedAt, COALESCE(t.RecheckedId, 0) AS RecheckedId, COALESCE(t.NewBefore, 0) AS NewBefore, COALESCE(t.NewTop, 0) AS NewTop, t.TriedAt, t.ErrorCode, t.ErrorMessage
            FROM Sources s LEFT JOIN TelegramChannels t ON t.SourceId = s.Id
            WHERE s.Format = @format ORDER BY s.Id
            """, new { format = nameof(SourceFormat.Telegram) }, cancellationToken: ct))).ToList();
    }

    /// <summary>Gives the pace what was stored about it, once after a start.</summary>
    public async Task LoadPaceAsync(TelegramPace pace, CancellationToken ct)
    {
        if (pace.Loaded) return;
        await using var c = await db.OpenAsync(ct);
        var json = await c.ExecuteScalarAsync<string?>(new CommandDefinition("SELECT State FROM TelegramPace WHERE Id = 1", cancellationToken: ct));
        if (!pace.Loaded) pace.Restore(json is null ? null : JsonSerializer.Deserialize<TelegramPaceState>(json));
    }

    public async Task SavePaceAsync(TelegramPace pace, DateTimeOffset now, CancellationToken ct)
    {
        var state = pace.State;
        await using var c = await db.OpenAsync(ct);
        await c.ExecuteAsync(new CommandDefinition("""
            INSERT INTO TelegramPace (Id, State, RestUntil, UpdatedAt) VALUES (1, @json, @rest, @now)
            ON DUPLICATE KEY UPDATE State = @json, RestUntil = @rest, UpdatedAt = @now
            """, new { json = JsonSerializer.Serialize(state), rest = state.RestUntil?.UtcDateTime, now = now.UtcDateTime }, cancellationToken: ct));
    }

    /// <summary>The files of one source, or of all, that are still in their channel or still stored.</summary>
    public async Task<IReadOnlyList<TelegramFileRow>> FilesAsync(long? sourceId, CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        return (await c.QueryAsync<TelegramFileRow>(new CommandDefinition("""
            SELECT Id, SourceId, MessageId, ItemKey, TelegramFileId, LinkUrl, FileName, SizeBytes, PostText, PostedAt, RemovedAt, ReadState, Attempts, RetryAt,
              Error, BundleId, AppName, Version, Build, MinOS, IconHash, FileKey, StorageMessageId, CloudState
            FROM TelegramFiles WHERE (@sourceId IS NULL OR SourceId = @sourceId) AND (RemovedAt IS NULL OR StorageMessageId IS NOT NULL OR CloudState <> 'None')
            ORDER BY PostedAt DESC, Id DESC
            """, new { sourceId }, cancellationToken: ct))).ToList();
    }

    /// <summary>Files that may not be offered because of a takedown: of their listing (found by the copy's address), their app,
    /// their variant or their whole source. The takedown of an app also covers files that were never listed.</summary>
    public async Task<IReadOnlySet<long>> TakenDownAsync(long? fileId, CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        return (await c.QueryAsync<long>(new CommandDefinition("""
            SELECT f.Id FROM TelegramFiles f
              JOIN DownloadLinks l ON l.SourceId = f.SourceId AND RIGHT(l.Url, CHAR_LENGTH(f.FileKey)) = f.FileKey
              JOIN VersionSources vs ON vs.VersionId = l.VersionId AND vs.SourceId = l.SourceId AND vs.Eligibility = 'TakenDown'
              WHERE f.FileKey IS NOT NULL AND (@fileId IS NULL OR f.Id = @fileId)
            UNION
            SELECT f.Id FROM ModerationActions ma JOIN TelegramFiles f ON f.SourceId = ma.TargetId
              WHERE ma.Action = 'takedown' AND ma.ReversedAt IS NULL AND ma.TargetType = 'source' AND (@fileId IS NULL OR f.Id = @fileId)
            UNION
            SELECT f.Id FROM ModerationActions ma JOIN Applications a ON a.Id = ma.TargetId JOIN TelegramFiles f ON LOWER(f.BundleId) = LOWER(a.CanonicalBundleId)
              WHERE ma.Action = 'takedown' AND ma.ReversedAt IS NULL AND ma.TargetType = 'application' AND (@fileId IS NULL OR f.Id = @fileId)
            UNION
            SELECT f.Id FROM ModerationActions ma JOIN Variants v ON v.Id = ma.TargetId JOIN Applications a ON a.Id = v.ApplicationId
              JOIN TelegramFiles f ON LOWER(f.BundleId) = LOWER(a.CanonicalBundleId)
              WHERE ma.Action = 'takedown' AND ma.ReversedAt IS NULL AND ma.TargetType = 'variant' AND (@fileId IS NULL OR f.Id = @fileId)
                AND EXISTS (SELECT 1 FROM Versions ver JOIN VersionSources vs ON vs.VersionId = ver.Id WHERE ver.VariantId = v.Id AND vs.SourceId = f.SourceId)
            """, new { fileId }, cancellationToken: ct))).ToHashSet();
    }
}
