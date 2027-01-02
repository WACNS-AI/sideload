using Dapper;
using IPAHub.Application.Ingestion;
using IPAHub.Application.Ports;
using IPAHub.Domain;
using MySqlConnector;

namespace IPAHub.Infrastructure.Persistence;

public sealed class SourceRepository(Db db) : ISourceRepository, ISourceAliasStore, ISourceContentLookup, ISourceFeedTokenStore
{
    /// <summary>The columns of a <see cref="SourceRecord"/>. Never <c>FeedTokenHash</c>: the hash of a private feed token is
    /// only ever compared in SQL (<see cref="FindByFeedTokenHashAsync"/>), it is not read back.</summary>
    internal const string Columns = """
        Id, Name, CanonicalUrl, Format, Status, TrustState, RightsState, RightsEvidence, Description, IconUrl, Website,
        ActivityTier, PollOverrideMinutes, NextRunAt, LastFetchAt, LastSuccessAt, LastChangedAt, ConsecutiveFailures,
        ETag, LastModified, LastContentHash, EntryCount, QualityScore, QualitySamples, ParentSourceId, DiscoveredFrom,
        CreatedAt, UpdatedAt, Visibility, FeedTokenPrefix, FeedTokenCreatedAt, ListedSince
        """;

    internal sealed class Row
    {
        public long Id { get; set; }
        public string Name { get; set; } = "";
        public string CanonicalUrl { get; set; } = "";
        public string Format { get; set; } = "";
        public string Status { get; set; } = "";
        public string TrustState { get; set; } = "";
        public string RightsState { get; set; } = "";
        public string? RightsEvidence { get; set; }
        public string? Description { get; set; }
        public string? IconUrl { get; set; }
        public string? Website { get; set; }
        public string ActivityTier { get; set; } = "";
        public int? PollOverrideMinutes { get; set; }
        public DateTime? NextRunAt { get; set; }
        public DateTime? LastFetchAt { get; set; }
        public DateTime? LastSuccessAt { get; set; }
        public DateTime? LastChangedAt { get; set; }
        public int ConsecutiveFailures { get; set; }
        public string? ETag { get; set; }
        public string? LastModified { get; set; }
        public string? LastContentHash { get; set; }
        public int EntryCount { get; set; }
        public decimal? QualityScore { get; set; }
        public int QualitySamples { get; set; }
        public long? ParentSourceId { get; set; }
        public string? DiscoveredFrom { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime UpdatedAt { get; set; }
        /// <summary>Null when the query did not select the column: read as Unlisted (hidden), never as Listed.</summary>
        public string? Visibility { get; set; }
        public string? FeedTokenPrefix { get; set; }
        public DateTime? FeedTokenCreatedAt { get; set; }
        public DateTime? ListedSince { get; set; }

        public SourceRecord ToRecord() => new()
        {
            Id = Id,
            Name = Name,
            CanonicalUrl = CanonicalUrl,
            Format = EnumText.Parse<SourceFormat>(Format),
            Status = EnumText.Parse<SourceStatus>(Status),
            TrustState = EnumText.Parse<TrustState>(TrustState),
            RightsState = EnumText.Parse<RightsState>(RightsState),
            RightsEvidence = RightsEvidence,
            Description = Description,
            IconUrl = IconUrl,
            Website = Website,
            ActivityTier = EnumText.Parse<ActivityTier>(ActivityTier),
            PollOverrideMinutes = PollOverrideMinutes,
            NextRunAt = Utc(NextRunAt),
            LastFetchAt = Utc(LastFetchAt),
            LastSuccessAt = Utc(LastSuccessAt),
            LastChangedAt = Utc(LastChangedAt),
            ConsecutiveFailures = ConsecutiveFailures,
            ETag = ETag,
            LastModified = LastModified,
            LastContentHash = LastContentHash,
            EntryCount = EntryCount,
            QualityScore = QualityScore is { } q ? (double)q : null,
            QualitySamples = QualitySamples,
            ParentSourceId = ParentSourceId,
            DiscoveredFrom = DiscoveredFrom,
            CreatedAt = Utc(CreatedAt)!.Value,
            UpdatedAt = Utc(UpdatedAt)!.Value,
            Visibility = SourceVisibilityText.Parse(Visibility),
            FeedTokenPrefix = FeedTokenPrefix,
            FeedTokenCreatedAt = Utc(FeedTokenCreatedAt),
            ListedSince = Utc(ListedSince),
        };
    }

