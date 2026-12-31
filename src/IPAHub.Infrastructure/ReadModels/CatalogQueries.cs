using System.Data;
using System.Text;
using Dapper;
using IPAHub.Application.Normalization;
using IPAHub.Contracts;
using IPAHub.Domain;
using IPAHub.Infrastructure.Persistence;
using Microsoft.Extensions.Options;
using MySqlConnector;

namespace IPAHub.Infrastructure.ReadModels;

/// <summary>
/// Read models for the public catalog (spec §12): applications, search, variants, versions, provenance, categories,
/// tags and the updates feed. Only published data (<see cref="PublishedFilter"/>); every count, latest version, score
/// and update time is derived from published listings only. Keyset pagination with an id tie-break, on indexed keys
/// (spec §17: 500k listings): <c>Versions.UpdateKey</c> for newest-first orderings and the <see cref="PublicAppProjection"/>
/// for the score and update-time sorts. Whole-catalog aggregates are cached per catalog revision
/// (<see cref="ReadModelCache"/>). All SQL text is fixed or assembled from fixed fragments chosen by validated enums;
/// values are always parameters.
/// <para>Merged applications follow the exports (<see cref="ApplicationMerges"/>): a merged application is never listed or
/// found itself, and its variants, versions, sources and keys count for the application at the end of its merge chain
/// in every read here (lists, details, variants, versions, provenance, updates, categories, tags).</para>
/// </summary>
public sealed class CatalogQueries(Db db, IOptions<CatalogOptions> options, TimeProvider clock, PublicAppProjection projection, ReadModelCache cache)
{
    /// <summary>Release time of a version (generated column, migration 0070): release date, else first seen.</summary>
    private const string UpdateKey = "ver.UpdateKey";
    private const string MatchExpr = "MATCH(a.Name, a.CanonicalBundleId, a.Description) AGAINST (@terms IN BOOLEAN MODE)";
    /// <summary><see cref="PublicAppProjection.NotPublished"/> as a typed SQL constant.</summary>
    internal const string NotPublishedSql = "CAST('1000-01-01 00:00:00' AS DATETIME(6))";

    /// <summary>
    /// Statement hint for keyset pages that walk an index in order. MySQL would otherwise turn the published EXISTS into
    /// a semi-join, materialize every published listing first and sort them all (seen with EXPLAIN on 40k versions); with
    /// semi-joins off the EXISTS is checked per row of the index walk, which stops after one page.
    /// </summary>
    internal const string IndexWalkHint = "/*+ MAX_EXECUTION_TIME(3000) SET_VAR(optimizer_switch = 'semijoin=off') */";

    /// <summary>
    /// Server-side time limit of the anonymous keyset reads (the application lists and /updates), in milliseconds. A
    /// filter that matches nothing (minOS=1, updatedWithin with the name sort) cannot stop an index walk after one page;
    /// the walk is cut here instead of holding a pooled connection for the 60 s command timeout, and the API answers 503
    /// (<see cref="ReadModelTimeoutException"/>). Part of <see cref="IndexWalkHint"/> and <see cref="TimeLimitHint"/>.
    /// </summary>
    public const int MaxExecutionMilliseconds = 3000;

    /// <summary>Statement hint for keyset reads that do not walk an index: the time limit only.</summary>
    internal const string TimeLimitHint = "/*+ MAX_EXECUTION_TIME(3000) */";

    /// <summary>The first /updates page is cached up to this page size (bounded number of cache entries).</summary>
    public const int CachedUpdatesMaxLimit = 50;

    /// <summary>First pages of an application list up to this size are cached (<see cref="ListAppsAsync"/>).</summary>
    public const int CachedAppsMaxLimit = 50;

    /// <summary>A published listing is verified (<see cref="PublicationPolicy.IsVerified"/>) on source alias <c>s</c> and
    /// variant alias <c>v</c>; the value pairs come from the enums, never from input.</summary>
    private static readonly string VerifiedSql = BuildVerifiedSql();

    internal sealed class AppRow
    {
        public long Id { get; set; }
        public string Name { get; set; } = "";
        public string Bundle { get; set; } = "";
        public string? Developer { get; set; }
        public string? Subtitle { get; set; }
        public string? Description { get; set; }
        public string? IconUrl { get; set; }
        public string Category { get; set; } = "";
        public DateTime CreatedAt { get; set; }
        public DateTime UpdatedAt { get; set; }
    }

    internal sealed class ListingRow
    {
        /// <summary>1 for a link of <see cref="LatestVersionOrder.OfficialSql"/>.</summary>
        public long Official { get; set; }
        public long AppId { get; set; }
        public long VariantId { get; set; }
        public string VariantKey { get; set; } = "";
        public string Label { get; set; } = "";
        public string Modification { get; set; } = "";
        public string Provenance { get; set; } = "";
        public long VersionId { get; set; }
        public string VersionRaw { get; set; } = "";
        public string BuildRaw { get; set; } = "";
        public DateTime? ReleaseDate { get; set; }
        public DateTime FirstSeenAt { get; set; }
        public long SourceId { get; set; }
        public string SourceTrust { get; set; } = "";
        public decimal? SourceScore { get; set; }
        /// <summary>Bundle id of the application that owns the variant. Unlike <see cref="AppId"/> it is never rewritten
        /// to the merge target: a merged application's variant keeps its own bundle id, as in the exports.</summary>
        public string OwnerBundle { get; set; } = "";
    }

    /// <summary>Published listings of one variant through one source, aggregated (<see cref="SummarySql"/>).</summary>
    private sealed class SummaryRow
    {
        public long OwnerId { get; set; }
        public long VariantId { get; set; }
        public long SourceId { get; set; }
        public decimal? Score { get; set; }
        public long Verified { get; set; }
        public DateTime UpdatedAt { get; set; }
    }

    private sealed record Summary(int VariantCount, int SourceCount, decimal? Score, bool Verified, DateTime UpdatedAt);

    private sealed class LatestRow
    {
        public long OwnerId { get; set; }
        public long VersionId { get; set; }
        public string VersionRaw { get; set; } = "";
        public string BuildRaw { get; set; } = "";
        public DateTime? ReleaseDate { get; set; }
        public DateTime FirstSeenAt { get; set; }
        public long Official { get; set; }

        public VersionRank Rank => new(VersionRaw, BuildRaw, ReleaseDate, FirstSeenAt, VersionId, Official == 1);
    }

    private sealed class ScreenshotRow
    {
        public string Url { get; set; } = "";
        public long? SourceId { get; set; }
    }

    private sealed class KeyRow
    {
        public long Id { get; set; }
        public object SortKey { get; set; } = null!;
    }

    private sealed class VersionRow
    {
        public long Id { get; set; }
        public long VariantId { get; set; }
        public string VersionRaw { get; set; } = "";
        public string BuildRaw { get; set; } = "";
        public DateTime? ReleaseDate { get; set; }
        public string? MinOS { get; set; }
        public string? Changelog { get; set; }
        public DateTime FirstSeenAt { get; set; }
        public DateTime SortKey { get; set; }
    }

    internal sealed class LinkRow
    {
        public long Id { get; set; }
        public long VersionId { get; set; }
        public long SourceId { get; set; }
        public string SourceName { get; set; } = "";
        public string Url { get; set; } = "";
        public long? SizeBytes { get; set; }
        public string? Sha256Claimed { get; set; }
        public string? Sha256Observed { get; set; }
        public string State { get; set; } = "";
        public DateTime? LastCheckedAt { get; set; }
        public string SourceTrust { get; set; } = "";
        public string SourceStatus { get; set; } = "";
        public DateTime? SourceLastSuccessAt { get; set; }
        public DateTime SourceCreatedAt { get; set; }
    }

    private sealed class AppSourceRow
    {
        public long SourceId { get; set; }
        public string Name { get; set; } = "";
        public string CanonicalUrl { get; set; } = "";
        public string TrustState { get; set; } = "";
        public string Status { get; set; } = "";
        public long VersionCount { get; set; }
        public DateTime FirstSeenAt { get; set; }
        public DateTime LastSeenAt { get; set; }
        public long AllAbsent { get; set; }
    }

    private sealed class SourceVariantRow
    {
        public long SourceId { get; set; }
        public long VariantId { get; set; }
    }

