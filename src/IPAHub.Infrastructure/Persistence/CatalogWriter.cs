using Dapper;
using IPAHub.Application.Normalization;
using IPAHub.Application.Ports;
using IPAHub.Domain;
using MySqlConnector;

namespace IPAHub.Infrastructure.Persistence;

/// <summary>
/// Transactional upsert of one source observation (spec §6, §8). Idempotent: applying the same observation twice
/// changes nothing but LastSeenAt. Listings the source stopped listing get AbsentSince (not deleted); the reader keeps
/// publishing them for the grace period. Existing moderation decisions (Excluded, TakenDown) are never overwritten.
/// <para>Moderation sticks (spec §10, §11): a provenance row that is inserted or seen again gets the eligibility the
/// recorded moderation actions covering it imply (<see cref="ModerationReplay"/>), so a new version of a taken-down
/// application, variant or source is TakenDown, not Eligible.</para>
/// <para>Merges are followed (spec §8): an application is found by bundle id even when it was merged away, so a
/// merged application is never recreated. Its variants stay where they are (the bundle id they carry is the real one)
/// and the reader lists them under the merge target (<see cref="ApplicationMerges"/>), whose freshness is bumped.</para>
/// </summary>
public sealed class CatalogWriter(Db db) : ICatalogWriter
{
    public Task<ObservationResult> ApplyObservationAsync(SourceRecord source, IReadOnlyList<NormalizedListing> listings,
        DateTimeOffset observedAt, CancellationToken ct) =>
        db.InTransactionAsync((c, tx) => Apply(c, tx, source, listings, observedAt.UtcDateTime, ct), ct);

