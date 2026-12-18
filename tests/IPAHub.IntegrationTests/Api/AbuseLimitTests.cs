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

/// <summary>Pure parts of the abuse limits: the shared write ceilings, the costly-filter rules and the 503 on a read that
/// hit the database time limit.</summary>
public sealed class AbuseLimitRuleTests
{
    [Fact]
    public void Each_write_channel_has_its_own_ceiling_and_a_refusal_carries_retry_after()
    {
        using var ceilings = new WriteCeilings(submissionsPerHour: 2, reportsPerHour: 1);
        Assert.True(ceilings.Acquire(WriteChannel.SourceSubmission).IsAcquired);
        Assert.True(ceilings.Acquire(WriteChannel.SourceSubmission).IsAcquired);
        var refused = ceilings.Acquire(WriteChannel.SourceSubmission);
        Assert.False(refused.IsAcquired);
        Assert.True(refused.TryGetMetadata(MetadataName.RetryAfter, out var retry));
        Assert.InRange(retry, TimeSpan.FromMinutes(59), TimeSpan.FromHours(1));

        // A flooded discovery queue leaves both report channels open, and routine reports leave takedown and abuse open.
        Assert.True(ceilings.Acquire(WriteChannel.Report).IsAcquired);
        Assert.False(ceilings.Acquire(WriteChannel.Report).IsAcquired);
        Assert.True(ceilings.Acquire(WriteChannel.UrgentReport).IsAcquired);
        Assert.False(ceilings.Acquire(WriteChannel.UrgentReport).IsAcquired);
    }

    [Theory]
    [InlineData("takedown", WriteChannel.UrgentReport)]
    [InlineData("abuse", WriteChannel.UrgentReport)]
    [InlineData("correction", WriteChannel.Report)]
    [InlineData("broken_link", WriteChannel.Report)]
    [InlineData("other", WriteChannel.Report)]
    public void Report_kinds_map_to_their_channel(string kind, WriteChannel channel)
    {
        Assert.Contains(kind, PublicSubmissions.ReportKinds);
        Assert.Equal(channel, WriteCeilings.ChannelOf(kind));
    }

    [Fact]
    public void A_write_refused_by_a_ceiling_answers_429_with_retry_after()
    {
        using var ceilings = new WriteCeilings(1, 1);
        ceilings.Acquire(WriteChannel.Report).Dispose();
        var http = new DefaultHttpContext();
        var problem = Assert.IsType<ProblemHttpResult>(PublicApiEndpoints.CeilingReached(http, ceilings.Acquire(WriteChannel.Report)));
        Assert.Equal(StatusCodes.Status429TooManyRequests, problem.StatusCode);
        Assert.Equal("Too many requests", problem.ProblemDetails.Title);
        Assert.InRange(int.Parse(http.Response.Headers.RetryAfter.ToString(), System.Globalization.CultureInfo.InvariantCulture), 3540, 3600);
    }

    private static IQueryCollection Query(string query) => new DefaultHttpContext { Request = { QueryString = new QueryString(query) } }.Request.Query;

    [Theory]
    [InlineData("", false)]
    [InlineData("?q=x&category=games", false)]
    [InlineData("?minOS=15", true)]
    [InlineData("?minOS=15&sort=score", true)]
    [InlineData("?minOS=%20", false)]
    [InlineData("?updatedWithin=7", false)]
    [InlineData("?updatedWithin=7&sort=updated", false)]
    [InlineData("?updatedWithin=7&sort=UPDATED", false)]
    [InlineData("?updatedWithin=7&sort=name", true)]
    [InlineData("?updatedWithin=7&sort=created", true)]
    // The score sort tests updatedWithin on PublishedUpdatedAt, a column of the projection index it walks, like "updated".
    [InlineData("?updatedWithin=7&sort=score", false)]
    [InlineData("?updatedWithin=7&sort=%20score%20", false)]
    // minScore on the name or created sort walks that index with the published EXISTS and a correlated score per row.
    [InlineData("?minScore=100&sort=name", true)]
    [InlineData("?minScore=100&sort=Created", true)]
    [InlineData("?minScore=100", false)]
    [InlineData("?minScore=100&sort=updated", false)]
    [InlineData("?minScore=100&sort=score", false)]
    [InlineData("?minScore=&sort=name", false)]
    [InlineData("?sort=name", false)]
    public void Filters_that_may_walk_the_whole_index_are_costly(string query, bool costly) =>
        Assert.Equal(costly, CostlyFilterMetadata.AppList.Applies(Query(query)));

