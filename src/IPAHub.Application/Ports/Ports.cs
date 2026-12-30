using IPAHub.Application.Normalization;
using IPAHub.Application.Publication;
using IPAHub.Domain;

namespace IPAHub.Application.Ports;

// ---------------------------------------------------------------- fetching

/// <param name="Range">Only this part of the file. A server that would send the whole file instead is refused
/// (<c>range_unsupported</c>) before its body is read.</param>
public sealed record FetchRequest(string Url, string? ETag, string? LastModified, long MaxBytes, long MaxDecompressedBytes, TimeSpan Deadline,
    ByteRange? Range = null);

/// <summary><paramref name="Length"/> bytes from offset <paramref name="From"/>; fewer at the end of the file.</summary>
public readonly record struct ByteRange(long From, long Length);

public enum FetchStatus
{
    Ok,
    NotModified,
    Failed,
}

public sealed record FetchResponse
{
    public required FetchStatus Status { get; init; }
    public int? HttpStatus { get; init; }
    public byte[]? Body { get; init; }
    public string? ContentHash { get; init; }
    /// <summary>Size of the whole file, when a <see cref="FetchRequest.Range"/> was asked for.</summary>
    public long? TotalLength { get; init; }
    public string? ETag { get; init; }
    public string? LastModified { get; init; }
    public TimeSpan? RetryAfter { get; init; }
    /// <summary>Stable machine code: timeout, dns, blocked_destination, too_large, tls, http_4xx, http_5xx, …</summary>
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
    /// <summary>True for failures that retrying soon will not fix (401/403/404/410, blocked destination, bad scheme).</summary>
    public bool Permanent { get; init; }
    public long BytesRead { get; init; }
    public TimeSpan Duration { get; init; }
}

/// <summary>Outbound HTTP with SSRF protection and size/time limits (spec §14). Never follows redirects to
/// non-public addresses; never sends credentials.</summary>
public interface ISafeFetcher
{
    Task<FetchResponse> GetAsync(FetchRequest request, CancellationToken ct);

    /// <summary>Availability probe for a download link: HEAD, or a bounded Range GET where HEAD is unsupported.
    /// Never reads the whole file.</summary>
    Task<LinkProbeResult> ProbeAsync(string url, TimeSpan deadline, CancellationToken ct);
}

public sealed record LinkProbeResult(LinkState State, int? HttpStatus, string Method, long? ContentLength, TimeSpan Latency, string? ErrorCode);

// ---------------------------------------------------------------- sources

