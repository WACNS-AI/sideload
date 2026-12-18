using System.Net;
using System.Text;
using System.Threading.RateLimiting;
using IPAHub.Host.Api;
using IPAHub.Host.Shared;
using IPAHub.Infrastructure.ReadModels;
using IPAHub.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

namespace IPAHub.IntegrationTests.Api;

/// <summary>Pure parts of the abuse limits: the shared submission ceiling, the costly-filter rule and the 503 on a
/// read that hit the database time limit.</summary>
public sealed class AbuseLimitRuleTests
{
    private static FixedWindowRateLimiter Window(int permits) =>
        new(new FixedWindowRateLimiterOptions { PermitLimit = permits, Window = TimeSpan.FromHours(1), QueueLimit = 0 });

    [Fact]
    public void The_ceiling_caps_all_clients_together_and_a_client_over_its_own_budget_does_not_use_it_up()
    {
        using var ceiling = Window(3);
        using var a = new CeilingLimiter(Window(2), ceiling);
        using var b = new CeilingLimiter(Window(2), ceiling);
        using var c = new CeilingLimiter(Window(2), ceiling);

        Assert.True(a.AttemptAcquire().IsAcquired);
        Assert.True(a.AttemptAcquire().IsAcquired);
        // Client a is over its own budget: rejected by its own limiter, the ceiling keeps its last permit.
        for (var i = 0; i < 5; i++) Assert.False(a.AttemptAcquire().IsAcquired);
        Assert.True(b.AttemptAcquire().IsAcquired);
        // The ceiling (3 per hour from everyone) is now used up: a fresh client is refused with a Retry-After.
        var refused = c.AttemptAcquire();
        Assert.False(refused.IsAcquired);
        Assert.True(refused.TryGetMetadata(MetadataName.RetryAfter, out _));
    }

    [Fact]
    public async Task Disposing_a_client_limiter_leaves_the_shared_ceiling_working()
    {
        using var ceiling = Window(2);
        var a = new CeilingLimiter(Window(5), ceiling);
        Assert.True((await a.AcquireAsync()).IsAcquired);
        await a.DisposeAsync();
        using var b = new CeilingLimiter(Window(5), ceiling);
        Assert.True((await b.AcquireAsync()).IsAcquired);
        Assert.False((await b.AcquireAsync()).IsAcquired);
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("?q=x&category=games", false)]
    [InlineData("?minOS=15", true)]
    [InlineData("?minOS=%20", false)]
    [InlineData("?updatedWithin=7", false)]
    [InlineData("?updatedWithin=7&sort=updated", false)]
    [InlineData("?updatedWithin=7&sort=UPDATED", false)]
    [InlineData("?updatedWithin=7&sort=name", true)]
    [InlineData("?updatedWithin=7&sort=created", true)]
    [InlineData("?updatedWithin=7&sort=score", true)]
    public void Filters_that_may_walk_the_whole_index_are_costly(string query, bool costly) =>
        Assert.Equal(costly, CostlyFilterMetadata.Applies(new DefaultHttpContext { Request = { QueryString = new QueryString(query) } }.Request.Query));

    [Fact]
    public async Task A_read_over_the_time_limit_answers_503_with_retry_after()
    {
        var http = new DefaultHttpContext();
        var result = await PublicApiEndpoints.TimeLimit(new DefaultEndpointFilterInvocationContext(http),
            _ => throw new ReadModelTimeoutException(new TimeoutException()));
        var problem = Assert.IsType<ProblemHttpResult>(result);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, problem.StatusCode);
        Assert.Equal(PublicApiEndpoints.BusyRetryAfterSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture), http.Response.Headers.RetryAfter.ToString());
    }
}

/// <summary>The abuse limits through the real host: body size cap on the anonymous writes, the global submission ceiling,
/// rate limits on /health/ready and the OpenAPI document, and costly filters drawing from the search budget.</summary>
[Collection(PublicApiCollection.Name)]
public sealed class AbuseLimitTests(MySqlFixture db) : IClassFixture<MySqlFixture>
{
    private static Task<HttpContext> SendAsync(HostFactory factory, string method, string path, string ip, byte[]? body = null, bool chunked = false,
        string query = "") =>
        factory.Server.SendAsync(ctx =>
        {
            ctx.Request.Method = method;
            ctx.Request.Path = path;
            ctx.Request.QueryString = new QueryString(query);
            ctx.Connection.RemoteIpAddress = IPAddress.Parse(ip);
            if (body is null) return;
            WithBody(ctx, body, chunked);
        });

    /// <summary>A JSON request body as the test server's HttpClient handler would send it.</summary>
    private static void WithBody(HttpContext ctx, byte[] body, bool chunked = false)
    {
        ctx.Request.ContentType = "application/json";
        ctx.Request.Body = new MemoryStream(body);
        if (!chunked) ctx.Request.ContentLength = body.Length;
        ctx.Features.Set<Microsoft.AspNetCore.Http.Features.IHttpRequestBodyDetectionFeature>(new HasBody());
    }

    private sealed class HasBody : Microsoft.AspNetCore.Http.Features.IHttpRequestBodyDetectionFeature
    {
        public bool CanHaveBody => true;
    }

    private static byte[] Report(string message) =>
        Encoding.UTF8.GetBytes("{\"kind\":\"other\",\"targetType\":\"source\",\"targetId\":1,\"message\":\"" + message + "\"}");