    private sealed class UpdateRow
    {
        public long VersionId { get; set; }
        public string VersionRaw { get; set; } = "";
        public DateTime? ReleaseDate { get; set; }
        public DateTime FirstSeenAt { get; set; }
        public DateTime SortKey { get; set; }
        public long VariantId { get; set; }
        public string VariantLabel { get; set; } = "";
        public long AppId { get; set; }
        public string AppName { get; set; } = "";
        public string Bundle { get; set; } = "";
        public string? IconUrl { get; set; }
        public string Category { get; set; } = "";
    }

    private sealed class CountRow
    {
        public string Key { get; set; } = "";
        public long Count { get; set; }
    }

    private sealed class TagRow
    {
        public string Slug { get; set; } = "";
        public string Name { get; set; } = "";
        public long AppCount { get; set; }
    }

    private sealed class CategoryRow
    {
        public string Slug { get; set; } = "";
        public string Name { get; set; } = "";
    }

    /// <summary>
    /// The display metadata of application alias <paramref name="app"/> may be shown: its provider
    /// (<c>Applications.DisplaySourceId</c>) is unknown (NULL: written before providers were recorded, shown as is) or a
    /// source that is publishable now (<see cref="PublishedFilter.Source"/>). A provider that was deleted or is no longer
    /// publishable is not: its subtitle, description and icon are left out (null is unknown, spec §8) until a publishable
    /// source supplies them, the same rule as the exports (<see cref="CatalogReader"/>).
    /// </summary>
    internal static string DisplayPublishable(string app) =>
        $"({app}.DisplaySourceId IS NULL OR EXISTS (SELECT 1 FROM Sources ds WHERE ds.Id = {app}.DisplaySourceId AND {PublishedFilter.Source("ds")}))";

    /// <summary>
    /// Application alias <paramref name="app"/> is found by the words of <c>@terms</c> (positive prefix terms only, see
    /// <see cref="SearchTerms"/>). The FULLTEXT index covers name, bundle ID and description; a description may only be
    /// searched while it may be shown (<see cref="DisplayPublishable"/>). Otherwise, as for an application whose provider
    /// became Unlisted or lost its rights, every word must also start a word of the name or bundle ID
    /// (<see cref="NameTermsMatch"/>), so no word of a hidden description finds the application. The FULLTEXT match
    /// stays first, so the index still selects the candidates.
    /// </summary>
    internal static string WordMatch(string app, int termCount) =>
        $"MATCH({app}.Name, {app}.CanonicalBundleId, {app}.Description) AGAINST (@terms IN BOOLEAN MODE) " +
        $"AND ({DisplayPublishable(app)} OR {NameTermsMatch(app, termCount)})";

    /// <summary>Every term <c>@nameTerm{i}</c> (<see cref="AddNameTerms"/>) starts a word of the name or bundle ID of
    /// application alias <paramref name="app"/>, case-insensitively: the FULLTEXT prefix match restricted to those two
    /// columns, which have no FULLTEXT index of their own.</summary>
    internal static string NameTermsMatch(string app, int termCount) =>
        "(" + string.Join(" AND ", Enumerable.Range(0, Math.Max(1, termCount))
            .Select(i => $"REGEXP_LIKE(CONCAT_WS(' ', {app}.Name, {app}.CanonicalBundleId), @nameTerm{i}, 'i')")) + ")";

    /// <summary>The parameters of <see cref="NameTermsMatch"/>. A term holds only letters, digits and '_'
    /// (<see cref="SearchTerms.Tokenize"/>), so it needs no escaping in the pattern.</summary>
    internal static void AddNameTerms(DynamicParameters p, IReadOnlyList<string> terms)
    {
        for (var i = 0; i < Math.Max(1, terms.Count); i++)
            p.Add($"nameTerm{i}", i < terms.Count ? "(^|[^[:alnum:]_])" + terms[i] : "(?!)");
    }

    /// <summary>A display column of application alias <paramref name="app"/>, NULL unless <see cref="DisplayPublishable"/>.</summary>
    internal static string DisplayColumn(string app, string column) => $"CASE WHEN {DisplayPublishable(app)} THEN {app}.{column} END";

    private static readonly string AppColumns = $"""
        a.Id, a.Name, a.CanonicalBundleId AS Bundle, d.Name AS Developer, {DisplayColumn("a", "Subtitle")} AS Subtitle,
        {DisplayColumn("a", "Description")} AS Description, {DisplayColumn("a", "IconUrl")} AS IconUrl, a.Category, a.CreatedAt, a.UpdatedAt
        """;

    internal DateTime Grace() => PublishedFilter.Grace(clock.GetUtcNow(), options.Value);

    /// <summary>Category as its public slug (e.g. "developer-tools"), the same form the category filter accepts.</summary>
    public static string CategorySlug(string enumName) => Classifier.Slug(EnumText.Parse<AppCategory>(enumName));

    internal static DateTimeOffset Utc(DateTime d) => new(DateTime.SpecifyKind(d, DateTimeKind.Utc));

    internal static DateTimeOffset? Utc(DateTime? d) => d is { } v ? Utc(v) : null;

    internal static async Task<long> RevisionAsync(MySqlConnection c, MySqlTransaction tx, CancellationToken ct) =>
        await c.ExecuteScalarAsync<long>(new CommandDefinition("SELECT Revision FROM CatalogState WHERE Id = 1", transaction: tx, cancellationToken: ct));

    /// <summary>Runs a multi-statement read in one consistent snapshot.</summary>
    internal async Task<T> ReadAsync<T>(Func<MySqlConnection, MySqlTransaction, Task<T>> work, CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        try
        {
            var result = await work(c, tx);
            await tx.CommitAsync(ct);
            return result;
        }
        catch (MySqlException e) when (e.ErrorCode == MySqlErrorCode.QueryTimeout)
        {
            throw new ReadModelTimeoutException(e);
        }
    }

    // ------------------------------------------------------------------ applications

    /// <summary>One page of an application list. The first page of a plain list (what Explore and the category pages open
    /// with: any sort, at most a category) is cached per catalog revision, but only while the ordering projection is at
    /// that revision, so an order that is still being refreshed is never kept.</summary>
    public async Task<Page<AppSummary>> ListAppsAsync(AppListQuery q, CancellationToken ct)
    {
        if (UsesProjection(q)) await projection.EnsureFreshAsync(ct);
        if (!IsCachedAppList(q)) return await ComputeAppsAsync(q, ct);
        PublicAppProjection.StateRow state;
        await using (var c = await db.OpenAsync(ct)) state = await PublicAppProjection.ReadStateAsync(c, null, ct);
        if (state.CatalogRevision != state.CurrentRevision) return await ComputeAppsAsync(q, ct);
        var key = $"{q.CursorSort}:{q.Category?.ToString() ?? "all"}:{q.Limit.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
        return await cache.GetAsync(key, state.CurrentRevision, () => ComputeAppsAsync(q, CancellationToken.None), ct);
    }

    /// <summary>The first page, of a usual size, with no filter but a category. Every filter is named by comparing with the
    /// same query without one, so a filter added later is not cached by mistake.</summary>
    internal static bool IsCachedAppList(AppListQuery q) =>
        q.Limit <= CachedAppsMaxLimit && q == new AppListQuery { Category = q.Category, Sort = q.Sort, Descending = q.Descending, Limit = q.Limit };

    private async Task<Page<AppSummary>> ComputeAppsAsync(AppListQuery q, CancellationToken ct)
    {
        return await ReadAsync(async (c, tx) =>
        {
            var statsMaxId = UsesProjection(q) ? (await PublicAppProjection.ReadStateAsync(c, tx, ct)).MaxApplicationId : 0;
            var p = new DynamicParameters();
            p.Add("grace", Grace());
            p.Add("take", q.Limit + 1);
            var sql = BuildAppListSql(q, p, clock.GetUtcNow(), statsMaxId);
            var keys = (await c.QueryAsync<KeyRow>(new CommandDefinition(sql, p, tx, cancellationToken: ct))).ToList();
            var more = keys.Count > q.Limit;
            if (more) keys.RemoveAt(keys.Count - 1);
            var items = await SummariesAsync(c, tx, keys.Select(k => k.Id).ToList(), ct);
            var next = more ? CursorFor(q.CursorSort, keys[^1]).Encode() : null;
            return new Page<AppSummary>(items, next, await RevisionAsync(c, tx, ct));
        }, ct);
    }

    /// <summary>The sorts and filters served from <see cref="PublicAppProjection"/>.</summary>
    internal static bool UsesProjection(AppListQuery q) => q.Sort is AppSort.Updated or AppSort.Score || q.MinScore is not null;

