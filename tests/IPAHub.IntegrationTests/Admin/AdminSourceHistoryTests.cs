using System.Net;
using System.Text.Json;
using Dapper;
using IPAHub.Application.Ingestion;
using IPAHub.Domain;
using IPAHub.IntegrationTests.Infrastructure;
using static IPAHub.IntegrationTests.Admin.AdminTestData;

namespace IPAHub.IntegrationTests.Admin;

/// <summary>The admin fetch history carries each fetch's content hash (what an Owner accepts a suspicious shrink by); the
/// public source health API, which shares the other fields, does not.</summary>
public sealed class AdminSourceHistoryTests(MySqlFixture db) : IClassFixture<MySqlFixture>
{
    [MySqlFact]
    public async Task History_returns_the_content_hash_and_public_health_does_not()
    {
        using var factory = new HostFactory(db);
        var id = await SourceAsync(db.Db);
        var hash = Convert.ToHexStringLower(Guid.NewGuid().ToByteArray()) + Convert.ToHexStringLower(Guid.NewGuid().ToByteArray());
        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
        {
            await c.ExecuteAsync("""
                INSERT INTO SourceFetchHistory (SourceId, StartedAt, DurationMs, HttpStatus, Result, Bytes, ErrorCode, ErrorMessage, ContentHash, EntryCount)
                VALUES (@id, UTC_TIMESTAMP(6) - INTERVAL 1 HOUR, 90, 200, 'Changed', 4096, NULL, NULL, NULL, 120),
                       (@id, UTC_TIMESTAMP(6), 120, 200, 'Rejected', 512, @code, 'Parsed 7 listings, previously 120.', @hash, 7)
                """, new { id, hash, code = IngestionService.SuspiciousShrink });
        }

        using var auditor = factory.ClientAs("audrey", "Auditor");
        var history = await (await auditor.Get($"/sources/{id}/history")).JsonAsync(HttpStatusCode.OK);
        Assert.Equal(2, history.GetArrayLength());
        var newest = history[0];
        Assert.Equal(IngestionService.SuspiciousShrink, newest.GetProperty("errorCode").GetString());
        Assert.Equal(hash, newest.GetProperty("contentHash").GetString());
        Assert.Equal(7, newest.GetProperty("entryCount").GetInt32());
        Assert.Equal(512, newest.GetProperty("bytes").GetInt64());
        Assert.Equal(JsonValueKind.Null, history[1].GetProperty("contentHash").ValueKind);
        Assert.False(newest.TryGetProperty("errorMessage", out _));

        using var anon = factory.CreateClient();
        var response = await anon.GetAsync($"/api/v1/sources/{id}/health");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("contentHash", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(hash, body, StringComparison.Ordinal);
        using var health = JsonDocument.Parse(body);
        var recent = health.RootElement.GetProperty("recent");
        Assert.Equal(2, recent.GetArrayLength());
        Assert.Equal(IngestionService.SuspiciousShrink, recent[0].GetProperty("errorCode").GetString());
    }
}