    internal static DateTimeOffset? Utc(DateTime? d) =>
        d is { } v ? new DateTimeOffset(DateTime.SpecifyKind(v, DateTimeKind.Utc)) : null;

    public async Task<SourceRecord?> GetAsync(long id, CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        var row = await c.QuerySingleOrDefaultAsync<Row>(new CommandDefinition($"SELECT {Columns} FROM Sources WHERE Id = @id", new { id }, cancellationToken: ct));
        return row?.ToRecord();
    }

    public async Task<SourceRecord?> FindByUrlHashAsync(string urlHash, CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        var row = await c.QuerySingleOrDefaultAsync<Row>(new CommandDefinition(
            $"""
             SELECT {Columns} FROM Sources WHERE UrlHash = @urlHash
             UNION ALL
             SELECT {string.Join(", ", Columns.Split(',').Select(x => "s." + x.Trim()))}
             FROM SourceAliases a JOIN Sources s ON s.Id = a.SourceId WHERE a.UrlHash = @urlHash
             LIMIT 1
             """, new { urlHash }, cancellationToken: ct));
        return row?.ToRecord();
    }

    public async Task<long?> FindOtherWithContentAsync(long sourceId, string contentHash, CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        return await SourceDuplicates.FindByContentAsync(c, contentHash, sourceId, ct);
    }

    public async Task<long> InsertAsync(SourceRecord s, CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        return await c.ExecuteScalarAsync<long>(new CommandDefinition("""
            INSERT INTO Sources (Name, CanonicalUrl, UrlHash, Format, Status, TrustState, RightsState, RightsEvidence, Description,
              IconUrl, Website, ParentSourceId, DiscoveredFrom, ActivityTier, PollOverrideMinutes, NextRunAt, CreatedAt, UpdatedAt, Visibility)
            VALUES (@Name, @CanonicalUrl, @UrlHash, @Format, @Status, @TrustState, @RightsState, @RightsEvidence, @Description,
              @IconUrl, @Website, @ParentSourceId, @DiscoveredFrom, @ActivityTier, @PollOverrideMinutes, @NextRunAt, @CreatedAt, @CreatedAt, @Visibility);
            SELECT LAST_INSERT_ID();
            """, new
        {
            s.Name,
            s.CanonicalUrl,
            UrlHash = UrlCanonicalizer.Hash(s.CanonicalUrl),
            Format = s.Format.ToString(),
            Status = s.Status.ToString(),
            TrustState = s.TrustState.ToString(),
            RightsState = s.RightsState.ToString(),
            s.RightsEvidence,
            s.Description,
            s.IconUrl,
            s.Website,
            s.ParentSourceId,
            s.DiscoveredFrom,
            ActivityTier = s.ActivityTier.ToString(),
            s.PollOverrideMinutes,
            NextRunAt = s.NextRunAt?.UtcDateTime,
            CreatedAt = s.CreatedAt.UtcDateTime,
            Visibility = s.Visibility.ToString(),
        }, cancellationToken: ct));
    }

