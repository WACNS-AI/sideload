using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using IPAHub.Application.Normalization;
using IPAHub.Application.Ports;
using IPAHub.Application.Sources;
using IPAHub.Application.Sources.Adapters;
using IPAHub.Application.Sources.Releases;
using IPAHub.Domain;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace IPAHub.Application.Ingestion;

public sealed class IngestionOptions
{
    public const string Section = "Ingestion";
    /// <summary>Compressed response cap (spec §14 example: 20 MiB).</summary>
    public long MaxResponseBytes { get; set; } = 20L * 1024 * 1024;
    /// <summary>Decompressed cap (spec §14 example: 100 MiB).</summary>
    public long MaxDecompressedBytes { get; set; } = 100L * 1024 * 1024;
    public int MaxJsonDepth { get; set; } = 64;
    public int FetchDeadlineSeconds { get; set; } = 60;
    public int MaxEntriesPerSource { get; set; } = 20_000;
    /// <summary>A parse that keeps fewer than this share of the previous entry count is treated as suspicious and not
    /// applied (protects against a truncated or broken upstream wiping listings).</summary>
    public double MinRetainedShare { get; set; } = 0.2;
    /// <summary>A suspicious shrink is accepted automatically once the same document (by content hash) has been seen
    /// this many times in a row (including the current fetch) over at least <see cref="ShrinkAutoAcceptHours"/>.
    /// 0 disables automatic acceptance (an administrator can still accept, see <see cref="IIngestionStateStore.AcceptShrinkKey"/>).</summary>
    public int ShrinkAutoAcceptObservations { get; set; } = 3;
    public int ShrinkAutoAcceptHours { get; set; } = 24;
    public int DegradedAfterFailures { get; set; } = 2;
    public int OfflineAfterFailures { get; set; } = 6;
}

public sealed record IngestionResult(long SourceId, FetchOutcome Outcome, string? ErrorCode, ObservationResult? Observation, DateTimeOffset NextRunAt,
    IReadOnlyList<string> LinkedSources);

