using Dapper;
using IPAHub.Application.Ports;
using IPAHub.Application.Publication;
using IPAHub.Domain;
using Microsoft.Extensions.Options;
using MySqlConnector;

namespace IPAHub.Infrastructure.Persistence;

public sealed class CatalogOptions
{
    public const string Section = "Catalog";
    /// <summary>How long a listing stays published after its source stopped listing it (spec §8 grace period).</summary>
    public int AbsentGraceDays { get; set; } = 7;
    /// <summary>Versions per listing kept in exports.</summary>
    public int MaxVersionsPerListing { get; set; } = 25;
}

/// <summary>
/// Application merges (spec §8: reversible manual merge). A merge only records <c>Applications.MergedIntoId</c>; nothing
/// moves. A merged application is never listed itself, but its variants are listed under the application at the end
/// of its merge chain. The admin module refuses chained merges, so real chains have one hop; longer chains (up to
/// <see cref="MaxDepth"/> hops) are still followed, and a cycle or a longer chain resolves to nothing (hidden).
/// <see cref="ReadModels.PublishedFilter"/> applies the same rule in SQL.
/// </summary>
public static class ApplicationMerges
{
    /// <summary>Most merge hops followed from an application to the one it is listed under.</summary>
    public const int MaxDepth = 3;

    /// <summary>The application <paramref name="applicationId"/>'s listings are published under: itself when it is
    /// not merged, otherwise the end of its merge chain; null when the chain is cyclic or longer than
    /// <see cref="MaxDepth"/>.</summary>
    public static long? Resolve(long applicationId, IReadOnlyDictionary<long, long> mergedInto)
    {
        var current = applicationId;
        for (var hops = 0; hops <= MaxDepth; hops++)
        {
            if (!mergedInto.TryGetValue(current, out var next)) return current;
            current = next;
        }

        return null;
    }

    /// <summary>Every merged application and the one it is merged into (Id → MergedIntoId). Small: merges are
    /// manual decisions.</summary>
    public static async Task<IReadOnlyDictionary<long, long>> LoadAsync(MySqlConnection c, MySqlTransaction? tx, CancellationToken ct) =>
        (await c.QueryAsync<(long Id, long MergedIntoId)>(new CommandDefinition(
            "SELECT Id, MergedIntoId FROM Applications WHERE MergedIntoId IS NOT NULL", transaction: tx, cancellationToken: ct)))
        .ToDictionary(r => r.Id, r => r.MergedIntoId);
}

