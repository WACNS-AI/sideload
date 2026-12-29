using System.Text;
using Dapper;
using IPAHub.Application.Normalization;
using IPAHub.Contracts;
using IPAHub.Domain;
using IPAHub.Infrastructure.Persistence;
using MySqlConnector;

namespace IPAHub.Infrastructure.ReadModels;

/// <summary>
/// Public sources directory (spec §12): approved, publishable sources only (the same source rule as the exports, see
/// <see cref="PublishedFilter.Source"/>). Pending, validating, quarantined, disabled, retired or rights-unknown sources
/// are invisible here and answer 404 by id.
/// <para>Everything about a source's published applications (its app count and categories, the <c>category</c> filter,
/// the app-count sorts and the counts of /sources/summary) comes from <see cref="SourceFacets"/>, one read model per
/// catalog revision, so the list, its filters and its summary agree with each other and with /sources/{id}/apps.</para>
/// </summary>
public sealed class SourceQueries(CatalogQueries catalog, SourceFacetQueries facetQueries)
{
    public const int HealthSamples = 50;
    public static readonly TimeSpan AvailabilityWindow = TimeSpan.FromDays(7);

    /// <summary>The order of the trust facet (contract: most reviewed first), for the keys that are publishable.</summary>
    private static readonly IReadOnlyList<TrustState> TrustFacetOrder = new[] { TrustState.PublisherVerified, TrustState.CommunityReviewed, TrustState.Unreviewed }
        .Where(PublishedFilter.SourceTrusts.Contains)
        .Concat(PublishedFilter.SourceTrusts.Where(t => t is not (TrustState.PublisherVerified or TrustState.CommunityReviewed or TrustState.Unreviewed)))
        .ToList();

    /// <summary>Sort key of <see cref="SourceSort.ChangedDesc"/>: the last content change, and a fixed minimum date for a
    /// source that never changed, so those come last and still have a key a cursor can carry. The cursor predicate, the
    /// ORDER BY and the cursor value all use this one expression.</summary>
    internal const string ChangedKeySql = "COALESCE(" + LastChangedSql + ", " + CatalogQueries.NotPublishedSql + ")";

    /// <summary>A source time column as the public answers show it: unknown (NULL) while it is earlier than
    /// <c>Sources.ListedSince</c>, the time the source last became Listed after being Unlisted (unlisted sources), so no
    /// date of its unlisted period is published. A source that was never relisted (ListedSince NULL) shows the column.</summary>
    private static string SinceListedSql(string column) =>
        $"CASE WHEN s.ListedSince IS NOT NULL AND s.{column} < s.ListedSince THEN NULL ELSE s.{column} END";

    /// <summary><see cref="SinceListedSql"/> of LastChangedAt (a constant, for <see cref="ChangedKeySql"/>).</summary>
    private const string LastChangedSql = "CASE WHEN s.ListedSince IS NOT NULL AND s.LastChangedAt < s.ListedSince THEN NULL ELSE s.LastChangedAt END";

    /// <summary>The selected columns. CreatedAt is reported as ListedSince when that is later; LastSuccessAt, LastChangedAt
    /// and LastFetchAt go through <see cref="SinceListedSql"/>.</summary>
    private static readonly string Columns = $"""
        s.Id, s.Name, s.CanonicalUrl, s.Format, s.Status, s.TrustState, s.IconUrl, s.Description, s.EntryCount,
        {SinceListedSql("LastSuccessAt")} AS LastSuccessAt, {LastChangedSql} AS LastChangedAt, s.QualityScore, s.QualitySamples,
        s.Website, s.ActivityTier, s.NextRunAt, s.ConsecutiveFailures,
        GREATEST(s.CreatedAt, COALESCE(s.ListedSince, s.CreatedAt)) AS CreatedAt, {SinceListedSql("LastFetchAt")} AS LastFetchAt,
        s.RightsState
        """;

