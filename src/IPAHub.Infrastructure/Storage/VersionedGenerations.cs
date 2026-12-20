using IPAHub.Contracts.Admin;
using System.Collections.Concurrent;
using Dapper;
using System.Text.Json;
using IPAHub.Application.Ports;
using IPAHub.Application.Publication;
using IPAHub.Domain;
using IPAHub.Infrastructure.Admin;
using IPAHub.Infrastructure.Persistence;
using Microsoft.Extensions.Logging;

namespace IPAHub.Infrastructure.Storage;

/// <summary>One switch of the live pointer: <see cref="Previous"/> was replaced by <see cref="Current"/> at <see cref="At"/>.</summary>
public sealed record GenerationSwitch(string Previous, string Current, DateTimeOffset At);

/// <summary>Remembers the last switch of the live generation (written by <see cref="FilePublicationStore.Activate"/>).
/// "Previous" means the generation that was live before, not the next name in sort order, so a rollback is handled.</summary>
public interface IGenerationSwitchLog
{
    GenerationSwitch? LastSwitch();
}

/// <summary>When a generation was built, and the decisions since that take listings out of publication.</summary>
/// <param name="CreatedAt">Publications.CreatedAt of the generation; null when no publication row has that generation.</param>
/// <param name="LatestRevocationAt">Latest unreversed takedown or exclusion of a listing. Only when the generation's sources
/// are unknown (<see cref="IGenerationRevocationLookup.GetAsync(string, CancellationToken)"/>) does it also include the
/// latest change of a source that is now revoked, restricted, quarantined, blocked, disabled, retired or unlisted; null
/// when there is none.</param>
/// <param name="SourceRevoked">A source the generation was built with is gone or no longer publishable
/// (<see cref="PublicationPolicy.SourceIsPublishable"/>); only set by
/// <see cref="IGenerationRevocationLookup.GetAsync(string, IReadOnlyCollection{long}, CancellationToken)"/>.</param>
public sealed record GenerationRevocationInfo(DateTimeOffset? CreatedAt, DateTimeOffset? LatestRevocationAt, bool SourceRevoked = false);

public interface IGenerationRevocationLookup
{
    /// <summary>For a generation whose sources are unknown: every later change of a now-revoked source counts as a
    /// revocation (conservative).</summary>
    Task<GenerationRevocationInfo> GetAsync(string generation, CancellationToken ct);

    /// <summary>For a generation built with <paramref name="sourceIds"/> (its sources.json): source revocation is decided
    /// by those sources' state now, not by when they last changed, so an ordinary fetch of a revoked source is not a
    /// new revocation. Without an override, falls back to the conservative <see cref="GetAsync(string, CancellationToken)"/>.</summary>
    Task<GenerationRevocationInfo> GetAsync(string generation, IReadOnlyCollection<long> sourceIds, CancellationToken ct) => GetAsync(generation, ct);
}

/// <summary>
/// Reads <see cref="GenerationRevocationInfo"/> with parameterized queries. Two kinds of decision remove listings:
/// listing moderation (ModerationActions; a restore/include sets ReversedAt, so the action time is the real revocation
/// time) and source-level revocation (rights revoked or restricted, quarantine, block, disable, retire, or the source being
/// made Unlisted: <see cref="SourceVisibility"/>), which records no moderation row and no revocation time. Sources.UpdatedAt is not one: every fetch sets it. So when the sources a
/// generation was built with are known, a generation is revoked by a source exactly when one of them is gone or no longer
/// publishable now (the rule rollback applies, <see cref="MySqlPublicationControl.RevokedSinceAsync"/>): a source revoked
/// before the build is not in it, one revoked after is. Only for a generation without a readable sources.json is the
/// revoked sources' UpdatedAt used, conservatively. In that fallback an Unlisted source counts as revoked too, and an
/// Unlisted source is polled like any other (every fetch moves its UpdatedAt), so while one exists such a generation is
/// almost always refused, even if that source was never Listed. Accepted: it fails closed, costs only the grace-period
/// serving of a previous generation, and every publication writes sources.json, so only a generation whose file is
/// missing or damaged takes this path.
/// </summary>
public sealed class MySqlGenerationRevocationLookup(Db db) : IGenerationRevocationLookup
{
    /// <summary>Moderation actions that take listings out of publication.</summary>
    public static readonly IReadOnlyList<string> RevokingActions = [ModerationActions.Takedown, ModerationActions.Exclude];

