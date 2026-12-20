using System.Text.Json;
using Dapper;
using IPAHub.Application.Ports;
using IPAHub.Application.Publication;
using IPAHub.Application.Publication.PrivateFeed;
using IPAHub.Domain;
using IPAHub.Infrastructure.ReadModels;
using Microsoft.Extensions.Options;

namespace IPAHub.Infrastructure.Persistence;

/// <summary>
/// What the private feed of one unlisted source exports (spec §10, design section 5): that source's own listings, read
/// from the live database (never the published snapshot) in one REPEATABLE READ transaction.
/// <list type="bullet">
/// <item>The source must be Unlisted and meet the rights rule at read time
/// (<see cref="PublicationPolicy.SourceMayServePrivateFeed"/>), else null.</item>
/// <item>Only rows of that source: its <c>VersionSources</c> and <c>DownloadLinks</c>, with the public listing rules
/// (Eligible, not absent past the grace period, link not Blocked/Expired/retired, link rights Permitted/Unknown, an Offline
/// source only within <see cref="CatalogOptions.OfflineFreshnessDays"/>), checked in SQL and again with
/// <see cref="PublicationPolicy.ListingIsPublishable"/>.</item>
/// <item>Per variant the newest <see cref="CatalogOptions.MaxVersionsPerListing"/> versions (version, build, release date,
/// first seen, id), each with one of the source's own links (an Available one first, then the lowest id).</item>
/// <item>The source's own words first: the release date, minimum OS and changelog it stated for a version
/// (<c>VersionSources.Stated*</c>) and its own first-seen time; per variant the name, label, developer, subtitle,
/// description, icon, category, modification, screenshots and tags it stated (<c>SourceListingMetadata</c>, all or nothing:
/// a null there means the source states nothing). A variant with a stated row is the marker that the source has been
/// observed as Unlisted: its versions show only the <c>Stated*</c> values, field by field, so a null there is a null in
/// the feed and never what another source wrote to the shared <c>Versions</c> row. Without a stated row (right after a
/// Listed source was made Unlisted, before its forced refresh) the listing shows exactly what the public reader shows:
/// for its application subtitle, description and icon only from a publishable display source or this source, no
/// screenshots, no tags; for a version the shared release date, minimum OS and changelog only while the version is
/// published (<see cref="PublishedFilter.VersionPublished"/>), else none.</item>
/// <item>Merges are not followed: a listing stays under its own application.</item>
/// </list>
/// Nothing is cached. Every value is a parameter.
/// </summary>
public sealed class PrivateFeedReader(Db db, IOptions<CatalogOptions> options) : IPrivateFeedReader
{
    /// <summary>One listing row of the source: a version as the source lists it through one of its links. Short fields only.</summary>
    private sealed class Row
    {
        public long AppId { get; set; }
        public string Bundle { get; set; } = "";
        public long VariantId { get; set; }
        public string VariantKey { get; set; } = "";
        public string VariantLabel { get; set; } = "";
        public string Modification { get; set; } = "";
        public string Provenance { get; set; } = "";
        public long VersionId { get; set; }
        public string VersionRaw { get; set; } = "";
        public string BuildRaw { get; set; } = "";
        public DateTime? StatedReleaseDate { get; set; }
        public string? StatedMinOS { get; set; }
        public DateTime? SharedReleaseDate { get; set; }
        public string? SharedMinOS { get; set; }
        /// <summary>1 when the shared Versions fields may be shown: the variant has no stated row and the version is published.</summary>
        public long SharedShown { get; set; }
        public DateTime? ReleaseDate { get; private set; }
        public string? MinOS { get; private set; }
        public DateTime FirstSeenAt { get; set; }
        public string ExternalEntryId { get; set; } = "";
        public string Eligibility { get; set; } = "";
        public long LinkId { get; set; }
        public string Url { get; set; } = "";
        public long? SizeBytes { get; set; }
        public string? Sha256 { get; set; }
        public string LinkState { get; set; } = "";
        public string LinkRights { get; set; } = "";