    private sealed class Row
    {
        public long Id { get; set; }
        public string Name { get; set; } = "";
        public string CanonicalUrl { get; set; } = "";
        public string Format { get; set; } = "";
        public string Status { get; set; } = "";
        public string TrustState { get; set; } = "";
        public string? IconUrl { get; set; }
        public string? Description { get; set; }
        public int EntryCount { get; set; }
        public DateTime? LastSuccessAt { get; set; }
        public DateTime? LastChangedAt { get; set; }
        public decimal? QualityScore { get; set; }
        public int QualitySamples { get; set; }
        public string? Website { get; set; }
        public string ActivityTier { get; set; } = "";
        public DateTime? NextRunAt { get; set; }
        public int ConsecutiveFailures { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime? LastFetchAt { get; set; }
        public string RightsState { get; set; } = "";
        /// <summary><see cref="ChangedKeySql"/>; selected by the keyset list only.</summary>
        public DateTime ChangedKey { get; set; }

        public SourceSummary ToSummary(SourceFacets facets)
        {
            double? score = QualityScore is { } q ? (double)q : null;
            return new SourceSummary(Id, Name, CanonicalUrl, EnumText.Parse<SourceFormat>(Format).ToString(), EnumText.Parse<SourceStatus>(Status).ToString(),
                EnumText.Parse<TrustState>(TrustState).ToString(), IconUrl, Description, EntryCount, CatalogQueries.Utc(LastSuccessAt),
                CatalogQueries.Utc(LastChangedAt), score, Domain.QualityScore.BandOf(score).ToString(), QualitySamples,
                CatalogQueries.Utc(LastFetchAt), ConsecutiveFailures, EnumText.Parse<RightsState>(RightsState).ToString(), facets.AppCount(Id),
                facets.CategoriesOf(Id));
        }
    }

    private sealed class IconRow
    {
        public long Id { get; set; }
        public string IconUrl { get; set; } = "";
    }

    /// <summary>The icons of applications <c>@ids</c>, only while they may be shown (<see cref="CatalogQueries.DisplayPublishable"/>).</summary>
    internal static readonly string AppIconsSql =
        $"SELECT a.Id, a.IconUrl FROM Applications a WHERE a.Id IN @ids AND a.IconUrl IS NOT NULL AND {CatalogQueries.DisplayPublishable("a")}";

    /// <summary>Gives each row without an icon that of its first published application (<see cref="SourceFacets.IconApp"/>).
    /// The icon is read here and not taken from the facets, which may be stale: an icon whose provider was since blocked
    /// or made Unlisted must not be shown.</summary>
    private static async Task FillIconsAsync(MySqlConnection c, MySqlTransaction tx, IReadOnlyCollection<Row> rows, SourceFacets facets, CancellationToken ct)
    {
        var without = rows.Where(r => r.IconUrl is null && facets.IconApp(r.Id) is not null).ToList();
        if (without.Count == 0) return;
        var ids = without.Select(r => facets.IconApp(r.Id)!.Value).Distinct().ToList();
        var icons = (await c.QueryAsync<IconRow>(new CommandDefinition(AppIconsSql, new { ids }, tx, cancellationToken: ct)))
            .ToDictionary(i => i.Id, i => i.IconUrl);
        foreach (var r in without) r.IconUrl = icons.GetValueOrDefault(facets.IconApp(r.Id)!.Value);
    }

    /// <summary>What the summary counts need of one source.</summary>
    internal sealed class FacetRow
    {
        public long Id { get; set; }
        public string Status { get; set; } = "";
        public string TrustState { get; set; } = "";
    }

    private sealed class FetchRow
    {
        public DateTime StartedAt { get; set; }
        public int DurationMs { get; set; }
        public int? HttpStatus { get; set; }
        public string Result { get; set; } = "";
        public long? Bytes { get; set; }
        public string? ErrorCode { get; set; }
        public int? EntryCount { get; set; }
    }

    private sealed class AvailabilityRow
    {
        public long Total { get; set; }
        public long Ok { get; set; }
    }