    private static PageCursor CursorFor(string sort, KeyRow k) => k.SortKey switch
    {
        DateTime d => PageCursor.Of(sort, d, k.Id),
        string s => PageCursor.Of(sort, s, k.Id),
        decimal m => PageCursor.Of(sort, m, k.Id),
        long l => PageCursor.Of(sort, l, k.Id),
        int i => PageCursor.Of(sort, (long)i, k.Id),
        ulong u => PageCursor.Of(sort, (long)u, k.Id),
        double f => PageCursor.Of(sort, (decimal)f, k.Id),
        _ => throw new InvalidOperationException($"Unexpected sort key type {k.SortKey?.GetType().Name}."),
    };

    /// <summary>Score of an app, live: the best quality score among the sources that publish it, its own listings or those
    /// of applications merged into it (as in the exports); -1 when unknown. The same definition as
    /// <c>PublicAppStats.Score</c>.</summary>
    private static string ScoreExpr(string app) => PublishedFilter.ListingMax(app, "sc_", "MAX(sc_s.QualityScore)", "-1");

    /// <summary>Update time of an app, live: the newest release time among its published listings (merged applications
    /// included). The same definition as <c>PublicAppStats.PublishedUpdatedAt</c>.</summary>
    private static string PublishedUpdatedExpr(string app) => PublishedFilter.ListingMax(app, "pu_", "MAX(pu_ver.UpdateKey)", NotPublishedSql);

    private static string OsKey(string col)
    {
        var x = $"CONCAT({col}, '.0.0')";
        return $"(CAST(SUBSTRING_INDEX({x}, '.', 1) AS UNSIGNED) * 10000 " +
               $"+ CAST(SUBSTRING_INDEX(SUBSTRING_INDEX({x}, '.', 2), '.', -1) AS UNSIGNED) * 100 " +
               $"+ CAST(SUBSTRING_INDEX(SUBSTRING_INDEX({x}, '.', 3), '.', -1) AS UNSIGNED))";
    }

    /// <summary>
    /// The keyset query of an application list. <paramref name="statsMaxId"/> is <c>PublicAppStatsState.MaxApplicationId</c>
    /// read in the same snapshot.
    /// <para>Applications published through their own variants (<see cref="PublishedFilter.OwnPublished"/>) and those
    /// published only through applications merged into them (<see cref="PublishedFilter.MergeOnlyPublished"/>) are two
    /// disjoint arms of a UNION ALL: an OR of the two could never be a semi-join, so a selective filter (one source, a
    /// rare tag) would test every application. The merge arm is driven from <see cref="PublishedFilter.MergeTargets"/>
    /// (the few applications something is merged into) and costs nothing when there is no merge.</para>
    /// <para>The score and update-time sorts are a UNION of branches that never overlap: applications covered by the
    /// projection walk its index (<c>IX_PublicAppStats_Score</c> / <c>_Updated</c>) and stop after one page; applications
    /// created after the last refresh (<c>Id &gt; statsMaxId</c>, a short primary-key range) and merge targets get live
    /// keys. The other sorts walk their index (or let the optimizer choose) inside the own arm, which carries the cursor,
    /// ORDER BY and LIMIT itself. A search that is both a bundle ID and words reads its matches as a UNION of the
    /// FULLTEXT index and the bundle-ID index, because MySQL cannot use a FULLTEXT index for a MATCH inside an OR.</para>
    /// </summary>
    internal static string BuildAppListSql(AppListQuery q, DynamicParameters p, DateTimeOffset now, long statsMaxId)
    {
        // Conditions that must hold on one and the same published listing.
        var listing = new List<string>();
        if (q.SourceId is { } sid)
        {
            listing.Add("pa_s.Id = @sourceId");
            p.Add("sourceId", sid);
        }

        if (q.Modification is { } mod)
        {
            listing.Add("pa_var.ModificationType = @modification");
            p.Add("modification", mod.ToString());
        }

        if (q.VerifiedOnly)
        {
            listing.Add("pa_s.TrustState = @verifiedTrust AND pa_var.ProvenanceState = @verifiedProvenance");
            p.Add("verifiedTrust", nameof(TrustState.PublisherVerified));
            p.Add("verifiedProvenance", nameof(ProvenanceState.Verified));
        }

        if (q.MinOsKey is { } os)
        {
            // Only well-formed values ("15", "15.4", "15.4.1") are compared; anything else is unknown and never matches.
            listing.Add($"pa_ver.MinOS REGEXP '^[0-9]{{1,2}}([.][0-9]{{1,2}}){{0,2}}$' AND {OsKey("pa_ver.MinOS")} <= @minOs");
            p.Add("minOs", os);
        }

        if (q.UpdatedWithinDays is { } days)
        {
            // On the published listing itself: Applications.LatestReleaseDate/UpdatedAt also move for unpublished sources.
            listing.Add("pa_ver.UpdateKey >= @since");
            p.Add("since", now.UtcDateTime.AddDays(-days));
        }

        var extra = listing.Count == 0 ? null : string.Join(" AND ", listing);

        // Cheap conditions first: MySQL evaluates the AND-list in order, so the published EXISTS only runs for rows that
        // pass them.
        var category = "";
        if (q.Category is { } cat)
        {
            category = "a.Category = @category AND ";
            p.Add("category", cat.ToString());
        }

        var tag = "";
        if (q.Tag is { } tagSlug)
        {
            tag = " AND EXISTS (SELECT 1 FROM ApplicationTags tg JOIN Tags t ON t.Id = tg.TagId WHERE tg.ApplicationId = a.Id AND t.Slug = @tag)";
            p.Add("tag", tagSlug);
        }

        var from = "Applications a";
        var mergeFrom = PublishedFilter.MergeTargets + " STRAIGHT_JOIN Applications a ON a.Id = mt.Id";
        string ownSearch = "", mergeSearch = "";
        if (q.Search is { } s)
        {
            if (s.BooleanQuery is not null)
            {
                p.Add("terms", s.BooleanQuery);
                AddNameTerms(p, s.Terms);
            }

            if (s.ExactBundleId is not null) p.Add("bundle", s.ExactBundleId);
            if (s.ExactBundleId is not null)
            {
                // The candidates are read from the indexes (FULLTEXT, bundle ID, merge chain) as a union: an OR could use
                // none of them. The bundle ID also finds the application a merged application is listed under.
                var words = s.BooleanQuery is null
                    ? ""
                    : $"SELECT m1.Id FROM Applications m1 WHERE {WordMatch("m1", s.Terms.Count)} UNION ";
                from = $"({words}{BundleCandidatesSql}) m JOIN Applications a ON a.Id = m.Id";
                // The merge arm is a handful of rows read by primary key: a per-row test is cheaper than the union.
                mergeSearch = $" AND ({BundleMatch("a")}{(s.BooleanQuery is null ? "" : $" OR ({WordMatch("a", s.Terms.Count)})")})";
            }
            else
            {
                ownSearch = " AND " + WordMatch("a", s.Terms.Count);
                mergeSearch = ownSearch;
            }
        }

        var whereOwn = category + PublishedFilter.OwnPublished("a", "pa_", extra) + tag + ownSearch;
        var whereMerge = category + PublishedFilter.MergeOnlyPublished("a", "pa_", extra) + tag + mergeSearch;

        if (q.MinScore is { } min) p.Add("minScore", (decimal)min);
        var cmp = q.Descending ? "<" : ">";
        var dir = q.Descending ? "DESC" : "ASC";
        if (q.Cursor is { } cur)
        {
            p.Add("cid", cur.Id);
            switch (q.Sort)
            {
                case AppSort.Name: p.Add("ck", cur.KeyAsString(), DbType.String); break;
                case AppSort.Score: p.Add("ck", cur.KeyAsDecimal()); break;
                case AppSort.Relevance: p.Add("ck", cur.KeyAsInt64()); break;
                default: p.Add("ck", cur.KeyAsDateTime()); break;
            }
        }

        var cursorOnX = q.Cursor is null ? "" : $" WHERE (x.SortKey {cmp} @ck OR (x.SortKey = @ck AND x.Id {cmp} @cid))";
        var walk = WalksSortIndex(q);
        var sql = new StringBuilder("SELECT ").Append(walk ? IndexWalkHint : TimeLimitHint).Append(' ');
        if (q.Sort is AppSort.Score or AppSort.Updated)
        {
            p.Add("statsMaxId", statsMaxId);
            var col = q.Sort == AppSort.Score ? "st.Score" : "st.PublishedUpdatedAt";
            var live = q.Sort == AppSort.Score ? ScoreExpr("a") : PublishedUpdatedExpr("a");
            var liveMinScore = q.MinScore is null ? "" : " AND " + ScoreExpr("a") + " >= @minScore";
            sql.Append("x.Id, x.SortKey FROM ((SELECT a.Id, ").Append(col).Append(" AS SortKey FROM ")
                .Append(q.Search is not null
                    ? from + " JOIN PublicAppStats st ON st.ApplicationId = a.Id"
                    : walk
                        ? "PublicAppStats st STRAIGHT_JOIN Applications a ON a.Id = st.ApplicationId"
                        : "PublicAppStats st JOIN Applications a ON a.Id = st.ApplicationId")
                .Append(" WHERE st.ApplicationId <= @statsMaxId");
            // Projection columns first (both indexes cover Score and PublishedUpdatedAt): rows they reject never reach
            // the published EXISTS. Like the ordering, these filters follow the projection and lag it by one refresh.
            if (q.MinScore is not null) sql.Append(" AND st.Score >= @minScore");
            if (q.UpdatedWithinDays is not null) sql.Append(" AND st.PublishedUpdatedAt >= @since");
            if (q.Cursor is not null)
                sql.Append($" AND ({col} {cmp} @ck OR ({col} = @ck AND st.ApplicationId {cmp} @cid))");
            sql.Append(" AND ").Append(whereOwn);
            sql.Append(" ORDER BY ").Append(col).Append(' ').Append(dir).Append(", st.ApplicationId ").Append(dir).Append(" LIMIT @take)");
            sql.Append(" UNION ALL (SELECT a.Id, ").Append(live).Append(" AS SortKey FROM ").Append(from)
                .Append(" WHERE a.Id > @statsMaxId AND ").Append(whereOwn).Append(liveMinScore).Append(')');
            sql.Append(" UNION ALL (SELECT a.Id, ").Append(live).Append(" AS SortKey FROM ").Append(mergeFrom)
                .Append(" WHERE ").Append(whereMerge).Append(liveMinScore).Append(')');
            sql.Append(") x").Append(cursorOnX);
        }
        else
        {
            var minScore = q.MinScore is null
                ? ""
                : " AND COALESCE((SELECT st.Score FROM PublicAppStats st WHERE st.ApplicationId = a.Id), " + ScoreExpr("a") + ") >= @minScore";
            var sortExpr = q.Sort switch
            {
                AppSort.Name => "a.Name",
                AppSort.Created => "a.CreatedAt",
                _ => RelevanceExpr(q.Search!),
            };
            var cursorOn = q.Cursor is null ? "" : $" AND ({sortExpr} {cmp} @ck OR ({sortExpr} = @ck AND a.Id {cmp} @cid))";
            var orderBy = q.Sort is AppSort.Name or AppSort.Created ? sortExpr : "SortKey";
            sql.Append("x.Id, x.SortKey FROM ((SELECT a.Id, ").Append(sortExpr).Append(" AS SortKey FROM ").Append(from).Append(" WHERE ")
                .Append(whereOwn).Append(minScore).Append(cursorOn)
                .Append(" ORDER BY ").Append(orderBy).Append(' ').Append(dir).Append(", a.Id ").Append(dir).Append(" LIMIT @take)");
            sql.Append(" UNION ALL (SELECT a.Id, ").Append(sortExpr).Append(" AS SortKey FROM ").Append(mergeFrom).Append(" WHERE ")
                .Append(whereMerge).Append(minScore).Append(')');
            sql.Append(") x").Append(cursorOnX);
        }

        sql.Append(" ORDER BY x.SortKey ").Append(dir).Append(", x.Id ").Append(dir).Append(" LIMIT @take");
        return sql.ToString();
    }