    [MySqlFact]
    public async Task Anonymous_writes_refuse_bodies_over_16_KiB_before_binding()
    {
        using var factory = new HostFactory(db);
        // The largest valid report (4000 characters) fits.
        var fits = await SendAsync(factory, "POST", "/api/v1/reports", "198.51.100.61", Report(new string('y', 4000)));
        Assert.True(fits.Response.StatusCode == StatusCodes.Status202Accepted, $"{fits.Response.StatusCode}: {await new StreamReader(fits.Response.Body).ReadToEndAsync()}");

        var big = Report(new string('a', 20_000));
        Assert.True(big.Length > PublicApiEndpoints.MaxWriteBodyBytes);
        Assert.Equal(StatusCodes.Status413PayloadTooLarge, (await SendAsync(factory, "POST", "/api/v1/reports", "198.51.100.62", big)).Response.StatusCode);
        Assert.Equal(StatusCodes.Status413PayloadTooLarge,
            (await SendAsync(factory, "POST", "/api/v1/reports", "198.51.100.63", big, chunked: true)).Response.StatusCode);
        var submit = Encoding.UTF8.GetBytes("{\"url\":\"https://repo.example.com/apps.json\",\"note\":\"" + new string('n', 20_000) + "\",\"rightsConfirmed\":true}");
        Assert.Equal(StatusCodes.Status413PayloadTooLarge, (await SendAsync(factory, "POST", "/api/v1/sources/submit", "198.51.100.64", submit)).Response.StatusCode);
    }

    [MySqlFact]
    public async Task Submissions_and_reports_from_all_networks_share_a_ceiling()
    {
        using var root = new HostFactory(db);
        using var factory = root.WithWebHostBuilder(b => b.UseSetting(RateLimits.SubmitCeilingKey, "2"));
        var t = ApiSeed.Token();
        Assert.Equal(StatusCodes.Status202Accepted, (await SendAsync(factory.Server, "198.51.100.71", Report($"first {t}"))).Response.StatusCode);
        Assert.Equal(StatusCodes.Status202Accepted, (await SendAsync(factory.Server, "2001:db8:71::1", Report($"second {t}"))).Response.StatusCode);
        // Each network is far within its own 5 per hour; the ceiling of 2 from everyone is reached.
        var third = await SendAsync(factory.Server, "198.51.100.72", Report($"third {t}"));
        Assert.Equal(StatusCodes.Status429TooManyRequests, third.Response.StatusCode);
        Assert.False(string.IsNullOrEmpty(third.Response.Headers.RetryAfter.ToString()));
    }

    private static Task<HttpContext> SendAsync(Microsoft.AspNetCore.TestHost.TestServer server, string ip, byte[] body) =>
        server.SendAsync(ctx =>
        {
            ctx.Request.Method = "POST";
            ctx.Request.Path = "/api/v1/reports";
            ctx.Connection.RemoteIpAddress = IPAddress.Parse(ip);
            WithBody(ctx, body);
        });

    [MySqlFact]
    public async Task Readiness_and_the_openapi_document_are_rate_limited_per_network()
    {
        using var factory = new HostFactory(db);
        foreach (var path in new[] { "/health/ready", "/api/openapi/v1.json" })
        {
            const string ip = "198.51.100.81";
            for (var i = 0; i < RateLimits.ProbePermits; i++)
                Assert.Equal(StatusCodes.Status200OK, (await SendAsync(factory, "GET", path, ip)).Response.StatusCode);
            Assert.Equal(StatusCodes.Status429TooManyRequests, (await SendAsync(factory, "GET", path, ip)).Response.StatusCode);
            Assert.Equal(StatusCodes.Status200OK, (await SendAsync(factory, "GET", path, "198.51.100.82")).Response.StatusCode);
        }

        // Liveness (the Docker health check) is never limited.
        for (var i = 0; i <= RateLimits.ProbePermits; i++)
            Assert.Equal(StatusCodes.Status200OK, (await SendAsync(factory, "GET", "/health/live", "198.51.100.81")).Response.StatusCode);
    }

    [MySqlFact]
    public async Task Filters_that_may_walk_the_whole_index_draw_from_the_search_budget()
    {
        using var factory = new HostFactory(db);
        const string ip = "198.51.100.91";
        for (var i = 0; i < RateLimits.SearchPermits; i++)
            Assert.Equal(StatusCodes.Status200OK, (await SendAsync(factory, "GET", "/api/v1/apps", ip, query: "?minOS=1&limit=1")).Response.StatusCode);

        Assert.Equal(StatusCodes.Status429TooManyRequests, (await SendAsync(factory, "GET", "/api/v1/apps", ip, query: "?minOS=15")).Response.StatusCode);
        Assert.Equal(StatusCodes.Status429TooManyRequests,
            (await SendAsync(factory, "GET", "/api/v1/apps", ip, query: "?updatedWithin=1&sort=name")).Response.StatusCode);
        Assert.Equal(StatusCodes.Status429TooManyRequests,
            (await SendAsync(factory, "GET", "/api/v1/sources/1/apps", ip, query: "?minOS=15")).Response.StatusCode);
        // The read budget is untouched: browsing, and updatedWithin on the default sort (prefiltered by the projection).
        Assert.Equal(StatusCodes.Status200OK, (await SendAsync(factory, "GET", "/api/v1/apps", ip, query: "?limit=1")).Response.StatusCode);
        Assert.Equal(StatusCodes.Status200OK, (await SendAsync(factory, "GET", "/api/v1/apps", ip, query: "?updatedWithin=1&limit=1")).Response.StatusCode);
    }
}