        /// <summary>The release date and minimum OS the feed shows: what the source stated, else the shared value where
        /// <see cref="SharedShown"/> allows it.</summary>
        public Row Resolve()
        {
            ReleaseDate = StatedReleaseDate ?? (SharedShown != 0 ? SharedReleaseDate : null);
            MinOS = StatedMinOS ?? (SharedShown != 0 ? SharedMinOS : null);
            return this;
        }
    }

    /// <summary>One version of the source: the provenance row it is read from (stated values, first seen) and its link,
    /// chosen independently (a source may list one version under several entry ids and through several links).</summary>
    private sealed class Pick(Row entry, Row link)
    {
        public Row Entry { get; set; } = entry;
        public Row Link { get; set; } = link;
    }

    private sealed class Stated
    {
        public long VariantId { get; set; }
        public string Name { get; set; } = "";
        public string VariantLabel { get; set; } = "";
        public string? Developer { get; set; }
        public string? Subtitle { get; set; }
        public string? Description { get; set; }
        public string? IconUrl { get; set; }
        public string Category { get; set; } = "";
        public string ModificationType { get; set; } = "";
        public string? ScreenshotsJson { get; set; }
        public string? TagsJson { get; set; }
    }

    private sealed class Shared
    {
        public long AppId { get; set; }
        public string AppName { get; set; } = "";
        public string? Subtitle { get; set; }
        public string? Description { get; set; }
        public string? IconUrl { get; set; }
        public string Category { get; set; } = "";
        public string? Developer { get; set; }
        public long? DisplaySourceId { get; set; }
        public string? DisplayStatus { get; set; }
        public string? DisplayTrust { get; set; }
        public string? DisplayRights { get; set; }
        public string? DisplayVisibility { get; set; }

        /// <summary>The rule of the public reader (unknown provider or a publishable one), plus this source itself.</summary>
        public bool DisplayShown(long sourceId) => DisplaySourceId is null || DisplaySourceId == sourceId
            || DisplayStatus is not null && PublicationPolicy.SourceIsPublishable(EnumText.Parse<SourceStatus>(DisplayStatus),
                EnumText.Parse<TrustState>(DisplayTrust), EnumText.Parse<RightsState>(DisplayRights),
                SourceVisibilityText.Parse(DisplayVisibility));
    }

    private sealed class ChangelogRow
    {
        public long VersionId { get; set; }
        public string ExternalEntryId { get; set; } = "";
        public string? StatedChangelog { get; set; }
        public string? Changelog { get; set; }
    }

    public async Task<PrivateFeedCatalog?> LoadAsync(long sourceId, DateTimeOffset now, CancellationToken ct)
    {
        var o = options.Value;
        var grace = now.UtcDateTime.AddDays(-o.AbsentGraceDays);
        var offlineCutoff = o.OfflineCutoff(now);
        var maxVersions = Math.Max(1, o.MaxVersionsPerListing);
        await using var c = await db.OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);

        var sourceRow = await c.QuerySingleOrDefaultAsync<SourceRepository.Row>(new CommandDefinition(
            $"SELECT {SourceRepository.Columns} FROM Sources WHERE Id = @sourceId", new { sourceId }, tx, cancellationToken: ct));
        if (sourceRow is null) return null;
        var source = sourceRow.ToRecord();
        if (!PublicationPolicy.SourceMayServePrivateFeed(source.Status, source.TrustState, source.RightsState, source.Visibility)) return null;

        var revision = await c.ExecuteScalarAsync<long>(new CommandDefinition(
            "SELECT Revision FROM CatalogState WHERE Id = 1", transaction: tx, cancellationToken: ct));

