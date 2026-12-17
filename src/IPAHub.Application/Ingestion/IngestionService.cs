using System.Text.Json;
using IPAHub.Application.Normalization;
using IPAHub.Application.Ports;
using IPAHub.Application.Sources;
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
    public int DegradedAfterFailures { get; set; } = 2;
    public int OfflineAfterFailures { get; set; } = 6;
}

public sealed record IngestionResult(long SourceId, FetchOutcome Outcome, string? ErrorCode, ObservationResult? Observation, DateTimeOffset NextRunAt,
    IReadOnlyList<string> LinkedSources);

/// <summary>
/// One fetch of one source (spec §6): conditional GET → bounded parse → adapter → normalize → transactional upsert →
/// observation record → catalog marked dirty. A 304 updates health but not the content-change time. A malformed
/// response never replaces the last good data.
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
    ISourceSettingsReader? settingsReader = null)
{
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

        var response = await fetcher.GetAsync(new FetchRequest(source.CanonicalUrl, source.ETag, source.LastModified, _o.MaxResponseBytes,
            _o.MaxDecompressedBytes, TimeSpan.FromSeconds(_o.FetchDeadlineSeconds)), ct);

        FetchOutcome outcome;
        string? errorCode = response.ErrorCode;
        string? errorMessage = response.ErrorMessage;
        ObservationResult? observation = null;
        ParsedSource? parsed = null;

        switch (response.Status)
        {
            case FetchStatus.NotModified:
                outcome = FetchOutcome.NotModified;
                break;
            case FetchStatus.Failed:
                outcome = response.Permanent ? FetchOutcome.PermanentFailure : FetchOutcome.TransientFailure;
                break;
            default:
                if (response.ContentHash is not null && response.ContentHash == source.LastContentHash)
                {
                    outcome = FetchOutcome.Unchanged;
                    break;
                }

                var context = AdapterContext.FromSettings(
                    settingsReader is null ? null : await settingsReader.GetSettingsJsonAsync(source.Id, ct), source.Name, source.CanonicalUrl);
                (outcome, parsed, errorCode, errorMessage) = Parse(source, response.Body!, context);
                if (outcome == FetchOutcome.Changed && parsed is not null)
                {
                    var listings = normalizer.Normalize(parsed.Entries);
                    if (source.EntryCount >= 20 && listings.Count < source.EntryCount * _o.MinRetainedShare)
                    {
                        outcome = FetchOutcome.Rejected;
                        errorCode = "suspicious_shrink";
                        errorMessage = $"Parsed {listings.Count} listings, previously {source.EntryCount}; kept the last good data.";
                    }
                    else
                    {
                        await snapshots.SaveAsync(source.Id, response.ContentHash!, response.Body, ct);
                        observation = await catalog.ApplyObservationAsync(source, listings, started, ct);
                    }
                }

                break;
        }

        var success = outcome is FetchOutcome.Changed or FetchOutcome.Unchanged or FetchOutcome.NotModified;
        var failures = success ? 0 : source.ConsecutiveFailures + 1;
        var status = SourceLifecycle.AfterFetch(source.Status, outcome, failures, _o.DegradedAfterFailures, _o.OfflineAfterFailures);
        var contentChanged = outcome == FetchOutcome.Changed && observation is not null;

        var changes = await sources.CountChangesAsync(source.Id, TimeSpan.FromDays(7), started, ct) + (contentChanged ? 1 : 0);
        var lastChange = contentChanged ? started : source.LastChangedAt;
        var tier = PollingPolicy.TierFromChanges(changes, lastChange is { } lc ? started - lc : null);
        var delay = PollingPolicy.NextDelay(tier, failures, response.RetryAfter, jitter01,
            source.PollOverrideMinutes is { } m ? TimeSpan.FromMinutes(m) : null);
        var nextRun = started + delay;

        var finished = clock.GetUtcNow();
        await sources.ApplyFetchAsync(
            new SourceFetchUpdate(source.Id, status, started, success, contentChanged, failures, nextRun, tier,
                success ? response.ETag ?? source.ETag : source.ETag,
                success ? response.LastModified ?? source.LastModified : source.LastModified,
                contentChanged || outcome == FetchOutcome.Unchanged ? response.ContentHash : source.LastContentHash,
                parsed?.Meta.SchemaVersion,
                observation?.Listings,
                source.Format == SourceFormat.Unknown ? parsed?.Format : null,
                parsed?.Meta.Name, parsed?.Meta.Description, parsed?.Meta.IconUrl),
            new FetchHistoryRecord(source.Id, started, (int)(finished - started).TotalMilliseconds, response.HttpStatus, outcome,
                response.BytesRead, errorCode, Truncate(errorMessage, 1000), response.ContentHash, observation?.Listings, correlationId),
            ct);

        log.LogInformation("Fetched source {SourceId}: {Outcome} {ErrorCode} listings={Listings} next={NextRun:o}",
            source.Id, outcome, errorCode, observation?.Listings, nextRun);
        return new IngestionResult(source.Id, outcome, errorCode, observation, nextRun, parsed?.LinkedSources ?? []);
    }

    private (FetchOutcome, ParsedSource?, string?, string?) Parse(SourceRecord source, byte[] body, AdapterContext context)
    {
        try
        {
            using var doc = JsonDocument.Parse(body, new JsonDocumentOptions
            {
                MaxDepth = _o.MaxJsonDepth,
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
            });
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
    }

    private static string? Truncate(string? s, int max) => s is null || s.Length <= max ? s : s[..max];
}