    /// <summary>
    /// The WHERE clause of the directory for <paramref name="q"/>: public sources, then status, trust, text and
    /// category. <paramref name="inCategory"/> is the set of sources with a published application in the wanted category
    /// (from <see cref="SourceFacets"/>; null without a category filter, never empty here). Values are parameters.
    /// </summary>
    internal static string Where(SourcesQuery q, DynamicParameters p, IReadOnlyCollection<long>? inCategory)
    {
        var sql = new StringBuilder(PublishedFilter.Source("s"));
        if (q.Status is { } st)
        {
            sql.Append(" AND s.Status = @status");
            p.Add("status", st.ToString());
        }

        if (q.Trust is { } trust)
        {
            sql.Append(" AND s.TrustState = @trust");
            p.Add("trust", trust.ToString());
        }

        AppendText(sql, q, p);
        if (inCategory is not null)
        {
            sql.Append(" AND s.Id IN @inCategory");
            p.Add("inCategory", inCategory);
        }

        return sql.ToString();
    }

    private static void AppendText(StringBuilder sql, SourcesQuery q, DynamicParameters p)
    {
        if (q.LikeText is not { } like) return;
        sql.Append(" AND (s.Name LIKE CONCAT('%', @like, '%') ESCAPE '\\\\' OR s.CanonicalUrl LIKE CONCAT('%', @like, '%') ESCAPE '\\\\')");
        p.Add("like", like);
    }

    /// <summary>The sources with a published application in the query's category; null when it has no category filter.</summary>
    private static IReadOnlyList<long>? InCategory(SourcesQuery q, SourceFacets facets) =>
        q.Category is { } category ? facets.SourcesIn(Classifier.Slug(category)) : null;

    public async Task<Page<SourceSummary>> ListAsync(SourcesQuery q, CancellationToken ct)
    {
        var facets = await facetQueries.GetAsync(ct);
        return await catalog.ReadAsync(async (c, tx) =>
        {
            var inCategory = InCategory(q, facets);
            // No source lists the category: an empty page, not an empty IN list.
            if (inCategory is { Count: 0 }) return new Page<SourceSummary>([], null, await CatalogQueries.RevisionAsync(c, tx, ct));
            return q.Sort is SourceSort.AppsDesc or SourceSort.AppsAsc
                ? await ListByAppsAsync(c, tx, q, facets, inCategory, ct)
                : await ListByKeysetAsync(c, tx, q, facets, inCategory, ct);
        }, ct);
    }