        // Per version: the provenance row and the link, each chosen deterministically. Streamed; only the picks are kept.
        var picks = new Dictionary<long, Pick>();
        await foreach (var r in c.QueryUnbufferedAsync<Row>($"""
                           SELECT a.Id AS AppId, a.CanonicalBundleId AS Bundle,
                                  v.Id AS VariantId, v.VariantKey, v.Label AS VariantLabel, v.ModificationType AS Modification, v.ProvenanceState AS Provenance,
                                  ver.Id AS VersionId, ver.VersionRaw, ver.BuildRaw,
                                  vs.StatedReleaseDate, vs.StatedMinOS, ver.ReleaseDate AS SharedReleaseDate, ver.MinOS AS SharedMinOS,
                                  (m.VariantId IS NULL AND {PublishedFilter.VersionPublished("ver")}) AS SharedShown,
                                  vs.FirstSeenAt, vs.ExternalEntryId, vs.Eligibility,
                                  l.Id AS LinkId, l.Url, l.SizeBytes, COALESCE(l.Sha256Observed, l.Sha256Claimed) AS Sha256,
                                  l.State AS LinkState, l.RightsState AS LinkRights
                           FROM VersionSources vs
                           JOIN Sources s ON s.Id = vs.SourceId
                           JOIN Versions ver ON ver.Id = vs.VersionId
                           JOIN Variants v ON v.Id = ver.VariantId
                           JOIN Applications a ON a.Id = v.ApplicationId
                           JOIN DownloadLinks l ON l.VersionId = vs.VersionId AND l.SourceId = @sourceId
                           LEFT JOIN SourceListingMetadata m ON m.SourceId = @sourceId AND m.VariantId = v.Id
                           WHERE vs.SourceId = @sourceId
                             AND {CatalogReader.OfflineFresh("s")}
                             AND vs.Eligibility = 'Eligible'
                             AND (vs.AbsentSince IS NULL OR vs.AbsentSince > @grace)
                             AND l.State NOT IN ('Blocked','Expired')
                             AND l.RightsState IN ('Permitted','Unknown')
                             AND l.RetiredAt IS NULL
                           """, new { sourceId, grace, offlineCutoff }, tx, commandTimeout: 600).WithCancellation(ct))
        {
            r.Resolve();
            if (!PublicationPolicy.ListingIsPublishable(EnumText.Parse<Eligibility>(r.Eligibility), EnumText.Parse<RightsState>(r.LinkRights),
                    EnumText.Parse<LinkState>(r.LinkState)))
                continue;

            if (!picks.TryGetValue(r.VersionId, out var pick))
            {
                picks[r.VersionId] = new Pick(r, r);
                continue;
            }

            if (CompareEntry(r, pick.Entry) < 0) pick.Entry = r;
            if (CompareLink(r, pick.Link) < 0) pick.Link = r;
        }

        // The newest versions of each variant.
        var listings = picks.Values
            .GroupBy(p => p.Entry.VariantId)
            .Select(g =>
            {
                var versions = g.ToList();
                versions.Sort((x, y) => CompareNewest(y.Entry, x.Entry));
                return versions.Take(maxVersions).ToList();
            })
            .ToList();

        var variantIds = listings.Select(l => l[0].Entry.VariantId).Distinct().Order().ToArray();
        var stated = new Dictionary<long, Stated>();
        foreach (var chunk in variantIds.Chunk(5000))
        {
            foreach (var m in await c.QueryAsync<Stated>(new CommandDefinition("""
                         SELECT VariantId, Name, VariantLabel, Developer, Subtitle, Description, IconUrl, Category, ModificationType,
                                ScreenshotsJson, TagsJson
                         FROM SourceListingMetadata WHERE SourceId = @sourceId AND VariantId IN @ids
                         """, new { sourceId, ids = chunk }, tx, cancellationToken: ct)))
                stated[m.VariantId] = m;
        }