    private static async Task<ObservationResult> Apply(MySqlConnection c, MySqlTransaction tx, SourceRecord source,
        IReadOnlyList<NormalizedListing> listings, DateTime now, CancellationToken ct)
    {
        int newApps = 0, newVariants = 0, newVersions = 0, newLinks = 0, moderated = 0;
        var permitted = source.RightsState == RightsState.Permitted;
        var authoritative = source.TrustState == TrustState.PublisherVerified;
        var defaultEligibility = permitted ? Eligibility.Eligible : Eligibility.PendingReview;

        // Loaded once per observation, not per row: the merge graph and the moderation actions that can cover rows of
        // the applications this observation can land in (found by bundle id, merged ones included).
        var merges = await ApplicationMerges.LoadAsync(c, tx, ct);
        var moderation = await ModerationScope.LoadAsync(c, tx, source.Id,
            listings.Select(l => l.CanonicalBundleId).Distinct(StringComparer.Ordinal).ToList(), ct);

        foreach (var l in listings)
        {
            ct.ThrowIfCancellationRequested();
            long? developerId = null;
            if (l.Developer is not null && l.DeveloperKey is { Length: > 0 })
            {
                developerId = await c.ExecuteScalarAsync<long>(new CommandDefinition("""
                    INSERT INTO Developers (Name, NameKey, CreatedAt) VALUES (@Name, @Key, @now)
                    ON DUPLICATE KEY UPDATE Id = LAST_INSERT_ID(Id);
                    SELECT LAST_INSERT_ID();
                    """, new { Name = l.Developer, Key = l.DeveloperKey, now }, tx, cancellationToken: ct));
            }

            // Application: by bundle ID, merged applications included (a merge moves nothing, so re-creating the
            // merged one would duplicate its variants). When admins split one bundle ID into several applications, the
            // one that already owns this variant key wins; then one that is not merged away; then the oldest.
            var found = await c.QueryFirstOrDefaultAsync<FoundApp>(new CommandDefinition("""
                SELECT a.Id AS AppId, v.Id AS VariantId FROM Applications a
                LEFT JOIN Variants v ON v.ApplicationId = a.Id AND v.VariantKey = @VariantKey
                WHERE a.CanonicalBundleId = @Bundle
                ORDER BY (v.Id IS NOT NULL) DESC, (a.MergedIntoId IS NULL) DESC, a.Id
                LIMIT 1
                """, new { Bundle = l.CanonicalBundleId, l.VariantKey }, tx, cancellationToken: ct));

            long? appId = found?.AppId;
            // The application this listing is published under: the end of the merge chain (itself when not merged).
            long listedAppId;
            if (appId is null)
            {
                appId = await c.ExecuteScalarAsync<long>(new CommandDefinition("""
                    INSERT INTO Applications (CanonicalBundleId, DeveloperId, Name, Subtitle, Description, IconUrl, Category, CreatedAt, UpdatedAt)
                    VALUES (@Bundle, @DeveloperId, @Name, @Subtitle, @Description, @IconUrl, @Category, @now, @now);
                    SELECT LAST_INSERT_ID();
                    """, new
                {
                    Bundle = l.CanonicalBundleId,
                    DeveloperId = developerId,
                    l.Name,
                    l.Subtitle,
                    l.Description,
                    l.IconUrl,
                    Category = l.Category.ToString(),
                    now,
                }, tx, cancellationToken: ct));
                newApps++;
                listedAppId = appId.Value;
            }
            else
            {
                listedAppId = ApplicationMerges.Resolve(appId.Value, merges) ?? appId.Value;
                // Display precedence (spec §8): a publisher-verified source overwrites; others only fill gaps.
                await c.ExecuteAsync(new CommandDefinition("""
                    UPDATE Applications SET
                      DeveloperId = CASE WHEN @auth OR DeveloperId IS NULL THEN COALESCE(@DeveloperId, DeveloperId) ELSE DeveloperId END,
                      Name = CASE WHEN @auth THEN @Name ELSE Name END,
                      Subtitle = CASE WHEN @auth OR Subtitle IS NULL THEN COALESCE(@Subtitle, Subtitle) ELSE Subtitle END,
                      Description = CASE WHEN @auth OR Description IS NULL THEN COALESCE(@Description, Description) ELSE Description END,
                      IconUrl = CASE WHEN @auth OR IconUrl IS NULL THEN COALESCE(@IconUrl, IconUrl) ELSE IconUrl END,
                      Category = CASE WHEN CategoryLocked = 0 AND (Category = 'Unknown' OR @auth) AND @Category <> 'Unknown' THEN @Category ELSE Category END
                    WHERE Id = @appId
                    """, new
                {
                    auth = authoritative,
                    DeveloperId = developerId,
                    l.Name,
                    l.Subtitle,
                    l.Description,
                    l.IconUrl,
                    Category = l.Category.ToString(),
                    appId,
                }, tx, cancellationToken: ct));
            }

            // The lookup above already returned the variant when this application owns the key.
            var variantId = found?.VariantId;
            if (variantId is null)
            {
                variantId = await c.ExecuteScalarAsync<long>(new CommandDefinition("""
                    INSERT INTO Variants (ApplicationId, VariantKey, Label, ModificationType, ProvenanceState, CreatedAt, UpdatedAt)
                    VALUES (@appId, @VariantKey, @Label, @Mod, @Prov, @now, @now);
                    SELECT LAST_INSERT_ID();
                    """, new
                {
                    appId,
                    l.VariantKey,
                    Label = l.VariantLabel,
                    Mod = l.Modification.ToString(),
                    Prov = (authoritative ? ProvenanceState.PublisherClaimed : ProvenanceState.Unverified).ToString(),
                    now,
                }, tx, cancellationToken: ct));
                newVariants++;
            }
            else if (l.Modification != ModificationType.Unknown)
            {
                await c.ExecuteAsync(new CommandDefinition(
                    "UPDATE Variants SET ModificationType = @Mod, UpdatedAt = @now WHERE Id = @variantId AND ModificationType = 'Unknown'",
                    new { Mod = l.Modification.ToString(), now, variantId }, tx, cancellationToken: ct));
            }

            DateTime? latestRelease = null;
            var anyNew = false;
            foreach (var v in l.Versions)
            {
                var versionId = await c.ExecuteScalarAsync<long?>(new CommandDefinition(
                    "SELECT Id FROM Versions WHERE VariantId = @variantId AND VersionRaw = @VersionRaw AND BuildRaw = @BuildRaw",
                    new { variantId, v.VersionRaw, v.BuildRaw }, tx, cancellationToken: ct));
                if (versionId is null)
                {
                    versionId = await c.ExecuteScalarAsync<long>(new CommandDefinition("""
                        INSERT INTO Versions (VariantId, VersionRaw, BuildRaw, ReleaseDate, MinOS, Changelog, MetadataHash, FirstSeenAt, LastSeenAt)
                        VALUES (@variantId, @VersionRaw, @BuildRaw, @ReleaseDate, @MinOS, @Changelog, @MetadataHash, @now, @now);
                        SELECT LAST_INSERT_ID();
                        """, new
                    {
                        variantId,
                        v.VersionRaw,
                        v.BuildRaw,
                        ReleaseDate = v.ReleaseDate?.UtcDateTime,
                        v.MinOS,
                        v.Changelog,
                        v.MetadataHash,
                        now,
                    }, tx, cancellationToken: ct));
                    newVersions++;
                    anyNew = true;
                }
                else
                {
                    await c.ExecuteAsync(new CommandDefinition("""
                        UPDATE Versions SET LastSeenAt = @now,
                          ReleaseDate = COALESCE(ReleaseDate, @ReleaseDate), MinOS = COALESCE(MinOS, @MinOS),
                          Changelog = COALESCE(Changelog, @Changelog)
                        WHERE Id = @versionId
                        """, new { now, ReleaseDate = v.ReleaseDate?.UtcDateTime, v.MinOS, v.Changelog, versionId }, tx, cancellationToken: ct));
                }

                if (v.ReleaseDate is { } rd && (latestRelease is null || rd.UtcDateTime > latestRelease)) latestRelease = rd.UtcDateTime;

                // Moderation first: a recorded takedown/exclusion covering this row wins over the default and over
                // the PendingReview/Absent promotion; TakenDown is never downgraded to Excluded.
                var ext = l.ExternalEntryId ?? string.Empty;
                var imposed = moderation.Imposed(appId.Value, variantId.Value, versionId.Value);
                if (imposed is not null)
                {
                    var before = await c.ExecuteScalarAsync<string?>(new CommandDefinition(
                        "SELECT Eligibility FROM VersionSources WHERE VersionId = @versionId AND SourceId = @SourceId AND ExternalEntryId = @ext",
                        new { versionId, SourceId = source.Id, ext }, tx, cancellationToken: ct));
                    var after = before is null ? imposed.Value : ModerationReplay.Merge(EnumText.Parse<Eligibility>(before), imposed.Value);
                    if (before is not null && after.ToString() != before) moderated++;
                }

                await c.ExecuteAsync(new CommandDefinition("""
                    INSERT INTO VersionSources (VersionId, SourceId, ExternalEntryId, FirstSeenAt, LastSeenAt, AbsentSince, Eligibility, RawMetadata)
                    VALUES (@versionId, @SourceId, @Ext, @now, @now, NULL, @Elig, @Raw)
                    ON DUPLICATE KEY UPDATE LastSeenAt = @now, AbsentSince = NULL, RawMetadata = @Raw,
                      Eligibility = CASE
                        WHEN @imposed = 'TakenDown' THEN 'TakenDown'
                        WHEN @imposed = 'Excluded' AND Eligibility <> 'TakenDown' THEN 'Excluded'
                        WHEN Eligibility IN ('PendingReview','Absent') AND @permitted THEN 'Eligible'
                        WHEN Eligibility = 'Absent' THEN 'PendingReview'
                        ELSE Eligibility END
                    """, new
                {
                    versionId,
                    SourceId = source.Id,
                    Ext = ext,
                    now,
                    Elig = (imposed ?? defaultEligibility).ToString(),
                    Raw = l.RawJson,
                    permitted,
                    imposed = imposed?.ToString(),
                }, tx, cancellationToken: ct));

                var linkExisted = await c.ExecuteScalarAsync<long?>(new CommandDefinition(
                    "SELECT Id FROM DownloadLinks WHERE VersionId = @versionId AND SourceId = @SourceId AND UrlHash = @UrlHash",
                    new { versionId, SourceId = source.Id, UrlHash = v.DownloadUrlHash }, tx, cancellationToken: ct));
                if (linkExisted is null)
                {
                    await c.ExecuteAsync(new CommandDefinition("""
                        INSERT INTO DownloadLinks (VersionId, SourceId, Url, UrlHash, SizeBytes, Sha256Claimed, State, RightsState, NextCheckAt, FirstSeenAt, LastSeenAt)
                        VALUES (@versionId, @SourceId, @Url, @UrlHash, @SizeBytes, @Sha, 'Unknown', 'Unknown', @now, @now, @now)
                        """, new
                    {
                        versionId,
                        SourceId = source.Id,
                        Url = v.DownloadUrl,
                        UrlHash = v.DownloadUrlHash,
                        v.SizeBytes,
                        Sha = v.Sha256Claimed,
                        now,
                    }, tx, cancellationToken: ct));
                    newLinks++;
                    anyNew = true;
                }
                else
                {
                    await c.ExecuteAsync(new CommandDefinition("""
                        UPDATE DownloadLinks SET LastSeenAt = @now, SizeBytes = COALESCE(@SizeBytes, SizeBytes),
                          Sha256Claimed = COALESCE(@Sha, Sha256Claimed)
                        WHERE Id = @linkExisted
                        """, new { now, v.SizeBytes, Sha = v.Sha256Claimed, linkExisted }, tx, cancellationToken: ct));
                }
            }

            if (anyNew || latestRelease is not null)
            {
                // Freshness also moves the merge target, which is the application these listings are published under.
                await c.ExecuteAsync(new CommandDefinition("""
                    UPDATE Applications SET
                      LatestReleaseDate = CASE WHEN @latest IS NOT NULL AND (LatestReleaseDate IS NULL OR @latest > LatestReleaseDate) THEN @latest ELSE LatestReleaseDate END,
                      UpdatedAt = CASE WHEN @anyNew THEN @now ELSE UpdatedAt END
                    WHERE Id IN (@appId, @listedAppId)
                    """, new { latest = latestRelease, anyNew, now, appId, listedAppId }, tx, cancellationToken: ct));
            }

            if (l.Screenshots.Count > 0)
            {
                var has = await c.ExecuteScalarAsync<int>(new CommandDefinition(
                    "SELECT COUNT(*) FROM Screenshots WHERE ApplicationId = @appId", new { appId }, tx, cancellationToken: ct));
                if (has == 0)
                {
                    var order = 0;
                    foreach (var shot in l.Screenshots)
                        await c.ExecuteAsync(new CommandDefinition(
                            "INSERT INTO Screenshots (ApplicationId, Url, SortOrder, SourceId) VALUES (@appId, @shot, @order, @sid)",
                            new { appId, shot, order = order++, sid = source.Id }, tx, cancellationToken: ct));
                }
            }

            foreach (var tag in l.Tags)
            {
                var slug = TextNormalizer.NameKey(tag);
                if (slug.Length == 0) continue;
                if (slug.Length > 64) slug = slug[..64];
                var tagId = await c.ExecuteScalarAsync<int>(new CommandDefinition("""
                    INSERT INTO Tags (Slug, Name) VALUES (@slug, @tag) ON DUPLICATE KEY UPDATE Id = LAST_INSERT_ID(Id);
                    SELECT LAST_INSERT_ID();
                    """, new { slug, tag }, tx, cancellationToken: ct));
                await c.ExecuteAsync(new CommandDefinition(
                    "INSERT IGNORE INTO ApplicationTags (ApplicationId, TagId) VALUES (@appId, @tagId)",
                    new { appId, tagId }, tx, cancellationToken: ct));
            }
        }

        // Listings this source no longer lists: absent observation, not deletion (spec §8).
        var markedAbsent = await c.ExecuteAsync(new CommandDefinition("""
            UPDATE VersionSources SET AbsentSince = @now
            WHERE SourceId = @sid AND LastSeenAt < @now AND AbsentSince IS NULL
            """, new { sid = source.Id, now }, tx, cancellationToken: ct));

        // A moderation decision applied to a row seen again changes what is published, so it dirties the catalog too.
        var changed = newApps + newVariants + newVersions + newLinks + markedAbsent + moderated > 0;
        if (changed)
        {
            await c.ExecuteAsync(new CommandDefinition("""
                UPDATE CatalogState SET Revision = Revision + 1, DirtySince = COALESCE(DirtySince, @now), UpdatedAt = @now WHERE Id = 1
                """, new { now }, tx, cancellationToken: ct));
        }

        return new ObservationResult(listings.Count, newApps, newVariants, newVersions, newLinks, markedAbsent, changed);
    }

