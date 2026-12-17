using IPAHub.Contracts.Admin;
using System.Collections.Concurrent;
using Dapper;
using IPAHub.Application.Ports;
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

/// <summary>When a generation was built, and the latest moderation decision that removed listings from publication.</summary>
/// <param name="CreatedAt">Publications.CreatedAt of the generation; null when no publication row has that generation.</param>
/// <param name="LatestRevocationAt">Latest unreversed takedown or exclusion of a listing, or latest change of a source that
/// is now revoked, restricted, quarantined, blocked, disabled or retired; null when there is none.</param>
public sealed record GenerationRevocationInfo(DateTimeOffset? CreatedAt, DateTimeOffset? LatestRevocationAt);

public interface IGenerationRevocationLookup
{
    Task<GenerationRevocationInfo> GetAsync(string generation, CancellationToken ct);
}

/// <summary>
/// Reads <see cref="GenerationRevocationInfo"/> in one parameterized query. Two kinds of decision remove listings:
/// listing moderation (ModerationActions; a restore/include sets ReversedAt) and source-level revocation (rights
/// revoked or restricted, quarantine, block, disable, retire), which records no moderation row; for those the source's
/// UpdatedAt is used, which is conservative: any later change of such a source also counts.
/// </summary>
public sealed class MySqlGenerationRevocationLookup(Db db) : IGenerationRevocationLookup
{
    /// <summary>Moderation actions that take listings out of publication.</summary>
    public static readonly IReadOnlyList<string> RevokingActions = [ModerationActions.Takedown, ModerationActions.Exclude];

    private static readonly string[] RevokedRights = [nameof(RightsState.Restricted), nameof(RightsState.Revoked)];
    private static readonly string[] RevokedTrust = [nameof(TrustState.Quarantined), nameof(TrustState.Blocked)];
    private static readonly string[] RevokedStatus = [nameof(SourceStatus.Disabled), nameof(SourceStatus.Quarantined), nameof(SourceStatus.Retired)];

    private sealed class Row
    {
        public DateTime? CreatedAt { get; set; }
        public DateTime? LatestModerationAt { get; set; }
        public DateTime? LatestSourceRevocationAt { get; set; }
    }

    public async Task<GenerationRevocationInfo> GetAsync(string generation, CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        var row = await c.QuerySingleAsync<Row>(new CommandDefinition("""
            SELECT (SELECT p.CreatedAt FROM Publications p WHERE p.Generation = @generation) AS CreatedAt,
                   (SELECT MAX(m.At) FROM ModerationActions m WHERE m.Action IN @actions AND m.ReversedAt IS NULL) AS LatestModerationAt,
                   (SELECT MAX(s.UpdatedAt) FROM Sources s
                    WHERE s.RightsState IN @rights OR s.TrustState IN @trust OR s.Status IN @status) AS LatestSourceRevocationAt
            """, new { generation, actions = RevokingActions.ToArray(), rights = RevokedRights, trust = RevokedTrust, status = RevokedStatus },
            cancellationToken: ct));
        var latest = (Utc(row.LatestModerationAt), Utc(row.LatestSourceRevocationAt)) switch
        {
            ({ } m, { } s) => m > s ? m : s,
            (var m, var s) => m ?? s,
        };
        return new GenerationRevocationInfo(Utc(row.CreatedAt), latest);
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
/// manifest.json can finish fetching, and only if it was built after the latest revocation (listing takedown or
/// exclusion, or a source revoked, quarantined, blocked, disabled or retired).</item>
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

        if (info.CreatedAt is not { } created) return VersionedAccess.Denied;
        // A generation started at or before a takedown may contain the listing; only one built afterwards is safe.
        if (info.LatestRevocationAt is { } revoked && created <= revoked) return VersionedAccess.Denied;
        return new VersionedAccess(true, remaining);
    }

    private async Task<GenerationRevocationInfo> LookupAsync(string generation, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        if (_lookups.TryGetValue(generation, out var hit) && hit.Expires > now) return hit.Info;
        var info = await revocations!.GetAsync(generation, ct);
        if (_lookups.Count > 16) _lookups.Clear(); // only the previous generation is ever looked up
        _lookups[generation] = (now + LookupTtl, info);
        return info;
    }
}
