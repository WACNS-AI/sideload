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
/// tags and the updates feed. Only published data (<see cref="PublishedFilter"/>); every count, latest version and
/// score is derived from published listings only. Keyset pagination with an id tie-break. All SQL text is fixed or
/// assembled from fixed fragments chosen by validated enums; values are always parameters.
/// </summary>
public sealed class CatalogQueries(Db db, IOptions<CatalogOptions> options, TimeProvider clock)
{
    private const string UpdateKey = "COALESCE(ver.ReleaseDate, ver.FirstSeenAt)";
    private const string MatchExpr = "MATCH(a.Name, a.CanonicalBundleId, a.Description) AGAINST (@terms IN BOOLEAN MODE)";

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
        public long AppId { get; set; }
        public long VariantId { get; set; }
        public string VariantKey { get; set; } = "";
        public string Label { get; set; } = "";
        public string Modification { get; set; } = "";
        public string Provenance { get; set; } = "";
        public long VersionId { get; set; }
        public string VersionRaw { get; set; } = "";
        public DateTime? ReleaseDate { get; set; }
        public DateTime FirstSeenAt { get; set; }
        public long SourceId { get; set; }
        public string SourceTrust { get; set; } = "";
        public decimal? SourceScore { get; set; }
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

    private sealed class LinkRow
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
    }

    private sealed class AppSourceRow
    {
        public long SourceId { get; set; }
        public string Name { get; set; } = "";
        public string CanonicalUrl { get; set; } = "";
        public string TrustState { get; set; } = "";
        public long VersionCount { get; set; }
        public DateTime FirstSeenAt { get; set; }
        public DateTime LastSeenAt { get; set; }
        public long AllAbsent { get; set; }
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

    private const string AppColumns = """
        a.Id, a.Name, a.CanonicalBundleId AS Bundle, d.Name AS Developer, a.Subtitle, a.Description, a.IconUrl, a.Category,
        a.CreatedAt, a.UpdatedAt
        """;

    private DateTime Grace() => PublishedFilter.Grace(clock.GetUtcNow(), options.Value);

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
        var result = await work(c, tx);
        await tx.CommitAsync(ct);
        return result;
    }

    // ------------------------------------------------------------------ applications

    public Task<Page<AppSummary>> ListAppsAsync(AppListQuery q, CancellationToken ct) =>
        ReadAsync(async (c, tx) =>
        {
            var p = new DynamicParameters();
            p.Add("grace", Grace());
            p.Add("take", q.Limit + 1);
            var sql = BuildAppListSql(q, p, clock.GetUtcNow());
            var keys = (await c.QueryAsync<KeyRow>(new CommandDefinition(sql, p, tx, cancellationToken: ct))).ToList();
            var more = keys.Count > q.Limit;
            if (more) keys.RemoveAt(keys.Count - 1);
            var items = await SummariesAsync(c, tx, keys.Select(k => k.Id).ToList(), ct);
            var next = more ? CursorFor(q.CursorSort, keys[^1]).Encode() : null;
            return new Page<AppSummary>(items, next, await RevisionAsync(c, tx, ct));
        }, ct);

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

    /// <summary>Score of an app: the best quality score among the sources that publish it (as in the exports); -1 when unknown.</summary>
    private static string ScoreExpr(string app) =>
        $"COALESCE((SELECT MAX(sc_s.QualityScore) FROM Variants sc_var JOIN Versions sc_ver ON sc_ver.VariantId = sc_var.Id " +
        $"{PublishedFilter.ListingJoins("sc_ver", "sc_")} WHERE sc_var.ApplicationId = {app}.Id AND {PublishedFilter.Listing("sc_")}), -1)";

    private static string OsKey(string col)
    {
        var x = $"CONCAT({col}, '.0.0')";
        return $"(CAST(SUBSTRING_INDEX({x}, '.', 1) AS UNSIGNED) * 10000 " +
               $"+ CAST(SUBSTRING_INDEX(SUBSTRING_INDEX({x}, '.', 2), '.', -1) AS UNSIGNED) * 100 " +
               $"+ CAST(SUBSTRING_INDEX(SUBSTRING_INDEX({x}, '.', 3), '.', -1) AS UNSIGNED))";
    }

    internal static string BuildAppListSql(AppListQuery q, DynamicParameters p, DateTimeOffset now)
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
            listing.Add("COALESCE(pa_ver.ReleaseDate, pa_ver.FirstSeenAt) >= @since");
            p.Add("since", now.UtcDateTime.AddDays(-days));
        }

        var where = new StringBuilder(PublishedFilter.AppPublished("a", "pa_", listing.Count == 0 ? null : string.Join(" AND ", listing)));
        if (q.Category is { } cat)
        {
            where.Append(" AND a.Category = @category");
            p.Add("category", cat.ToString());
        }

        if (q.Tag is { } tag)
        {
            where.Append(" AND EXISTS (SELECT 1 FROM ApplicationTags tg JOIN Tags t ON t.Id = tg.TagId WHERE tg.ApplicationId = a.Id AND t.Slug = @tag)");
            p.Add("tag", tag);
        }

        if (q.MinScore is { } min)
        {
            where.Append(" AND ").Append(ScoreExpr("a")).Append(" >= @minScore");
            p.Add("minScore", (decimal)min);
        }

        if (q.Search is { } s)
        {
            var parts = new List<string>();
            if (s.BooleanQuery is not null)
            {
                parts.Add(MatchExpr);
                p.Add("terms", s.BooleanQuery);
            }

            if (s.ExactBundleId is not null)
            {
                parts.Add("a.CanonicalBundleId = @bundle");
                p.Add("bundle", s.ExactBundleId);
            }

            where.Append(" AND (").Append(string.Join(" OR ", parts)).Append(')');
        }

        var sortExpr = q.Sort switch
        {
            AppSort.Name => "a.Name",
            AppSort.Created => "a.CreatedAt",
            AppSort.Score => ScoreExpr("a"),
            AppSort.Relevance => RelevanceExpr(q.Search!),
            _ => "a.UpdatedAt",
        };

        var sql = new StringBuilder();
        sql.Append("SELECT x.Id, x.SortKey FROM (SELECT a.Id, ").Append(sortExpr).Append(" AS SortKey FROM Applications a WHERE ")
            .Append(where).Append(") x");

        var cmp = q.Descending ? "<" : ">";
        if (q.Cursor is { } cur)
        {
            sql.Append(" WHERE (x.SortKey ").Append(cmp).Append(" @ck OR (x.SortKey = @ck AND x.Id ").Append(cmp).Append(" @cid))");
            p.Add("cid", cur.Id);
            switch (q.Sort)
            {
                case AppSort.Name: p.Add("ck", cur.KeyAsString(), DbType.String); break;
                case AppSort.Score: p.Add("ck", cur.KeyAsDecimal()); break;
                case AppSort.Relevance: p.Add("ck", cur.KeyAsInt64()); break;
                default: p.Add("ck", cur.KeyAsDateTime()); break;
            }
        }

        var dir = q.Descending ? "DESC" : "ASC";
        sql.Append(" ORDER BY x.SortKey ").Append(dir).Append(", x.Id ").Append(dir).Append(" LIMIT @take");
        return sql.ToString();
    }

    /// <summary>Exact bundle-ID match first, then FULLTEXT relevance quantized to an integer so the cursor key compares
    /// exactly (no float equality).</summary>
    private static string RelevanceExpr(SearchTerms s)
    {
        var exact = s.ExactBundleId is null ? "0" : "(CASE WHEN a.CanonicalBundleId = @bundle THEN 1000000000000 ELSE 0 END)";
        var relevance = s.BooleanQuery is null ? "0" : $"LEAST(CAST(ROUND({MatchExpr} * 1000000) AS SIGNED), 999999999999)";
        return $"CAST({exact} + {relevance} AS SIGNED)";
    }

    internal async Task<IReadOnlyList<AppSummary>> SummariesAsync(MySqlConnection c, MySqlTransaction tx, IReadOnlyList<long> ids, CancellationToken ct)
    {
        if (ids.Count == 0) return [];
        var apps = (await c.QueryAsync<AppRow>(new CommandDefinition(
                $"SELECT {AppColumns} FROM Applications a LEFT JOIN Developers d ON d.Id = a.DeveloperId WHERE a.Id IN @ids",
                new { ids }, tx, cancellationToken: ct)))
            .ToDictionary(a => a.Id);
        var listings = (await ListingsAsync(c, tx, ids, ct)).ToLookup(r => r.AppId);
        var result = new List<AppSummary>(ids.Count);
        foreach (var id in ids)
        {
            if (!apps.TryGetValue(id, out var a)) continue;
            var rows = listings[id].ToList();
            if (rows.Count == 0) continue; // unpublished between the two statements; never show it
            result.Add(Summary(a, rows));
        }

        return result;
    }

    private async Task<IReadOnlyList<ListingRow>> ListingsAsync(MySqlConnection c, MySqlTransaction tx, IReadOnlyList<long> appIds, CancellationToken ct) =>
        (await c.QueryAsync<ListingRow>(new CommandDefinition($"""
            SELECT DISTINCT v.ApplicationId AS AppId, v.Id AS VariantId, v.VariantKey, v.Label, v.ModificationType AS Modification,
                   v.ProvenanceState AS Provenance, ver.Id AS VersionId, ver.VersionRaw, ver.ReleaseDate, ver.FirstSeenAt,
                   s.Id AS SourceId, s.TrustState AS SourceTrust, s.QualityScore AS SourceScore
            FROM Variants v
            JOIN Versions ver ON ver.VariantId = v.Id
            {PublishedFilter.ListingJoins("ver", "")}
            WHERE v.ApplicationId IN @ids AND {PublishedFilter.Listing("")}
            """, new { ids = appIds, grace = Grace() }, tx, cancellationToken: ct))).ToList();

    /// <summary>Newest first, the same order as the exports: release date (or first seen), version ordering, id.</summary>
    private static ListingRow Latest(IEnumerable<ListingRow> rows) =>
        rows.OrderByDescending(r => r.ReleaseDate ?? r.FirstSeenAt)
            .ThenByDescending(r => r.VersionRaw, VersionOrdering.Instance)
            .ThenByDescending(r => r.VersionId)
            .First();

    private static bool IsVerified(ListingRow r) =>
        PublicationPolicy.IsVerified(EnumText.Parse<TrustState>(r.SourceTrust), EnumText.Parse<ProvenanceState>(r.Provenance));

    private static double? MaxScore(IEnumerable<ListingRow> rows) => rows.Max(r => r.SourceScore) is { } m ? (double)m : null;

    private static AppSummary Summary(AppRow a, IReadOnlyList<ListingRow> rows)
    {
        var latest = Latest(rows);
        return new AppSummary(a.Id, a.Name, a.Bundle, a.Developer, a.Subtitle, a.IconUrl, CategorySlug(a.Category), latest.VersionRaw,
            Utc(latest.ReleaseDate), rows.Select(r => r.VariantId).Distinct().Count(), rows.Select(r => r.SourceId).Distinct().Count(),
            rows.Any(IsVerified), MaxScore(rows), Utc(a.UpdatedAt));
    }

    private static List<VariantDto> Variants(IReadOnlyList<ListingRow> rows) =>
        rows.GroupBy(r => r.VariantId)
            .Select(g =>
            {
                var latest = Latest(g);
                return new VariantDto(g.Key, latest.VariantKey, latest.Label, latest.Modification, latest.Provenance, g.Any(IsVerified),
                    latest.VersionRaw, Utc(latest.ReleaseDate), g.Select(r => r.VersionId).Distinct().Count());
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
            var shots = (await c.QueryAsync<string>(new CommandDefinition(
                "SELECT Url FROM Screenshots WHERE ApplicationId = @id ORDER BY SortOrder, Id",
                new { id }, tx, cancellationToken: ct))).ToList();
            return (AppDetail?)new AppDetail(a.Id, a.Name, a.Bundle, a.Developer, a.Subtitle, a.Description, a.IconUrl, CategorySlug(a.Category), tags,
                shots, Variants(rows), Utc(a.CreatedAt), Utc(a.UpdatedAt));
        }, ct);

    /// <summary>Published variants of a published application; null when the application is not published.</summary>
    public Task<IReadOnlyList<VariantDto>?> GetVariantsAsync(long id, CancellationToken ct) =>
        ReadAsync(async (c, tx) =>
        {
            var merged = await c.ExecuteScalarAsync<int>(new CommandDefinition(
                "SELECT COUNT(*) FROM Applications WHERE Id = @id AND MergedIntoId IS NULL", new { id }, tx, cancellationToken: ct));
            if (merged == 0) return null;
            var rows = await ListingsAsync(c, tx, [id], ct);
            return rows.Count == 0 ? null : (IReadOnlyList<VariantDto>?)Variants(rows);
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

            if (q.VariantId is { } vid)
            {
                var ok = await c.ExecuteScalarAsync<int>(new CommandDefinition($"""
                    SELECT COUNT(*) FROM Variants v WHERE v.Id = @vid AND v.ApplicationId = @id
                      AND EXISTS (SELECT 1 FROM Versions ver WHERE ver.VariantId = v.Id AND {PublishedFilter.VersionPublished("ver")})
                    """, new { vid, id = q.ApplicationId, grace }, tx, cancellationToken: ct));
                if (ok == 0) throw new QueryValidationException("variant", "'variant' is not a published variant of this application.");
            }

            var p = new DynamicParameters(new { id = q.ApplicationId, grace, take = q.Limit + 1 });
            var sql = new StringBuilder($"""
                SELECT ver.Id, ver.VariantId, ver.VersionRaw, ver.BuildRaw, ver.ReleaseDate, ver.MinOS, ver.Changelog, ver.FirstSeenAt,
                       {UpdateKey} AS SortKey
                FROM Versions ver JOIN Variants v ON v.Id = ver.VariantId
                WHERE v.ApplicationId = @id AND {PublishedFilter.VersionPublished("ver")}
                """);
            if (q.VariantId is { } variantId)
            {
                sql.Append(" AND v.Id = @variantId");
                p.Add("variantId", variantId);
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

            var links = rows.Count == 0
                ? []
                : (await c.QueryAsync<LinkRow>(new CommandDefinition($"""
                    SELECT DISTINCT l.Id, l.VersionId, l.SourceId, s.Name AS SourceName, l.Url, l.SizeBytes, l.Sha256Claimed, l.Sha256Observed,
                           l.State, l.LastCheckedAt
                    FROM DownloadLinks l
                    JOIN VersionSources vs ON vs.VersionId = l.VersionId AND vs.SourceId = l.SourceId
                    JOIN Sources s ON s.Id = l.SourceId
                    WHERE l.VersionId IN @ids AND {PublishedFilter.Listing("")}
                    """, new { ids = rows.Select(r => r.Id).ToArray(), grace }, tx, cancellationToken: ct))).ToList();
            var byVersion = links.ToLookup(l => l.VersionId);

            var items = rows.Select(r => new VersionDto(r.Id, r.VariantId, r.VersionRaw, r.BuildRaw.Length == 0 ? null : r.BuildRaw, Utc(r.ReleaseDate),
                    r.MinOS, r.Changelog, Utc(r.FirstSeenAt),
                    byVersion[r.Id]
                        .OrderBy(l => l.State == nameof(LinkState.Available) ? 0 : 1).ThenBy(l => l.SourceId).ThenBy(l => l.Id)
                        .Select(l => new DownloadDto(l.Id, l.SourceId, l.SourceName, l.Url, l.SizeBytes, l.Sha256Observed ?? l.Sha256Claimed,
                            l.Sha256Observed is not null, EnumText.Parse<LinkState>(l.State).ToString(), Utc(l.LastCheckedAt)))
                        .ToList()))
                .ToList();
            var next = more ? PageCursor.Of(VersionsQuery.CursorSortFor(q.ApplicationId, q.VariantId), rows[^1].SortKey, rows[^1].Id).Encode() : null;
            return (Page<VersionDto>?)new Page<VersionDto>(items, next, await RevisionAsync(c, tx, ct));
        }, ct);

    /// <summary>Provenance: the publishable sources listing a published application; null when it is not published.</summary>
    public Task<IReadOnlyList<AppSourceDto>?> GetAppSourcesAsync(long id, CancellationToken ct) =>
        ReadAsync(async (c, tx) =>
        {
            var merged = await c.ExecuteScalarAsync<int>(new CommandDefinition(
                "SELECT COUNT(*) FROM Applications WHERE Id = @id AND MergedIntoId IS NULL", new { id }, tx, cancellationToken: ct));
            if (merged == 0) return null;
            var rows = (await c.QueryAsync<AppSourceRow>(new CommandDefinition($"""
                SELECT s.Id AS SourceId, s.Name, s.CanonicalUrl, s.TrustState, COUNT(DISTINCT ver.Id) AS VersionCount,
                       MIN(vs.FirstSeenAt) AS FirstSeenAt, MAX(vs.LastSeenAt) AS LastSeenAt, MIN(vs.AbsentSince IS NOT NULL) AS AllAbsent
                FROM Variants v
                JOIN Versions ver ON ver.VariantId = v.Id
                {PublishedFilter.ListingJoins("ver", "")}
                WHERE v.ApplicationId = @id AND {PublishedFilter.Listing("")}
                GROUP BY s.Id, s.Name, s.CanonicalUrl, s.TrustState
                ORDER BY s.Id
                """, new { id, grace = Grace() }, tx, cancellationToken: ct))).ToList();
            if (rows.Count == 0) return null;
            return (IReadOnlyList<AppSourceDto>?)rows.Select(r => new AppSourceDto(r.SourceId, r.Name, r.CanonicalUrl,
                EnumText.Parse<TrustState>(r.TrustState).ToString(), (int)r.VersionCount, Utc(r.FirstSeenAt), Utc(r.LastSeenAt), r.AllAbsent == 1)).ToList();
        }, ct);

    // ------------------------------------------------------------------ classification

    public Task<IReadOnlyList<CategoryDto>> CategoriesAsync(CancellationToken ct) =>
        ReadAsync((c, tx) => CategoriesAsync(c, tx, ct), ct);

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

    /// <summary>The 200 tags with the most published applications (tags with none are left out).</summary>
    public Task<IReadOnlyList<TagDto>> TagsAsync(CancellationToken ct) =>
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

    /// <summary>Published versions, newest first by release date (first-seen time when the upstream gives none).</summary>
    public Task<Page<UpdateDto>> UpdatesAsync(UpdatesQuery q, CancellationToken ct) =>
        ReadAsync(async (c, tx) =>
        {
            var p = new DynamicParameters(new { grace = Grace(), take = q.Limit + 1 });
            var sql = new StringBuilder($"""
                SELECT ver.Id AS VersionId, ver.VersionRaw, ver.ReleaseDate, ver.FirstSeenAt, {UpdateKey} AS SortKey,
                       v.Id AS VariantId, v.Label AS VariantLabel, a.Id AS AppId, a.Name AS AppName, a.CanonicalBundleId AS Bundle,
                       a.IconUrl, a.Category
                FROM Versions ver
                JOIN Variants v ON v.Id = ver.VariantId
                JOIN Applications a ON a.Id = v.ApplicationId
                WHERE a.MergedIntoId IS NULL AND {PublishedFilter.VersionPublished("ver")}
                """);
            if (q.Category is { } cat)
            {
                sql.Append(" AND a.Category = @category");
                p.Add("category", cat.ToString());
            }

            if (q.Days is { } days)
            {
                sql.Append($" AND {UpdateKey} >= @since");
                p.Add("since", clock.GetUtcNow().UtcDateTime.AddDays(-days));
            }

            if (q.Cursor is { } cur)
            {
                sql.Append($" AND ({UpdateKey} < @ck OR ({UpdateKey} = @ck AND ver.Id < @cid))");
                p.Add("ck", cur.KeyAsDateTime());
                p.Add("cid", cur.Id);
            }

            sql.Append(" ORDER BY SortKey DESC, ver.Id DESC LIMIT @take");
            var rows = (await c.QueryAsync<UpdateRow>(new CommandDefinition(sql.ToString(), p, tx, cancellationToken: ct))).ToList();
            var more = rows.Count > q.Limit;
            if (more) rows.RemoveAt(rows.Count - 1);
            var items = rows.Select(r => new UpdateDto(r.AppId, r.AppName, r.Bundle, r.IconUrl, CategorySlug(r.Category), r.VariantId, r.VariantLabel,
                r.VersionRaw, Utc(r.ReleaseDate), Utc(r.FirstSeenAt))).ToList();
            var next = more ? PageCursor.Of(UpdatesQuery.CursorSort, rows[^1].SortKey, rows[^1].VersionId).Encode() : null;
            return new Page<UpdateDto>(items, next, await RevisionAsync(c, tx, ct));
        }, ct);
}