    private sealed class FoundApp
    {
        public long AppId { get; set; }
        public long? VariantId { get; set; }
    }
}

/// <summary>
/// Replays recorded moderation actions (spec §10) to decide the eligibility a provenance row must have. The actions
/// are those of <c>AdminCatalogService.ModerateAsync</c> (<c>exclude</c>, <c>include</c>, <c>takedown</c>,
/// <c>restore</c>) whose scope covers the row, in the order they were taken; each has the effect it had on the rows
/// that existed then (<c>AdminCatalogService.EligibilityChange</c>). A row that appears later therefore ends where the
/// rows that existed at the time ended: excluded or taken down, or back to normal after a later include/restore of a
/// narrower or broader scope. Takedown wins over exclusion; include never lifts a takedown (only restore does).
/// </summary>
public static class ModerationReplay
{
    public const string Exclude = "exclude";
    public const string Include = "include";
    public const string Takedown = "takedown";
    public const string Restore = "restore";

    /// <summary>The actions that matter: exclusions and takedowns that were not reversed, and every include/restore
    /// (they are never marked reversed themselves).</summary>
    public static readonly IReadOnlyList<string> Actions = [Exclude, Include, Takedown, Restore];

    /// <summary>The moderation state the actions leave: <see cref="Eligibility.Excluded"/>,
    /// <see cref="Eligibility.TakenDown"/>, or null when they leave the row to the normal rules.</summary>
    public static Eligibility? Replay(IEnumerable<(DateTime At, long Id, string Action)> actions)
    {
        Eligibility? state = null;
        foreach (var (_, _, action) in actions.OrderBy(a => a.At).ThenBy(a => a.Id))
        {
            state = action switch
            {
                Exclude when state != Eligibility.TakenDown => Eligibility.Excluded,
                Include when state == Eligibility.Excluded => null,
                Takedown => Eligibility.TakenDown,
                Restore when state == Eligibility.TakenDown => null,
                _ => state,
            };
        }

        return state;
    }