    /// <summary>The orders SQL can page by an indexed or cheap key: name, upstream entry count, last change.</summary>
    private static async Task<Page<SourceSummary>> ListByKeysetAsync(MySqlConnection c, MySqlTransaction tx, SourcesQuery q, SourceFacets facets,
        IReadOnlyList<long>? inCategory, CancellationToken ct)
    {
        var p = new DynamicParameters(new { take = q.Limit + 1 });
        var sql = new StringBuilder($"SELECT {Columns}, {ChangedKeySql} AS ChangedKey FROM Sources s WHERE ").Append(Where(q, p, inCategory));
        if (q.Cursor is { } cur)
        {
            sql.Append(q.Sort switch
            {
                SourceSort.EntriesDesc => " AND (s.EntryCount < @ck OR (s.EntryCount = @ck AND s.Id > @cid))",
                SourceSort.EntriesAsc => " AND (s.EntryCount > @ck OR (s.EntryCount = @ck AND s.Id > @cid))",
                SourceSort.ChangedDesc => $" AND ({ChangedKeySql} < @ck OR ({ChangedKeySql} = @ck AND s.Id > @cid))",
                _ => " AND (s.Name > @ck OR (s.Name = @ck AND s.Id > @cid))",
            });
            switch (q.Sort)
            {
                case SourceSort.Name: p.Add("ck", cur.KeyAsString(), System.Data.DbType.String); break;
                case SourceSort.ChangedDesc: p.Add("ck", cur.KeyAsDateTime()); break;
                default: p.Add("ck", cur.KeyAsInt64()); break;
            }

            p.Add("cid", cur.Id);
        }

        sql.Append(q.Sort switch
        {
            SourceSort.EntriesDesc => " ORDER BY s.EntryCount DESC, s.Id LIMIT @take",
            SourceSort.EntriesAsc => " ORDER BY s.EntryCount, s.Id LIMIT @take",
            SourceSort.ChangedDesc => $" ORDER BY {ChangedKeySql} DESC, s.Id LIMIT @take",
            _ => " ORDER BY s.Name, s.Id LIMIT @take",
        });
        var rows = (await c.QueryAsync<Row>(new CommandDefinition(sql.ToString(), p, tx, cancellationToken: ct))).ToList();
        var more = rows.Count > q.Limit;
        if (more) rows.RemoveAt(rows.Count - 1);
        var next = !more ? null : (q.Sort switch
        {
            SourceSort.Name => PageCursor.Of(q.CursorSort, rows[^1].Name, rows[^1].Id),
            SourceSort.ChangedDesc => PageCursor.Of(q.CursorSort, rows[^1].ChangedKey, rows[^1].Id),
            _ => PageCursor.Of(q.CursorSort, rows[^1].EntryCount, rows[^1].Id),
        }).Encode();
        await FillIconsAsync(c, tx, rows, facets, ct);
        return new Page<SourceSummary>(rows.Select(r => r.ToSummary(facets)).ToList(), next, await CatalogQueries.RevisionAsync(c, tx, ct));
    }

    /// <summary>
    /// The app-count orders. The count is not a column (it comes from <see cref="SourceFacets"/>), and the directory is
    /// a few hundred rows at most, so the ids matching the filters are read once, ordered and cut in memory
    /// (<see cref="PageByApps"/>), and only the page's rows are loaded.
    /// </summary>
    private static async Task<Page<SourceSummary>> ListByAppsAsync(MySqlConnection c, MySqlTransaction tx, SourcesQuery q, SourceFacets facets,
        IReadOnlyList<long>? inCategory, CancellationToken ct)
    {
        var p = new DynamicParameters();
        var matching = (await c.QueryAsync<long>(new CommandDefinition($"SELECT s.Id FROM Sources s WHERE {Where(q, p, inCategory)}", p, tx,
            cancellationToken: ct))).ToList();
        (long Count, long Id)? after = q.Cursor is { } cur ? (cur.KeyAsInt64(), cur.Id) : null;
        var (ids, more) = PageByApps(matching, facets.AppCount, q.Sort == SourceSort.AppsDesc, after, q.Limit);
        var revision = await CatalogQueries.RevisionAsync(c, tx, ct);
        if (ids.Count == 0) return new Page<SourceSummary>([], null, revision);

        var rows = (await c.QueryAsync<Row>(new CommandDefinition(
                $"SELECT {Columns} FROM Sources s WHERE s.Id IN @ids AND {PublishedFilter.Source("s")}", new { ids }, tx, cancellationToken: ct)))
            .ToDictionary(r => r.Id);
        await FillIconsAsync(c, tx, rows.Values, facets, ct);
        var items = ids.Where(rows.ContainsKey).Select(id => rows[id].ToSummary(facets)).ToList();
        var next = more ? PageCursor.Of(q.CursorSort, (long)facets.AppCount(ids[^1]), ids[^1]).Encode() : null;
        return new Page<SourceSummary>(items, next, revision);
    }

