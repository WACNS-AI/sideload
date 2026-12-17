using System.Globalization;
using System.Text;
using Dapper;
using IPAHub.Domain;
using IPAHub.Infrastructure.Persistence;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MySqlConnector;

namespace IPAHub.Infrastructure.ReadModels;

/// <summary>
/// Maintains <c>PublicAppStats</c>, the per-application ordering keys of the public catalog (migration 0070): the best
/// published quality score and the newest published release time. They let <c>sort=score</c>, <c>minScore</c> and the
/// default <c>sort=updated</c> walk an index and stop after one page instead of aggregating every application per request
/// (spec §17: 500k listings).
/// <para>The keys come from published listings only (<see cref="PublishedFilter"/>), so activity from unapproved sources
/// never moves an application; the listings of applications merged into one count for it. The projection is maintained from the read side: a refresh recomputes it in batches of
/// application ids and writes only the rows that changed. It runs when the catalog revision moved or the projection is
/// older than <see cref="ReadModelOptions.ProjectionMaxAgeSeconds"/> (grace-period expiry changes publication without a
/// revision bump). One refresh runs at a time per process (in-process single flight) and per database (GET_LOCK).</para>
/// <para>Queries treat the projection as an index, never as the truth: they still apply the live published predicate,
/// and applications created after the last refresh (<c>Id &gt; MaxApplicationId</c>) are ordered with live keys. A
/// lagging projection can therefore delay a re-ordering, but never hides or exposes an application.</para>
/// </summary>
public sealed class PublicAppProjection(Db db, IOptions<CatalogOptions> catalogOptions, IOptions<ReadModelOptions> options, TimeProvider clock,
    ILogger<PublicAppProjection> log) : IDisposable
{
    /// <summary>PublishedUpdatedAt of an application without a published listing (MySQL's smallest DATETIME).</summary>
    public static readonly DateTime NotPublished = new(1000, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private const string LockName = "ipahub.public-app-stats";
    /// <summary>Wait for another process's refresh; kept well below the command timeout so GET_LOCK returns 0 instead of
    /// the command being cancelled.</summary>
    private const int LockWaitSeconds = 30;
    private const int RowsPerStatement = 500;

    private readonly Lock _sync = new();
    private readonly CancellationTokenSource _stopping = new();
    private Task? _running;
    private bool _disposed;

    internal sealed class StateRow
    {
        public long CurrentRevision { get; set; }
        public long CatalogRevision { get; set; }
        public long MaxApplicationId { get; set; }
        public DateTime? RefreshedAt { get; set; }
    }

    internal sealed class StatsRow
    {
        public long ApplicationId { get; set; }
        public decimal Score { get; set; }
        public DateTime PublishedUpdatedAt { get; set; }
    }

    /// <summary>Completed refreshes in this process (diagnostics and tests).</summary>
    public int RefreshCount { get; private set; }

    internal static string StateSql =>
        "SELECT (SELECT Revision FROM CatalogState WHERE Id = 1) AS CurrentRevision, CatalogRevision, MaxApplicationId, RefreshedAt " +
        "FROM PublicAppStatsState WHERE Id = 1";

    /// <summary>
    /// Makes the projection usable for a request: nothing when it is current; when it lags but was refreshed within
    /// <see cref="ReadModelOptions.ProjectionMaxStaleSeconds"/>, returns at once and starts a background refresh (at most
    /// one per <see cref="ReadModelOptions.ProjectionMinRefreshIntervalSeconds"/>, so a busy catalog whose revision moves
    /// every few seconds does not keep a whole-catalog refresh running back to back); otherwise waits for a refresh.
    /// A failed refresh is logged and the request proceeds (the queries stay correct).
    /// </summary>
    public async Task EnsureFreshAsync(CancellationToken ct)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            StateRow state;
            await using (var c = await db.OpenAsync(ct))
                state = await ReadStateAsync(c, null, ct);
            var now = clock.GetUtcNow().UtcDateTime;
            if (!NeedsRefresh(state, now, options.Value)) return;
            var maxStale = TimeSpan.FromSeconds(Math.Max(0, options.Value.ProjectionMaxStaleSeconds));
            if (state.RefreshedAt is { } at && now - at <= maxStale && maxStale > TimeSpan.Zero)
            {
                if (now - at >= TimeSpan.FromSeconds(Math.Max(0, options.Value.ProjectionMinRefreshIntervalSeconds))) _ = RefreshInBackground();
                return;
            }

            await RefreshInBackground().WaitAsync(ct);
        }
    }

    /// <summary>Starts a refresh unless one is running; returns the running refresh. Never faults.</summary>
    public Task RefreshInBackground()
    {
        lock (_sync)
        {
            if (_disposed) return Task.CompletedTask;
            if (_running is { IsCompleted: false } running) return running;
            var token = _stopping.Token;
            return _running = Task.Run(() => RefreshSafelyAsync(token), CancellationToken.None);
        }
    }

    internal static bool NeedsRefresh(StateRow s, DateTime now, ReadModelOptions o) =>
        s.CatalogRevision != s.CurrentRevision || s.RefreshedAt is null ||
        now - DateTime.SpecifyKind(s.RefreshedAt.Value, DateTimeKind.Utc) > TimeSpan.FromSeconds(Math.Max(1, o.ProjectionMaxAgeSeconds));

    internal static Task<StateRow> ReadStateAsync(MySqlConnection c, MySqlTransaction? tx, CancellationToken ct) =>
        c.QuerySingleAsync<StateRow>(new CommandDefinition(StateSql, transaction: tx, cancellationToken: ct));

    private async Task RefreshSafelyAsync(CancellationToken ct)
    {
        try
        {
            await RefreshAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception e) when (e is MySqlException or InvalidOperationException or TimeoutException or OperationCanceledException)
        {
            log.LogWarning(e, "Refreshing the public application projection failed; ordering keys stay as they were");
        }
    }

    /// <summary>Recomputes the projection now (waiting for a refresh another process is running).</summary>
    internal async Task RefreshAsync(CancellationToken ct)
    {
        var started = clock.GetTimestamp();
        await using var c = await db.OpenAsync(ct);
        var locked = await c.ExecuteScalarAsync<long?>(new CommandDefinition("SELECT GET_LOCK(@name, @wait)",
            new { name = LockName, wait = LockWaitSeconds }, commandTimeout: LockWaitSeconds + 30, cancellationToken: ct));
        if (locked != 1)
        {
            log.LogWarning("Public application projection: another refresh holds the lock for over {Seconds} s", LockWaitSeconds);
            return;
        }

        try
        {
            var now = clock.GetUtcNow();
            var state = await ReadStateAsync(c, null, ct);
            if (!NeedsRefresh(state, now.UtcDateTime, options.Value)) return; // another process refreshed it meanwhile

            // The revision is read before the data, so any change during the refresh leaves it stale and triggers the next one.
            var revision = state.CurrentRevision;
            var maxId = await c.ExecuteScalarAsync<long>(new CommandDefinition("SELECT COALESCE(MAX(Id), 0) FROM Applications", cancellationToken: ct));
            var grace = PublishedFilter.Grace(now, catalogOptions.Value);
            var batch = Math.Max(100, options.Value.ProjectionBatchSize);
            long written = 0, removed = 0;
            for (long lo = 0; lo < maxId; lo += batch)
            {
                var hi = Math.Min(lo + batch, maxId);
                var (w, r) = await RefreshRangeAsync(c, lo, hi, grace, ct);
                written += w;
                removed += r;
            }

            removed += await c.ExecuteAsync(new CommandDefinition("DELETE FROM PublicAppStats WHERE ApplicationId > @maxId", new { maxId },
                cancellationToken: ct));
            await c.ExecuteAsync(new CommandDefinition(
                "UPDATE PublicAppStatsState SET CatalogRevision = @revision, MaxApplicationId = @maxId, RefreshedAt = @now WHERE Id = 1",
                new { revision, maxId, now = now.UtcDateTime }, cancellationToken: ct));
            RefreshCount++;
            log.LogInformation("Refreshed the public application projection at revision {Revision}: {Applications} applications, {Written} written, {Removed} removed, {Ms} ms",
                revision, maxId, written, removed, (int)clock.GetElapsedTime(started).TotalMilliseconds);
        }
        finally
        {
            await c.ExecuteScalarAsync<long?>(new CommandDefinition("SELECT RELEASE_LOCK(@name)", new { name = LockName }, cancellationToken: CancellationToken.None));
        }
    }

    /// <summary>The projection rows of the applications with <paramref name="lo"/> &lt; Id ≤ <paramref name="hi"/>, computed
    /// from published listings: every application not merged away, with -1 / <see cref="NotPublished"/> when it has no
    /// published listing. The listings of applications merged into one (<see cref="ApplicationMerges"/>, up to
    /// <see cref="ApplicationMerges.MaxDepth"/> hops) count for it, as in the exports and the live published predicate, so
    /// the row is final before it is compared with the stored one even when the merged application lies in another id
    /// range. The join order is fixed (variants of the id range first, merge chains from the merge index): left to
    /// itself MySQL starts from the few Sources rows and reads every VersionSources row of each source for every batch.</summary>
    internal static string ComputeSql
    {
        get
        {
            var parts = new List<string>
            {
                $"""
                 SELECT /*+ JOIN_FIXED_ORDER() */ v.ApplicationId, MAX(s.QualityScore) AS Score, MAX(ver.UpdateKey) AS UpdatedAt
                 FROM Variants v
                 JOIN Versions ver ON ver.VariantId = v.Id
                 {PublishedFilter.ListingJoins("ver", "")}
                 WHERE v.ApplicationId > @lo AND v.ApplicationId <= @hi AND {PublishedFilter.Listing("")}
                 GROUP BY v.ApplicationId
                 """,
            };
            for (var depth = 1; depth <= ApplicationMerges.MaxDepth; depth++)
            {
                parts.Add($"""
                           SELECT mg_m1.MergedIntoId AS ApplicationId, MAX(mg_s.QualityScore) AS Score, MAX(mg_ver.UpdateKey) AS UpdatedAt
                           {PublishedFilter.MergedListingJoins("mg_", depth)}
                           WHERE mg_m1.MergedIntoId > @lo AND mg_m1.MergedIntoId <= @hi AND {PublishedFilter.Listing("mg_")}
                           GROUP BY mg_m1.MergedIntoId
                           """);
            }

            return $"""
                    SELECT a.Id AS ApplicationId, COALESCE(p.Score, -1) AS Score, COALESCE(p.UpdatedAt, {CatalogQueries.NotPublishedSql}) AS PublishedUpdatedAt
                    FROM Applications a
                    LEFT JOIN (
                      SELECT u.ApplicationId, MAX(u.Score) AS Score, MAX(u.UpdatedAt) AS UpdatedAt
                      FROM ({string.Join("\nUNION ALL\n", parts)}) u
                      GROUP BY u.ApplicationId
                    ) p ON p.ApplicationId = a.Id
                    WHERE a.Id > @lo AND a.Id <= @hi AND a.MergedIntoId IS NULL
                    """;
        }
    }

    private static async Task<(int Written, int Removed)> RefreshRangeAsync(MySqlConnection c, long lo, long hi, DateTime grace, CancellationToken ct)
    {
        var computed = (await c.QueryAsync<StatsRow>(new CommandDefinition(ComputeSql, new { lo, hi, grace },
            cancellationToken: ct))).ToList();
        var existing = (await c.QueryAsync<StatsRow>(new CommandDefinition(
                "SELECT ApplicationId, Score, PublishedUpdatedAt FROM PublicAppStats WHERE ApplicationId > @lo AND ApplicationId <= @hi",
                new { lo, hi }, cancellationToken: ct)))
            .ToDictionary(r => r.ApplicationId);

        var changed = new List<StatsRow>();
        foreach (var row in computed)
        {
            if (existing.Remove(row.ApplicationId, out var old) && old.Score == row.Score &&
                old.PublishedUpdatedAt.Ticks == row.PublishedUpdatedAt.Ticks) continue;
            changed.Add(row);
        }

        for (var i = 0; i < changed.Count; i += RowsPerStatement)
            await UpsertAsync(c, changed.Skip(i).Take(RowsPerStatement).ToList(), ct);
        var gone = existing.Keys.ToList();
        for (var i = 0; i < gone.Count; i += RowsPerStatement)
            await c.ExecuteAsync(new CommandDefinition("DELETE FROM PublicAppStats WHERE ApplicationId IN @ids",
                new { ids = gone.Skip(i).Take(RowsPerStatement).ToArray() }, cancellationToken: ct));
        return (changed.Count, gone.Count);
    }

    private static Task<int> UpsertAsync(MySqlConnection c, List<StatsRow> rows, CancellationToken ct)
    {
        // Fixed SQL text per row count; every value is a parameter.
        var sql = new StringBuilder("INSERT INTO PublicAppStats (ApplicationId, Score, PublishedUpdatedAt) VALUES ");
        var p = new DynamicParameters();
        for (var i = 0; i < rows.Count; i++)
        {
            var n = i.ToString(CultureInfo.InvariantCulture);
            if (i > 0) sql.Append(',');
            sql.Append("(@i").Append(n).Append(", @s").Append(n).Append(", @u").Append(n).Append(')');
            p.Add("i" + n, rows[i].ApplicationId);
            p.Add("s" + n, rows[i].Score);
            p.Add("u" + n, DateTime.SpecifyKind(rows[i].PublishedUpdatedAt, DateTimeKind.Utc));
        }

        sql.Append(" AS n ON DUPLICATE KEY UPDATE Score = n.Score, PublishedUpdatedAt = n.PublishedUpdatedAt");
        return c.ExecuteAsync(new CommandDefinition(sql.ToString(), p, cancellationToken: ct));
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            _stopping.Cancel();
        }

        _stopping.Dispose();
    }
}