    /// <summary>
    /// True when the list is a plain browse (optionally by category or with value filters) that should walk its sort
    /// index and stop after one page. Filters that select a small set through their own index (a source, a tag, the
    /// verified or modification flags, a search) are left to the optimizer: a forced walk would run the published EXISTS
    /// for every application to find the few that match.
    /// </summary>
    internal static bool WalksSortIndex(AppListQuery q) =>
        q.Search is null && q.SourceId is null && q.Tag is null && !q.VerifiedOnly && q.Modification is null;

    /// <summary>The ids of the applications an exact bundle-ID search (<c>@bundle</c>) finds: those with that bundle ID,
    /// and the application each merged application with that bundle ID is listed under (the end of its merge chain,
    /// <see cref="PublishedFilter.ListedUnder"/>; a cyclic or too long chain finds nothing). Both read
    /// <c>IX_Applications_Bundle</c>; the chain is primary-key lookups. A merged placeholder (<c>UnlistedOnly = 1</c>; an
    /// admin may merge one into a public application) finds nothing: its bundle id is one only Unlisted sources list, so a
    /// search for it answers as for a bundle id that does not exist. (An unmerged placeholder is found here and dropped by
    /// the published predicate.)</summary>
    internal static readonly string BundleCandidatesSql =
        "SELECT m2.Id FROM Applications m2 WHERE m2.CanonicalBundleId = @bundle " +
        $"UNION SELECT {PublishedFilter.ListedUnder("bm_")} FROM Applications m3 {PublishedFilter.ListedUnderJoins("m3.Id", "bm_")} " +
        "WHERE m3.CanonicalBundleId = @bundle AND m3.MergedIntoId IS NOT NULL AND m3.UnlistedOnly = 0";

    /// <summary>Application alias <paramref name="app"/> is found by the exact bundle ID <c>@bundle</c>: its own, or that
    /// of an application merged into it (<see cref="BundleCandidatesSql"/>).</summary>
    internal static string BundleMatch(string app) =>
        $"({app}.CanonicalBundleId = @bundle OR {app}.Id IN (SELECT bmx.Id FROM ({BundleCandidatesSql}) bmx WHERE bmx.Id IS NOT NULL))";

    /// <summary>Exact bundle-ID match first (the application's own bundle ID or that of an application merged into it),
    /// then FULLTEXT relevance quantized to an integer so the cursor key compares exactly (no float equality).</summary>
    private static string RelevanceExpr(SearchTerms s)
    {
        var exact = s.ExactBundleId is null ? "0" : $"(CASE WHEN {BundleMatch("a")} THEN 1000000000000 ELSE 0 END)";
        // A description whose provider may not be shown adds nothing (WordMatch): such an application ranks by its exact
        // bundle ID only.
        var relevance = s.BooleanQuery is null
            ? "0"
            : $"LEAST(CAST(ROUND((CASE WHEN {DisplayPublishable("a")} THEN {MatchExpr} ELSE 0 END) * 1000000) AS SIGNED), 999999999999)";
        return $"CAST({exact} + {relevance} AS SIGNED)";
    }

    private static string BuildVerifiedSql()
    {
        var pairs = (from t in Enum.GetValues<TrustState>()
                     from pr in Enum.GetValues<ProvenanceState>()
                     where PublicationPolicy.IsVerified(t, pr)
                     select $"('{t}','{pr}')").ToList();
        return pairs.Count == 0 ? "FALSE" : $"(s.TrustState, v.ProvenanceState) IN ({string.Join(",", pairs)})";
    }

    /// <summary>Summary aggregates per variant and source, computed in SQL so a page costs a few rows per application
    /// however long its history is; <see cref="SummariesAsync"/> folds them per listed application (merged applications
    /// included). Join order fixed from the page's variants (never from the few Sources rows outward).</summary>
    internal static string SummarySql =>
        $"""
         SELECT /*+ JOIN_FIXED_ORDER() */ v.ApplicationId AS OwnerId, v.Id AS VariantId, s.Id AS SourceId, MAX(s.QualityScore) AS Score,
                MAX(CASE WHEN {VerifiedSql} THEN 1 ELSE 0 END) AS Verified, MAX(ver.UpdateKey) AS UpdatedAt
         FROM Variants v
         JOIN Versions ver ON ver.VariantId = v.Id
         {PublishedFilter.ListingJoins("ver", "")}
         WHERE v.ApplicationId IN @owners AND {PublishedFilter.Listing("")}
         GROUP BY v.ApplicationId, v.Id, s.Id
         """;