    /// <summary>
    /// One page of <paramref name="ids"/> ordered by published app count (descending or ascending), then id ascending:
    /// the rows after the cursor position <paramref name="after"/> (the count and id of the previous page's last row),
    /// at most <paramref name="limit"/> of them, and whether more follow. Ties and sources without applications (count 0)
    /// have a total order through the id, so pages neither repeat nor skip a source.
    /// </summary>
    internal static (IReadOnlyList<long> Ids, bool More) PageByApps(IEnumerable<long> ids, Func<long, int> appCount, bool descending,
        (long Count, long Id)? after, int limit)
    {
        var keyed = ids.Distinct().Select(id => (Count: (long)appCount(id), Id: id));
        if (after is var (count, lastId))
            keyed = keyed.Where(k => k.Count == count ? k.Id > lastId : descending ? k.Count < count : k.Count > count);
        var ordered = (descending ? keyed.OrderByDescending(k => k.Count) : keyed.OrderBy(k => k.Count)).ThenBy(k => k.Id)
            .Take(limit + 1)
            .Select(k => k.Id)
            .ToList();
        var more = ordered.Count > limit;
        if (more) ordered.RemoveAt(ordered.Count - 1);
        return (ordered, more);
    }

    /// <summary>
    /// Counts for the directory's filters (GET /sources/summary). The public sources matching the text filter are read
    /// once; everything else is counted in memory with <see cref="SourceFacets"/> (<see cref="Summarize"/>), by the same
    /// rules as <see cref="ListAsync"/>: <c>Matching</c> is the number of sources that list returns over all its pages.
    /// </summary>
    public async Task<SourcesSummaryDto> SummaryAsync(SourcesQuery q, CancellationToken ct)
    {
        var facets = await facetQueries.GetAsync(ct);
        return await catalog.ReadAsync(async (c, tx) =>
        {
            var total = await c.ExecuteScalarAsync<int>(new CommandDefinition(
                $"SELECT COUNT(*) FROM Sources s WHERE {PublishedFilter.Source("s")}", transaction: tx, cancellationToken: ct));
            var p = new DynamicParameters();
            var sql = new StringBuilder($"SELECT s.Id, s.Status, s.TrustState FROM Sources s WHERE {PublishedFilter.Source("s")}");
            AppendText(sql, q, p);
            var rows = (await c.QueryAsync<FacetRow>(new CommandDefinition(sql.ToString(), p, tx, cancellationToken: ct))).ToList();
            return Summarize(total, rows, facets, q, await CatalogQueries.RevisionAsync(c, tx, ct));
        }, ct);
    }

    /// <summary>
    /// The summary of <paramref name="rows"/> (the public sources matching the text filter). Each facet list is counted
    /// with the other filters applied and its own left out, so a count is the number of sources the list would return
    /// after choosing that value; every key is present, zero counts included.
    /// </summary>
    internal static SourcesSummaryDto Summarize(int total, IReadOnlyList<FacetRow> rows, SourceFacets facets, SourcesQuery q, long revision)
    {
        var slug = q.Category is { } category ? Classifier.Slug(category) : null;
        var sources = rows.Select(r => (r.Id, Status: EnumText.Parse<SourceStatus>(r.Status), Trust: EnumText.Parse<TrustState>(r.TrustState))).ToList();
        bool StatusOk(SourceStatus s) => q.Status is not { } wanted || s == wanted;
        bool TrustOk(TrustState t) => q.Trust is not { } wanted || t == wanted;
        bool CategoryOk(long id) => slug is null || facets.Lists(id, slug);

        var matching = sources.Count(s => StatusOk(s.Status) && TrustOk(s.Trust) && CategoryOk(s.Id));
        var byStatus = PublishedFilter.SourceStatuses
            .Select(k => new FacetCount(k.ToString(), sources.Count(s => s.Status == k && TrustOk(s.Trust) && CategoryOk(s.Id))))
            .ToList();
        var byTrust = TrustFacetOrder
            .Select(k => new FacetCount(k.ToString(), sources.Count(s => s.Trust == k && StatusOk(s.Status) && CategoryOk(s.Id))))
            .ToList();
        var byCategory = facets.Categories
            .Select(k => new FacetCount(k.Slug, sources.Count(s => StatusOk(s.Status) && TrustOk(s.Trust) && facets.Lists(s.Id, k.Slug))))
            .ToList();
        return new SourcesSummaryDto(total, matching, byStatus, byTrust, byCategory, revision);
    }