    /// <summary>The eligibility an existing row gets when <paramref name="imposed"/> applies to it: TakenDown always
    /// wins; Excluded replaces anything but TakenDown.</summary>
    public static Eligibility Merge(Eligibility current, Eligibility imposed) => imposed switch
    {
        Eligibility.TakenDown => Eligibility.TakenDown,
        Eligibility.Excluded when current != Eligibility.TakenDown => Eligibility.Excluded,
        _ => current,
    };
}

/// <summary>
/// The moderation actions that can cover rows of one observation, loaded once (not per row) and indexed by scope.
/// Scopes match the admin module exactly: <c>source</c> (Sources.Id), <c>application</c> (the variant's own
/// Applications.Id), <c>variant</c>, <c>version</c>, and <c>observation</c> (a DownloadLinks.Id, which stands for the
/// version-source pair of that link; only this source's links matter here).
/// </summary>
internal sealed class ModerationScope
{
    private const int Chunk = 1000;
    private readonly List<Entry> _source = [];
    private readonly Dictionary<long, List<Entry>> _application = [];
    private readonly Dictionary<long, List<Entry>> _variant = [];
    private readonly Dictionary<long, List<Entry>> _version = [];
    private readonly Dictionary<long, List<Entry>> _observation = [];

    private sealed class Entry
    {
        public long Id { get; set; }
        public DateTime At { get; set; }
        public string Action { get; set; } = "";
        public string TargetType { get; set; } = "";
        /// <summary>TargetId, except for an observation: the VersionId of its link.</summary>
        public long ScopeKey { get; set; }
    }