    /// <summary>
    /// The candidates for each owner's latest version (<see cref="LatestVersionOrder"/>, the rule of the exports): its
    /// published versions (only the official ones where it has any, <see cref="LatestVersionOrder.OfficialSql"/>), less those
    /// that start with a number lower than the owner's highest leading number
    /// (<see cref="LatestVersionOrder.LeadingNumberSql"/>), which can never be the latest. The final choice, by version
    /// ordering, build, release date, first-seen time and id, is made in code. <c>@repeated</c>: the variants
    /// <see cref="DuplicateListings"/> folds into another one.
    /// </summary>
    internal static string LatestCandidatesSql =>
        $"""
         SELECT c.OwnerId, c.VersionId, c.VersionRaw, c.BuildRaw, c.ReleaseDate, c.FirstSeenAt, c.Official
         FROM (
           SELECT p.*, MAX(p.VersionLead) OVER (PARTITION BY p.OwnerId, p.Official) AS TopVersionLead,
                  MAX(p.Official) OVER (PARTITION BY p.OwnerId) AS AnyOfficial
           FROM (
             SELECT v.ApplicationId AS OwnerId, ver.Id AS VersionId, ver.VersionRaw, ver.BuildRaw, ver.ReleaseDate, ver.FirstSeenAt,
                    {LatestVersionOrder.LeadingNumberSql("ver.VersionRaw")} AS VersionLead,
                    CASE WHEN {PublishedFilter.VersionPublished("ver", "po_", LatestVersionOrder.OfficialSql("po_"))} THEN 1 ELSE 0 END AS Official
             FROM Variants v
             JOIN Versions ver ON ver.VariantId = v.Id
             WHERE v.ApplicationId IN @owners AND v.Id NOT IN @repeated AND {PublishedFilter.VersionPublished("ver")}
           ) p
         ) c
         WHERE c.Official = c.AnyOfficial AND (c.VersionLead IS NULL OR c.VersionLead = c.TopVersionLead)
         """;

    /// <summary>
    /// The applications whose variants are listed under <paramref name="targets"/> (unmerged applications), each mapped to
    /// the target it is listed under: every target itself, and every application whose merge chain ends at one of them
    /// (<see cref="ApplicationMerges.Resolve"/>, the rule of the exports). Merges are manual decisions, so the merge
    /// table read here is small; queries then select variants by the indexed owner column and fold rows per target.
    /// </summary>
    internal static async Task<IReadOnlyDictionary<long, long>> ListedOwnersAsync(MySqlConnection c, MySqlTransaction tx, IReadOnlyCollection<long> targets,
        CancellationToken ct)
    {
        var wanted = targets.ToHashSet();
        var owners = wanted.ToDictionary(t => t, t => t);
        var merges = await ApplicationMerges.LoadAsync(c, tx, ct);
        foreach (var id in merges.Keys)
        {
            if (ApplicationMerges.Resolve(id, merges) is { } target && wanted.Contains(target)) owners[id] = target;
        }

        return owners;
    }

    /// <summary>Ids for a SQL <c>NOT IN</c>: never empty (0 is no id).</summary>
    private static long[] NoneOr(IEnumerable<long> ids) => [0, .. ids];

    internal async Task<IReadOnlyList<AppSummary>> SummariesAsync(MySqlConnection c, MySqlTransaction tx, IReadOnlyList<long> ids, CancellationToken ct)
    {
        if (ids.Count == 0) return [];
        var grace = Grace();
        var apps = (await c.QueryAsync<AppRow>(new CommandDefinition(
                $"SELECT {AppColumns} FROM Applications a LEFT JOIN Developers d ON d.Id = a.DeveloperId WHERE a.Id IN @ids",
                new { ids }, tx, cancellationToken: ct)))
            .ToDictionary(a => a.Id);
        var owners = await ListedOwnersAsync(c, tx, ids, ct);
        var ownerIds = owners.Keys.ToArray();
        var summaryRows = (await c.QueryAsync<SummaryRow>(new CommandDefinition(SummarySql, new { owners = ownerIds, grace }, tx, cancellationToken: ct))).ToList();
        var several = summaryRows.GroupBy(r => owners[r.OwnerId]).Where(g => g.Select(r => r.VariantId).Distinct().Skip(1).Any()).Select(g => g.Key).ToHashSet();
        var repeated = await DuplicateListings.LoadAsync(c, tx, owners.Where(o => several.Contains(o.Value)).ToDictionary(), grace, ct);
        var aggregates = summaryRows
            .GroupBy(r => owners[r.OwnerId])
            .ToDictionary(g => g.Key, g => new Summary(g.Select(r => r.VariantId).Where(v => !repeated.ContainsKey(v)).Distinct().Count(), g.Select(r => r.SourceId).Distinct().Count(),
                g.Max(r => r.Score), g.Any(r => r.Verified == 1), g.Max(r => r.UpdatedAt)));
        var latest = aggregates.Count == 0
            ? []
            : (await c.QueryAsync<LatestRow>(new CommandDefinition(LatestCandidatesSql, new { owners = ownerIds, repeated = NoneOr(repeated.Keys), grace }, tx, cancellationToken: ct)))
            .GroupBy(r => owners[r.OwnerId])
            .ToDictionary(g => g.Key, g => LatestVersionOrder.Latest(g, r => r.Rank));

        var result = new List<AppSummary>(ids.Count);
        foreach (var id in ids)
        {
            // Unpublished between the statements: never show it.
            if (!apps.TryGetValue(id, out var a) || !aggregates.TryGetValue(id, out var agg) || !latest.TryGetValue(id, out var top)) continue;
            result.Add(new AppSummary(a.Id, a.Name, a.Bundle, a.Developer, a.Subtitle, a.IconUrl, CategorySlug(a.Category), top.VersionRaw,
                Utc(top.ReleaseDate), agg.VariantCount, agg.SourceCount, agg.Verified, agg.Score is { } m ? (double)m : null, Utc(agg.UpdatedAt)));
        }

        return result;
    }

    /// <summary>The published listings of the given (unmerged) applications, merged applications' listings included and
    /// reported under the application they are listed under.</summary>
    private async Task<IReadOnlyList<ListingRow>> ListingsAsync(MySqlConnection c, MySqlTransaction tx, IReadOnlyList<long> appIds, CancellationToken ct)
    {
        var owners = await ListedOwnersAsync(c, tx, appIds, ct);
        var rows = (await c.QueryAsync<ListingRow>(new CommandDefinition($"""
            SELECT DISTINCT v.ApplicationId AS AppId, v.Id AS VariantId, v.VariantKey, v.Label, v.ModificationType AS Modification,
                   v.ProvenanceState AS Provenance, ver.Id AS VersionId, ver.VersionRaw, ver.BuildRaw, ver.ReleaseDate, ver.FirstSeenAt,
                   s.Id AS SourceId, s.TrustState AS SourceTrust, s.QualityScore AS SourceScore, oa.CanonicalBundleId AS OwnerBundle,
                   {LatestVersionOrder.OfficialSql("")} AS Official
            FROM Variants v
            JOIN Applications oa ON oa.Id = v.ApplicationId
            JOIN Versions ver ON ver.VariantId = v.Id
            {PublishedFilter.ListingJoins("ver", "")}
            WHERE v.ApplicationId IN @owners AND {PublishedFilter.Listing("")}
            """, new { owners = owners.Keys.ToArray(), grace = Grace() }, tx, cancellationToken: ct))).ToList();
        foreach (var r in rows) r.AppId = owners[r.AppId];
        return rows;
    }

    /// <summary>The latest version among published listing rows, by the rule of the exports (<see cref="LatestVersionOrder"/>).</summary>
    private static ListingRow Latest(IEnumerable<ListingRow> rows) =>
        LatestVersionOrder.Latest(rows, r => new VersionRank(r.VersionRaw, r.BuildRaw, r.ReleaseDate, r.FirstSeenAt, r.VersionId, r.Official == 1));

    private static bool IsVerified(ListingRow r) =>
        PublicationPolicy.IsVerified(EnumText.Parse<TrustState>(r.SourceTrust), EnumText.Parse<ProvenanceState>(r.Provenance));

    /// <summary>Newest release time among published listings (the public "updated" time).</summary>
    private static DateTime PublishedUpdatedAt(IEnumerable<ListingRow> rows) => rows.Max(r => r.ReleaseDate ?? r.FirstSeenAt);

