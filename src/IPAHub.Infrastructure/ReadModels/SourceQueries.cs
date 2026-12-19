using System.Text;
using Dapper;
using IPAHub.Contracts;
using IPAHub.Domain;
using IPAHub.Infrastructure.Persistence;
using MySqlConnector;

namespace IPAHub.Infrastructure.ReadModels;

/// <summary>
/// Public sources directory (spec §12): approved, publishable sources only (the same source rule as the exports, see
/// <see cref="PublishedFilter.Source"/>). Pending, validating, quarantined, disabled, retired or rights-unknown sources
/// are invisible here and answer 404 by id.
/// </summary>
public sealed class SourceQueries(CatalogQueries catalog)
{
    public const int HealthSamples = 50;
    public static readonly TimeSpan AvailabilityWindow = TimeSpan.FromDays(7);

    private const string Columns = """
        s.Id, s.Name, s.CanonicalUrl, s.Format, s.Status, s.TrustState, s.IconUrl, s.Description, s.EntryCount, s.LastSuccessAt,
        s.LastChangedAt, s.QualityScore, s.QualitySamples, s.Website, s.ActivityTier, s.NextRunAt, s.ConsecutiveFailures, s.CreatedAt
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

        public SourceSummary ToSummary()
        {
            double? score = QualityScore is { } q ? (double)q : null;
            return new SourceSummary(Id, Name, CanonicalUrl, EnumText.Parse<SourceFormat>(Format).ToString(), EnumText.Parse<SourceStatus>(Status).ToString(),
                EnumText.Parse<TrustState>(TrustState).ToString(), IconUrl, Description, EntryCount, CatalogQueries.Utc(LastSuccessAt),
                CatalogQueries.Utc(LastChangedAt), score, Domain.QualityScore.BandOf(score).ToString(), QualitySamples);
        }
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

    public Task<Page<SourceSummary>> ListAsync(SourcesQuery q, CancellationToken ct) =>
        catalog.ReadAsync(async (c, tx) =>
        {
            var p = new DynamicParameters(new { take = q.Limit + 1 });
            var sql = new StringBuilder($"SELECT {Columns} FROM Sources s WHERE {PublishedFilter.Source("s")}");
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

            if (q.LikeText is { } like)
            {
                sql.Append(" AND (s.Name LIKE CONCAT('%', @like, '%') ESCAPE '\\\\' OR s.CanonicalUrl LIKE CONCAT('%', @like, '%') ESCAPE '\\\\')");
                p.Add("like", like);
            }

            if (q.Cursor is { } cur)
            {
                sql.Append(q.Sort switch
                {
                    SourceSort.EntriesDesc => " AND (s.EntryCount < @ck OR (s.EntryCount = @ck AND s.Id > @cid))",
                    SourceSort.EntriesAsc => " AND (s.EntryCount > @ck OR (s.EntryCount = @ck AND s.Id > @cid))",
                    _ => " AND (s.Name > @ck OR (s.Name = @ck AND s.Id > @cid))",
                });
                if (q.Sort == SourceSort.Name) p.Add("ck", cur.KeyAsString(), System.Data.DbType.String);
                else p.Add("ck", cur.KeyAsInt64());
                p.Add("cid", cur.Id);
            }

            sql.Append(q.Sort switch
            {
                SourceSort.EntriesDesc => " ORDER BY s.EntryCount DESC, s.Id LIMIT @take",
                SourceSort.EntriesAsc => " ORDER BY s.EntryCount, s.Id LIMIT @take",
                _ => " ORDER BY s.Name, s.Id LIMIT @take",
            });
            var rows = (await c.QueryAsync<Row>(new CommandDefinition(sql.ToString(), p, tx, cancellationToken: ct))).ToList();
            var more = rows.Count > q.Limit;
            if (more) rows.RemoveAt(rows.Count - 1);
            var next = !more ? null : (q.Sort == SourceSort.Name
                ? PageCursor.Of(q.CursorSort, rows[^1].Name, rows[^1].Id)
                : PageCursor.Of(q.CursorSort, rows[^1].EntryCount, rows[^1].Id)).Encode();
            return new Page<SourceSummary>(rows.Select(r => r.ToSummary()).ToList(), next, await CatalogQueries.RevisionAsync(c, tx, ct));
        }, ct);

    private static Task<Row?> FindAsync(MySqlConnection c, MySqlTransaction tx, long id, CancellationToken ct) =>
        c.QuerySingleOrDefaultAsync<Row>(new CommandDefinition($"SELECT {Columns} FROM Sources s WHERE s.Id = @id AND {PublishedFilter.Source("s")}",
            new { id }, tx, cancellationToken: ct));

    /// <summary>True when <paramref name="id"/> is a publishable source.</summary>
    public Task<bool> IsPublicAsync(long id, CancellationToken ct) =>
        catalog.ReadAsync(async (c, tx) => await FindAsync(c, tx, id, ct) is not null, ct);

    public Task<SourceDetail?> GetAsync(long id, CancellationToken ct) =>
        catalog.ReadAsync(async (c, tx) =>
        {
            var r = await FindAsync(c, tx, id, ct);
            return r is null
                ? null
                : new SourceDetail(r.ToSummary(), r.Website, EnumText.Parse<ActivityTier>(r.ActivityTier).ToString(), CatalogQueries.Utc(r.NextRunAt),
                    r.ConsecutiveFailures, CatalogQueries.Utc(r.CreatedAt));
        }, ct);

    /// <summary>The last <see cref="HealthSamples"/> fetches and the share of successful fetches over the last 7 days
    /// (null when there were none). Error messages are not exposed, only stable error codes.</summary>
    public Task<SourceHealthDto?> GetHealthAsync(long id, DateTimeOffset now, CancellationToken ct) =>
        catalog.ReadAsync(async (c, tx) =>
        {
            if (await FindAsync(c, tx, id, ct) is null) return null;
            var recent = (await c.QueryAsync<FetchRow>(new CommandDefinition("""
                SELECT StartedAt, DurationMs, HttpStatus, Result, Bytes, ErrorCode, EntryCount FROM SourceFetchHistory
                WHERE SourceId = @id ORDER BY StartedAt DESC, Id DESC LIMIT @take
                """, new { id, take = HealthSamples }, tx, cancellationToken: ct))).ToList();
            var ok = new[] { nameof(FetchOutcome.Changed), nameof(FetchOutcome.NotModified), nameof(FetchOutcome.Unchanged) };
            var a = await c.QuerySingleAsync<AvailabilityRow>(new CommandDefinition("""
                SELECT COUNT(*) AS Total, CAST(COALESCE(SUM(Result IN @ok), 0) AS SIGNED) AS Ok FROM SourceFetchHistory
                WHERE SourceId = @id AND StartedAt >= @since
                """, new { id, ok, since = (now - AvailabilityWindow).UtcDateTime }, tx, cancellationToken: ct));
            double? availability = a.Total == 0 ? null : Math.Round(100.0 * a.Ok / a.Total, 1);
            return (SourceHealthDto?)new SourceHealthDto(id, availability, (int)a.Total,
                recent.Select(r => new FetchSampleDto(CatalogQueries.Utc(r.StartedAt), r.DurationMs, r.HttpStatus, r.Result,
                    r.Bytes, r.ErrorCode, r.EntryCount)).ToList());
        }, ct);
}