/// <summary>
/// Loads every publishable listing in one REPEATABLE READ transaction so all exports of a publication come from one
/// consistent catalog revision (spec §11). Eligibility is enforced in SQL and re-checked with
/// <see cref="PublicationPolicy"/> in code. Variants of a merged application are listed under its merge target
/// (<see cref="ApplicationMerges"/>) with the target's display metadata and their own bundle id.
/// <para>Retired download links (<c>DownloadLinks.RetiredAt</c>: the source still lists the version but no longer this
/// URL) are never published. Display metadata is published only from a publishable source: when the application's
/// <c>DisplaySourceId</c> is no longer publishable, its subtitle, description and icon are left out (null is unknown,
/// spec §8) until a publishable source supplies them; screenshots are published only from a source that publishes a
/// listing of the application (rows without a source were not written by ingestion and are kept).</para>
/// </summary>
public sealed class CatalogReader(Db db, IOptions<CatalogOptions> options, TimeProvider? clock = null) : ICatalogReader, ICatalogState
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    private sealed class Row
    {
        public long AppId { get; set; }
        public string AppName { get; set; } = "";
        public string Bundle { get; set; } = "";
        public string? Subtitle { get; set; }
        public string? Description { get; set; }
        public string? IconUrl { get; set; }
        public string Category { get; set; } = "";
        public DateTime AppUpdatedAt { get; set; }
        public string? Developer { get; set; }
        public long? MergedIntoId { get; set; }
        public long? DisplaySourceId { get; set; }
        public string? DisplayStatus { get; set; }
        public string? DisplayTrust { get; set; }
        public string? DisplayRights { get; set; }
        public long VariantId { get; set; }
        public string VariantKey { get; set; } = "";
        public string VariantLabel { get; set; } = "";
        public string Modification { get; set; } = "";
        public string Provenance { get; set; } = "";
        public long VersionId { get; set; }
        public string VersionRaw { get; set; } = "";
        public string BuildRaw { get; set; } = "";
        public DateTime? ReleaseDate { get; set; }
        public string? MinOS { get; set; }
        public string? Changelog { get; set; }
        public DateTime FirstSeenAt { get; set; }
        public string Url { get; set; } = "";
        public long? SizeBytes { get; set; }
        public string? Sha256 { get; set; }
        public string LinkState { get; set; } = "";
        public string LinkRights { get; set; } = "";
        public long SourceId { get; set; }
        public string SourceTrust { get; set; } = "";
        public string SourceStatus { get; set; } = "";
        public string SourceRights { get; set; } = "";
        public string Eligibility { get; set; } = "";
        public decimal? SourceScore { get; set; }

        /// <summary>The display metadata may be published: its provider is unknown (written before providers were
        /// recorded) or a source that is publishable now. A deleted provider is not.</summary>
        public bool DisplayPublishable => DisplaySourceId is null
            || DisplayStatus is not null && PublicationPolicy.SourceIsPublishable(EnumText.Parse<SourceStatus>(DisplayStatus),
                EnumText.Parse<TrustState>(DisplayTrust), EnumText.Parse<RightsState>(DisplayRights));
    }

    private const string DisplayColumns =
        "a.DisplaySourceId, ds.Status AS DisplayStatus, ds.TrustState AS DisplayTrust, ds.RightsState AS DisplayRights";

    public async Task<CatalogSnapshot> LoadSnapshotAsync(DateTimeOffset now, CancellationToken ct)
    {
        var grace = now.UtcDateTime.AddDays(-options.Value.AbsentGraceDays);
        var maxVersions = Math.Max(1, options.Value.MaxVersionsPerListing);
        await using var c = await db.OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);

        var revision = await c.ExecuteScalarAsync<long>(new CommandDefinition("SELECT Revision FROM CatalogState WHERE Id = 1", transaction: tx, cancellationToken: ct));

        var rows = await c.QueryAsync<Row>(new CommandDefinition($"""
            SELECT a.Id AS AppId, a.Name AS AppName, a.CanonicalBundleId AS Bundle, a.Subtitle, a.Description, a.IconUrl, a.Category,
                   a.UpdatedAt AS AppUpdatedAt, d.Name AS Developer, a.MergedIntoId, {DisplayColumns},
                   v.Id AS VariantId, v.VariantKey, v.Label AS VariantLabel, v.ModificationType AS Modification, v.ProvenanceState AS Provenance,
                   ver.Id AS VersionId, ver.VersionRaw, ver.BuildRaw, ver.ReleaseDate, ver.MinOS, ver.Changelog, ver.FirstSeenAt,
                   l.Url, l.SizeBytes, COALESCE(l.Sha256Observed, l.Sha256Claimed) AS Sha256, l.State AS LinkState, l.RightsState AS LinkRights,
                   s.Id AS SourceId, s.TrustState AS SourceTrust, s.Status AS SourceStatus, s.RightsState AS SourceRights,
                   vs.Eligibility, s.QualityScore AS SourceScore
            FROM Versions ver
            JOIN Variants v ON v.Id = ver.VariantId
            JOIN Applications a ON a.Id = v.ApplicationId
            LEFT JOIN Developers d ON d.Id = a.DeveloperId
            LEFT JOIN Sources ds ON ds.Id = a.DisplaySourceId
            JOIN VersionSources vs ON vs.VersionId = ver.Id
            JOIN Sources s ON s.Id = vs.SourceId
            JOIN DownloadLinks l ON l.VersionId = ver.Id AND l.SourceId = vs.SourceId
            WHERE s.Status IN ('Active','Degraded','Offline')
              AND s.TrustState IN ('Unreviewed','PublisherVerified','CommunityReviewed')
              AND s.RightsState = 'Permitted'
              AND vs.Eligibility = 'Eligible'
              AND (vs.AbsentSince IS NULL OR vs.AbsentSince > @grace)
              AND l.State NOT IN ('Blocked','Expired')
              AND l.RightsState IN ('Permitted','Unknown')
              AND l.RetiredAt IS NULL
            """, new { grace }, tx, commandTimeout: 600, cancellationToken: ct));

        var publishable = rows
            .Where(r => PublicationPolicy.SourceIsPublishable(EnumText.Parse<SourceStatus>(r.SourceStatus), EnumText.Parse<TrustState>(r.SourceTrust),
                            EnumText.Parse<RightsState>(r.SourceRights))
                        && PublicationPolicy.ListingIsPublishable(EnumText.Parse<Eligibility>(r.Eligibility), EnumText.Parse<RightsState>(r.LinkRights),
                            EnumText.Parse<LinkState>(r.LinkState)))
            .ToList();

        // Merged applications: their variants are listed under the merge target, which supplies the display metadata.
        var merges = publishable.Any(r => r.MergedIntoId is not null)
            ? await ApplicationMerges.LoadAsync(c, tx, ct)
            : new Dictionary<long, long>();
        var listedUnder = new Dictionary<long, long?>();
        long? ListedUnder(Row r) => r.MergedIntoId is null ? r.AppId
            : listedUnder.TryGetValue(r.AppId, out var t) ? t : listedUnder[r.AppId] = ApplicationMerges.Resolve(r.AppId, merges);

        var targets = new Dictionary<long, Row>();
        foreach (var r in publishable.Where(r => r.MergedIntoId is null)) targets.TryAdd(r.AppId, r);
        var missing = publishable.Select(ListedUnder).OfType<long>().Where(id => !targets.ContainsKey(id)).Distinct().ToArray();
        foreach (var chunk in missing.Chunk(5000))
        {
            foreach (var t in await c.QueryAsync<Row>(new CommandDefinition($"""
                         SELECT a.Id AS AppId, a.Name AS AppName, a.CanonicalBundleId AS Bundle, a.Subtitle, a.Description, a.IconUrl, a.Category,
                                a.UpdatedAt AS AppUpdatedAt, d.Name AS Developer, a.MergedIntoId, {DisplayColumns}
                         FROM Applications a LEFT JOIN Developers d ON d.Id = a.DeveloperId LEFT JOIN Sources ds ON ds.Id = a.DisplaySourceId
                         WHERE a.Id IN @ids AND a.MergedIntoId IS NULL
                         """, new { ids = chunk }, tx, cancellationToken: ct)))
                targets[t.AppId] = t;
        }

        var apps = new List<ExportApp>();
        foreach (var listing in publishable
                     .Select(r => (Row: r, Target: ListedUnder(r)))
                     .Where(x => x.Target is { } t && targets.ContainsKey(t))
                     .GroupBy(x => (Target: x.Target!.Value, x.Row.VariantId), x => x.Row))
        {
            var first = listing.First();
            var target = targets[listing.Key.Target];
            // One link per version: prefer known-available, then a publisher-verified source, then the lowest source id.
            var versions = listing
                .GroupBy(r => r.VersionId)
                .Select(g => g.OrderBy(r => r.LinkState == nameof(LinkState.Available) ? 0 : 1)
                    .ThenBy(r => r.SourceTrust == nameof(TrustState.PublisherVerified) ? 0 : 1)
                    .ThenBy(r => r.SourceId).First())
                .OrderByDescending(r => r.ReleaseDate ?? r.FirstSeenAt)
                .ThenByDescending(r => r.VersionRaw, VersionOrdering.Instance)
                .ThenByDescending(r => r.VersionId)
                .Take(maxVersions)
                .Select(r => new ExportVersion(r.VersionId, r.VersionRaw, r.BuildRaw.Length == 0 ? null : r.BuildRaw,
                    r.ReleaseDate is { } d ? new DateTimeOffset(DateTime.SpecifyKind(d, DateTimeKind.Utc)) : null,
                    r.Url, r.SizeBytes, r.MinOS, r.Sha256, r.Changelog, r.SourceId))
                .ToList();
            if (versions.Count == 0) continue;

            var trusts = listing.Select(r => EnumText.Parse<TrustState>(r.SourceTrust)).Distinct().ToList();
            var provenance = EnumText.Parse<ProvenanceState>(first.Provenance);
            var updatedAt = first.AppUpdatedAt > target.AppUpdatedAt ? first.AppUpdatedAt : target.AppUpdatedAt;
            var displayOk = target.DisplayPublishable;
            apps.Add(new ExportApp
            {
                ApplicationId = target.AppId,
                VariantId = first.VariantId,
                Name = target.AppName,
                // The variant's own bundle id: it is what the listed builds carry, even under a merge target.
                BundleId = first.Bundle,
                Developer = target.Developer,
                Subtitle = displayOk ? target.Subtitle : null,
                Description = displayOk ? target.Description : null,
                IconUrl = displayOk ? target.IconUrl : null,
                Category = EnumText.Parse<AppCategory>(target.Category),
                VariantKey = first.VariantKey,
                VariantLabel = first.VariantLabel,
                Modification = EnumText.Parse<ModificationType>(first.Modification),
                Provenance = provenance,
                Verified = trusts.Any(t => PublicationPolicy.IsVerified(t, provenance)),
                QualityScore = listing.Max(r => r.SourceScore) is { } q ? (double)q : null,
                SourceIds = listing.Select(r => r.SourceId).Distinct().Order().ToList(),
                Versions = versions,
                UpdatedAt = new DateTimeOffset(DateTime.SpecifyKind(updatedAt, DateTimeKind.Utc)),
            });
        }

        var appIds = apps.Select(a => a.ApplicationId).Distinct().ToArray();
        if (appIds.Length > 0)
        {
            var shots = new Dictionary<long, List<string>>();
            var tags = new Dictionary<long, List<string>>();
            // Sources publishing a listing of each listed application: screenshots from any other source stay private.
            var publishing = apps.GroupBy(a => a.ApplicationId).ToDictionary(g => g.Key, g => g.SelectMany(a => a.SourceIds).ToHashSet());
            foreach (var chunk in appIds.Chunk(5000))
            {
                foreach (var (appId, url, shotSource) in await c.QueryAsync<(long, string, long?)>(new CommandDefinition(
                             "SELECT ApplicationId, Url, SourceId FROM Screenshots WHERE ApplicationId IN @ids ORDER BY ApplicationId, SortOrder, Id",
                             new { ids = chunk }, tx, cancellationToken: ct)))
                {
                    if (shotSource is { } sid && !publishing[appId].Contains(sid)) continue;
                    (shots.TryGetValue(appId, out var l) ? l : shots[appId] = []).Add(url);
                }

                foreach (var (appId, name) in await c.QueryAsync<(long, string)>(new CommandDefinition(
                             "SELECT at.ApplicationId, t.Name FROM ApplicationTags at JOIN Tags t ON t.Id = at.TagId WHERE at.ApplicationId IN @ids ORDER BY t.Slug",
                             new { ids = chunk }, tx, cancellationToken: ct)))
                    (tags.TryGetValue(appId, out var l) ? l : tags[appId] = []).Add(name);
            }

            for (var i = 0; i < apps.Count; i++)
            {
                var a = apps[i];
                apps[i] = a with
                {
                    Screenshots = shots.TryGetValue(a.ApplicationId, out var s) ? s : [],
                    Tags = tags.TryGetValue(a.ApplicationId, out var t) ? t : [],
                };
            }
        }

        var sources = (await c.QueryAsync<SourceRepository.Row>(new CommandDefinition($"""
            SELECT {SourceRepository.Columns} FROM Sources
            WHERE Status IN ('Active','Degraded','Offline') AND TrustState IN ('Unreviewed','PublisherVerified','CommunityReviewed') AND RightsState = 'Permitted'
            ORDER BY Id
            """, transaction: tx, cancellationToken: ct)))
            .Select(r => r.ToRecord())
            .Select(s => new ExportSource(s.Id, s.Name, s.CanonicalUrl, s.Format, s.Status, s.TrustState, s.LastSuccessAt, s.EntryCount, s.QualityScore))
            .ToList();

        await tx.CommitAsync(ct);
        return new CatalogSnapshot(revision, now, apps, sources);
    }

    public async Task<(long Revision, DateTimeOffset? DirtySince)> GetAsync(CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        var (rev, dirty) = await c.QuerySingleAsync<(long, DateTime?)>(new CommandDefinition(
            "SELECT Revision, DirtySince FROM CatalogState WHERE Id = 1", cancellationToken: ct));
        return (rev, SourceRepository.Utc(dirty));
    }

    public async Task MarkDirtyAsync(DateTimeOffset now, CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        await c.ExecuteAsync(new CommandDefinition(
            "UPDATE CatalogState SET Revision = Revision + 1, DirtySince = COALESCE(DirtySince, @now), UpdatedAt = @now WHERE Id = 1",
            new { now = now.UtcDateTime }, cancellationToken: ct));
    }

    /// <summary>
    /// Clears the dirty flag when nothing changed since <paramref name="publishedRevision"/>. When something changed
    /// while the publication ran, the catalog stays dirty but from now (the end of that publication), not from the
    /// first change before it: the scheduler then waits a full coalescing window again instead of starting the next
    /// publication immediately, so steady ingestion does not cause back-to-back full publications.
    /// </summary>
    public async Task ClearDirtyAsync(long publishedRevision, CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        await c.ExecuteAsync(new CommandDefinition("""
            UPDATE CatalogState SET DirtySince = CASE WHEN Revision = @publishedRevision THEN NULL ELSE GREATEST(DirtySince, @now) END
            WHERE Id = 1 AND DirtySince IS NOT NULL
            """, new { publishedRevision, now = _clock.GetUtcNow().UtcDateTime }, cancellationToken: ct));
    }
}
