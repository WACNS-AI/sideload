using Dapper;
using IPAHub.Application.Publication;
using IPAHub.Contracts;
using IPAHub.Domain;
using IPAHub.Infrastructure.Persistence;
using Microsoft.Extensions.Options;

namespace IPAHub.Infrastructure.ReadModels;

/// <summary>
/// Public statistics, status and publication metadata (spec §12, §13). Every number is a real count from the database
/// (spec §13: no fake statistics); counts cover published data only, so a source without permission is never counted.
/// The whole-catalog counts are computed once per catalog revision (<see cref="ReadModelCache"/>); source counts, the
/// last publication and the revision are read live on every request.
/// </summary>
public sealed class StatusQueries(Db db, CatalogQueries catalog, IOptions<CatalogOptions> catalogOptions, IOptions<PublicationOptions> publication,
    TimeProvider clock, ReadModelCache cache)
{
    public const int PublicationHistory = 20;

    /// <summary>Publication states shown publicly: generations that were (or are) served. Building and failed attempts are
    /// operational detail for the admin API.</summary>
    private static readonly string[] ServedStates =
        [nameof(PublicationState.Current), nameof(PublicationState.Superseded), nameof(PublicationState.RolledBack), nameof(PublicationState.Validated)];

    private sealed class PublicationRow
    {
        public long Id { get; set; }
        public long CatalogRevision { get; set; }
        public string State { get; set; } = "";
        public string Generation { get; set; } = "";
        public string? ManifestHash { get; set; }
        public int EntryCount { get; set; }
        public long TotalBytes { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime? CompletedAt { get; set; }
    }

    private sealed class FileRow
    {
        public string Path { get; set; } = "";
        public string Format { get; set; } = "";
        public string FilterKey { get; set; } = "";
        public long SizeBytes { get; set; }
        public int EntryCount { get; set; }
    }

    private sealed record CatalogCounts(long Applications, ListingCounts Listings);

    private sealed class ListingCounts
    {
        public long Variants { get; set; }
        public long Versions { get; set; }
        public long Links { get; set; }
    }

    private sealed class StatusCount
    {
        public string Status { get; set; } = "";
        public long Count { get; set; }
    }

    private sealed class QueueRow
    {
        public long Depth { get; set; }
        public DateTime? OldestDue { get; set; }
    }

    private sealed class CatalogStateRow
    {
        public long Revision { get; set; }
        public DateTime? DirtySince { get; set; }
    }

    private const string PublicationColumns = "Id, CatalogRevision, State, Generation, ManifestHash, EntryCount, TotalBytes, CreatedAt, CompletedAt";

    public async Task<StatisticsDto> StatisticsAsync(CancellationToken ct)
    {
        var revision = await catalog.CurrentRevisionAsync(ct);
        var counts = await cache.GetAsync("statistics", revision, () => CountsAsync(CancellationToken.None), ct);
        var categories = await catalog.CategoriesAsync(ct);
        return await catalog.ReadAsync(async (c, tx) =>
        {
            var byStatus = await SourcesByStatusAsync(c, tx, ct);
            var current = await CurrentAsync(c, tx, ct);
            var live = await CatalogQueries.RevisionAsync(c, tx, ct);
            return new StatisticsDto(counts.Applications, counts.Listings.Variants, counts.Listings.Versions, counts.Listings.Links,
                byStatus.GetValueOrDefault(nameof(SourceStatus.Active)), byStatus.Values.Sum(), categories,
                current is null ? null : CatalogQueries.Utc(current.CompletedAt ?? current.CreatedAt), live);
        }, ct);
    }

    /// <summary>Published applications, variants, versions and links (whole-catalog aggregates). A merged application's
    /// listings count under the application it is merged into (<see cref="PublishedFilter.ListedUnder"/>), as in the
    /// exports; a cyclic or too long merge chain hides them.</summary>
    private Task<CatalogCounts> CountsAsync(CancellationToken ct) =>
        catalog.ReadAsync(async (c, tx) =>
        {
            var grace = PublishedFilter.Grace(clock.GetUtcNow(), catalogOptions.Value);
            var apps = await c.ExecuteScalarAsync<long>(new CommandDefinition(
                $"SELECT COUNT(*) FROM Applications a WHERE {PublishedFilter.AppPublished("a")}", new { grace }, tx, cancellationToken: ct));
            var listing = await c.QuerySingleAsync<ListingCounts>(new CommandDefinition($"""
                SELECT COUNT(DISTINCT v.Id) AS Variants, COUNT(DISTINCT ver.Id) AS Versions, COUNT(DISTINCT l.Id) AS Links
                FROM Variants v
                {PublishedFilter.ListedUnderJoins("v.ApplicationId")}
                JOIN Versions ver ON ver.VariantId = v.Id
                {PublishedFilter.ListingJoins("ver", "")}
                WHERE {PublishedFilter.ListedUnder()} IS NOT NULL AND {PublishedFilter.Listing("")}
                """, new { grace }, tx, cancellationToken: ct));
            return new CatalogCounts(apps, listing);
        }, ct);

    /// <summary>Publishable sources (approved, trusted, permitted) by status.</summary>
    private static async Task<Dictionary<string, long>> SourcesByStatusAsync(MySqlConnector.MySqlConnection c, MySqlConnector.MySqlTransaction tx,
        CancellationToken ct) =>
        (await c.QueryAsync<StatusCount>(new CommandDefinition(
            $"SELECT s.Status, COUNT(*) AS Count FROM Sources s WHERE {PublishedFilter.Source("s")} GROUP BY s.Status",
            transaction: tx, cancellationToken: ct)))
        .ToDictionary(r => r.Status, r => r.Count, StringComparer.OrdinalIgnoreCase);

    private static Task<PublicationRow?> CurrentAsync(MySqlConnector.MySqlConnection c, MySqlConnector.MySqlTransaction tx, CancellationToken ct) =>
        c.QuerySingleOrDefaultAsync<PublicationRow>(new CommandDefinition(
            $"SELECT {PublicationColumns} FROM Publications WHERE State = 'Current' ORDER BY Id DESC LIMIT 1", transaction: tx, cancellationToken: ct));

    /// <summary>Operational status, or null when the database cannot be reached (the caller answers 503 without
    /// inventing numbers).</summary>
    public async Task<StatusDto?> StatusAsync(CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            return await catalog.ReadAsync(async (c, tx) =>
            {
                var now = clock.GetUtcNow();
                var state = await c.QuerySingleAsync<CatalogStateRow>(new CommandDefinition(
                    "SELECT Revision, DirtySince FROM CatalogState WHERE Id = 1", transaction: tx, cancellationToken: cts.Token));
                var current = await CurrentAsync(c, tx, cts.Token);
                var queue = await c.QuerySingleAsync<QueueRow>(new CommandDefinition("""
                    SELECT COUNT(*) AS Depth, MIN(DueAt) AS OldestDue FROM ScheduledJobs WHERE State = 'Pending' AND DueAt <= @now
                    """, new { now = now.UtcDateTime }, tx, cancellationToken: cts.Token));
                var byStatus = await SourcesByStatusAsync(c, tx, cts.Token);

                PublicationStatusDto? pub = null;
                if (current is not null)
                {
                    var at = CatalogQueries.Utc(current.CompletedAt ?? current.CreatedAt);
                    pub = new PublicationStatusDto(current.Id, current.Generation, current.CatalogRevision, CatalogQueries.Utc(current.CreatedAt),
                        Math.Max(0, Math.Round((now - at).TotalSeconds, 1)), current.EntryCount);
                }

                double? oldest = queue.OldestDue is { } due ? Math.Max(0, Math.Round((now - CatalogQueries.Utc(due)).TotalSeconds, 1)) : null;
                return (StatusDto?)new StatusDto(pub is null ? "degraded" : "ok", "ok", pub, state.Revision, CatalogQueries.Utc(state.DirtySince),
                    (int)queue.Depth, oldest, (int)byStatus.GetValueOrDefault(nameof(SourceStatus.Active)),
                    (int)byStatus.GetValueOrDefault(nameof(SourceStatus.Degraded)), (int)byStatus.GetValueOrDefault(nameof(SourceStatus.Offline)), now);
            }, cts.Token);
        }
        catch (Exception e) when (e is MySqlConnector.MySqlException or InvalidOperationException or TimeoutException
                                       || (e is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return null;
        }
    }

    /// <summary>The last <see cref="PublicationHistory"/> served generations, newest first.</summary>
    public async Task<IReadOnlyList<PublicationDto>> PublicationsAsync(CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        var rows = await c.QueryAsync<PublicationRow>(new CommandDefinition(
            $"SELECT {PublicationColumns} FROM Publications WHERE State IN @states ORDER BY Id DESC LIMIT @take",
            new { states = ServedStates, take = PublicationHistory }, cancellationToken: ct));
        return rows.Select(r => new PublicationDto(r.Id, r.CatalogRevision, r.State, r.Generation, r.ManifestHash, r.EntryCount, r.TotalBytes,
            CatalogQueries.Utc(r.CreatedAt), CatalogQueries.Utc(r.CompletedAt))).ToList();
    }

    /// <summary>Every file of the current publication with its stable public URL (Publication:BaseUrl + path), ordered by key.</summary>
    public async Task<IReadOnlyList<RepositoryLinkDto>> RepositoriesAsync(CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        var rows = await c.QueryAsync<FileRow>(new CommandDefinition("""
            SELECT f.Path, f.Format, f.FilterKey, f.SizeBytes, f.EntryCount
            FROM PublicationFiles f
            JOIN Publications p ON p.Id = f.PublicationId
            WHERE p.Id = (SELECT Id FROM Publications WHERE State = 'Current' ORDER BY Id DESC LIMIT 1)
            ORDER BY f.Path
            """, cancellationToken: ct));
        var baseUrl = publication.Value.BaseUrl.TrimEnd('/');
        return rows.OrderBy(r => RepositoryNames.Key(r.Path), StringComparer.Ordinal)
            .Select(r => new RepositoryLinkDto(RepositoryNames.Key(r.Path), RepositoryNames.Title(r.Format, r.FilterKey), baseUrl + "/" + r.Path, r.Format,
                r.EntryCount, r.SizeBytes, RepositoryNames.Description(r.Format, r.FilterKey)))
            .ToList();
    }
}

/// <summary>Human titles for publication files. Describes content only; never claims installer compatibility (that is
/// tracked in the real-device matrix, spec §11).</summary>
public static class RepositoryNames
{
    public static string Key(string path) => path.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? path[..^5] : path;

    public static string FormatName(string format) => format.ToLowerInvariant() switch
    {
        "altstore" => "AltStore",
        "altstore-full" => "AltStore (full version history)",
        "sidestore" => "SideStore",
        "livecontainer" => "LiveContainer",
        "feather" => "Feather",
        "esign" => "ESign",
        "ksign" => "KSign",
        "scarlet" => "Scarlet",
        "sources" => "Source list",
        _ => format,
    };

    public static string FilterName(string filterKey) => filterKey.ToLowerInvariant() switch
    {
        "all" => "All apps",
        "lite" => $"Lite ({DefaultEditionCatalog.LiteLimit} most recently updated)",
        "mini" => $"Mini ({DefaultEditionCatalog.MiniLimit} most recently updated)",
        "games" => "Games",
        "apps" => "Apps",
        "emulators" => "Emulators",
        "utilities" => "Utilities and developer tools",
        "tweaked" => "Modified apps",
        "opensource" => "Open-source apps",
        "original" => "Original apps",
        "recent" => $"Updated in the last {DefaultEditionCatalog.RecentDays} days",
        "verified" => "Verified publishers",
        _ => filterKey,
    };

    public static string Title(string format, string filterKey)
    {
        var f = format.ToLowerInvariant();
        if (f == "sources") return "Source list";
        if (filterKey.Equals("all", StringComparison.OrdinalIgnoreCase)) return f == "altstore" ? "All apps" : FormatName(format);
        return FilterName(filterKey);
    }

    public static string Description(string format, string filterKey) =>
        format.Equals("sources", StringComparison.OrdinalIgnoreCase)
            ? "The approved upstream sources this catalog is built from."
            : $"{FilterName(filterKey)}, {FormatName(format)} format.";
}
