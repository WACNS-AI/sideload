namespace IPAHub.Application.Ingestion;

/// <summary>The trailing run of <c>suspicious_shrink</c> rejections of one exact document (by content hash).</summary>
/// <param name="Count">Earlier fetches in the run (not counting the current one).</param>
/// <param name="FirstSeenAt">When the run started, or null when <paramref name="Count"/> is 0.</param>
public sealed record ShrinkStreak(int Count, DateTimeOffset? FirstSeenAt)
{
    public static readonly ShrinkStreak None = new(0, null);
}

/// <summary>
/// Ingestion bookkeeping that is not part of the source row: which adapter/settings produced the source's current data,
/// and the evidence for accepting a large drop in entries (spec §6: a malformed response must not replace good data,
/// but a legitimate removal must eventually go through). Optional: without it there is no forced re-parse after an
/// adapter or settings change and no way past the shrink guard.
/// </summary>
public interface IIngestionStateStore
{
    /// <summary>The SystemSettings key an administrator sets to accept a suspicious shrink of one source. Its value is the
    /// content hash of the exact document to accept (shown in the rejection message and the fetch history).</summary>
    static string AcceptShrinkKey(long sourceId) => $"Ingestion:AcceptShrink:{sourceId}";

    /// <summary>The parse fingerprint (adapter format and version plus the source's adapter settings) recorded with the
    /// last applied document, or null when none was recorded.</summary>
    Task<string?> GetParseFingerprintAsync(long sourceId, CancellationToken ct);

    Task SaveParseFingerprintAsync(long sourceId, string fingerprint, string adapterVersion, DateTimeOffset now, CancellationToken ct);

    /// <summary>Earlier consecutive <c>suspicious_shrink</c> rejections of the document with <paramref name="contentHash"/>.
    /// Fetches that got no document (transient or permanent failures) do not break the run; any other document, a 304 or
    /// an applied fetch does.</summary>
    Task<ShrinkStreak> GetShrinkStreakAsync(long sourceId, string contentHash, CancellationToken ct);

    /// <summary>The value of <see cref="AcceptShrinkKey"/> for this source, or null.</summary>
    Task<string?> GetShrinkAcceptanceAsync(long sourceId, CancellationToken ct);
}