    /// <summary>The listings shown: one that only repeats another's files is left out, and its sources count for that
    /// other one (<see cref="DuplicateListings"/>).</summary>
    private async Task<List<VariantDto>> VariantsAsync(MySqlConnection c, MySqlTransaction tx, long appId, IReadOnlyList<ListingRow> rows, CancellationToken ct)
    {
        var all = Variants(rows);
        if (all.Count < 2) return all;
        var repeated = await DuplicateListings.LoadAsync(c, tx, await ListedOwnersAsync(c, tx, [appId], ct), Grace(), ct);
        if (repeated.Count == 0) return all;
        return all.Where(v => !repeated.ContainsKey(v.Id)).Select(v =>
        {
            var copies = all.Where(o => repeated.TryGetValue(o.Id, out var original) && original == v.Id).ToList();
            return copies.Count == 0 ? v : v with
            {
                SourceIds = copies.SelectMany(o => o.SourceIds ?? []).Concat(v.SourceIds ?? []).Distinct().Order().ToList(),
            };
        }).ToList();
    }

    private static List<VariantDto> Variants(IReadOnlyList<ListingRow> rows) =>
        rows.GroupBy(r => r.VariantId)
            .Select(g =>
            {
                var latest = Latest(g);
                return new VariantDto(g.Key, latest.VariantKey, latest.Label, latest.Modification, latest.Provenance, g.Any(IsVerified),
                    latest.VersionRaw, Utc(latest.ReleaseDate), g.Select(r => r.VersionId).Distinct().Count(),
                    latest.OwnerBundle, VariantChannels.FromKey(latest.VariantKey),
                    g.Select(r => r.SourceId).Distinct().Order().ToList(),
                    g.Where(IsVerified).Select(r => r.SourceId).Distinct().Order().ToList());
            })
            .OrderBy(v => v.Key, StringComparer.Ordinal)
            .ThenBy(v => v.Id)
            .ToList();

    /// <summary>Canonical details, or null when the application does not exist or is not published.</summary>
    public Task<AppDetail?> GetAppAsync(long id, CancellationToken ct) =>
        ReadAsync(async (c, tx) =>
        {
            var a = await c.QuerySingleOrDefaultAsync<AppRow>(new CommandDefinition(
                $"SELECT {AppColumns} FROM Applications a LEFT JOIN Developers d ON d.Id = a.DeveloperId WHERE a.Id = @id AND a.MergedIntoId IS NULL",
                new { id }, tx, cancellationToken: ct));
            if (a is null) return null;
            var rows = await ListingsAsync(c, tx, [id], ct);
            if (rows.Count == 0) return null;
            var tags = (await c.QueryAsync<string>(new CommandDefinition(
                "SELECT t.Name FROM ApplicationTags tg JOIN Tags t ON t.Id = tg.TagId WHERE tg.ApplicationId = @id ORDER BY t.Slug",
                new { id }, tx, cancellationToken: ct))).ToList();
            var shots = PublishedScreenshots(await c.QueryAsync<ScreenshotRow>(new CommandDefinition(
                "SELECT Url, SourceId FROM Screenshots WHERE ApplicationId = @id ORDER BY SortOrder, Id",
                new { id }, tx, cancellationToken: ct)), rows);
            return (AppDetail?)new AppDetail(a.Id, a.Name, a.Bundle, a.Developer, a.Subtitle, a.Description, a.IconUrl, CategorySlug(a.Category), tags,
                shots, await VariantsAsync(c, tx, a.Id, rows, ct), Utc(a.CreatedAt), Utc(PublishedUpdatedAt(rows)));
        }, ct);

    /// <summary>
    /// The published application a merged application is listed under, for the redirect of GET /apps/{id}: the end of
    /// its merge chain (<see cref="PublishedFilter.ListedUnder"/>, the rule of <see cref="ApplicationMerges.Resolve"/>)
    /// when that application is published. Null when <paramref name="id"/> does not exist, is not merged, its chain is
    /// cyclic or too long, or the application at its end is not published. Also null for a placeholder
    /// (<c>UnlistedOnly = 1</c>) merged into a public application: its id answers 404 like an id that never existed, never a
    /// redirect that tells it is an application of an unlisted catalog and which public application it equals.
    /// Primary-key lookups only.
    /// </summary>
    public Task<long?> GetMergeTargetAsync(long id, CancellationToken ct) =>
        ReadAsync(async (c, tx) => await c.ExecuteScalarAsync<long?>(new CommandDefinition(MergeTargetSql, new { id, grace = Grace() }, tx,
            cancellationToken: ct)), ct);

    internal static readonly string MergeTargetSql =
        $"SELECT a.Id FROM Applications m {PublishedFilter.ListedUnderJoins("m.Id", "rd_")} " +
        $"JOIN Applications a ON a.Id = {PublishedFilter.ListedUnder("rd_")} " +
        $"WHERE m.Id = @id AND m.MergedIntoId IS NOT NULL AND m.UnlistedOnly = 0 AND {PublishedFilter.AppPublished("a")}";

    /// <summary>Screenshots shown publicly: those stored from a source that publishes a listing of this application (spec
    /// §10, §12: published data only). Rows without a source were not written by ingestion and are kept.</summary>
    private static List<string> PublishedScreenshots(IEnumerable<ScreenshotRow> shots, IReadOnlyList<ListingRow> published)
    {
        var sources = published.Select(r => r.SourceId).ToHashSet();
        return shots.Where(sh => sh.SourceId is not { } sid || sources.Contains(sid)).Select(sh => sh.Url).ToList();
    }

    /// <summary>Published variants of a published application; null when the application is not published.</summary>
    public Task<IReadOnlyList<VariantDto>?> GetVariantsAsync(long id, CancellationToken ct) =>
        ReadAsync(async (c, tx) =>
        {
            var merged = await c.ExecuteScalarAsync<int>(new CommandDefinition(
                "SELECT COUNT(*) FROM Applications WHERE Id = @id AND MergedIntoId IS NULL", new { id }, tx, cancellationToken: ct));
            if (merged == 0) return null;
            var rows = await ListingsAsync(c, tx, [id], ct);
            return rows.Count == 0 ? null : (IReadOnlyList<VariantDto>?)await VariantsAsync(c, tx, id, rows, ct);
        }, ct);