    /// <summary>
    /// The source whose active private feed token has this SHA-256 hash, or null: one equality lookup on the unique index
    /// <c>UX_Sources_FeedTokenHash</c> and nothing else, so the answer does not depend on how much of a wrong token is
    /// right. The caller applies the visibility and rights rules (<see cref="PublicationPolicy.SourceMayServePrivateFeed"/>).
    /// A value that is not a SHA-256 in hex is never looked up.
    /// </summary>
    public async Task<SourceRecord?> FindByFeedTokenHashAsync(string tokenHash, CancellationToken ct)
    {
        if (tokenHash is not { Length: FeedTokenHashLength } || !tokenHash.All(char.IsAsciiHexDigit)) return null;
        await using var c = await db.OpenAsync(ct);
        var row = await c.QuerySingleOrDefaultAsync<Row>(new CommandDefinition(
            $"SELECT {Columns} FROM Sources WHERE FeedTokenHash = @tokenHash", new { tokenHash = tokenHash.ToLowerInvariant() }, cancellationToken: ct));
        return row?.ToRecord();
    }

    /// <summary>Length of <c>Sources.FeedTokenHash</c>: a SHA-256 in hex.</summary>
    private const int FeedTokenHashLength = 64;

    /// <summary>
    /// Makes <paramref name="tokenHash"/> the source's one active private feed token, replacing any other in the same
    /// UPDATE (the old feed URL stops working at once). Stores the hash, the display prefix and the creation time, never the
    /// token. Runs in the caller's transaction.
    /// </summary>
    public static async Task SetFeedTokenAsync(MySqlConnection c, MySqlTransaction tx, long sourceId, string tokenHash, string prefix, DateTime nowUtc,
        CancellationToken ct) =>
        await c.ExecuteAsync(new CommandDefinition("""
            UPDATE Sources SET FeedTokenHash = @tokenHash, FeedTokenPrefix = @prefix, FeedTokenCreatedAt = @nowUtc, UpdatedAt = @nowUtc,
              RowVersion = RowVersion + 1
            WHERE Id = @sourceId
            """, new { sourceId, tokenHash, prefix, nowUtc }, tx, cancellationToken: ct));

    /// <summary>Revokes the source's private feed token (hash, prefix and creation time). True when a token was cleared.
    /// Runs in the caller's transaction.</summary>
    public static async Task<bool> ClearFeedTokenAsync(MySqlConnection c, MySqlTransaction tx, long sourceId, DateTime nowUtc, CancellationToken ct) =>
        await ClearFeedTokensAsync(c, tx, [sourceId], nowUtc, ct) > 0;

    /// <summary>As <see cref="ClearFeedTokenAsync"/> for several sources. Returns how many had a token.</summary>
    public static Task<int> ClearFeedTokensAsync(MySqlConnection c, MySqlTransaction tx, IReadOnlyCollection<long> sourceIds, DateTime nowUtc,
        CancellationToken ct) =>
        c.ExecuteAsync(new CommandDefinition("""
            UPDATE Sources SET FeedTokenHash = NULL, FeedTokenPrefix = NULL, FeedTokenCreatedAt = NULL, UpdatedAt = @nowUtc,
              RowVersion = RowVersion + 1
            WHERE Id IN @sourceIds AND FeedTokenHash IS NOT NULL
            """, new { sourceIds, nowUtc }, tx, cancellationToken: ct));