    public bool IsEmpty => _source.Count + _application.Count + _variant.Count + _version.Count + _observation.Count == 0;

    // Exclusions/takedowns count until reversed; include/restore are never marked reversed.
    private const string Active = "ma.Action IN @actions AND (ma.ReversedAt IS NULL OR ma.Action IN @lifting)";

    public static async Task<ModerationScope> LoadAsync(MySqlConnection c, MySqlTransaction tx, long sourceId, IReadOnlyList<string> bundles,
        CancellationToken ct)
    {
        var scope = new ModerationScope();
        var actions = ModerationReplay.Actions.ToArray();
        string[] lifting = [ModerationReplay.Include, ModerationReplay.Restore];

        scope.Add(await c.QueryAsync<Entry>(new CommandDefinition($"""
            SELECT ma.Id, ma.At, ma.Action, ma.TargetType, ma.TargetId AS ScopeKey FROM ModerationActions ma
            WHERE ma.TargetType = 'source' AND ma.TargetId = @sourceId AND {Active}
            """, new { sourceId, actions, lifting }, tx, cancellationToken: ct)));

        // Every application the observation's listings can land in has one of these bundle ids.
        var appIds = new List<long>();
        foreach (var chunk in bundles.Chunk(Chunk))
            appIds.AddRange(await c.QueryAsync<long>(new CommandDefinition(
                "SELECT Id FROM Applications WHERE CanonicalBundleId IN @chunk", new { chunk }, tx, cancellationToken: ct)));

        foreach (var apps in appIds.Distinct().Chunk(Chunk))
        {
            scope.Add(await c.QueryAsync<Entry>(new CommandDefinition($"""
                SELECT ma.Id, ma.At, ma.Action, ma.TargetType, ma.TargetId AS ScopeKey FROM ModerationActions ma
                WHERE ma.TargetType = 'application' AND ma.TargetId IN @apps AND {Active}
                UNION ALL
                SELECT ma.Id, ma.At, ma.Action, ma.TargetType, ma.TargetId FROM ModerationActions ma
                JOIN Variants v ON v.Id = ma.TargetId
                WHERE ma.TargetType = 'variant' AND v.ApplicationId IN @apps AND {Active}
                UNION ALL
                SELECT ma.Id, ma.At, ma.Action, ma.TargetType, ma.TargetId FROM ModerationActions ma
                JOIN Versions ver ON ver.Id = ma.TargetId JOIN Variants v ON v.Id = ver.VariantId
                WHERE ma.TargetType = 'version' AND v.ApplicationId IN @apps AND {Active}
                UNION ALL
                SELECT ma.Id, ma.At, ma.Action, ma.TargetType, l.VersionId FROM ModerationActions ma
                JOIN DownloadLinks l ON l.Id = ma.TargetId JOIN Versions ver ON ver.Id = l.VersionId JOIN Variants v ON v.Id = ver.VariantId
                WHERE ma.TargetType = 'observation' AND l.SourceId = @sourceId AND v.ApplicationId IN @apps AND {Active}
                """, new { apps, sourceId, actions, lifting }, tx, cancellationToken: ct)));
        }

        return scope;
    }