    /// <summary>Published versions with their published download links, newest first; null when the application is not
    /// published. A variant filter that is not a published variant of the application is a 400.</summary>
    public Task<Page<VersionDto>?> GetVersionsAsync(VersionsQuery q, CancellationToken ct) =>
        ReadAsync(async (c, tx) =>
        {
            var grace = Grace();
            var published = await c.ExecuteScalarAsync<int>(new CommandDefinition(
                $"SELECT COUNT(*) FROM Applications a WHERE a.Id = @id AND {PublishedFilter.AppPublished("a")}",
                new { id = q.ApplicationId, grace }, tx, cancellationToken: ct));
            if (published == 0) return null;

            // The application's own variants and those of applications merged into it.
            var listedOwners = await ListedOwnersAsync(c, tx, [q.ApplicationId], ct);
            var owners = listedOwners.Keys.ToArray();
            if (q.VariantId is { } vid)
            {
                var ok = await c.ExecuteScalarAsync<int>(new CommandDefinition($"""
                    SELECT COUNT(*) FROM Variants v WHERE v.Id = @vid AND v.ApplicationId IN @owners
                      AND EXISTS (SELECT 1 FROM Versions ver WHERE ver.VariantId = v.Id AND {PublishedFilter.VersionPublished("ver")})
                    """, new { vid, owners, grace }, tx, cancellationToken: ct));
                if (ok == 0) throw new QueryValidationException("variant", "'variant' is not a published variant of this application.");
            }

            var p = new DynamicParameters(new { owners, grace, take = q.Limit + 1 });
            var sql = new StringBuilder($"""
                SELECT ver.Id, ver.VariantId, ver.VersionRaw, ver.BuildRaw, ver.ReleaseDate, ver.MinOS, ver.Changelog, ver.FirstSeenAt,
                       {UpdateKey} AS SortKey
                FROM Versions ver JOIN Variants v ON v.Id = ver.VariantId
                WHERE v.ApplicationId IN @owners AND {PublishedFilter.VersionPublished("ver")}
                """);
            if (q.VariantId is { } variantId)
            {
                sql.Append(" AND v.Id = @variantId");
                p.Add("variantId", variantId);
            }
            else if (await DuplicateListings.LoadAsync(c, tx, listedOwners, grace, ct) is { Count: > 0 } repeated)
            {
                sql.Append(" AND v.Id NOT IN @repeated");
                p.Add("repeated", repeated.Keys.ToArray());
            }

            if (q.Cursor is { } cur)
            {
                sql.Append($" AND ({UpdateKey} < @ck OR ({UpdateKey} = @ck AND ver.Id < @cid))");
                p.Add("ck", cur.KeyAsDateTime());
                p.Add("cid", cur.Id);
            }

            sql.Append(" ORDER BY SortKey DESC, ver.Id DESC LIMIT @take");
            var rows = (await c.QueryAsync<VersionRow>(new CommandDefinition(sql.ToString(), p, tx, cancellationToken: ct))).ToList();
            var more = rows.Count > q.Limit;
            if (more) rows.RemoveAt(rows.Count - 1);

            // Published links only: PublishedFilter.Listing also requires l.RetiredAt IS NULL (a link the source replaced
            // for a version it still lists is never shown).
            var links = rows.Count == 0
                ? []
                : (await c.QueryAsync<LinkRow>(new CommandDefinition($"""
                    SELECT DISTINCT l.Id, l.VersionId, l.SourceId, s.Name AS SourceName, l.Url, l.SizeBytes, l.Sha256Claimed, l.Sha256Observed,
                           l.State, l.LastCheckedAt, s.TrustState AS SourceTrust, s.Status AS SourceStatus,
                           s.LastSuccessAt AS SourceLastSuccessAt, s.CreatedAt AS SourceCreatedAt
                    FROM DownloadLinks l
                    JOIN VersionSources vs ON vs.VersionId = l.VersionId AND vs.SourceId = l.SourceId
                    JOIN Sources s ON s.Id = l.SourceId
                    WHERE l.VersionId IN @ids AND {PublishedFilter.Listing("")}
                    """, new { ids = rows.Select(r => r.Id).ToArray(), grace }, tx, cancellationToken: ct))).ToList();
            var byVersion = links.ToLookup(l => l.VersionId);
            var offlineCutoff = options.Value.OfflineCutoff(clock.GetUtcNow());

            var items = rows.Select(r => new VersionDto(r.Id, r.VariantId, r.VersionRaw, r.BuildRaw.Length == 0 ? null : r.BuildRaw, Utc(r.ReleaseDate),
                    r.MinOS, r.Changelog, Utc(r.FirstSeenAt), Downloads(byVersion[r.Id], offlineCutoff)))
                .ToList();
            var next = more ? PageCursor.Of(VersionsQuery.CursorSortFor(q.ApplicationId, q.VariantId), rows[^1].SortKey, rows[^1].Id).Encode() : null;
            return (Page<VersionDto>?)new Page<VersionDto>(items, next, await RevisionAsync(c, tx, ct));
        }, ct);

    /// <summary>
    /// The export rule for the one link of a version, as the private <c>CatalogReader.CompareLink</c> states it (keep the
    /// two in step): a publisher-verified source's link unless it is known to be broken, then a known-available link, then a
    /// publisher-verified source, then the lowest source id. The lowest link id breaks what is left, so the order is total. Negative when <paramref name="x"/> is the better link.
    /// </summary>
    internal static int CompareLink(LinkRow x, LinkRow y)
    {
        var c = Rank(IsOfficial(x)).CompareTo(Rank(IsOfficial(y)));
        if (c != 0) return c;
        c = Rank(x.State == nameof(LinkState.Available)).CompareTo(Rank(y.State == nameof(LinkState.Available)));
        if (c != 0) return c;
        c = Rank(x.SourceTrust == nameof(TrustState.PublisherVerified)).CompareTo(Rank(y.SourceTrust == nameof(TrustState.PublisherVerified)));
        if (c != 0) return c;
        c = x.SourceId.CompareTo(y.SourceId);
        return c != 0 ? c : x.Id.CompareTo(y.Id);

        static int Rank(bool preferred) => preferred ? 0 : 1;
        static bool IsOfficial(LinkRow l) => l.SourceTrust == nameof(TrustState.PublisherVerified) && l.State != nameof(LinkState.Unavailable);
    }

    /// <summary>The source of a link is one the exports read from now: not an Offline source past its freshness window
    /// (<c>CatalogReader.OfflineFresh</c>, <see cref="CatalogOptions.OfflineCutoff"/>). The public API still shows such a
    /// link (the source is public, its status says why), but no feed would carry it.</summary>
    internal static bool Exported(LinkRow l, DateTime offlineCutoff) =>
        l.SourceStatus != nameof(SourceStatus.Offline) || (l.SourceLastSuccessAt ?? l.SourceCreatedAt) > offlineCutoff;

    /// <summary>The link of one version the exports choose under the current catalog: the best by
    /// <see cref="CompareLink"/> among the <see cref="Exported"/> ones; null when none qualifies.</summary>
    internal static LinkRow? PreferredLink(IEnumerable<LinkRow> links, DateTime offlineCutoff)
    {
        LinkRow? best = null;
        foreach (var l in links)
            if (Exported(l, offlineCutoff) && (best is null || CompareLink(l, best) < 0)) best = l;
        return best;
    }

    /// <summary>The published links of one version: the preferred one first (and marked), then by
    /// <see cref="CompareLink"/>.</summary>
    internal static List<DownloadDto> Downloads(IEnumerable<LinkRow> links, DateTime offlineCutoff)
    {
        var all = links.ToList();
        var preferred = PreferredLink(all, offlineCutoff);
        all.Sort((x, y) =>
        {
            var c = (ReferenceEquals(x, preferred) ? 0 : 1).CompareTo(ReferenceEquals(y, preferred) ? 0 : 1);
            return c != 0 ? c : CompareLink(x, y);
        });
        return all.Select(l => new DownloadDto(l.Id, l.SourceId, l.SourceName, l.Url, l.SizeBytes, l.Sha256Observed ?? l.Sha256Claimed,
                l.Sha256Observed is not null, EnumText.Parse<LinkState>(l.State).ToString(), Utc(l.LastCheckedAt),
                EnumText.Parse<TrustState>(l.SourceTrust).ToString(), ReferenceEquals(l, preferred)))
            .ToList();
    }

    /// <summary>Provenance: the publishable sources listing a published application; null when it is not published.</summary>
    public Task<IReadOnlyList<AppSourceDto>?> GetAppSourcesAsync(long id, CancellationToken ct) =>
        ReadAsync(async (c, tx) =>
        {
            var merged = await c.ExecuteScalarAsync<int>(new CommandDefinition(
                "SELECT COUNT(*) FROM Applications WHERE Id = @id AND MergedIntoId IS NULL", new { id }, tx, cancellationToken: ct));
            if (merged == 0) return null;
            var listedOwners = await ListedOwnersAsync(c, tx, [id], ct);
            var owners = listedOwners.Keys.ToArray();
            var grace = Grace();
            var rows = (await c.QueryAsync<AppSourceRow>(new CommandDefinition($"""
                SELECT s.Id AS SourceId, s.Name, s.CanonicalUrl, s.TrustState, s.Status, COUNT(DISTINCT ver.Id) AS VersionCount,
                       MIN(vs.FirstSeenAt) AS FirstSeenAt, MAX(vs.LastSeenAt) AS LastSeenAt, MIN(vs.AbsentSince IS NOT NULL) AS AllAbsent
                FROM Variants v
                JOIN Versions ver ON ver.VariantId = v.Id
                {PublishedFilter.ListingJoins("ver", "")}
                WHERE v.ApplicationId IN @owners AND {PublishedFilter.Listing("")}
                GROUP BY s.Id, s.Name, s.CanonicalUrl, s.TrustState, s.Status
                ORDER BY s.Id
                """, new { owners, grace }, tx, cancellationToken: ct))).ToList();
            if (rows.Count == 0) return null;
            var repeated = await DuplicateListings.LoadAsync(c, tx, listedOwners, grace, ct);
            // Which of the application's variants each source lists (same listings as above; a list per source, never a
            // GROUP_CONCAT, which cuts long values silently).
            var variants = (await c.QueryAsync<SourceVariantRow>(new CommandDefinition($"""
                    SELECT DISTINCT s.Id AS SourceId, v.Id AS VariantId
                    FROM Variants v
                    JOIN Versions ver ON ver.VariantId = v.Id
                    {PublishedFilter.ListingJoins("ver", "")}
                    WHERE v.ApplicationId IN @owners AND {PublishedFilter.Listing("")}
                    """, new { owners, grace }, tx, cancellationToken: ct)))
                .ToLookup(r => r.SourceId, r => repeated.GetValueOrDefault(r.VariantId, r.VariantId));
            return (IReadOnlyList<AppSourceDto>?)rows.Select(r => new AppSourceDto(r.SourceId, r.Name, r.CanonicalUrl,
                EnumText.Parse<TrustState>(r.TrustState).ToString(), (int)r.VersionCount, Utc(r.FirstSeenAt), Utc(r.LastSeenAt), r.AllAbsent == 1,
                EnumText.Parse<SourceStatus>(r.Status).ToString(), variants[r.SourceId].Distinct().Order().ToList())).ToList();
        }, ct);

