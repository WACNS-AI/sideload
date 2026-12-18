using System.Net;
using Dapper;
using IPAHub.Domain;
using IPAHub.Host.Api;
using IPAHub.Infrastructure.ReadModels;
using IPAHub.IntegrationTests.Infrastructure;
using IPAHub.IntegrationTests.ReadModels;
using static IPAHub.IntegrationTests.Api.ApiSeed;

namespace IPAHub.IntegrationTests.Api;

/// <summary>
/// The database time limit of the anonymous keyset reads, end to end: the SQL the read models generate is cut by MySQL
/// at <see cref="CatalogQueries.MaxExecutionMilliseconds"/> (<see cref="ReadModelTimeoutException"/>), and the API answers
/// 503 with Retry-After and no-store. The class has its own database, in which reading a version's minimum OS takes 5 s
/// (<see cref="SlowMinOsAsync"/>), so a minOS filter cannot finish under the 3 s limit: if the limit were missing from
/// the generated statement, or ignored by MySQL, these reads would finish without an error after 5 s per version.
/// </summary>
[Collection(PublicApiCollection.Name)]
public sealed class ReadTimeLimitTests(MySqlFixture db) : IClassFixture<MySqlFixture>
{
    private const int SleepSeconds = 5;

    /// <summary>
    /// Seeds one published application (once per class database), then replaces <c>Versions</c> with a view over the
    /// same rows whose <c>MinOS</c> column sleeps <see cref="SleepSeconds"/> per row read. Other columns are unchanged.
    /// Returns the seeded source.
    /// </summary>
    private async Task<long> SlowMinOsAsync()
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        const string sourceName = "Slow MinOS source";
        if (await c.ExecuteScalarAsync<long?>("SELECT Id FROM Sources WHERE Name = @sourceName", new { sourceName }) is { } seeded) return seeded;

        var seed = new ApiSeed(db);
        var t = Token();
        var source = await seed.SourceAsync(sourceName, RightsState.Permitted);
        var bundle = $"com.{t}.slow";
        await seed.ObserveAsync(source, Listing(bundle, $"{t} Slow", versions: [Version(bundle, "1.0", minOs: "15.0")]));

        var columns = (await c.QueryAsync<string>(
            "SELECT COLUMN_NAME FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'Versions' ORDER BY ORDINAL_POSITION")).ToList();
        Assert.Contains("MinOS", columns);
        var select = string.Join(", ", columns.Select(col => col == "MinOS"
            ? $"CASE WHEN SLEEP({SleepSeconds}) = 0 THEN b.`MinOS` END AS `MinOS`"
            : $"b.`{col}`"));
        await c.ExecuteAsync("RENAME TABLE Versions TO Versions_base");
        await c.ExecuteAsync($"CREATE VIEW Versions AS SELECT {select} FROM Versions_base b");
        return source;
    }

    [MySqlFact]
    public async Task A_minos_list_that_walks_the_sort_index_is_cut_at_the_time_limit()
    {
        await SlowMinOsAsync();
        using var h = new ReadModelHarness(db);
        // A plain browse with minOS walks the name index (IndexWalkHint, combined with SET_VAR).
        var q = AppListQuery.Parse(sort: "name", minOS: "1");
        Assert.True(CatalogQueries.WalksSortIndex(q));
        var e = await Assert.ThrowsAsync<ReadModelTimeoutException>(() => h.Catalog.ListAppsAsync(q, CancellationToken.None));
        Assert.Equal(MySqlConnector.MySqlErrorCode.QueryTimeout, Assert.IsType<MySqlConnector.MySqlException>(e.InnerException).ErrorCode);
    }

    [MySqlFact]
    public async Task A_minos_list_left_to_the_optimizer_is_cut_at_the_time_limit()
    {
        var source = await SlowMinOsAsync();
        using var h = new ReadModelHarness(db);
        // A source filter is left to the optimizer (TimeLimitHint alone).
        var q = AppListQuery.Parse(sort: "name", minOS: "1", source: source.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.False(CatalogQueries.WalksSortIndex(q));
        var e = await Assert.ThrowsAsync<ReadModelTimeoutException>(() => h.Catalog.ListAppsAsync(q, CancellationToken.None));
        Assert.Equal(MySqlConnector.MySqlErrorCode.QueryTimeout, Assert.IsType<MySqlConnector.MySqlException>(e.InnerException).ErrorCode);
    }

    [MySqlFact]
    public async Task The_api_answers_a_read_cut_at_the_time_limit_with_503_retry_after_and_no_store()
    {
        using var factory = new HostFactory(db);
        using var client = factory.CreateClient();
        // Start the host on the unchanged schema, then slow the minOS column down.
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/live")).StatusCode);
        await SlowMinOsAsync();

        var response = await client.GetAsync("/api/v1/apps?sort=name&minOS=1");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(PublicApiEndpoints.BusyRetryAfterSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
            response.Headers.RetryAfter?.ToString());
        Assert.True(response.Headers.CacheControl?.NoStore, response.Headers.CacheControl?.ToString());
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.Contains("Query too expensive", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }
}
