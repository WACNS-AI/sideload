using System.Text.Json;
using Dapper;
using IPAHub.Application.Ingestion;
using IPAHub.Application.Ports;
using IPAHub.Application.Sources;
using IPAHub.Domain;
using IPAHub.Infrastructure.Http;
using IPAHub.Infrastructure.Persistence;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MySqlConnector;

namespace IPAHub.Infrastructure.Operations;

public sealed record DiscoveryRunResult(int Linked, int Inserted, int AlreadyKnown, int Skipped, IReadOnlyList<long> NewCandidateIds);

public enum CandidateValidationOutcome
{
    /// <summary>Nothing to do (missing, or already past validation).</summary>
    NotApplicable,
    PendingReview,
    AutoApproved,
    Duplicate,
    Rejected,
    /// <summary>Transient failure; the caller should retry later. The candidate stays Discovered.</summary>
    RetryLater,
}

public sealed record CandidateValidationResult(CandidateValidationOutcome Outcome, string? Code, long? SourceId = null);

/// <summary>
/// Source discovery (spec §5). Reads links to other sources from a source's last good snapshot and records them as
/// candidates; validates candidates by fetching them through the SSRF-safe fetcher and detecting their format.
/// Candidates are quarantined for review; automatic approval only for allowlisted hosts and even then with rights
/// Unknown so nothing is published until a human states the rights. Never stores raw upstream content as evidence.
/// </summary>
public sealed class DiscoveryService(
    Db db,
    ISourceRepository sources,
    ISnapshotStore snapshots,
    ISafeFetcher fetcher,
    AdapterRegistry adapters,
    IAuditLog audit,
    IOptions<DiscoveryOptions> options,
    IOptions<IngestionOptions> ingestion,
    IOptions<FetcherOptions> fetcherOptions,
    TimeProvider clock,
    ILogger<DiscoveryService> log)
{
    private const int MaxAncestors = 32;
    private readonly DiscoveryOptions _o = options.Value;
    private readonly IngestionOptions _ingest = ingestion.Value;

    // ------------------------------------------------------------------ discovery from a source

    public async Task<DiscoveryRunResult> DiscoverFromSourceAsync(long sourceId, CancellationToken ct)
    {
        var empty = new DiscoveryRunResult(0, 0, 0, 0, []);
        var source = await sources.GetAsync(sourceId, ct);
        if (source is null) return empty;

        await using var c = await db.OpenAsync(ct);
        var storageKey = await c.ExecuteScalarAsync<string?>(new CommandDefinition(
            "SELECT StorageKey FROM SourceSnapshots WHERE SourceId = @sourceId ORDER BY CreatedAt DESC, Id DESC LIMIT 1",
            new { sourceId }, cancellationToken: ct));
        if (storageKey is null) return empty;
        var body = await snapshots.LoadAsync(storageKey, ct);
        if (body is null) return empty;

        IReadOnlyList<string> linked;
        try
        {
            using var doc = JsonDocument.Parse(body, JsonOptions());
            linked = adapters.Parse(source.Format, doc.RootElement, Limits()).LinkedSources;
        }
        catch (Exception ex) when (ex is JsonException or SourceFormatException)
        {
            log.LogInformation("Discovery: snapshot of source {SourceId} could not be parsed ({Error})", sourceId, ex.GetType().Name);
            return empty;
        }

        if (linked.Count == 0) return empty;

        // Never the source itself or any ancestor (aggregation cycles, spec §5).
        var excluded = new HashSet<string>(StringComparer.Ordinal) { UrlCanonicalizer.Hash(source.CanonicalUrl) };
        foreach (var url in await AncestorUrlsAsync(c, source, ct)) excluded.Add(UrlCanonicalizer.Hash(url));

        var allowHttp = fetcherOptions.Value.AllowHttp;
        var candidates = new Dictionary<string, string>(StringComparer.Ordinal); // hash → canonical url, first wins
        var skipped = 0;
        foreach (var raw in linked)
        {
            if (!UrlCanonicalizer.TryCanonicalize(raw, out var canonical, allowHttp))
            {
                skipped++;
                continue;
            }

            var hash = UrlCanonicalizer.Hash(canonical);
            if (excluded.Contains(hash))
            {
                skipped++;
                continue;
            }

            candidates.TryAdd(hash, canonical);
        }

        var known = await KnownHashesAsync(c, candidates.Keys.ToList(), ct);
        var now = clock.GetUtcNow().UtcDateTime;
        var knownCandidates = candidates.Keys.Where(known.Candidates.Contains).ToArray();
        foreach (var chunk in knownCandidates.Chunk(500))
            await c.ExecuteAsync(new CommandDefinition(
                "UPDATE DiscoveryCandidates SET LastSeenAt = @now WHERE UrlHash IN @chunk AND LastSeenAt < @now", new { now, chunk },
                cancellationToken: ct));

        var newIds = new List<long>();
        var cap = Math.Max(0, _o.MaxCandidatesPerRun);
        foreach (var (hash, url) in candidates)
        {
            if (known.Sources.Contains(hash) || known.Candidates.Contains(hash)) continue;
            if (newIds.Count >= cap)
            {
                skipped++;
                continue;
            }

            var inserted = await c.ExecuteAsync(new CommandDefinition("""
                INSERT IGNORE INTO DiscoveryCandidates (Url, UrlHash, DiscoveredFrom, DiscoveredFromSourceId, State, FirstSeenAt, LastSeenAt)
                VALUES (@url, @hash, @from, @sourceId, 'Discovered', @now, @now)
                """, new { url, hash, from = source.CanonicalUrl, sourceId, now }, cancellationToken: ct));
            if (inserted == 1)
                newIds.Add(await c.ExecuteScalarAsync<long>(new CommandDefinition("SELECT LAST_INSERT_ID()", cancellationToken: ct)));
        }

        var alreadyKnown = candidates.Keys.Count(h => known.Sources.Contains(h) || known.Candidates.Contains(h));
        if (newIds.Count > 0)
            log.LogInformation("Discovery from source {SourceId}: {New} new candidates, {Known} known, {Skipped} skipped", sourceId, newIds.Count,
                alreadyKnown, skipped);
        return new DiscoveryRunResult(linked.Count, newIds.Count, alreadyKnown, skipped, newIds);
    }

    private static async Task<List<string>> AncestorUrlsAsync(MySqlConnection c, SourceRecord source, CancellationToken ct)
    {
        var urls = new List<string>();
        var seen = new HashSet<long> { source.Id };
        var parent = source.ParentSourceId;
        while (parent is { } pid && seen.Add(pid) && seen.Count <= MaxAncestors)
        {
            var row = await c.QuerySingleOrDefaultAsync<(string Url, long? Parent)?>(new CommandDefinition(
                "SELECT CanonicalUrl, ParentSourceId FROM Sources WHERE Id = @pid", new { pid }, cancellationToken: ct));
            if (row is not { } r) break;
            urls.Add(r.Url);
            urls.AddRange(await c.QueryAsync<string>(new CommandDefinition(
                "SELECT Url FROM SourceAliases WHERE SourceId = @pid", new { pid }, cancellationToken: ct)));
            parent = r.Parent;
        }

        return urls;
    }

    private static async Task<(HashSet<string> Sources, HashSet<string> Candidates)> KnownHashesAsync(MySqlConnection c, IReadOnlyList<string> hashes,
        CancellationToken ct)
    {
        var src = new HashSet<string>(StringComparer.Ordinal);
        var cand = new HashSet<string>(StringComparer.Ordinal);
        foreach (var chunk in hashes.Chunk(500))
        {
            src.UnionWith(await c.QueryAsync<string>(new CommandDefinition("""
                SELECT UrlHash FROM Sources WHERE UrlHash IN @chunk
                UNION SELECT UrlHash FROM SourceAliases WHERE UrlHash IN @chunk
                """, new { chunk }, cancellationToken: ct)));
            cand.UnionWith(await c.QueryAsync<string>(new CommandDefinition(
                "SELECT UrlHash FROM DiscoveryCandidates WHERE UrlHash IN @chunk", new { chunk }, cancellationToken: ct)));
        }

        return (src, cand);
    }

    // ------------------------------------------------------------------ candidate validation

    private sealed class CandidateRow
    {
        public long Id { get; set; }
        public string Url { get; set; } = "";
        public string UrlHash { get; set; } = "";
        public string State { get; set; } = "";
        public string? DiscoveredFrom { get; set; }
        public long? DiscoveredFromSourceId { get; set; }
    }

    /// <param name="attempt">1-based attempt number of the calling job.</param>
    /// <param name="maxAttempts">Attempts after which a transient failure rejects the candidate instead of retrying.</param>
    public async Task<CandidateValidationResult> ValidateCandidateAsync(long candidateId, int attempt, int maxAttempts, CancellationToken ct)
    {
        CandidateRow? cand;
        await using (var c = await db.OpenAsync(ct))
            cand = await c.QuerySingleOrDefaultAsync<CandidateRow>(new CommandDefinition(
                "SELECT Id, Url, UrlHash, State, DiscoveredFrom, DiscoveredFromSourceId FROM DiscoveryCandidates WHERE Id = @candidateId",
                new { candidateId }, cancellationToken: ct));
        if (cand is null) return new CandidateValidationResult(CandidateValidationOutcome.NotApplicable, "missing");
        var state = EnumText.Parse<CandidateState>(cand.State);
        if (state is not (CandidateState.Discovered or CandidateState.Validating))
            return new CandidateValidationResult(CandidateValidationOutcome.NotApplicable, "already_" + state.ToString().ToLowerInvariant());

        var now = clock.GetUtcNow();
        if (await sources.FindByUrlHashAsync(cand.UrlHash, ct) is { } existing)
        {
            await SetResultAsync(cand.Id, CandidateState.Duplicate, null, null, null, Evidence(now, ("reason", "already_a_source"), ("sourceId", existing.Id)),
                null, now, ct);
            return new CandidateValidationResult(CandidateValidationOutcome.Duplicate, "already_a_source", existing.Id);
        }

        await SetStateAsync(cand.Id, CandidateState.Validating, now, ct);

        var response = await fetcher.GetAsync(new FetchRequest(cand.Url, null, null, _ingest.MaxResponseBytes, _ingest.MaxDecompressedBytes,
            TimeSpan.FromSeconds(Math.Max(5, _ingest.FetchDeadlineSeconds))), ct);
        now = clock.GetUtcNow();

        if (response.Status != FetchStatus.Ok || response.Body is null)
        {
            var code = response.ErrorCode ?? (response.Status == FetchStatus.NotModified ? "unexpected_not_modified" : "fetch_failed");
            if (!response.Permanent && attempt < maxAttempts)
            {
                await SetStateAsync(cand.Id, CandidateState.Discovered, now, ct);
                return new CandidateValidationResult(CandidateValidationOutcome.RetryLater, code);
            }

            await SetResultAsync(cand.Id, CandidateState.Rejected, null, null, null,
                Evidence(now, ("reason", "unreachable"), ("errorCode", code), ("httpStatus", response.HttpStatus), ("attempts", attempt)), null, now, ct);
            return new CandidateValidationResult(CandidateValidationOutcome.Rejected, code);
        }

        ISourceAdapter? adapter;
        ParsedSource parsed;
        try
        {
            using var doc = JsonDocument.Parse(response.Body, JsonOptions());
            adapter = adapters.Detect(doc.RootElement);
            if (adapter is null)
            {
                await SetResultAsync(cand.Id, CandidateState.Rejected, null, null, null,
                    Evidence(now, ("reason", "unparseable"), ("errorCode", "unsupported_format"), ("httpStatus", response.HttpStatus),
                        ("bytes", response.BytesRead), ("contentHash", response.ContentHash)), null, now, ct);
                return new CandidateValidationResult(CandidateValidationOutcome.Rejected, "unsupported_format");
            }

            parsed = adapter.Parse(doc.RootElement, Limits());
        }
        catch (Exception ex) when (ex is JsonException or SourceFormatException)
        {
            var code = ex is JsonException ? "invalid_json" : "unsupported_format";
            await SetResultAsync(cand.Id, CandidateState.Rejected, null, null, null,
                Evidence(now, ("reason", "unparseable"), ("errorCode", code), ("httpStatus", response.HttpStatus), ("bytes", response.BytesRead),
                    ("contentHash", response.ContentHash)), null, now, ct);
            return new CandidateValidationResult(CandidateValidationOutcome.Rejected, code);
        }

        var issueCodes = parsed.Issues.Select(i => i.Code).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Take(20).ToArray();
        var name = TextNormalizer.Clean(parsed.Meta.Name, 200);
        var evidenceBase = new (string, object?)[]
        {
            ("httpStatus", response.HttpStatus), ("bytes", response.BytesRead), ("contentHash", response.ContentHash),
            ("format", parsed.Format.ToString()), ("adapterVersion", parsed.AdapterVersion), ("schemaVersion", Cap(parsed.Meta.SchemaVersion, 32)),
            ("entries", parsed.Entries.Count), ("versions", parsed.Entries.Sum(e => e.Versions.Count)), ("issues", parsed.Issues.Count),
            ("issueCodes", issueCodes), ("linkedSources", parsed.LinkedSources.Count),
        };

        if (parsed.Entries.Count == 0)
        {
            await SetResultAsync(cand.Id, CandidateState.Rejected, parsed.Format, name, 0,
                Evidence(now, [("reason", "no_valid_entries"), .. evidenceBase]), null, now, ct);
            return new CandidateValidationResult(CandidateValidationOutcome.Rejected, "no_valid_entries");
        }

        var host = new Uri(cand.Url).IdnHost.ToLowerInvariant();
        if (_o.AutoApproveHosts.Any(h => string.Equals(h?.Trim().TrimEnd('.'), host, StringComparison.OrdinalIgnoreCase)))
        {
            var approval = await AutoApproveAsync(cand, parsed, name, host, Evidence(now, [("reason", "auto_approved_host"), .. evidenceBase]), now, ct);
            switch (approval.Outcome)
            {
                case AutoApproval.Approved:
                    return new CandidateValidationResult(CandidateValidationOutcome.AutoApproved, null, approval.SourceId);
                case AutoApproval.StateChanged:
                    // An admin reviewed the candidate while it was being fetched: their decision stands.
                    log.LogInformation("Discovery: candidate {CandidateId} was reviewed during validation ({State}); not auto-approved", cand.Id,
                        approval.State);
                    return new CandidateValidationResult(CandidateValidationOutcome.NotApplicable,
                        "already_" + (approval.State ?? "missing").ToLowerInvariant());
            }

            // Lost a race: the URL became a source meanwhile.
            await SetResultAsync(cand.Id, CandidateState.Duplicate, parsed.Format, name, parsed.Entries.Count,
                Evidence(now, [("reason", "already_a_source"), .. evidenceBase]), null, now, ct);
            return new CandidateValidationResult(CandidateValidationOutcome.Duplicate, "already_a_source", approval.SourceId);
        }

        await SetResultAsync(cand.Id, CandidateState.PendingReview, parsed.Format, name, parsed.Entries.Count,
            Evidence(now, [("reason", "valid"), .. evidenceBase]), null, now, ct);
        return new CandidateValidationResult(CandidateValidationOutcome.PendingReview, null);
    }

    private enum AutoApproval
    {
        Approved,
        AlreadyASource,
        StateChanged,
    }

    private sealed record AutoApprovalResult(AutoApproval Outcome, long? SourceId = null, string? State = null);

    /// <summary>
    /// Creates the source and marks the candidate Approved in one transaction that holds the candidate row lock (the same
    /// lock order as an admin approval or rejection), and only while the candidate is still Discovered or Validating. An
    /// admin who rejected (or approved) it during the fetch therefore wins: nothing is inserted.
    /// </summary>
    private async Task<AutoApprovalResult> AutoApproveAsync(CandidateRow cand, ParsedSource parsed, string? name, string host, string evidence,
        DateTimeOffset now, CancellationToken ct)
    {
        AutoApprovalResult result;
        try
        {
            result = await db.InTransactionAsync(async (c, tx) =>
            {
                var state = await c.ExecuteScalarAsync<string?>(new CommandDefinition(
                    "SELECT State FROM DiscoveryCandidates WHERE Id = @id FOR UPDATE", new { id = cand.Id }, tx, cancellationToken: ct));
                if (state is not (nameof(CandidateState.Discovered) or nameof(CandidateState.Validating)))
                    return new AutoApprovalResult(AutoApproval.StateChanged, State: state);

                var hash = UrlCanonicalizer.Hash(cand.Url);
                var existing = await c.ExecuteScalarAsync<long?>(new CommandDefinition("""
                    SELECT Id FROM Sources WHERE UrlHash = @hash
                    UNION ALL SELECT SourceId FROM SourceAliases WHERE UrlHash = @hash
                    LIMIT 1
                    """, new { hash }, tx, cancellationToken: ct));
                if (existing is { } existingId) return new AutoApprovalResult(AutoApproval.AlreadyASource, existingId);

                // Rights never inferred: an allowlisted host still needs a human to state the rights before anything publishes.
                var id = await c.ExecuteScalarAsync<long>(new CommandDefinition("""
                    INSERT INTO Sources (Name, CanonicalUrl, UrlHash, Format, Status, TrustState, RightsState, ParentSourceId, DiscoveredFrom,
                      ActivityTier, NextRunAt, CreatedAt, UpdatedAt)
                    VALUES (@name, @url, @hash, @format, @status, @trust, @rights, (SELECT p.Id FROM Sources p WHERE p.Id = @parent), @from,
                      @tier, @now, @now, @now);
                    SELECT LAST_INSERT_ID();
                    """, new
                {
                    name = name ?? Cap(host, 200),
                    url = cand.Url,
                    hash,
                    format = parsed.Format.ToString(),
                    status = nameof(SourceStatus.Active),
                    trust = nameof(TrustState.Unreviewed),
                    rights = nameof(RightsState.Unknown),
                    parent = cand.DiscoveredFromSourceId,
                    from = cand.DiscoveredFrom,
                    tier = nameof(ActivityTier.Normal),
                    now = now.UtcDateTime,
                }, tx, cancellationToken: ct));

                await c.ExecuteAsync(new CommandDefinition("""
                    UPDATE DiscoveryCandidates SET State = 'Approved', DetectedFormat = @format, DetectedName = @name, DetectedEntryCount = @entries,
                      Evidence = @evidence, ReviewNote = @note, ApprovedSourceId = @id, ReviewedAt = @now, LastSeenAt = GREATEST(LastSeenAt, @now)
                    WHERE Id = @candidateId
                    """, new
                {
                    format = parsed.Format.ToString(),
                    name,
                    entries = parsed.Entries.Count,
                    evidence = Cap(evidence, 4000),
                    note = "Automatically approved: host is allowlisted. Rights Unknown until reviewed.",
                    id,
                    now = now.UtcDateTime,
                    candidateId = cand.Id,
                }, tx, cancellationToken: ct));
                return new AutoApprovalResult(AutoApproval.Approved, id);
            }, ct);
        }
        catch (MySqlException ex) when (ex.ErrorCode == MySqlErrorCode.DuplicateKeyEntry)
        {
            return new AutoApprovalResult(AutoApproval.AlreadyASource);
        }

        if (result is not { Outcome: AutoApproval.Approved, SourceId: { } sourceId }) return result;
        await audit.WriteAsync(new AuditEntry("system", null, "discovery.auto_approve", "Source", sourceId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "Candidate host is in Discovery:AutoApproveHosts; rights left Unknown.", null,
            new { candidateId = cand.Id, url = UrlCanonicalizer.Redact(cand.Url), format = parsed.Format.ToString(), rights = nameof(RightsState.Unknown) },
            null), now, ct);
        log.LogInformation("Discovery: candidate {CandidateId} auto-approved as source {SourceId} ({Url})", cand.Id, sourceId, UrlCanonicalizer.Redact(cand.Url));
        return result;
    }

    private async Task SetStateAsync(long id, CandidateState state, DateTimeOffset now, CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        await c.ExecuteAsync(new CommandDefinition(
            "UPDATE DiscoveryCandidates SET State = @state, LastSeenAt = GREATEST(LastSeenAt, @now) WHERE Id = @id AND State IN ('Discovered','Validating')",
            new { id, state = state.ToString(), now = now.UtcDateTime }, cancellationToken: ct));
    }

    private async Task SetResultAsync(long id, CandidateState state, SourceFormat? format, string? name, int? entries, string evidence, string? note,
        DateTimeOffset now, CancellationToken ct, long? approvedSourceId = null)
    {
        await using var c = await db.OpenAsync(ct);
        await c.ExecuteAsync(new CommandDefinition("""
            UPDATE DiscoveryCandidates SET State = @state, DetectedFormat = @format, DetectedName = @name, DetectedEntryCount = @entries,
              Evidence = @evidence, ReviewNote = COALESCE(@note, ReviewNote), ApprovedSourceId = COALESCE(@approvedSourceId, ApprovedSourceId),
              ReviewedAt = CASE WHEN @approvedSourceId IS NULL THEN ReviewedAt ELSE @now END,
              LastSeenAt = GREATEST(LastSeenAt, @now)
            WHERE Id = @id AND State IN ('Discovered','Validating')
            """, new
        {
            id,
            state = state.ToString(),
            format = format?.ToString(),
            name,
            entries,
            evidence = Cap(evidence, 4000),
            note = Cap(note, 2000),
            approvedSourceId,
            now = now.UtcDateTime,
        }, cancellationToken: ct));
    }

    /// <summary>Evidence is our own summary (counts, codes, hashes), never raw upstream content (spec §5).</summary>
    internal static string Evidence(DateTimeOffset checkedAt, params (string Key, object? Value)[] fields)
    {
        var dict = new SortedDictionary<string, object?>(StringComparer.Ordinal) { ["checkedAt"] = checkedAt.UtcDateTime.ToString("O") };
        foreach (var (k, v) in fields)
            if (v is not null) dict[k] = v;
        var json = JsonSerializer.Serialize(dict);
        if (json.Length <= 4000) return json;
        dict.Remove("issueCodes");
        return Cap(JsonSerializer.Serialize(dict), 4000)!;
    }

    private JsonDocumentOptions JsonOptions() => new()
    {
        MaxDepth = _ingest.MaxJsonDepth,
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip,
    };

    private ParseLimits Limits() => ParseLimits.Default with { MaxEntries = _ingest.MaxEntriesPerSource, MaxDepth = _ingest.MaxJsonDepth };

    private static string? Cap(string? s, int max) => s is null || s.Length <= max ? s : s[..max];
}