    private static readonly string[] RevokedRights = [nameof(RightsState.Restricted), nameof(RightsState.Revoked)];
    private static readonly string[] RevokedTrust = [nameof(TrustState.Quarantined), nameof(TrustState.Blocked)];
    private static readonly string[] RevokedStatus = [nameof(SourceStatus.Disabled), nameof(SourceStatus.Quarantined), nameof(SourceStatus.Retired)];
    /// <summary>Any other visibility (Unlisted, or a value this code does not know) counts as revoked.</summary>
    private static readonly string[] PublicVisibility = [nameof(SourceVisibility.Listed)];

    private const int IdsPerQuery = 500;

    private sealed class Row
    {
        public DateTime? CreatedAt { get; set; }
        public DateTime? LatestModerationAt { get; set; }
        public DateTime? LatestSourceRevocationAt { get; set; }
    }

    private sealed class SourceRow
    {
        public long Id { get; set; }
        public string Status { get; set; } = "";
        public string TrustState { get; set; } = "";
        public string RightsState { get; set; } = "";
        public string? Visibility { get; set; }

        public bool Publishable =>
            Enum.TryParse<SourceStatus>(Status, out var status) && Enum.TryParse<TrustState>(TrustState, out var trust)
            && Enum.TryParse<RightsState>(RightsState, out var rights) && SourceVisibilityText.Parse(Visibility) is var visibility
            && PublicationPolicy.SourceIsPublishable(status, trust, rights, visibility);
    }

    public async Task<GenerationRevocationInfo> GetAsync(string generation, CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        var row = await c.QuerySingleAsync<Row>(new CommandDefinition("""
            SELECT (SELECT p.CreatedAt FROM Publications p WHERE p.Generation = @generation) AS CreatedAt,
                   (SELECT MAX(m.At) FROM ModerationActions m WHERE m.Action IN @actions AND m.ReversedAt IS NULL) AS LatestModerationAt,
                   (SELECT MAX(s.UpdatedAt) FROM Sources s
                    WHERE s.RightsState IN @rights OR s.TrustState IN @trust OR s.Status IN @status
                       OR s.Visibility NOT IN @visible) AS LatestSourceRevocationAt
            """, new { generation, actions = RevokingActions.ToArray(), rights = RevokedRights, trust = RevokedTrust, status = RevokedStatus, visible = PublicVisibility },
            cancellationToken: ct));
        var latest = (Utc(row.LatestModerationAt), Utc(row.LatestSourceRevocationAt)) switch
        {
            ({ } m, { } s) => m > s ? m : s,
            (var m, var s) => m ?? s,
        };
        return new GenerationRevocationInfo(Utc(row.CreatedAt), latest);
    }

    public async Task<GenerationRevocationInfo> GetAsync(string generation, IReadOnlyCollection<long> sourceIds, CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        var row = await c.QuerySingleAsync<Row>(new CommandDefinition("""
            SELECT (SELECT p.CreatedAt FROM Publications p WHERE p.Generation = @generation) AS CreatedAt,
                   (SELECT MAX(m.At) FROM ModerationActions m WHERE m.Action IN @actions AND m.ReversedAt IS NULL) AS LatestModerationAt
            """, new { generation, actions = RevokingActions.ToArray() }, cancellationToken: ct));

        var publishable = new HashSet<long>();
        foreach (var chunk in sourceIds.Distinct().Chunk(IdsPerQuery))
            foreach (var source in await c.QueryAsync<SourceRow>(new CommandDefinition(
                         "SELECT Id, Status, TrustState, RightsState, Visibility FROM Sources WHERE Id IN @ids", new { ids = chunk }, cancellationToken: ct)))
                if (source.Publishable) publishable.Add(source.Id);
        var revoked = sourceIds.Any(id => !publishable.Contains(id));
        return new GenerationRevocationInfo(Utc(row.CreatedAt), Utc(row.LatestModerationAt), revoked);
    }

    private static DateTimeOffset? Utc(DateTime? d) => d is { } v ? new DateTimeOffset(DateTime.SpecifyKind(v, DateTimeKind.Utc)) : null;
}

/// <summary>Whether a versioned URL may be served, and for how long a cache may keep the answer.</summary>
public sealed record VersionedAccess(bool Allowed, TimeSpan MaxAge)
{
    public static VersionedAccess Denied { get; } = new(false, TimeSpan.Zero);
}