    [Theory]
    [InlineData("", false)]
    [InlineData("?days=365", false)]
    [InlineData("?cursor=abc&limit=100", false)]
    [InlineData("?category=%20&days=365", false)]
    // A category walks IX_Versions_UpdateKey until it finds a page of that category. The cached first page does not
    // help a category with nothing to find: a walk cut at the time limit is not cached, so it would run on every request.
    [InlineData("?category=games", true)]
    [InlineData("?category=games&limit=50", true)]
    [InlineData("?category=games&limit=51", true)]
    [InlineData("?category=games&days=365", true)]
    [InlineData("?category=games&cursor=abc", true)]
    public void Updates_by_category_are_costly(string query, bool costly) =>
        Assert.Equal(costly, CostlyFilterMetadata.Updates.Applies(Query(query)));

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
    private static Task<HttpContext> SendAsync(Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> factory, string method, string path, string ip,
        byte[]? body = null, bool chunked = false, string query = "") =>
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

    private static byte[] Report(string kind, string message) =>
        Encoding.UTF8.GetBytes("{\"kind\":\"" + kind + "\",\"targetType\":\"source\",\"targetId\":1,\"message\":\"" + message + "\"}");

    private static byte[] Submission(string url) => Encoding.UTF8.GetBytes("{\"url\":\"" + url + "\",\"rightsConfirmed\":true}");

    private const string SubmitPath = "/api/v1/sources/submit";

    [MySqlFact]
    public async Task Reports_from_all_networks_share_a_ceiling_per_channel_apart_from_submissions()
    {
        using var root = new HostFactory(db);
        using var factory = root.WithWebHostBuilder(b => b.UseSetting(RateLimits.ReportCeilingKey, "2").UseSetting(RateLimits.SubmitCeilingKey, "1"));
        var t = ApiSeed.Token();
        Assert.Equal(StatusCodes.Status202Accepted, (await SendAsync(factory.Server, "198.51.100.71", Report($"first {t}"))).Response.StatusCode);
        Assert.Equal(StatusCodes.Status202Accepted, (await SendAsync(factory.Server, "2001:db8:71::1", Report("broken_link", $"second {t}"))).Response.StatusCode);
        // Each network is far within its own 5 per hour; the ceiling of 2 routine reports from everyone is reached.
        var third = await SendAsync(factory.Server, "198.51.100.72", Report("correction", $"third {t}"));
        Assert.Equal(StatusCodes.Status429TooManyRequests, third.Response.StatusCode);
        Assert.False(string.IsNullOrEmpty(third.Response.Headers.RetryAfter.ToString()));
        Assert.Equal("no-store", third.Response.Headers.CacheControl.ToString());
        Assert.Contains("Too many requests", await new StreamReader(third.Response.Body).ReadToEndAsync(), StringComparison.Ordinal);

        // Takedown and abuse reports have their own ceiling, and so do source submissions.
        Assert.Equal(StatusCodes.Status202Accepted, (await SendAsync(factory.Server, "198.51.100.73", Report("takedown", $"fourth {t}"))).Response.StatusCode);
        Assert.Equal(StatusCodes.Status202Accepted, (await SendAsync(factory.Server, "198.51.100.74", Report("abuse", $"fifth {t}"))).Response.StatusCode);
        Assert.Equal(StatusCodes.Status429TooManyRequests,
            (await SendAsync(factory.Server, "198.51.100.75", Report("takedown", $"sixth {t}"))).Response.StatusCode);
        Assert.Equal(StatusCodes.Status202Accepted,
            (await SendAsync(factory, "POST", SubmitPath, "198.51.100.76", Submission($"https://repo.example.com/{t}/a.json"))).Response.StatusCode);
    }