        // Shared display rows only for listings the source has stated nothing about yet.
        var sharedIds = listings.Where(l => !stated.ContainsKey(l[0].Entry.VariantId)).Select(l => l[0].Entry.AppId).Distinct().Order().ToArray();
        var shared = new Dictionary<long, Shared>();
        foreach (var chunk in sharedIds.Chunk(5000))
        {
            foreach (var a in await c.QueryAsync<Shared>(new CommandDefinition("""
                         SELECT a.Id AS AppId, a.Name AS AppName, a.Subtitle, a.Description, a.IconUrl, a.Category, d.Name AS Developer,
                                a.DisplaySourceId, ds.Status AS DisplayStatus, ds.TrustState AS DisplayTrust, ds.RightsState AS DisplayRights,
                                ds.Visibility AS DisplayVisibility
                         FROM Applications a LEFT JOIN Developers d ON d.Id = a.DeveloperId LEFT JOIN Sources ds ON ds.Id = a.DisplaySourceId
                         WHERE a.Id IN @ids
                         """, new { ids = chunk }, tx, cancellationToken: ct)))
                shared[a.AppId] = a;
        }

        // Changelogs (long text) only for the kept versions: the one the source stated on the chosen row, else the shared one
        // where the chosen row allows it (the rule of the release date and minimum OS).
        var chosenEntry = listings.SelectMany(l => l).ToDictionary(p => p.Entry.VersionId, p => p.Entry);
        var changelogs = new Dictionary<long, string>();
        foreach (var chunk in chosenEntry.Keys.Order().Chunk(5000))
        {
            foreach (var row in await c.QueryAsync<ChangelogRow>(new CommandDefinition("""
                         SELECT vs.VersionId, vs.ExternalEntryId, vs.StatedChangelog, ver.Changelog
                         FROM VersionSources vs JOIN Versions ver ON ver.Id = vs.VersionId
                         WHERE vs.SourceId = @sourceId AND vs.VersionId IN @ids
                         """, new { sourceId, ids = chunk }, tx, cancellationToken: ct)))
            {
                var entry = chosenEntry[row.VersionId];
                if (!string.Equals(entry.ExternalEntryId, row.ExternalEntryId, StringComparison.Ordinal)) continue;
                if ((row.StatedChangelog ?? (entry.SharedShown != 0 ? row.Changelog : null)) is { } text) changelogs[row.VersionId] = text;
            }
        }

        await tx.CommitAsync(ct);

        ExportVersion ToExport(Pick p) => new(p.Entry.VersionId, p.Entry.VersionRaw, p.Entry.BuildRaw.Length == 0 ? null : p.Entry.BuildRaw,
            p.Entry.ReleaseDate is { } d ? Utc(d) : null, p.Link.Url, p.Link.SizeBytes, p.Entry.MinOS, p.Link.Sha256,
            changelogs.GetValueOrDefault(p.Entry.VersionId), sourceId, Utc(p.Entry.FirstSeenAt));

        var apps = new List<ExportApp>(listings.Count);
        foreach (var versions in listings)
        {
            var first = versions[0].Entry;
            var app = new ExportApp
            {
                ApplicationId = first.AppId,
                VariantId = first.VariantId,
                Name = first.Bundle,
                BundleId = first.Bundle,
                VariantKey = first.VariantKey,
                VariantLabel = first.VariantLabel,
                Modification = EnumText.Parse<ModificationType>(first.Modification),
                Provenance = EnumText.Parse<ProvenanceState>(first.Provenance),
                Verified = false,
                VerifiedVersions = null,
                VerifiedUpdatedAt = null,
                QualityScore = source.QualityScore,
                SourceIds = [sourceId],
                Versions = versions.Select(ToExport).ToList(),
                UpdatedAt = Utc(versions.Max(p => p.Entry.ReleaseDate ?? p.Entry.FirstSeenAt)),
            };

            if (stated.TryGetValue(first.VariantId, out var m))
            {
                app = app with
                {
                    Name = m.Name,
                    VariantLabel = m.VariantLabel,
                    Developer = m.Developer,
                    Subtitle = m.Subtitle,
                    Description = m.Description,
                    IconUrl = m.IconUrl,
                    Category = EnumText.Parse<AppCategory>(m.Category),
                    Modification = EnumText.Parse<ModificationType>(m.ModificationType),
                    Screenshots = JsonStrings(m.ScreenshotsJson),
                    Tags = JsonStrings(m.TagsJson),
                };
            }
            else if (shared.TryGetValue(first.AppId, out var a))
            {
                var shown = a.DisplayShown(sourceId);
                app = app with
                {
                    Name = a.AppName,
                    Developer = a.Developer,
                    Subtitle = shown ? a.Subtitle : null,
                    Description = shown ? a.Description : null,
                    IconUrl = shown ? a.IconUrl : null,
                    Category = EnumText.Parse<AppCategory>(a.Category),
                };
            }

            apps.Add(app);
        }