/// <summary>
/// Decides which generations /g/{generation}/… serves (spec §10, §11: takedowns reach every copy promptly; an emergency
/// takedown overrides rollback eligibility). Served:
/// <list type="bullet">
/// <item>the current generation (the same bytes /repo*.json serves);</item>
/// <item>the generation it replaced, for <see cref="Grace"/> after the switch, so a client that read an older
/// manifest.json can finish fetching, and only if it was built after the latest listing takedown or exclusion and none
/// of the sources it was built with (its sources.json) has since been revoked, quarantined, blocked, disabled, retired,
/// made unlisted or deleted.</item>
/// </list>
/// Everything else, and anything that cannot be checked (no switch record, no publication row, database error), is
/// refused. Older generations stay on disk for rollback (<see cref="IPublicationStore.Prune"/>) but are not served.
/// </summary>
public sealed class VersionedGenerationPolicy(
    IPublicationStore store,
    IGenerationRevocationLookup? revocations,
    TimeProvider clock,
    TimeSpan grace,
    ILogger log)
{
    public const string GraceSecondsSetting = "Publication:PreviousGenerationGraceSeconds";
    public const int DefaultGraceSeconds = 300;

    /// <summary>How long revocation lookups are reused; bounds how long a just-recorded takedown can go unnoticed.</summary>
    private static readonly TimeSpan LookupTtl = TimeSpan.FromSeconds(5);

    private readonly ConcurrentDictionary<string, (DateTimeOffset Expires, GenerationRevocationInfo Info)> _lookups = new(StringComparer.Ordinal);

    public TimeSpan Grace { get; } = grace > TimeSpan.Zero ? grace : TimeSpan.FromSeconds(DefaultGraceSeconds);

    public async Task<VersionedAccess> CheckAsync(string generation, CancellationToken ct)
    {
        var current = store.CurrentGeneration();
        if (current is null || !store.Exists(generation)) return VersionedAccess.Denied;
        if (generation == current) return new VersionedAccess(true, Grace);

        var sw = (store as IGenerationSwitchLog)?.LastSwitch();
        if (sw is null || sw.Previous != generation || sw.Current != current) return VersionedAccess.Denied;
        var remaining = sw.At + Grace - clock.GetUtcNow();
        if (remaining <= TimeSpan.Zero) return VersionedAccess.Denied;
        if (remaining > Grace) remaining = Grace;

        if (revocations is null) return VersionedAccess.Denied;
        GenerationRevocationInfo info;
        try
        {
            info = await LookupAsync(generation, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning(ex, "Revocation lookup for generation {Generation} failed; refusing the versioned URL", generation);
            return VersionedAccess.Denied;
        }

        if (info.CreatedAt is not { } created || info.SourceRevoked) return VersionedAccess.Denied;
        // A generation started at or before a takedown may contain the listing; only one built afterwards is safe.
        if (info.LatestRevocationAt is { } revoked && created <= revoked) return VersionedAccess.Denied;
        return new VersionedAccess(true, remaining);
    }

    private async Task<GenerationRevocationInfo> LookupAsync(string generation, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        if (_lookups.TryGetValue(generation, out var hit) && hit.Expires > now) return hit.Info;
        // The sources the generation was built with decide source-level revocation exactly; without them (no readable
        // sources.json) the lookup falls back to the conservative time-based rule.
        var sources = GenerationSources.Read(store, generation);
        var info = sources is null ? await revocations!.GetAsync(generation, ct) : await revocations!.GetAsync(generation, sources, ct);
        if (_lookups.Count > 16) _lookups.Clear(); // only the previous generation is ever looked up
        _lookups[generation] = (now + LookupTtl, info);
        return info;
    }
}

/// <summary>The source ids in a generation's <see cref="PublicationService.SourcesFile"/>: the sources that were publishable
/// when it was built.</summary>
internal static class GenerationSources
{
    /// <summary>The ids, or null when the file is missing or not a sources file.</summary>
    public static List<long>? Read(IPublicationStore store, string generation)
    {
        var path = store.Resolve(generation, PublicationService.SourcesFile);
        if (path is null) return null;
        try
        {
            using var input = File.OpenRead(path);
            using var doc = JsonDocument.Parse(input);
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("sources", out var sources)
                || sources.ValueKind != JsonValueKind.Array) return null;
            var ids = new List<long>(sources.GetArrayLength());
            foreach (var s in sources.EnumerateArray())
            {
                if (s.ValueKind != JsonValueKind.Object || !s.TryGetProperty("id", out var id) || !id.TryGetInt64(out var value)) return null;
                ids.Add(value);
            }

            return ids;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