    private static Task<Row?> FindAsync(MySqlConnection c, MySqlTransaction tx, long id, CancellationToken ct) =>
        c.QuerySingleOrDefaultAsync<Row>(new CommandDefinition($"SELECT {Columns} FROM Sources s WHERE s.Id = @id AND {PublishedFilter.Source("s")}",
            new { id }, tx, cancellationToken: ct));

    /// <summary>True when <paramref name="id"/> is a publishable source.</summary>
    public Task<bool> IsPublicAsync(long id, CancellationToken ct) =>
        catalog.ReadAsync(async (c, tx) => await FindAsync(c, tx, id, ct) is not null, ct);

    public async Task<SourceDetail?> GetAsync(long id, CancellationToken ct)
    {
        var facets = await facetQueries.GetAsync(ct);
        return await catalog.ReadAsync(async (c, tx) =>
        {
            var r = await FindAsync(c, tx, id, ct);
            if (r is null) return null;
            await FillIconsAsync(c, tx, [r], facets, ct);
            return (SourceDetail?)new SourceDetail(r.ToSummary(facets), r.Website, EnumText.Parse<ActivityTier>(r.ActivityTier).ToString(), CatalogQueries.Utc(r.NextRunAt),
                    r.ConsecutiveFailures, CatalogQueries.Utc(r.CreatedAt));
        }, ct);
    }

    /// <summary>Fetch history from before a source was last made Listed is never public. The transition deletes those rows,
    /// but a fetch that started while the source was Unlisted can finish (and record its row with its original start time)
    /// after the transition committed, so the cutoff is applied where history is read as well.</summary>
    internal const string ListedSinceCutoff = "(s.ListedSince IS NULL OR h.StartedAt >= s.ListedSince)";

    /// <summary>The last <see cref="HealthSamples"/> fetches and the share of successful fetches over the last 7 days
    /// (null when there were none). Error messages are not exposed, only stable error codes.</summary>
    public Task<SourceHealthDto?> GetHealthAsync(long id, DateTimeOffset now, CancellationToken ct) =>
        catalog.ReadAsync(async (c, tx) =>
        {
            if (await FindAsync(c, tx, id, ct) is null) return null;
            var recent = (await c.QueryAsync<FetchRow>(new CommandDefinition($"""
                SELECT h.StartedAt, h.DurationMs, h.HttpStatus, h.Result, h.Bytes, h.ErrorCode, h.EntryCount
                FROM SourceFetchHistory h JOIN Sources s ON s.Id = h.SourceId
                WHERE h.SourceId = @id AND {ListedSinceCutoff}
                ORDER BY h.StartedAt DESC, h.Id DESC LIMIT @take
                """, new { id, take = HealthSamples }, tx, cancellationToken: ct))).ToList();
            var ok = new[] { nameof(FetchOutcome.Changed), nameof(FetchOutcome.NotModified), nameof(FetchOutcome.Unchanged) };
            var a = await c.QuerySingleAsync<AvailabilityRow>(new CommandDefinition($"""
                SELECT COUNT(*) AS Total, CAST(COALESCE(SUM(h.Result IN @ok), 0) AS SIGNED) AS Ok
                FROM SourceFetchHistory h JOIN Sources s ON s.Id = h.SourceId
                WHERE h.SourceId = @id AND h.StartedAt >= @since AND {ListedSinceCutoff}
                """, new { id, ok, since = (now - AvailabilityWindow).UtcDateTime }, tx, cancellationToken: ct));
            double? availability = a.Total == 0 ? null : Math.Round(100.0 * a.Ok / a.Total, 1);
            return (SourceHealthDto?)new SourceHealthDto(id, availability, (int)a.Total,
                recent.Select(r => new FetchSampleDto(CatalogQueries.Utc(r.StartedAt), r.DurationMs, r.HttpStatus, r.Result,
                    r.Bytes, r.ErrorCode, r.EntryCount)).ToList());
        }, ct);
}