public sealed record SourceRecord
{
    public long Id { get; init; }
    public required string Name { get; init; }
    public required string CanonicalUrl { get; init; }
    public SourceFormat Format { get; init; }
    public SourceStatus Status { get; init; }
    public TrustState TrustState { get; init; }
    public RightsState RightsState { get; init; }
    public string? RightsEvidence { get; init; }
    public string? Description { get; init; }
    public string? IconUrl { get; init; }
    public string? Website { get; init; }
    public ActivityTier ActivityTier { get; init; }
    public int? PollOverrideMinutes { get; init; }
    public DateTimeOffset? NextRunAt { get; init; }
    public DateTimeOffset? LastFetchAt { get; init; }
    public DateTimeOffset? LastSuccessAt { get; init; }
    public DateTimeOffset? LastChangedAt { get; init; }
    public int ConsecutiveFailures { get; init; }
    public string? ETag { get; init; }
    public string? LastModified { get; init; }
    public string? LastContentHash { get; init; }
    public int EntryCount { get; init; }
    public double? QualityScore { get; init; }
    public int QualitySamples { get; init; }
    public long? ParentSourceId { get; init; }
    public string? DiscoveredFrom { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset UpdatedAt { get; init; }
    /// <summary>Whether the source appears on public surfaces. A record built in code is Listed unless it says otherwise;
    /// a row read from the database without a readable value is Unlisted (hidden).</summary>
    public SourceVisibility Visibility { get; init; } = SourceVisibility.Listed;
    /// <summary>Display prefix of the active private feed token; null: no token. The token and its hash are never on the record.</summary>
    public string? FeedTokenPrefix { get; init; }
    public DateTimeOffset? FeedTokenCreatedAt { get; init; }
    /// <summary>When the source last became Listed after being Unlisted; null: never relisted. Public answers show no time
    /// of the source that is earlier (<see cref="SinceListed"/>).</summary>
    public DateTimeOffset? ListedSince { get; init; }

    /// <summary><paramref name="at"/> as a public answer shows it: null (unknown) while it is earlier than
    /// <see cref="ListedSince"/>, so no time of the source's unlisted period is published.</summary>
    public DateTimeOffset? SinceListed(DateTimeOffset? at) => at is { } t && ListedSince is { } since && t < since ? null : at;
}

public sealed record FetchHistoryRecord(long SourceId, DateTimeOffset StartedAt, int DurationMs, int? HttpStatus, FetchOutcome Result,
    long? Bytes, string? ErrorCode, string? ErrorMessage, string? ContentHash, int? EntryCount, string? CorrelationId);

/// <summary>State written back to the source row after a fetch attempt.</summary>
public sealed record SourceFetchUpdate(
    long SourceId,
    SourceStatus Status,
    DateTimeOffset FetchedAt,
    bool Success,
    bool ContentChanged,
    int ConsecutiveFailures,
    DateTimeOffset NextRunAt,
    ActivityTier Tier,
    string? ETag,
    string? LastModified,
    string? ContentHash,
    string? SchemaVersion,
    int? EntryCount,
    SourceFormat? DetectedFormat,
    string? NameFromDocument,
    string? DescriptionFromDocument,
    string? IconFromDocument);

public interface ISourceRepository
{
    Task<SourceRecord?> GetAsync(long id, CancellationToken ct);
    Task<SourceRecord?> FindByUrlHashAsync(string urlHash, CancellationToken ct);
    Task<long> InsertAsync(SourceRecord source, CancellationToken ct);
    Task ApplyFetchAsync(SourceFetchUpdate update, FetchHistoryRecord history, CancellationToken ct);
    /// <summary>Content changes observed in the last <paramref name="window"/>, for adaptive polling.</summary>
    Task<int> CountChangesAsync(long sourceId, TimeSpan window, DateTimeOffset now, CancellationToken ct);
    /// <summary>Sources due for a fetch, for the scheduler to turn into jobs.</summary>
    Task<IReadOnlyList<(long Id, DateTimeOffset DueAt)>> ListDueAsync(DateTimeOffset now, int max, CancellationToken ct);
}

/// <summary>Finds the source a private feed token belongs to (spec §10: unlisted sources).</summary>
public interface ISourceFeedTokenStore
{
    /// <summary>The source whose active feed token has this SHA-256 hash (PrivateFeedToken.Hash), or null. One indexed equality
    /// lookup on Sources.FeedTokenHash and nothing else: callers apply the visibility and rights rules.</summary>
    Task<SourceRecord?> FindByFeedTokenHashAsync(string tokenHash, CancellationToken ct);
}

/// <summary>Stores raw upstream documents by content hash so a malformed response never replaces a good snapshot
/// and ingestion can be replayed (spec §6, §15).</summary>
public interface ISnapshotStore
{
    Task<string> SaveAsync(long sourceId, string contentHash, ReadOnlyMemory<byte> body, CancellationToken ct);
    Task<byte[]?> LoadAsync(string storageKey, CancellationToken ct);
}

// ---------------------------------------------------------------- catalog

public sealed record ObservationResult(int Listings, int NewApplications, int NewVariants, int NewVersions, int NewLinks, int MarkedAbsent, bool CatalogChanged);

public interface ICatalogWriter
{
    /// <summary>
    /// Records one successful observation of a source in batches, not one transaction: the listings are applied in
    /// batches of whole bundle ids, each in its own short transaction (retried as a whole on a deadlock or lock wait
    /// timeout) that upserts applications, variants, versions, links and provenance and bumps the catalog revision and
    /// dirty flag when it changed anything, so batches already committed stay published when a later one fails. Only
    /// after every batch committed are the listings this source no longer lists marked absent (not deleted, spec §8),
    /// so an interrupted observation never marks anything absent. Not atomic as a whole: a failure leaves the earlier
    /// batches applied, and applying the same observation again completes it (idempotent).
    /// </summary>
    Task<ObservationResult> ApplyObservationAsync(SourceRecord source, IReadOnlyList<NormalizedListing> listings, DateTimeOffset observedAt,
        CancellationToken ct);
}

public interface ICatalogReader
{
    /// <summary>All publishable listings at the current revision (spec §10 eligibility applied in SQL and again in code).</summary>
    Task<CatalogSnapshot> LoadSnapshotAsync(DateTimeOffset now, CancellationToken ct);
}

public interface ICatalogState
{
    Task<(long Revision, DateTimeOffset? DirtySince)> GetAsync(CancellationToken ct);
    Task MarkDirtyAsync(DateTimeOffset now, CancellationToken ct);
    /// <summary>Clears the dirty flag if the revision is still <paramref name="publishedRevision"/>. Otherwise (the
    /// catalog changed while the publication ran) the catalog stays dirty, but from now rather than from its first change,
    /// so the next publication waits a full coalescing window instead of starting at once.</summary>
    Task ClearDirtyAsync(long publishedRevision, CancellationToken ct);
}

// ---------------------------------------------------------------- jobs

public sealed record JobRecord(long Id, JobType Type, long? EntityId, string IdempotencyKey, int Attempts, int MaxAttempts,
    string? PayloadJson, string? CorrelationId, DateTimeOffset DueAt);

/// <summary>How <see cref="IJobQueue.EnqueueAsync"/> treats an existing job with the same idempotency key.</summary>
public enum EnqueueMode
{
    /// <summary>An explicit request for the work (an operator action, a takedown, a new submission). A pending job's due
    /// time is pulled forward to the requested time even during retry backoff, and a finished job is re-armed whatever
    /// its outcome (Succeeded, Failed, Dead or Cancelled).</summary>
    Request,

