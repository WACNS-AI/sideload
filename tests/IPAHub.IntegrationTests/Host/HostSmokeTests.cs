using System.Net;
using System.Text.Json;
using IPAHub.IntegrationTests.Infrastructure;

namespace IPAHub.IntegrationTests.Host;

public sealed class HostSmokeTests(MySqlFixture db) : IClassFixture<MySqlFixture>
{
    [MySqlFact]
    public async Task Host_boots_and_reports_health()
    {
        using var factory = new HostFactory(db);
        using var client = factory.CreateClient();
        var live = await client.GetAsync("/health/live");
        Assert.Equal(HttpStatusCode.OK, live.StatusCode);
        Assert.True(live.Headers.Contains("X-Correlation-Id"));
        var ready = await client.GetStringAsync("/health/ready");
        Assert.Contains("\"db\":\"ok\"", ready, StringComparison.Ordinal);
        // No publication yet.
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("/repo.json")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/repo.../x.json")).StatusCode);
        var openApi = await client.GetAsync("/api/openapi/v1.json");
        Assert.Equal(HttpStatusCode.OK, openApi.StatusCode);
        // The document describes the public routes, the sources summary and the custom feeds included.
        using var doc = JsonDocument.Parse(await openApi.Content.ReadAsStringAsync());
        var paths = doc.RootElement.GetProperty("paths");
        foreach (var path in new[]
                 {
                     "/api/v1/apps", "/api/v1/apps/{id}", "/api/v1/sources", "/api/v1/sources/summary", "/api/v1/sources/{id}",
                     "/api/v1/sources/{id}/apps", "/custom/{installer}.json", "/custom/{installer}/{filters}.json",
                 })
            Assert.True(paths.TryGetProperty(path, out _), path);
        // An empty directory still answers the summary with every key.
        var summary = await client.GetAsync("/api/v1/sources/summary");
        Assert.Equal(HttpStatusCode.OK, summary.StatusCode);
        using var counts = JsonDocument.Parse(await summary.Content.ReadAsStringAsync());
        Assert.Equal(0, counts.RootElement.GetProperty("total").GetInt32());
        Assert.Equal(0, counts.RootElement.GetProperty("matching").GetInt32());
        Assert.Equal(3, counts.RootElement.GetProperty("byStatus").GetArrayLength());
        Assert.Equal(3, counts.RootElement.GetProperty("byTrust").GetArrayLength());
        Assert.Equal(6, counts.RootElement.GetProperty("byCategory").GetArrayLength());
    }
}