    [MySqlFact]
    public async Task Refused_writes_never_use_up_the_shared_ceilings()
    {
        using var root = new HostFactory(db);
        using var factory = root.WithWebHostBuilder(b => b.UseSetting(RateLimits.ReportCeilingKey, "1").UseSetting(RateLimits.SubmitCeilingKey, "1"));
        var t = ApiSeed.Token();
        var seed = new ApiSeed(db);
        var listed = await seed.SourceAsync($"Listed {t}", Domain.RightsState.Permitted);
        string listedUrl;
        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
            listedUrl = await Dapper.SqlMapper.ExecuteScalarAsync<string>(c, "SELECT CanonicalUrl FROM Sources WHERE Id = @listed", new { listed }) ?? "";

        // From many networks (a fresh one per request: each network's own 5 per hour counts every attempt): empty and
        // invalid bodies (400), oversized bodies (413), and submissions of a listed source (409), several times the ceilings.
        var n = 0;
        string Ip() => $"203.0.113.{++n}";
        var big = Report(new string('a', 20_000));
        for (var i = 0; i < 3; i++)
        {
            foreach (var path in new[] { "/api/v1/reports", SubmitPath })
            {
                Assert.Equal(StatusCodes.Status400BadRequest, (await SendAsync(factory, "POST", path, Ip(), "{}"u8.ToArray())).Response.StatusCode);
                Assert.Equal(StatusCodes.Status413PayloadTooLarge, (await SendAsync(factory, "POST", path, Ip(), big)).Response.StatusCode);
            }

            Assert.Equal(StatusCodes.Status400BadRequest, (await SendAsync(factory, "POST", "/api/v1/reports", Ip(), Report("too short"))).Response.StatusCode);
            Assert.Equal(StatusCodes.Status409Conflict, (await SendAsync(factory, "POST", SubmitPath, Ip(), Submission(listedUrl))).Response.StatusCode);
        }

        // The ceilings (1 per hour each) are intact: the first valid report and submission are accepted.
        Assert.Equal(StatusCodes.Status202Accepted, (await SendAsync(factory.Server, Ip(), Report($"valid report {t}"))).Response.StatusCode);
        Assert.Equal(StatusCodes.Status202Accepted,
            (await SendAsync(factory, "POST", SubmitPath, Ip(), Submission($"https://repo.example.com/{t}/new.json"))).Response.StatusCode);

        // Now used up: another URL and the same URL again get the same 429 (a repeat is not told apart from a new URL),
        // while a listed source is still answered 409.
        Assert.Equal(StatusCodes.Status429TooManyRequests,
            (await SendAsync(factory, "POST", SubmitPath, Ip(), Submission($"https://repo.example.com/{t}/other.json"))).Response.StatusCode);
        Assert.Equal(StatusCodes.Status429TooManyRequests,
            (await SendAsync(factory, "POST", SubmitPath, Ip(), Submission($"https://repo.example.com/{t}/new.json"))).Response.StatusCode);
        Assert.Equal(StatusCodes.Status409Conflict, (await SendAsync(factory, "POST", SubmitPath, Ip(), Submission(listedUrl))).Response.StatusCode);
        Assert.Equal(StatusCodes.Status429TooManyRequests, (await SendAsync(factory.Server, Ip(), Report($"another report {t}"))).Response.StatusCode);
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
        Assert.Equal(StatusCodes.Status429TooManyRequests,
            (await SendAsync(factory, "GET", "/api/v1/apps", ip, query: "?minScore=100&sort=name")).Response.StatusCode);
        Assert.Equal(StatusCodes.Status429TooManyRequests,
            (await SendAsync(factory, "GET", "/api/v1/updates", ip, query: "?category=games&days=365")).Response.StatusCode);
        // The read budget is untouched: browsing, and updatedWithin on the default sort (prefiltered by the projection).
        Assert.Equal(StatusCodes.Status200OK, (await SendAsync(factory, "GET", "/api/v1/apps", ip, query: "?limit=1")).Response.StatusCode);
        Assert.Equal(StatusCodes.Status200OK, (await SendAsync(factory, "GET", "/api/v1/apps", ip, query: "?updatedWithin=1&limit=1")).Response.StatusCode);
        Assert.Equal(StatusCodes.Status200OK,
            (await SendAsync(factory, "GET", "/api/v1/apps", ip, query: "?updatedWithin=1&sort=score&limit=1")).Response.StatusCode);
        Assert.Equal(StatusCodes.Status429TooManyRequests, (await SendAsync(factory, "GET", "/api/v1/updates", ip, query: "?category=games")).Response.StatusCode);
        Assert.Equal(StatusCodes.Status200OK, (await SendAsync(factory, "GET", "/api/v1/updates", ip, query: "?days=365&limit=5")).Response.StatusCode);
    }
}
