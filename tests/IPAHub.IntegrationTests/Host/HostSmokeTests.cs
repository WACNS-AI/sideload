using System.Net;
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
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/openapi/v1.json")).StatusCode);
    }
}
