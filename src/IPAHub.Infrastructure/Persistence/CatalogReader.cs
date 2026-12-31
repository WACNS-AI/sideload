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
    /// <summary>How long the listings of an Offline source stay published (spec §5: keep last successful data subject to
    /// freshness limits), counted from its last successful fetch (from its creation when it never had one). Older
    /// listings of an Offline source are left out until it recovers; Active and Degraded sources are not affected.</summary>
    public int OfflineFreshnessDays { get; set; } = 30;

    /// <summary>Cut-off for Offline sources (<see cref="OfflineFreshnessDays"/>): their listings are published while the
    /// last successful fetch is after this instant. Bind it as <c>@offlineCutoff</c> for <see cref="CatalogReader.OfflineFresh"/>.</summary>
    public DateTime OfflineCutoff(DateTimeOffset now) => now.UtcDateTime.AddDays(-Math.Max(0, OfflineFreshnessDays));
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
/// <see cref="PublicationPolicy"/> in code. An Unlisted source (<see cref="SourceVisibility"/>) is never in the snapshot:
/// neither its listings nor its row in the source directory, and display metadata it supplied is left out like that of
/// any source that is not publishable. Variants of a merged application are listed under its merge target
/// (<see cref="ApplicationMerges"/>) with the target's display metadata and their own bundle id. Placeholders
/// (<c>UnlistedOnly = 1</c>, <see cref="SourceVisibilityTransitions.NoPlaceholderSql"/>) are never in the snapshot, whatever
/// made a listing on them Eligible: neither a listing whose application, variant or version is one, nor a placeholder
/// application as the merge target listings are published under.
/// <para>Retired download links (<c>DownloadLinks.RetiredAt</c>: the source still lists the version but no longer this
/// URL) are never published. Display metadata is published only from a publishable source: when the application's
/// <c>DisplaySourceId</c> is no longer publishable, its subtitle, description and icon are left out (null is unknown,
/// spec §8) until a publishable source supplies them; screenshots are published only from a source that publishes a
/// listing of the application (rows without a source were not written by ingestion and are kept). An Offline source's
/// listings are published only within <see cref="CatalogOptions.OfflineFreshnessDays"/> of its last successful fetch
/// (<see cref="OfflineFresh"/>); the source itself stays in the snapshot's source directory (the rule of
/// <see cref="ReadModels.PublishedFilter.Source"/>), where its status and last success show why it lists nothing. Time
/// alone ends that window, so <see cref="MarkDirtyIfOfflineExpiredAsync"/> must run periodically to republish.</para>
/// <para>The listing rows (version x source x link) are streamed, never buffered, and carry no long text: each
/// variant keeps only its <see cref="CatalogOptions.MaxVersionsPerListing"/> newest versions while the rows go by
/// (<see cref="CompareNewest"/>), and application display fields and changelogs are read afterwards, once per listed
/// application and kept version.</para>
/// </summary>
public sealed class CatalogReader(Db db, IOptions<CatalogOptions> options, TimeProvider? clock = null) : ICatalogReader, ICatalogState
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary>Source alias <paramref name="s"/> is not an Offline source past its freshness window
    /// (<see cref="CatalogOptions.OfflineFreshnessDays"/>); needs the parameter <c>@offlineCutoff</c>
    /// (<see cref="CatalogOptions.OfflineCutoff"/>).</summary>
    public static string OfflineFresh(string s) =>
        $"({s}.Status <> '{nameof(SourceStatus.Offline)}' OR COALESCE({s}.LastSuccessAt, {s}.CreatedAt) > @offlineCutoff)";

    /// <summary>One streamed listing row: a version as offered by one source through one link. Short fields only.</summary>
    private sealed class Row
    {
        public long AppId { get; set; }
        public string Bundle { get; set; } = "";
        public long? MergedIntoId { get; set; }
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
        public string? SourceVisibility { get; set; }
        public string Eligibility { get; set; } = "";
        public decimal? SourceScore { get; set; }

        /// <summary>Freshness of this version (the rule of <c>Versions.UpdateKey</c>).</summary>
        public DateTime Freshness => ReleaseDate ?? FirstSeenAt;

        /// <summary>Replaces the short texts that most rows repeat (states, names of the variant, iOS versions) by one
        /// shared copy each. The database client creates new strings for every row, and the kept rows stay in memory until
        /// the whole snapshot is built.</summary>
        public void ShareTexts(Dictionary<string, string> texts)
        {
            Bundle = Shared(Bundle);
            VariantKey = Shared(VariantKey);
            VariantLabel = Shared(VariantLabel);
            Modification = Shared(Modification);
            Provenance = Shared(Provenance);
            MinOS = MinOS is null ? null : Shared(MinOS);
            LinkState = Shared(LinkState);
            LinkRights = Shared(LinkRights);
            SourceTrust = Shared(SourceTrust);
            SourceStatus = Shared(SourceStatus);
            SourceRights = Shared(SourceRights);
            SourceVisibility = SourceVisibility is null ? null : Shared(SourceVisibility);
            Eligibility = Shared(Eligibility);

            string Shared(string text) => texts.TryGetValue(text, out var first) ? first : texts[text] = text;
        }
    }

    /// <summary>Display metadata of an application a listing is published under.</summary>
    private sealed class Target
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

        /// <summary>The display metadata may be published: its provider is unknown (written before providers were
        /// recorded) or a source that is publishable now. A deleted provider is not, nor is an Unlisted one.</summary>
        public bool DisplayPublishable => DisplaySourceId is null
            || DisplayStatus is not null && PublicationPolicy.SourceIsPublishable(EnumText.Parse<SourceStatus>(DisplayStatus),
                EnumText.Parse<TrustState>(DisplayTrust), EnumText.Parse<RightsState>(DisplayRights),
                SourceVisibilityText.Parse(DisplayVisibility));
    }

    /// <summary>
    /// The order of a listing's versions, newest first when sorted descending: version (<see cref="VersionOrdering"/>),
    /// then build (<see cref="VersionOrdering"/>; an empty build is oldest), then release date (undated oldest), then
    /// first seen, then id. Dates only break ties, so an undated old build first seen today never outranks a dated newer
    /// one. Positive when <paramref name="x"/> is newer.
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

    /// <summary>A link of a publisher-verified source that is not known to be broken. The versions with such a link lead
    /// their listing (<see cref="ListingState.NewestFirst"/>), whatever number another source states.</summary>
    private static bool IsOfficial(Row r) => r.SourceTrust == nameof(TrustState.PublisherVerified) && r.LinkState != nameof(LinkState.Unavailable);

    /// <summary>One link per version: prefer an official one, then known-available, then a publisher-verified source, then the lowest source
    /// id. Negative when <paramref name="x"/> is the better link.</summary>
    private static int CompareLink(Row x, Row y)
    {
        var c = Rank(IsOfficial(x)).CompareTo(Rank(IsOfficial(y)));
        if (c != 0) return c;
        c = Rank(x.LinkState == nameof(LinkState.Available)).CompareTo(Rank(y.LinkState == nameof(LinkState.Available)));
        if (c != 0) return c;
        c = Rank(x.SourceTrust == nameof(TrustState.PublisherVerified)).CompareTo(Rank(y.SourceTrust == nameof(TrustState.PublisherVerified)));
        return c != 0 ? c : x.SourceId.CompareTo(y.SourceId);

        static int Rank(bool preferred) => preferred ? 0 : 1;
    }

    /// <summary>
    /// The newest <c>cap</c> versions of one listing, each with its best link, kept while rows stream by in any order.
    /// Eviction depends only on the version (<see cref="CompareNewest"/>), never on the link, so a version that was
    /// dropped is dropped again when another of its rows arrives, and a kept version sees every one of its rows.
    /// </summary>
    private sealed class NewestVersions(int cap)
    {
        private readonly Dictionary<long, Row> _kept = [];
        private Row? _oldest;

        public int Count => _kept.Count;

        public void Offer(Row r)
        {
            if (_kept.TryGetValue(r.VersionId, out var best))
            {
                // Same version (same order key), so the eviction candidate does not change.
                if (CompareLink(r, best) < 0) _kept[r.VersionId] = r;
                return;
            }

            if (_kept.Count >= cap)
            {
                var oldest = _oldest ??= _kept.Values.Aggregate((a, b) => CompareNewest(a, b) <= 0 ? a : b);
                if (CompareNewest(r, oldest) <= 0) return;
                _kept.Remove(oldest.VersionId);
                _oldest = null;
            }
            else if (_oldest is not null && CompareNewest(r, _oldest) < 0)
            {
                _oldest = r;
            }

            _kept[r.VersionId] = r;
        }

        /// <summary>Kept versions, newest first.</summary>
        public List<Row> NewestFirst()
        {
            var list = _kept.Values.ToList();
            list.Sort((a, b) => CompareNewest(b, a));
            return list;
        }
    }

    /// <summary>Everything one listing (a variant under its merge target) needs, accumulated over its streamed rows.</summary>
    private sealed class ListingState(Row first, long? target, int cap)
    {
        public Row First { get; } = first;
        /// <summary>Application the variant is listed under; null for a cyclic or too long merge chain (not listed).</summary>
        public long? Target { get; } = target;
        public NewestVersions All { get; } = new(cap);
        /// <summary>Versions with an official link (<see cref="IsOfficial"/>), so the cap never drops them for others.</summary>
        public NewestVersions Official { get; } = new(cap);
        /// <summary>Versions from publisher-verified sources only; filled only for a variant with Verified provenance.</summary>
        public NewestVersions Verified { get; } = new(cap);
        public SortedSet<long> SourceIds { get; } = [];
        public SortedSet<long> PublisherSourceIds { get; } = [];
        public decimal? MaxScore { get; set; }

        /// <summary>The versions to publish: the official ones, newest first, then the others, newest first. A list that
        /// repackages an app under a higher number so never replaces the publisher's build as the latest one.</summary>
        public List<Row> NewestFirst()
        {
            var official = Official.NewestFirst();
            if (official.Count == 0) return All.NewestFirst();
            var ids = official.Select(r => r.VersionId).ToHashSet();
            return official.Concat(All.NewestFirst().Where(r => !ids.Contains(r.VersionId))).Take(cap).ToList();
        }
    }

    public async Task<CatalogSnapshot> LoadSnapshotAsync(DateTimeOffset now, CancellationToken ct)
    {
        var o = options.Value;
        var grace = now.UtcDateTime.AddDays(-o.AbsentGraceDays);
        var offlineCutoff = o.OfflineCutoff(now);
        var maxVersions = Math.Max(1, o.MaxVersionsPerListing);
        await using var c = await db.OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);

        var revision = await c.ExecuteScalarAsync<long>(new CommandDefinition("SELECT Revision FROM CatalogState WHERE Id = 1", transaction: tx, cancellationToken: ct));

        // Merges are few (manual decisions) and must be known before the stream: one reader per connection at a time.
        var merges = await ApplicationMerges.LoadAsync(c, tx, ct);
        var listedUnder = new Dictionary<long, long?>();
        long? ListedUnder(Row r) => r.MergedIntoId is null ? r.AppId
            : listedUnder.TryGetValue(r.AppId, out var t) ? t : listedUnder[r.AppId] = ApplicationMerges.Resolve(r.AppId, merges);

        var listings = new Dictionary<long, ListingState>();
        var texts = new Dictionary<string, string>(StringComparer.Ordinal);
        await foreach (var r in c.QueryUnbufferedAsync<Row>($"""
                           SELECT a.Id AS AppId, a.CanonicalBundleId AS Bundle, a.MergedIntoId,
                                  v.Id AS VariantId, v.VariantKey, v.Label AS VariantLabel, v.ModificationType AS Modification, v.ProvenanceState AS Provenance,
                                  ver.Id AS VersionId, ver.VersionRaw, ver.BuildRaw, ver.ReleaseDate, ver.MinOS, ver.FirstSeenAt,
                                  l.Url, l.SizeBytes, COALESCE(l.Sha256Observed, l.Sha256Claimed) AS Sha256, l.State AS LinkState, l.RightsState AS LinkRights,
                                  s.Id AS SourceId, s.TrustState AS SourceTrust, s.Status AS SourceStatus, s.RightsState AS SourceRights,
                                  s.Visibility AS SourceVisibility, vs.Eligibility, s.QualityScore AS SourceScore
                           FROM Versions ver
                           JOIN Variants v ON v.Id = ver.VariantId
                           JOIN Applications a ON a.Id = v.ApplicationId
                           JOIN VersionSources vs ON vs.VersionId = ver.Id
                           JOIN Sources s ON s.Id = vs.SourceId
                           JOIN DownloadLinks l ON l.VersionId = ver.Id AND l.SourceId = vs.SourceId
                           WHERE s.Status IN ('Active','Degraded','Offline')
                             AND s.TrustState IN ('Unreviewed','PublisherVerified','CommunityReviewed')
                             AND s.RightsState = 'Permitted'
                             AND s.Visibility = 'Listed'
                             AND {SourceVisibilityTransitions.NoPlaceholderSql}
                             AND {OfflineFresh("s")}
                             AND vs.Eligibility = 'Eligible'
                             AND (vs.AbsentSince IS NULL OR vs.AbsentSince > @grace)
                             AND l.State NOT IN ('Blocked','Expired')
                             AND l.RightsState IN ('Permitted','Unknown')
                             AND l.RetiredAt IS NULL
                           """, new { grace, offlineCutoff }, tx, commandTimeout: 600).WithCancellation(ct))
        {
            var trust = EnumText.Parse<TrustState>(r.SourceTrust);
            if (!PublicationPolicy.SourceIsPublishable(EnumText.Parse<SourceStatus>(r.SourceStatus), trust, EnumText.Parse<RightsState>(r.SourceRights),
                    SourceVisibilityText.Parse(r.SourceVisibility))
                || !PublicationPolicy.ListingIsPublishable(EnumText.Parse<Eligibility>(r.Eligibility), EnumText.Parse<RightsState>(r.LinkRights),
                    EnumText.Parse<LinkState>(r.LinkState)))
                continue;

            r.ShareTexts(texts);
            if (!listings.TryGetValue(r.VariantId, out var listing))
                listings[r.VariantId] = listing = new ListingState(r, ListedUnder(r), maxVersions);
            if (listing.Target is null) continue;

            listing.All.Offer(r);
            if (IsOfficial(r)) listing.Official.Offer(r);
            if (PublicationPolicy.IsVerified(trust, EnumText.Parse<ProvenanceState>(r.Provenance))) listing.Verified.Offer(r);
            listing.SourceIds.Add(r.SourceId);
            if (trust == TrustState.PublisherVerified) listing.PublisherSourceIds.Add(r.SourceId);
            if (r.SourceScore is { } score && (listing.MaxScore is null || score > listing.MaxScore)) listing.MaxScore = score;
        }

        var listed = listings.Values.Where(l => l.Target is not null && l.All.Count > 0).ToList();

        // Display metadata, once per application listings are published under (never a merged-away one).
        var targets = new Dictionary<long, Target>();
        foreach (var chunk in listed.Select(l => l.Target!.Value).Distinct().Order().Chunk(5000))
        {
            foreach (var t in await c.QueryAsync<Target>(new CommandDefinition("""
                         SELECT a.Id AS AppId, a.Name AS AppName, a.Subtitle, a.Description, a.IconUrl, a.Category, d.Name AS Developer,
                                a.DisplaySourceId, ds.Status AS DisplayStatus, ds.TrustState AS DisplayTrust, ds.RightsState AS DisplayRights,
                                ds.Visibility AS DisplayVisibility
                         FROM Applications a LEFT JOIN Developers d ON d.Id = a.DeveloperId LEFT JOIN Sources ds ON ds.Id = a.DisplaySourceId
                         WHERE a.Id IN @ids AND a.MergedIntoId IS NULL AND a.UnlistedOnly = 0
                         """, new { ids = chunk }, tx, cancellationToken: ct)))
                targets[t.AppId] = t;
        }

        listed = listed.Where(l => targets.ContainsKey(l.Target!.Value))
            .OrderBy(l => l.Target!.Value).ThenBy(l => l.First.VariantId).ToList();
        var kept = listed.Select(l => (All: l.NewestFirst(), Verified: l.Verified.NewestFirst())).ToList();

        // Listings that only repeat another one's files, judged on the versions and links published here (an expired Offline
        // source's file or one past the version cap is not in the export, so it cannot stand in for anything).
        var several = listed.Select((l, i) => (Listing: l, Rows: kept[i].All)).GroupBy(x => x.Listing.Target!.Value).Where(g => g.Skip(1).Any())
            .SelectMany(g => g).ToDictionary(x => x.Listing.First.VariantId);
        var duplicates = DuplicateListings.Find(several.Values.SelectMany(x => x.Rows.Select(r => new ListingFile(x.Listing.Target!.Value,
            x.Listing.First.Bundle, r.VariantId, UrlCanonicalizer.Hash(r.Url), x.Listing.PublisherSourceIds.Count > 0))));

        IReadOnlyList<RepeatedLink>? RepeatedLinks(long variantId)
        {
            if (!duplicates.TryGetValue(variantId, out var original)) return null;
            var there = several[original].Rows.ToLookup(r => UrlCanonicalizer.Hash(r.Url), r => r.SourceId);
            return several[variantId].Rows
                .Select(r => new RepeatedLink(r.SourceId, there[UrlCanonicalizer.Hash(r.Url)].Distinct().Order().ToList())).ToList();
        }

        // Changelogs (long text) only for the versions that are published.
        var changelogs = new Dictionary<long, string>();
        foreach (var chunk in kept.SelectMany(k => k.All.Concat(k.Verified)).Select(r => r.VersionId).Distinct().Order().Chunk(5000))
        {
            foreach (var (id, changelog) in await c.QueryAsync<(long, string)>(new CommandDefinition(
                         "SELECT Id, Changelog FROM Versions WHERE Id IN @ids AND Changelog IS NOT NULL",
                         new { ids = chunk }, tx, cancellationToken: ct)))
                changelogs[id] = changelog;
        }

        ExportVersion ToExport(Row r) => new(r.VersionId, r.VersionRaw, r.BuildRaw.Length == 0 ? null : r.BuildRaw,
            r.ReleaseDate is { } d ? Utc(d) : null, r.Url, r.SizeBytes, r.MinOS, r.Sha256,
            changelogs.GetValueOrDefault(r.VersionId), r.SourceId, Utc(r.FirstSeenAt));

        var apps = new List<ExportApp>(listed.Count);
        for (var i = 0; i < listed.Count; i++)
        {
            var listing = listed[i];
            var (all, verified) = kept[i];
            var first = listing.First;
            var target = targets[listing.Target!.Value];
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
                Provenance = EnumText.Parse<ProvenanceState>(first.Provenance),
                Verified = verified.Count > 0,
                QualityScore = listing.MaxScore is { } q ? (double)q : null,
                SourceIds = listing.SourceIds.ToList(),
                PublisherSourceIds = listing.PublisherSourceIds.Count > 0 ? listing.PublisherSourceIds.ToList() : null,
                OfficialSourceId = displayOk && target.DisplayTrust == nameof(TrustState.PublisherVerified) ? target.DisplaySourceId : null,
                DuplicateOfVariantId = duplicates.TryGetValue(first.VariantId, out var original) ? original : null,
                RepeatedLinks = RepeatedLinks(first.VariantId),
                Versions = all.Select(ToExport).ToList(),
                // Freshness from the published versions only, never Applications.UpdatedAt (moved by unpublished activity).
                UpdatedAt = Utc(all.Max(r => r.Freshness)),
                VerifiedVersions = verified.Count > 0 ? verified.Select(ToExport).ToList() : null,
                VerifiedUpdatedAt = verified.Count > 0 ? Utc(verified.Max(r => r.Freshness)) : null,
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

        // The source directory keeps an Offline source past its freshness window (it is still an approved source); only
        // its listings are left out above. An Unlisted source is never in it (the rule in SQL, checked again in code).
        var sources = (await c.QueryAsync<SourceRepository.Row>(new CommandDefinition($"""
            SELECT {SourceRepository.Columns} FROM Sources
            WHERE Status IN ('Active','Degraded','Offline') AND TrustState IN ('Unreviewed','PublisherVerified','CommunityReviewed') AND RightsState = 'Permitted'
              AND Visibility = 'Listed'
            ORDER BY Id
            """, transaction: tx, cancellationToken: ct)))
            .Select(r => r.ToRecord())
            .Where(s => PublicationPolicy.SourceIsPublishable(s.Status, s.TrustState, s.RightsState, s.Visibility))
            .Select(s => new ExportSource(s.Id, s.Name, s.CanonicalUrl, s.Format, s.Status, s.TrustState, s.SinceListed(s.LastSuccessAt),
                s.EntryCount, s.QualityScore))
            .ToList();

        await tx.CommitAsync(ct);
        return new CatalogSnapshot(revision, now, apps, sources);
    }

    private static DateTimeOffset Utc(DateTime d) => new(DateTime.SpecifyKind(d, DateTimeKind.Utc));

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
    /// Marks the catalog dirty when time alone took listings out of it: an Offline source's freshness window
    /// (<see cref="CatalogOptions.OfflineFreshnessDays"/>) ended after the current publication's snapshot was taken, so
    /// the published files still carry listings that <see cref="LoadSnapshotAsync"/> now leaves out, and no catalog
    /// change will ever trigger the republication. Meant for a periodic job (daily retention); returns whether it marked.
    /// <para>Stateless: the current publication's <c>CreatedAt</c> is the instant its snapshot was taken (the publisher
    /// passes the same time to both), so the sources whose window ended since then are exactly those with
    /// <c>OfflineCutoff(published) &lt; COALESCE(LastSuccessAt, CreatedAt) &lt;= OfflineCutoff(now)</c>. Only a publishable
    /// (so Listed: an Unlisted source has nothing in the published files) Offline source with a listing still in the grace period counts. Nothing is marked while the catalog is already
    /// dirty (the pending publication takes the snapshot after <paramref name="now"/>) or before the first publication,
    /// so repeated calls never bump the revision again. A source that turns Offline after its window already ended is a
    /// status change, which its writer must mark itself.</para>
    /// </summary>
    public async Task<bool> MarkDirtyIfOfflineExpiredAsync(DateTimeOffset now, CancellationToken ct)
    {
        var o = options.Value;
        await using var c = await db.OpenAsync(ct);
        var (clean, publishedAt) = await c.QuerySingleAsync<(bool Clean, DateTime? PublishedAt)>(new CommandDefinition("""
            SELECT cs.DirtySince IS NULL,
                   (SELECT p.CreatedAt FROM Publications p WHERE p.State = @current ORDER BY p.Id DESC LIMIT 1)
            FROM CatalogState cs WHERE cs.Id = 1
            """, new { current = nameof(PublicationState.Current) }, cancellationToken: ct));
        if (!clean || publishedAt is not { } published) return false;

        var lower = o.OfflineCutoff(Utc(published));
        var upper = o.OfflineCutoff(now);
        if (upper <= lower) return false;

        var expired = await c.ExecuteScalarAsync<long?>(new CommandDefinition("""
            SELECT s.Id FROM Sources s
            WHERE s.Status = @offline
              AND s.TrustState IN ('Unreviewed','PublisherVerified','CommunityReviewed')
              AND s.RightsState = 'Permitted'
              AND s.Visibility = 'Listed'
              AND COALESCE(s.LastSuccessAt, s.CreatedAt) > @lower AND COALESCE(s.LastSuccessAt, s.CreatedAt) <= @upper
              AND EXISTS (SELECT 1 FROM VersionSources vs WHERE vs.SourceId = s.Id AND vs.Eligibility = 'Eligible'
                          AND (vs.AbsentSince IS NULL OR vs.AbsentSince > @grace))
            ORDER BY s.Id LIMIT 1
            """, new
            {
                offline = nameof(SourceStatus.Offline),
                lower,
                upper,
                grace = now.UtcDateTime.AddDays(-o.AbsentGraceDays),
            }, cancellationToken: ct));
        if (expired is null) return false;

        // Re-checked under the row lock: a change marked meanwhile keeps its own (earlier) dirty time and revision.
        return await c.ExecuteAsync(new CommandDefinition(
            "UPDATE CatalogState SET Revision = Revision + 1, DirtySince = @now, UpdatedAt = @now WHERE Id = 1 AND DirtySince IS NULL",
            new { now = now.UtcDateTime }, cancellationToken: ct)) > 0;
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