    /// <summary>Periodic re-enqueueing of recurring work (the scheduler). A pending job that has already failed keeps its
    /// retry backoff (only a never-attempted pending job is pulled forward), and only a job that Succeeded is re-armed:
    /// a Dead, Failed or Cancelled job stays as it is until an operator retries it or an explicit request re-arms it.</summary>
    Recurring,
}

/// <summary>Durable at-least-once job queue in MySQL with leases (spec §6). Never claims exactly-once.</summary>
public interface IJobQueue
{
    /// <summary>Queues the work identified by <paramref name="idempotencyKey"/> (one row per key). With no row, a job is
    /// inserted. A pending job is coalesced: its priority becomes the higher of the two (lower number) and, as
    /// <paramref name="mode"/> allows, its due time the earlier of the two; its attempts, attempt budget and payload are
    /// kept. A leased (running) job is left alone. A finished job is re-armed (Pending, attempts reset, new due time,
    /// priority, payload and attempt budget) when <paramref name="mode"/> allows it, otherwise left alone.
    /// Returns true only when a job was created or re-armed; false when the request coalesced into a pending or
    /// running job, or the finished job was left alone.</summary>
    Task<bool> EnqueueAsync(JobType type, long? entityId, string idempotencyKey, DateTimeOffset dueAt, int priority, string? payloadJson,
        CancellationToken ct, int maxAttempts = 5, EnqueueMode mode = EnqueueMode.Request);

    Task<IReadOnlyList<JobRecord>> ClaimAsync(string workerId, IReadOnlyCollection<JobType> types, int max, TimeSpan lease, DateTimeOffset now,
        CancellationToken ct);