    private void Add(IEnumerable<Entry> entries)
    {
        foreach (var e in entries)
        {
            var map = e.TargetType switch
            {
                "source" => null,
                "application" => _application,
                "variant" => _variant,
                "version" => _version,
                "observation" => _observation,
                _ => throw new InvalidOperationException($"Unexpected moderation target type '{e.TargetType}'."),
            };
            if (map is null) _source.Add(e);
            else (map.TryGetValue(e.ScopeKey, out var list) ? list : map[e.ScopeKey] = []).Add(e);
        }
    }

    /// <summary>The moderation state imposed on this source's row for the version, or null.</summary>
    public Eligibility? Imposed(long applicationId, long variantId, long versionId)
    {
        if (IsEmpty) return null;
        IEnumerable<Entry> covering = _source;
        if (_application.TryGetValue(applicationId, out var a)) covering = covering.Concat(a);
        if (_variant.TryGetValue(variantId, out var v)) covering = covering.Concat(v);
        if (_version.TryGetValue(versionId, out var ver)) covering = covering.Concat(ver);
        if (_observation.TryGetValue(versionId, out var o)) covering = covering.Concat(o);
        // The same action can arrive twice (an observation on two links of one version is two actions, never one twice).
        return ModerationReplay.Replay(covering.DistinctBy(e => e.Id).Select(e => (e.At, e.Id, e.Action)));
    }
}