    public async Task ApplyFetchAsync(SourceFetchUpdate u, FetchHistoryRecord h, CancellationToken ct)
    {
        await db.InTransactionAsync(async (c, tx) =>
        {
            // Status: never overwrite an administrative state set concurrently by an admin (re-checked in SQL).
            // Name: a source added without one is named after its host; the document's own name replaces only that.
            await c.ExecuteAsync(new CommandDefinition("""
                UPDATE Sources SET
                  Status = CASE WHEN Status IN ('Disabled','Quarantined','Retired','PendingApproval') THEN Status ELSE @Status END,
                  LastFetchAt = @FetchedAt,
                  LastSuccessAt = CASE WHEN @Success THEN @FetchedAt ELSE LastSuccessAt END,
                  LastChangedAt = CASE WHEN @ContentChanged THEN @FetchedAt ELSE LastChangedAt END,
                  ConsecutiveFailures = @ConsecutiveFailures,
                  NextRunAt = @NextRunAt,
                  ActivityTier = @Tier,
                  ETag = @ETag,
                  LastModified = @LastModified,
                  LastContentHash = @ContentHash,
                  LastSchemaVersion = COALESCE(@SchemaVersion, LastSchemaVersion),
                  EntryCount = COALESCE(@EntryCount, EntryCount),
                  Format = CASE WHEN Format = 'Unknown' AND @DetectedFormat IS NOT NULL THEN @DetectedFormat ELSE Format END,
                  Name = CASE WHEN @Name IS NOT NULL AND Name = SUBSTRING_INDEX(SUBSTRING_INDEX(SUBSTRING_INDEX(CanonicalUrl, '/', 3), '/', -1), ':', 1)
                    THEN @Name ELSE Name END,
                  Description = COALESCE(Description, @Description),
                  IconUrl = COALESCE(@Icon, IconUrl),
                  UpdatedAt = @FetchedAt,
                  RowVersion = RowVersion + 1
                WHERE Id = @SourceId
                """, new
            {
                u.SourceId,
                Status = u.Status.ToString(),
                FetchedAt = u.FetchedAt.UtcDateTime,
                u.Success,
                u.ContentChanged,
                u.ConsecutiveFailures,
                NextRunAt = u.NextRunAt.UtcDateTime,
                Tier = u.Tier.ToString(),
                ETag = Cap(u.ETag, 512),
                LastModified = Cap(u.LastModified, 128),
                u.ContentHash,
                SchemaVersion = Cap(u.SchemaVersion, 32),
                u.EntryCount,
                DetectedFormat = u.DetectedFormat?.ToString(),
                Name = Cap(string.IsNullOrWhiteSpace(u.NameFromDocument) ? null : u.NameFromDocument.Trim(), 200),
                Description = Cap(u.DescriptionFromDocument, 4000),
                Icon = u.IconFromDocument,
            }, tx, cancellationToken: ct));

            await c.ExecuteAsync(new CommandDefinition("""
                INSERT INTO SourceFetchHistory (SourceId, StartedAt, DurationMs, HttpStatus, Result, Bytes, ErrorCode, ErrorMessage, ContentHash, EntryCount, CorrelationId)
                VALUES (@SourceId, @StartedAt, @DurationMs, @HttpStatus, @Result, @Bytes, @ErrorCode, @ErrorMessage, @ContentHash, @EntryCount, @CorrelationId)
                """, new
            {
                h.SourceId,
                StartedAt = h.StartedAt.UtcDateTime,
                h.DurationMs,
                h.HttpStatus,
                Result = h.Result.ToString(),
                h.Bytes,
                ErrorCode = Cap(h.ErrorCode, 64),
                ErrorMessage = Cap(h.ErrorMessage, 1000),
                h.ContentHash,
                h.EntryCount,
                CorrelationId = Cap(h.CorrelationId, 64),
            }, tx, cancellationToken: ct));
            return 0;
        }, ct);
    }