    Task ExtendLeaseAsync(long jobId, string workerId, TimeSpan lease, DateTimeOffset now, CancellationToken ct);
    Task CompleteAsync(long jobId, string workerId, DateTimeOffset now, CancellationToken ct);
    /// <summary>Fails the attempt: re-queues at <paramref name="retryAt"/>, or marks Dead when attempts are exhausted or retryAt is null.</summary>
    Task FailAsync(long jobId, string workerId, string error, DateTimeOffset? retryAt, DateTimeOffset now, CancellationToken ct);
    /// <summary>Returns jobs whose lease expired (crashed worker) to Pending. Returns how many.</summary>
    Task<int> RecoverExpiredLeasesAsync(DateTimeOffset now, CancellationToken ct);
    /// <summary>Releases this worker's leases on shutdown so another worker can take them immediately.</summary>
    Task ReleaseAllAsync(string workerId, DateTimeOffset now, CancellationToken ct);
}

// ---------------------------------------------------------------- publication

public sealed record PublicationRecord(long Id, long CatalogRevision, PublicationState State, string Generation, string? ManifestHash,
    long? PreviousId, int EntryCount, long TotalBytes, DateTimeOffset CreatedAt, DateTimeOffset? CompletedAt, string? Error);

public sealed record PublicationFileRecord(string Path, string Format, string FilterKey, long SizeBytes, string Sha256, int EntryCount);

public interface IPublicationRepository
{
    Task<long> CreateAsync(long revision, string generation, long? previousId, DateTimeOffset now, CancellationToken ct);
    Task CompleteAsync(long id, PublicationState state, string? manifestHash, int entryCount, long totalBytes, int durationMs,
        IReadOnlyList<PublicationFileRecord> files, string? error, DateTimeOffset now, CancellationToken ct);
    /// <summary>Marks <paramref name="id"/> Current and the previous current one Superseded, in one transaction.</summary>
    Task MarkCurrentAsync(long id, DateTimeOffset now, CancellationToken ct);
    Task<PublicationRecord?> GetCurrentAsync(CancellationToken ct);
    Task<PublicationRecord?> GetAsync(long id, CancellationToken ct);
    Task<IReadOnlyList<PublicationRecord>> ListAsync(int limit, CancellationToken ct);
}

/// <summary>Staged, atomically switched static output (spec §11). Files are immutable inside a generation.</summary>
public interface IPublicationStore
{
    /// <summary>Creates an empty staging directory for a new generation.</summary>
    IPublicationStaging Begin(string generation);
    /// <summary>The generation currently served, or null when nothing has been published yet.</summary>
    string? CurrentGeneration();
    /// <summary>Atomically points "current" at <paramref name="generation"/> (rename on the same filesystem).</summary>
    void Activate(string generation);
    bool Exists(string generation);
    /// <summary>Full path of a file in the current generation, or null.</summary>
    string? ResolveCurrent(string relativePath);
    /// <summary>Full path of a file in a given sealed generation, or null.</summary>
    string? Resolve(string generation, string relativePath);
    /// <summary>Deletes generations beyond the newest <paramref name="keep"/>, never the current one.</summary>
    int Prune(int keep);
    IReadOnlyList<string> ListGenerations();
}

public interface IPublicationStaging : IDisposable
{
    string Generation { get; }
    /// <summary>Writes a file (and its .gz and .br siblings) and returns its size and SHA-256 of the uncompressed bytes.</summary>
    (long Size, string Sha256) WriteFile(string relativePath, Action<Stream> write);
    /// <summary>Moves the staging directory into place as a finished generation. Does not activate it.</summary>
    void Seal();
}

// ---------------------------------------------------------------- audit

public sealed record AuditEntry(string ActorName, long? ActorUserId, string Action, string TargetType, string? TargetId, string? Reason,
    object? Before, object? After, string? CorrelationId);

public interface IAuditLog
{
    Task WriteAsync(AuditEntry entry, DateTimeOffset now, CancellationToken ct);
}
