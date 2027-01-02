using System.Net;
using System.Text.Json;
using Dapper;
using IPAHub.Domain;
using IPAHub.IntegrationTests.Api;
using IPAHub.IntegrationTests.Infrastructure;
using static IPAHub.IntegrationTests.Admin.AdminTestData;

namespace IPAHub.IntegrationTests.Admin;

/// <summary>Paging of GET /admin/sources through the real host and MySQL.</summary>
public sealed class AdminSourcePagingTests(MySqlFixture db) : IClassFixture<MySqlFixture>
{
    private async Task<string> SeedAsync(int count)
    {
        var marker = Guid.NewGuid().ToString("N");
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        await c.ExecuteAsync("""
            INSERT INTO Sources (Name, CanonicalUrl, UrlHash, CreatedAt, UpdatedAt) VALUES (@marker, @url, @hash, UTC_TIMESTAMP(6), UTC_TIMESTAMP(6))
            """, Enumerable.Range(0, count).Select(i => $"https://page.example.com/{marker}/{i}.json").Select(url => new { marker, url, hash = UrlCanonicalizer.Hash(url) }));
        return marker;
    }

    private static async Task<List<long[]>> WalkAsync(HttpClient client, string query, int total)
    {
        var pages = new List<long[]>();
        string? cursor = null;
        do
        {
            var page = await (await client.Get($"/sources?{query}" + (cursor is null ? "" : "&cursor=" + cursor))).JsonAsync(HttpStatusCode.OK);
            var ids = page.GetProperty("items").EnumerateArray().Select(x => x.GetProperty("id").GetInt64()).ToArray();
            Assert.Equal(total, page.GetProperty("total").GetInt64());
            cursor = page.GetProperty("nextCursor").GetString();
            if (cursor is not null) Assert.Equal(ids[^1].ToString(System.Globalization.CultureInfo.InvariantCulture), cursor);
            pages.Add(ids);
            Assert.True(pages.Count <= 10, "Paging does not end.");
        }
        while (cursor is not null);
        return pages;
    }

    [MySqlFact]
    public async Task Following_the_cursor_returns_every_source_once()
    {
        using var factory = new HostFactory(db);
        using var auditor = factory.ClientAs("audrey", "Auditor");
        var marker = await SeedAsync(450);
        await SeedAsync(3); // other sources: neither in the pages nor in the total
        var all = (await IdsAsync(marker)).ToArray();

        foreach (var query in new[] { $"q={marker}&limit=200", $"q={marker}" }) // 200 is also the default
        {
            var pages = await WalkAsync(auditor, query, 450);
            Assert.Equal([200, 200, 50], pages.Select(p => p.Length));
            Assert.Equal(all, pages.SelectMany(p => p));
        }

        var newestFirst = await WalkAsync(auditor, $"q={marker}&limit=200&order=desc", 450);
        Assert.Equal([200, 200, 50], newestFirst.Select(p => p.Length));
        Assert.Equal(all.Reverse(), newestFirst.SelectMany(p => p));

        Assert.Equal([450], (await WalkAsync(auditor, $"q={marker}&limit=1000", 450)).Select(p => p.Length));
    }

    [MySqlFact]
    public async Task An_exact_multiple_of_the_limit_has_no_empty_last_page()
    {
        using var factory = new HostFactory(db);
        using var auditor = factory.ClientAs("audrey", "Auditor");
        var marker = await SeedAsync(40);
        Assert.Equal([20, 20], (await WalkAsync(auditor, $"q={marker}&limit=20", 40)).Select(p => p.Length));

        var none = await WalkAsync(auditor, $"q={marker}&status=Active", 0);
        Assert.Empty(Assert.Single(none));
    }

    [MySqlTheory]
    [InlineData("limit=0")]
    [InlineData("limit=-1")]
    [InlineData("limit=1001")]
    [InlineData("limit=abc")]
    [InlineData("cursor=abc")]
    [InlineData("cursor=0")]
    [InlineData("cursor=-5")]
    [InlineData("cursor=1.5")]
    [InlineData("cursor=99999999999999999999")]
    [InlineData("order=up")]
    [InlineData("offset=200")]
    [InlineData("offset=0")]
    public async Task Bad_paging_parameters_are_refused(string query)
    {
        using var factory = new HostFactory(db);
        using var auditor = factory.ClientAs("audrey", "Auditor");
        await (await auditor.Get("/sources?" + query)).AssertProblemAsync(HttpStatusCode.BadRequest);
    }

    [MySqlFact]
    public async Task The_answer_is_never_cached()
    {
        using var factory = new HostFactory(db);
        using var auditor = factory.ClientAs("audrey", "Auditor");
        Assert.True((await auditor.Get("/sources?limit=1")).Headers.CacheControl?.NoStore);
    }

    private async Task<IEnumerable<long>> IdsAsync(string marker)
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        return await c.QueryAsync<long>("SELECT Id FROM Sources WHERE Name = @marker ORDER BY Id", new { marker });
    }
}