    // ------------------------------------------------------------------ classification

    /// <summary>The current catalog revision (one primary-key read), the key of every cached read model.</summary>
    internal async Task<long> CurrentRevisionAsync(CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        return await c.ExecuteScalarAsync<long>(new CommandDefinition("SELECT Revision FROM CatalogState WHERE Id = 1", cancellationToken: ct));
    }

    /// <summary>Categories with published application counts, computed once per catalog revision (and cache TTL).</summary>
    public async Task<IReadOnlyList<CategoryDto>> CategoriesAsync(CancellationToken ct)
    {
        var revision = await CurrentRevisionAsync(ct);
        return await cache.GetAsync("categories", revision,
            () => ReadAsync((c, tx) => CategoriesAsync(c, tx, CancellationToken.None), CancellationToken.None), ct);
    }

    internal async Task<IReadOnlyList<CategoryDto>> CategoriesAsync(MySqlConnection c, MySqlTransaction tx, CancellationToken ct)
    {
        var counts = (await c.QueryAsync<CountRow>(new CommandDefinition(
                $"SELECT a.Category AS `Key`, COUNT(*) AS Count FROM Applications a WHERE {PublishedFilter.AppPublished("a")} GROUP BY a.Category",
                new { grace = Grace() }, tx, cancellationToken: ct)))
            .GroupBy(r => CategorySlug(r.Key))
            .ToDictionary(g => g.Key, g => g.Sum(r => r.Count), StringComparer.Ordinal);
        var categories = await c.QueryAsync<CategoryRow>(new CommandDefinition(
            "SELECT Slug, Name FROM Categories ORDER BY SortOrder, Slug", transaction: tx, cancellationToken: ct));
        return categories.Select(r => new CategoryDto(r.Slug, r.Name, (int)counts.GetValueOrDefault(r.Slug))).ToList();
    }

    /// <summary>The 200 tags with the most published applications (tags with none are left out), computed once per
    /// catalog revision (and cache TTL).</summary>
    public async Task<IReadOnlyList<TagDto>> TagsAsync(CancellationToken ct)
    {
        var revision = await CurrentRevisionAsync(ct);
        return await cache.GetAsync("tags", revision, () => ComputeTagsAsync(CancellationToken.None), ct);
    }

    private Task<IReadOnlyList<TagDto>> ComputeTagsAsync(CancellationToken ct) =>
        ReadAsync(async (c, tx) => (IReadOnlyList<TagDto>)(await c.QueryAsync<TagRow>(new CommandDefinition($"""
                SELECT t.Slug, t.Name, COUNT(*) AS AppCount
                FROM Tags t JOIN ApplicationTags tg ON tg.TagId = t.Id JOIN Applications a ON a.Id = tg.ApplicationId
                WHERE {PublishedFilter.AppPublished("a")}
                GROUP BY t.Id, t.Slug, t.Name
                ORDER BY AppCount DESC, t.Slug
                LIMIT 200
                """, new { grace = Grace() }, tx, cancellationToken: ct)))
            .Select(r => new TagDto(r.Slug, r.Name, (int)r.AppCount)).ToList(), ct);

    // ------------------------------------------------------------------ updates feed

    /// <summary>Published versions, newest first by release date (first-seen time when the upstream gives none). The
    /// first page without a day filter (what the home page asks for) is cached per catalog revision.</summary>
    public async Task<Page<UpdateDto>> UpdatesAsync(UpdatesQuery q, CancellationToken ct)
    {
        if (q.Cursor is not null || q.Days is not null || q.Limit > CachedUpdatesMaxLimit) return await ComputeUpdatesAsync(q, ct);
        var revision = await CurrentRevisionAsync(ct);
        var key = $"updates:{q.Category?.ToString() ?? "all"}:{q.Limit.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
        return await cache.GetAsync(key, revision, () => ComputeUpdatesAsync(q, CancellationToken.None), ct);
    }

    /// <summary>
    /// The /updates keyset query. It walks <c>IX_Versions_UpdateKey</c> backwards (STRAIGHT_JOIN keeps Versions first so
    /// the optimizer cannot start from Applications and sort everything) and stops after one page of published rows;
    /// the cursor is written as a range on the index. A rare category can make the walk longer, never unbounded beyond
    /// the versions newer than the cursor. A version of a merged application is listed under the application it is
    /// merged into (<see cref="PublishedFilter.ListedUnder"/>, primary-key lookups along the chain), with that
    /// application's name, icon and category and the build's own bundle ID, as in the exports.
    /// </summary>
    internal static string BuildUpdatesSql(UpdatesQuery q, DynamicParameters p, DateTimeOffset now)
    {
        var sql = new StringBuilder($"""
            SELECT {IndexWalkHint} ver.Id AS VersionId, ver.VersionRaw, ver.ReleaseDate, ver.FirstSeenAt, ver.UpdateKey AS SortKey,
                   v.Id AS VariantId, v.Label AS VariantLabel, a.Id AS AppId, a.Name AS AppName, lu_o.CanonicalBundleId AS Bundle,
                   {DisplayColumn("a", "IconUrl")} AS IconUrl, a.Category
            FROM Versions ver
            STRAIGHT_JOIN Variants v ON v.Id = ver.VariantId
            {PublishedFilter.ListedUnderJoins("v.ApplicationId", "lu_", "STRAIGHT_JOIN")}
            STRAIGHT_JOIN Applications a ON a.Id = {PublishedFilter.ListedUnder("lu_")}
            WHERE a.MergedIntoId IS NULL
            """);
        // The category test is cheap and comes before the published EXISTS (MySQL evaluates the AND-list in order).
        if (q.Category is { } cat)
        {
            sql.Append(" AND a.Category = @category");
            p.Add("category", cat.ToString());
        }

        sql.Append(" AND ").Append(PublishedFilter.VersionPublished("ver"));

        if (q.Days is { } days)
        {
            sql.Append(" AND ver.UpdateKey >= @since");
            p.Add("since", now.UtcDateTime.AddDays(-days));
        }

        if (q.Cursor is { } cur)
        {
            sql.Append(" AND ver.UpdateKey <= @ck AND (ver.UpdateKey < @ck OR ver.Id < @cid)");
            p.Add("ck", cur.KeyAsDateTime());
            p.Add("cid", cur.Id);
        }

        sql.Append(" ORDER BY ver.UpdateKey DESC, ver.Id DESC LIMIT @take");
        return sql.ToString();
    }

    private Task<Page<UpdateDto>> ComputeUpdatesAsync(UpdatesQuery q, CancellationToken ct) =>
        ReadAsync(async (c, tx) =>
        {
            var p = new DynamicParameters(new { grace = Grace(), take = q.Limit + 1 });
            var sql = BuildUpdatesSql(q, p, clock.GetUtcNow());
            var rows = (await c.QueryAsync<UpdateRow>(new CommandDefinition(sql, p, tx, cancellationToken: ct))).ToList();
            var more = rows.Count > q.Limit;
            if (more) rows.RemoveAt(rows.Count - 1);
            // Repeated listings are dropped after the page was read, so a page may be shorter than its limit; the cursor is
            // still that of the last row read.
            var repeated = rows.Count == 0 ? new Dictionary<long, long>()
                : await DuplicateListings.LoadAsync(c, tx, await ListedOwnersAsync(c, tx, rows.Select(r => r.AppId).Distinct().ToList(), ct), Grace(), ct);
            var items = rows.Where(r => !repeated.ContainsKey(r.VariantId)).Select(r => new UpdateDto(r.AppId, r.AppName, r.Bundle, r.IconUrl, CategorySlug(r.Category), r.VariantId, r.VariantLabel,
                r.VersionRaw, Utc(r.ReleaseDate), Utc(r.FirstSeenAt))).ToList();
            var next = more ? PageCursor.Of(UpdatesQuery.CursorSort, rows[^1].SortKey, rows[^1].VersionId).Encode() : null;
            return new Page<UpdateDto>(items, next, await RevisionAsync(c, tx, ct));
        }, ct);
}