/// <summary>
/// One fetch of one source (spec §6): conditional GET → bounded parse → adapter → normalize → transactional upsert →
/// observation record → catalog marked dirty. A 304 updates health but not the content-change time. A malformed
/// response never replaces the last good data, and a rejected document never changes the source's metadata.
/// Every fetch attempt ends in a fetch-history row and a rescheduled source, even when the fetcher, the adapter or the
/// normalizer throws unexpectedly (only database errors and caller cancellation escape).
/// A permanent failure (401/403/404/410/451, blocked destination, bad URL) does not follow the transient backoff: the
/// source waits <see cref="PollingPolicy.PermanentFailureDelay"/> and is flagged for review (at least Degraded, with a
/// note in the fetch history). After every successful fetch the source's aliases are reconciled with the redirects
/// that fetch followed (see <see cref="SourceAliasRules.AliasesFor"/>): new permanent-redirect targets become aliases,
/// so submissions and discovery of them find this source, and aliases whose redirect is no longer seen are dropped.
/// Redirects and aliases need the fetcher to be an <see cref="IRedirectReportingFetcher"/> and the repository an
/// <see cref="ISourceAliasStore"/> (the real ones are); otherwise aliases are left untouched.
/// </summary>
public sealed class IngestionService(
    ISourceRepository sources,
    ISafeFetcher fetcher,
    ISnapshotStore snapshots,
    ICatalogWriter catalog,
    AdapterRegistry adapters,
    ListingNormalizer normalizer,
    IOptions<IngestionOptions> options,
    TimeProvider clock,
    ILogger<IngestionService> log,
    ISourceSettingsReader? settingsReader = null,
    IIngestionStateStore? state = null,
    IAppIconReader? icons = null,
    ITelegramDocuments? telegram = null,
    IAppFileReader? appFiles = null)
{
    public const string SuspiciousShrink = "suspicious_shrink";
    public const string ShrinkAccepted = "shrink_accepted";
    /// <summary>History code of an applied document that another source already serves, byte for byte.</summary>
    public const string DuplicateContent = "duplicate_content";
    /// <summary>Appended to the fetch-history message of a permanent failure.</summary>
    public const string PermanentFailureNote = "Permanent failure: not retried for about 24 h; review the source URL.";

    private readonly IngestionOptions _o = options.Value;

    public async Task<IngestionResult> RunAsync(long sourceId, string? correlationId, CancellationToken ct, double jitter01 = 0.5)
    {
        var source = await sources.GetAsync(sourceId, ct) ?? throw new InvalidOperationException($"Source {sourceId} not found.");
        var started = clock.GetUtcNow();

        if (!SourceLifecycle.IsPolled(source.Status))
        {
            log.LogInformation("Source {SourceId} is {Status}; not fetching", source.Id, source.Status);
            return new IngestionResult(source.Id, FetchOutcome.Rejected, "not_polled", null, started.AddHours(24), []);
        }

        var settingsJson = settingsReader is null ? null : await settingsReader.GetSettingsJsonAsync(source.Id, ct);

        // When the adapter (or its settings) changed since the current data was produced, the unchanged upstream document
        // must be parsed again: skip the conditional headers and the content-hash short-circuit.
        var reparse = false;
        if (state is not null)
        {
            var expected = ExpectedFingerprint(source.Format, settingsJson, source.Visibility);
            reparse = expected is null || !string.Equals(expected, await state.GetParseFingerprintAsync(source.Id, ct), StringComparison.Ordinal);
        }

        var redirects = new List<FetchRedirect>();
        var response = await FetchAsync(source, reparse, redirects, ct);

        FetchOutcome outcome;
        string? errorCode = response.ErrorCode;
        string? errorMessage = response.ErrorMessage;
        ObservationResult? observation = null;
        ParsedSource? parsed = null;
        // Listings in a document that was parsed but not applied (suspicious shrink): recorded in the fetch history so an
        // Owner can see what accepting it would leave. Never written to the source itself.
        int? rejectedCount = null;
        var filesPending = false;

        switch (response.Status)
        {
            case FetchStatus.NotModified:
                outcome = FetchOutcome.NotModified;
                break;
            case FetchStatus.Failed:
                outcome = response.Permanent ? FetchOutcome.PermanentFailure : FetchOutcome.TransientFailure;
                break;
            default:
                if (!reparse && response.ContentHash is not null && response.ContentHash == source.LastContentHash)
                {
                    outcome = FetchOutcome.Unchanged;
                    break;
                }

                var context = AdapterContext.FromSettings(settingsJson, source.Name, source.CanonicalUrl);
                IReadOnlyList<NormalizedListing>? listings = null;
                (outcome, parsed, errorCode, errorMessage) = Parse(source, response.Body!, context);
                if (appFiles is not null && parsed is not null && adapters.For(parsed.Format) is ReleaseListAdapter releases)
                {
                    FetchResponse? failed;
                    (outcome, parsed, errorCode, errorMessage, filesPending, failed) = await WithAppFilesAsync(source, releases, response.Body!, context, ct);
                    if (failed is not null)
                    {
                        // The rest of the project's releases could not be read: what this document lacks may be there.
                        response = failed;
                        break;
                    }
                }

                if (outcome == FetchOutcome.Changed && parsed is not null)
                {
                    (parsed, var iconPending) = await WithIconAsync(source, parsed, context, ct);
                    filesPending |= iconPending;
                    (outcome, parsed, listings, errorCode, errorMessage) = Normalize(source, parsed);
                }

                if (outcome != FetchOutcome.Changed || parsed is null || listings is null) break;

                if (IsSuspiciousShrink(source, listings.Count))
                {
                    var acceptedBecause = await ShrinkAcceptanceAsync(source, response.ContentHash!, started, ct);
                    if (acceptedBecause is null)
                    {
                        outcome = FetchOutcome.Rejected;
                        errorCode = SuspiciousShrink;
                        rejectedCount = listings.Count;
                        errorMessage = $"Parsed {listings.Count} listings, previously {source.EntryCount}; kept the last good data. " +
                            $"Accepted automatically after {_o.ShrinkAutoAcceptObservations} identical fetches over {_o.ShrinkAutoAcceptHours} h, " +
                            $"or now by setting {IIngestionStateStore.AcceptShrinkKey(source.Id)} to {response.ContentHash}.";
                        break;
                    }

                    errorCode = ShrinkAccepted;
                    errorMessage = $"Accepted a drop from {source.EntryCount} to {listings.Count} listings: {acceptedBecause}.";
                    log.LogWarning("Source {SourceId}: accepted a drop from {Before} to {After} listings ({Reason})",
                        source.Id, source.EntryCount, listings.Count, acceptedBecause);
                }

                await snapshots.SaveAsync(source.Id, response.ContentHash!, response.Body, ct);
                // The raw document is not needed any more: let it go before the (long) catalog apply, so only the
                // normalized listings stay alive.
                response = response with { Body = null };
                observation = await catalog.ApplyObservationAsync(source, listings, started, ct);
                if (errorCode is null && sources is ISourceContentLookup lookup
                    && await lookup.FindOtherWithContentAsync(source.Id, response.ContentHash!, ct) is { } twin)
                {
                    // Applied all the same (its listings merge with the other's); an administrator decides which one to retire.
                    errorCode = DuplicateContent;
                    errorMessage = $"The document is identical to that of source {twin}; one of the two can be retired.";
                    log.LogWarning("Source {SourceId} serves the same document as source {OtherId}", source.Id, twin);
                }

                // Re-parsed for a new adapter or settings while the upstream document itself did not change.
                if (response.ContentHash == source.LastContentHash) outcome = FetchOutcome.Unchanged;
                break;
        }

        var success = outcome is FetchOutcome.Changed or FetchOutcome.Unchanged or FetchOutcome.NotModified;
        var failures = success ? 0 : CountsAsFailure(errorCode) ? source.ConsecutiveFailures + 1 : source.ConsecutiveFailures;
        var status = SourceLifecycle.AfterFetch(source.Status, outcome, failures, _o.DegradedAfterFailures, _o.OfflineAfterFailures);
        var permanent = outcome == FetchOutcome.PermanentFailure;
        if (permanent)
        {
            // Flag at once instead of after DegradedAfterFailures attempts: with a day between attempts that would take days.
            if (status == SourceStatus.Active) status = SourceStatus.Degraded;
            errorMessage = string.IsNullOrEmpty(errorMessage) ? PermanentFailureNote : $"{errorMessage.TrimEnd('.')}. {PermanentFailureNote}";
            log.LogWarning("Source {SourceId} failed permanently ({ErrorCode}, HTTP {HttpStatus}); next attempt in about 24 h",
                source.Id, errorCode, response.HttpStatus);
        }

        // Document-derived fields are written only when the document was applied; a rejected one changes nothing.
        var applied = observation is not null ? parsed : null;
        var contentChanged = outcome == FetchOutcome.Changed && applied is not null;

        var changes = await sources.CountChangesAsync(source.Id, TimeSpan.FromDays(7), started, ct) + (contentChanged ? 1 : 0);
        var lastChange = contentChanged ? started : source.LastChangedAt;
        var tier = PollingPolicy.TierFromChanges(changes, lastChange is { } lc ? started - lc : null);
        var delay = PollingPolicy.NextDelay(tier, failures, response.RetryAfter, jitter01,
            source.PollOverrideMinutes is { } m ? TimeSpan.FromMinutes(m) : null, permanentFailure: permanent);
        var nextRun = started + delay;

        var finished = clock.GetUtcNow();
        await sources.ApplyFetchAsync(
            new SourceFetchUpdate(source.Id, status, started, success, contentChanged, failures, nextRun, tier,
                success ? response.ETag ?? source.ETag : source.ETag,
                success ? response.LastModified ?? source.LastModified : source.LastModified,
                success && response.ContentHash is not null ? response.ContentHash : source.LastContentHash,
                applied?.Meta.SchemaVersion,
                observation?.Listings,
                source.Format == SourceFormat.Unknown ? applied?.Format : null,
                applied?.Meta.Name, applied?.Meta.Description, applied?.Meta.IconUrl),
            new FetchHistoryRecord(source.Id, started, (int)(finished - started).TotalMilliseconds, response.HttpStatus, outcome,
                response.BytesRead, errorCode, Truncate(errorMessage, 1000), response.ContentHash, observation?.Listings ?? rejectedCount, correlationId),
            ct);

        if (applied is not null && state is not null)
            // While an app file or icon is pending the stored fingerprint matches nothing, so the next fetch parses the document
            // again, changed or not, and asks for it again.
            await state.SaveParseFingerprintAsync(source.Id,
                Fingerprint(applied.Format, applied.AdapterVersion + (filesPending ? "\nfiles pending" : ""), settingsJson, source.Visibility),
                $"{applied.Format}/{applied.AdapterVersion}", finished, ct);

        if (success)
            await RecordAliasesAsync(source, redirects, finished, ct);

        log.LogInformation("Fetched source {SourceId}: {Outcome} {ErrorCode} listings={Listings} next={NextRun:o}",
            source.Id, outcome, errorCode, observation?.Listings, nextRun);
        return new IngestionResult(source.Id, outcome, errorCode, observation, nextRun, parsed?.LinkedSources ?? []);
    }

    /// <summary>Errors that say nothing bad about the upstream do not push it towards Degraded/Offline: a local queue
    /// timeout, resting connections or a failing outbound proxy never reached it, and a suspicious shrink is a well-formed answer we chose not to apply yet.</summary>
    private static bool CountsAsFailure(string? errorCode) => errorCode != SuspiciousShrink && !FetchErrorCodes.IsLocal(errorCode);

    /// <summary>Reconciles the source's aliases with the redirects a successful fetch followed: new permanent targets
    /// are added, aliases whose redirect is gone are removed. Only when the fetcher reports redirects (with a plain
    /// fetcher an empty list means "unknown", not "no redirect"). Best effort: a failure here is logged and never fails
    /// the fetch, which is already recorded.</summary>
    private async Task RecordAliasesAsync(SourceRecord source, IReadOnlyList<FetchRedirect> redirects, DateTimeOffset now, CancellationToken ct)
    {
        if (sources is not ISourceAliasStore aliasStore || fetcher is not IRedirectReportingFetcher) return;
        var aliases = SourceAliasRules.AliasesFor(source, redirects);
        try
        {
            var changes = await aliasStore.ReconcileAliasesAsync(source.Id, aliases, now, ct);
            if (changes.Added > 0 || changes.Removed > 0)
                log.LogInformation("Source {SourceId} redirect aliases: {Added} added, {Removed} removed", source.Id, changes.Added, changes.Removed);
        }
        catch (Exception ex) when (!(ex is OperationCanceledException && ct.IsCancellationRequested))
        {
            log.LogWarning(ex, "Could not record redirect aliases for source {SourceId}", source.Id);
        }
    }

    private async Task<FetchResponse> FetchAsync(SourceRecord source, bool reparse, ICollection<FetchRedirect> redirects, CancellationToken ct)
    {
        var request = new FetchRequest(source.CanonicalUrl, reparse ? null : source.ETag, reparse ? null : source.LastModified, _o.MaxResponseBytes,
            _o.MaxDecompressedBytes, TimeSpan.FromSeconds(_o.FetchDeadlineSeconds));
        try
        {
            // A Telegram channel is no document on the web: it is built from what the channel's sync has stored (ADR 0016).
            var response = source.Format == SourceFormat.Telegram
                ? telegram is null ? Failed(FetchErrorCodes.TelegramNotScanned, "Telegram channels are not available.") : await telegram.GetAsync(source, ct)
                : fetcher is IRedirectReportingFetcher reporting
                ? await reporting.GetAsync(request, redirects, ct)
                : await fetcher.GetAsync(request, ct);
            if (response.Status == FetchStatus.Ok && (response.Body is null || response.ContentHash is null))
                return Failed("fetch_error", "The fetcher returned no body.");
            return response;
        }
        catch (Exception ex) when (!(ex is OperationCanceledException && ct.IsCancellationRequested))
        {
            // Never let one odd response escape: the attempt would not be recorded, the source not rescheduled, and the
            // scheduler would re-enqueue it on every tick.
            log.LogWarning(ex, "Fetcher threw for source {SourceId}", source.Id);
            return Failed("fetch_error", $"Unexpected {ex.GetType().Name} while fetching.");
        }

        static FetchResponse Failed(string code, string message) =>
            new() { Status = FetchStatus.Failed, ErrorCode = code, ErrorMessage = message };
    }

    private bool IsSuspiciousShrink(SourceRecord source, int listings) =>
        source.EntryCount >= 20 && listings < source.EntryCount * _o.MinRetainedShare;

    /// <summary>Why this shrunken document may be applied, or null when it may not (yet).</summary>
    private async Task<string?> ShrinkAcceptanceAsync(SourceRecord source, string contentHash, DateTimeOffset now, CancellationToken ct)
    {
        if (state is null) return null;
        var acknowledged = await state.GetShrinkAcceptanceAsync(source.Id, ct);
        if (acknowledged is not null && string.Equals(acknowledged.Trim(), contentHash, StringComparison.OrdinalIgnoreCase))
            return $"accepted by an administrator ({IIngestionStateStore.AcceptShrinkKey(source.Id)})";

        if (_o.ShrinkAutoAcceptObservations <= 0) return null;
        var streak = await state.GetShrinkStreakAsync(source.Id, contentHash, ct);
        var seen = streak.Count + 1;
        if (seen >= _o.ShrinkAutoAcceptObservations && streak.FirstSeenAt is { } first && now - first >= TimeSpan.FromHours(_o.ShrinkAutoAcceptHours))
            return $"the same document was seen {seen} times in a row since {first:u}";
        return null;
    }

    /// <summary>The fingerprint the current data should have been produced with, or null when it cannot be known before
    /// parsing (format still Unknown, or no adapter registered for it).</summary>
    private string? ExpectedFingerprint(SourceFormat format, string? settingsJson, SourceVisibility visibility) =>
        format != SourceFormat.Unknown && adapters.For(format) is { } adapter ? Fingerprint(adapter.Format, adapter.Version, settingsJson, visibility) : null;

    /// <summary>
    /// What the stored data of a source was produced with: format, adapter version, settings and, for an Unlisted source,
    /// its visibility. The visibility is the one the run started with (the record read first), and the next run compares
    /// it with the record it reads then, so a visibility change during a fetch (whose re-apply would otherwise be lost when
    /// the running fetch saves its fingerprint after the change deleted it) makes the next fetch parse the document again.
    /// A Listed source's fingerprint is the one stored before unlisted sources existed, so a deploy re-parses nothing.
    /// </summary>
    internal static string Fingerprint(SourceFormat format, string adapterVersion, string? settingsJson, SourceVisibility visibility = SourceVisibility.Listed) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{format}\n{adapterVersion}\n{settingsJson ?? ""}{(visibility == SourceVisibility.Listed ? "" : "\nvisibility=" + visibility)}")));

    /// <summary>
    /// Parses a release list again with what its app files say about themselves (ADR 0017), so names decide nothing that the
    /// files answer. An app the source lists but this document has no file for is looked for in the project's longer list:
    /// a project that releases its editions in turn never has them all in its newest release.
    /// </summary>
    /// <returns><c>Failed</c>: the longer list was needed and could not be read; the fetch counts as failed.</returns>
    private async Task<(FetchOutcome, ParsedSource?, string?, string?, bool Pending, FetchResponse? Failed)> WithAppFilesAsync(SourceRecord source,
        ReleaseListAdapter adapter, byte[] body, AdapterContext context, CancellationToken ct)
    {
        var (files, count) = Files(body);
        var result = await appFiles!.ReadAsync(source, context, files, ct);
        ParsedSource? longer = null;
        var newestOnly = source.CanonicalUrl.EndsWith("/latest", StringComparison.OrdinalIgnoreCase);
        if (result.Missing && LongerListUrl(source.CanonicalUrl, count) is { } url)
        {
            var more = await FetchAsync(source with { CanonicalUrl = url }, reparse: true, [], ct);
            if (more.Status != FetchStatus.Ok) return (more.Permanent ? FetchOutcome.PermanentFailure : FetchOutcome.TransientFailure, null, more.ErrorCode, more.ErrorMessage, false, more);
            // The address of the newest release never gives a prerelease; the longer list does.
            var listContext = newestOnly ? context with { IncludePrereleases = false } : context;
            var (all, _) = Files(more.Body!, listContext);
            result = await appFiles.ReadAsync(source, context, [.. all, .. files.Where(f => all.All(a => a.Key != f.Key))], ct);
            longer = Parse(source with { Format = adapter.Format }, more.Body!, listContext with { Apps = result.Apps }).Item2;
        }

        var (outcome, parsed, code, message) = Parse(source with { Format = adapter.Format }, body, context with { Apps = result.Apps });
        if (longer is { Entries.Count: > 0 } && parsed is not null)
        {
            var entries = newestOnly
                ? [.. parsed.Entries, .. longer.Entries.Where(l => parsed.Entries.All(e => e.ExternalEntryId != l.ExternalEntryId))
                    .Select(l => l with { Versions = l.Versions.Take(1).ToList() })]
                : longer.Entries;
            var icon = parsed.Meta.IconUrl ?? longer.Meta.IconUrl;
            (outcome, parsed, code, message) = (FetchOutcome.Changed, parsed with { Entries = entries, Meta = parsed.Meta with { IconUrl = icon } }, null, null);
        }

        return (outcome, parsed, code, message, result.Pending, null);

        (IReadOnlyList<AppFile> Files, int Releases) Files(byte[] document, AdapterContext? with = null)
        {
            using var doc = Document(document);
            return (adapter.ListFiles(doc.RootElement, with ?? context), ReleaseListAdapter.Count(doc.RootElement));
        }
    }

    /// <summary>The address of the project's newest 100 releases, or null when the source's own address already gives them
    /// all, or names a page or a release of its own.</summary>
    internal static string? LongerListUrl(string url, int releases)
    {
        const string latest = "/releases/latest";
        if (url.EndsWith(latest, StringComparison.OrdinalIgnoreCase)) return url[..^"/latest".Length] + "?per_page=100";
        // Without per_page GitHub gives 30 releases and GitLab 20.
        return url.EndsWith("/releases", StringComparison.OrdinalIgnoreCase) && releases >= 20 ? url + "?per_page=100" : null;
    }

    /// <summary>GitHub and GitLab releases state no icon: unless the source's settings or the opened app files do, it is read
    /// from the newest file of the source's own app. An icon is an extra, so failing to get one never fails the fetch.
    /// True: ask again at the next fetch.</summary>
    private async Task<(ParsedSource Parsed, bool Pending)> WithIconAsync(SourceRecord source, ParsedSource parsed, AdapterContext context, CancellationToken ct)
    {
        if (icons is null || parsed.Format is not (SourceFormat.GitHubReleases or SourceFormat.GitLabReleases)) return (parsed, false);
        bool Own(ParsedEntry e) => e.IconUrl is null && e.BundleId == context.BundleId
            && (e.ExternalEntryId == e.BundleId || e.ExternalEntryId == $"{e.BundleId}#{ReleaseListAdapter.BetaVariant}");
        if (parsed.Entries.Where(Own).SelectMany(e => e.Versions).FirstOrDefault() is not { } newest) return (parsed, false);
        try
        {
            var icon = await icons.ReadAsync(source.Id, newest, ct);
            return icon.Url is null
                ? (parsed, icon.Retry)
                : (parsed with
                {
                    Meta = parsed.Meta with { IconUrl = parsed.Meta.IconUrl ?? icon.Url },
                    Entries = parsed.Entries.Select(e => Own(e) ? e with { IconUrl = icon.Url } : e).ToList(),
                }, icon.Retry);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.LogWarning(ex, "Could not store the icon of source {SourceId}", source.Id);
            return (parsed, true);
        }
    }

    private (FetchOutcome, ParsedSource?, IReadOnlyList<NormalizedListing>?, string?, string?) Normalize(SourceRecord source, ParsedSource parsed)
    {
        try
        {
            return (FetchOutcome.Changed, parsed, normalizer.Normalize(parsed.Entries), null, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning(ex, "Normalizer threw for source {SourceId}", source.Id);
            return (FetchOutcome.Rejected, null, null, "normalize_error", $"Unexpected {ex.GetType().Name} while normalizing: {ex.Message}");
        }
    }

    private (FetchOutcome, ParsedSource?, string?, string?) Parse(SourceRecord source, byte[] body, AdapterContext context)
    {
        try
        {
            using var doc = Document(body);
            var parsed = adapters.Parse(source.Format, doc.RootElement, ParseLimits.Default with { MaxEntries = _o.MaxEntriesPerSource, MaxDepth = _o.MaxJsonDepth }, context);
            if (parsed.Entries.Count == 0 && parsed.Issues.Count > 0)
                return (FetchOutcome.Rejected, parsed, "no_valid_entries", parsed.Issues[0].Message);
            return (FetchOutcome.Changed, parsed, null, null);
        }
        catch (JsonException ex)
        {
            return (FetchOutcome.Rejected, null, "invalid_json", ex.Message);
        }
        catch (SourceFormatException ex)
        {
            return (FetchOutcome.Rejected, null, "unsupported_format", ex.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Adapters are pure code over a parsed document; an exception here is an adapter bug on odd input. Record it
            // against this fetch instead of failing the job (which would leave the source unscheduled).
            log.LogWarning(ex, "Adapter threw for source {SourceId}", source.Id);
            return (FetchOutcome.Rejected, null, "adapter_error", $"Unexpected {ex.GetType().Name} while parsing: {ex.Message}");
        }
    }

    private JsonDocument Document(byte[] body)
    {
        // JsonDocument.Parse over bytes does not skip a UTF-8 BOM (only the Stream overload does).
        ReadOnlyMemory<byte> json = body.AsSpan().StartsWith(Utf8Bom) ? body.AsMemory(Utf8Bom.Length) : body;
        return JsonDocument.Parse(json, new JsonDocumentOptions
        {
            MaxDepth = _o.MaxJsonDepth,
            AllowTrailingCommas = true,
            CommentHandling = JsonCommentHandling.Skip,
        });
    }

    private static ReadOnlySpan<byte> Utf8Bom => [0xEF, 0xBB, 0xBF];

    private static string? Truncate(string? s, int max) => s is null || s.Length <= max ? s : s[..max];
}