    public async Task<int> CountChangesAsync(long sourceId, TimeSpan window, DateTimeOffset now, CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        return await c.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT COUNT(*) FROM SourceFetchHistory WHERE SourceId = @sourceId AND StartedAt >= @since AND Result = 'Changed'",
            new { sourceId, since = (now - window).UtcDateTime }, cancellationToken: ct));
    }

    /// <summary>
    /// Makes <paramref name="canonicalUrls"/> the source's alias rows (see <see cref="ISourceAliasStore"/>). Aliases of
    /// the source that are not listed are deleted first, matched by <c>UrlHash</c> (the <c>Url</c> column's collation is
    /// case- and accent-insensitive). A listed URL that is already some source's canonical URL or already an alias (of any
    /// source: UX_SourceAliases_UrlHash) is left alone, so this never moves a URL between sources and is idempotent; nor
    /// is one added once the source holds <see cref="SourceAliasRules.MaxAliasesPerSource"/> aliases. URLs that do not
    /// fit <c>SourceAliases.Url</c> are skipped.
    /// </summary>
    public async Task<AliasChanges> ReconcileAliasesAsync(long sourceId, IReadOnlyCollection<string> canonicalUrls, DateTimeOffset now, CancellationToken ct)
    {
        var urls = canonicalUrls.Where(u => !string.IsNullOrEmpty(u) && u.Length <= SourceAliasRules.MaxUrlLength)
            .Distinct(StringComparer.Ordinal).ToList();
        var hashes = urls.Select(UrlCanonicalizer.Hash).ToList();
        await using var c = await db.OpenAsync(ct);
        var removed = hashes.Count == 0
            ? await c.ExecuteAsync(new CommandDefinition("DELETE FROM SourceAliases WHERE SourceId = @sourceId", new { sourceId }, cancellationToken: ct))
            : await c.ExecuteAsync(new CommandDefinition("DELETE FROM SourceAliases WHERE SourceId = @sourceId AND UrlHash NOT IN @hashes",
                new { sourceId, hashes }, cancellationToken: ct));

        var added = 0;
        for (var i = 0; i < urls.Count; i++)
        {
            try
            {
                added += await c.ExecuteAsync(new CommandDefinition("""
                    INSERT INTO SourceAliases (SourceId, Url, UrlHash, CreatedAt)
                    SELECT @sourceId, @url, @hash, @now FROM DUAL
                    WHERE EXISTS (SELECT 1 FROM Sources WHERE Id = @sourceId)
                      AND NOT EXISTS (SELECT 1 FROM Sources WHERE UrlHash = @hash)
                      AND NOT EXISTS (SELECT 1 FROM SourceAliases WHERE UrlHash = @hash)
                      AND (SELECT COUNT(*) FROM SourceAliases WHERE SourceId = @sourceId) < @max
                    """, new { sourceId, url = urls[i], hash = hashes[i], now = now.UtcDateTime, max = SourceAliasRules.MaxAliasesPerSource },
                    cancellationToken: ct));
            }
            catch (MySqlException ex) when (ex.ErrorCode == MySqlErrorCode.DuplicateKeyEntry)
            {
                // Recorded concurrently (UX_SourceAliases_UrlHash): already an alias, nothing to add.
            }
        }

        return new AliasChanges(added, removed);
    }

    /// <summary>Idempotency key prefix of a source's fetch job ("fetch:{id}", the scheduler's and the admin module's key).</summary>
    public const string FetchJobKeyPrefix = "fetch:";

    /// <summary>
    /// Sources due for a fetch, publisher-verified first, then longest overdue. Sources whose fetch job is Dead or
    /// Cancelled are skipped: the scheduler would not revive that job anyway (only an operator retry or an explicit
    /// request does), so listing them would let a few hundred such sources fill every page and starve the rest.
    /// </summary>
    public async Task<IReadOnlyList<(long Id, DateTimeOffset DueAt)>> ListDueAsync(DateTimeOffset now, int max, CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        var rows = await c.QueryAsync<(long Id, DateTime DueAt)>(new CommandDefinition("""
            SELECT s.Id, COALESCE(s.NextRunAt, s.CreatedAt) AS DueAt FROM Sources s
            WHERE s.Status IN ('Active','Degraded','Offline','Validating') AND (s.NextRunAt IS NULL OR s.NextRunAt <= @now)
              AND NOT EXISTS (SELECT 1 FROM ScheduledJobs j
                              WHERE j.IdempotencyKey = CONCAT(@prefix, s.Id) AND j.State IN ('Dead','Cancelled'))
            ORDER BY (s.TrustState = 'PublisherVerified') DESC, s.NextRunAt, s.Id
            LIMIT @max
            """, new { now = now.UtcDateTime, max, prefix = FetchJobKeyPrefix }, cancellationToken: ct));
        return rows.Select(r => (r.Id, new DateTimeOffset(DateTime.SpecifyKind(r.DueAt, DateTimeKind.Utc)))).ToList();
    }

    internal static string? Cap(string? s, int max) => s is null || s.Length <= max ? s : s[..max];
}