        apps.Sort((x, y) =>
        {
            var c1 = StringComparer.OrdinalIgnoreCase.Compare(x.Name, y.Name);
            if (c1 != 0) return c1;
            c1 = x.ApplicationId.CompareTo(y.ApplicationId);
            return c1 != 0 ? c1 : x.VariantId.CompareTo(y.VariantId);
        });

        var sources = new List<ExportSource>
        {
            new(source.Id, source.Name, source.CanonicalUrl, source.Format, source.Status, source.TrustState, source.LastSuccessAt,
                source.EntryCount, source.QualityScore),
        };
        return new PrivateFeedCatalog(source, new CatalogSnapshot(revision, now, apps, sources));
    }

    /// <summary>
    /// The order of a listing's versions, newest first when sorted descending (the rule of the public reader): version
    /// (<see cref="VersionOrdering"/>), then build (an empty build is oldest), then release date (undated oldest), then first
    /// seen, then id. Positive when <paramref name="x"/> is newer.
    /// </summary>
    private static int CompareNewest(Row x, Row y)
    {
        var c = VersionOrdering.Instance.Compare(x.VersionRaw, y.VersionRaw);
        if (c != 0) return c;
        c = VersionOrdering.Instance.Compare(x.BuildRaw, y.BuildRaw);
        if (c != 0) return c;
        c = Nullable.Compare(x.ReleaseDate, y.ReleaseDate);
        if (c != 0) return c;
        c = x.FirstSeenAt.CompareTo(y.FirstSeenAt);
        return c != 0 ? c : x.VersionId.CompareTo(y.VersionId);
    }

    /// <summary>The provenance row a version is read from when the source lists it under several entry ids: the one it
    /// listed first, then the lowest entry id (ordinal). Negative when <paramref name="x"/> is preferred.</summary>
    private static int CompareEntry(Row x, Row y)
    {
        var c = x.FirstSeenAt.CompareTo(y.FirstSeenAt);
        return c != 0 ? c : string.CompareOrdinal(x.ExternalEntryId, y.ExternalEntryId);
    }

    /// <summary>One link per version: known-available first, then the lowest link id. Negative when <paramref name="x"/>
    /// is the better link.</summary>
    private static int CompareLink(Row x, Row y)
    {
        var c = Rank(x.LinkState).CompareTo(Rank(y.LinkState));
        return c != 0 ? c : x.LinkId.CompareTo(y.LinkId);

        static int Rank(string state) => state == nameof(LinkState.Available) ? 0 : 1;
    }

    /// <summary>The strings of a JSON array as stored (<c>ScreenshotsJson</c>, <c>TagsJson</c>); null, anything that is not
    /// an array of strings and blank entries give nothing.</summary>
    internal static IReadOnlyList<string> JsonStrings(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return [];
            var list = new List<string>();
            foreach (var e in doc.RootElement.EnumerateArray())
                if (e.ValueKind == JsonValueKind.String && e.GetString() is { Length: > 0 } s && !string.IsNullOrWhiteSpace(s))
                    list.Add(s);
            return list;
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static DateTimeOffset Utc(DateTime d) => new(DateTime.SpecifyKind(d, DateTimeKind.Utc));
}
