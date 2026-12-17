using System.Buffers.Binary;
using System.Net;
using System.Text.Json;
using IPAHub.Application.Publication;
using IPAHub.Host.Security;
using IPAHub.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace IPAHub.IntegrationTests.Host;

/// <summary>
/// Host composition: middleware order (security before static files), security headers on static files and publication
/// files, the running commit in /health/ready and /api/v1/status, the placeholder icon, forwarded headers from known
/// networks only, and several hosts starting at once in one process.
/// </summary>
public sealed class HostWiringTests(MySqlFixture db) : IClassFixture<MySqlFixture>
{
    private const string AuthenticatedHeader = "X-Test-Static-Authenticated";

    private static void AssertSecurityHeaders(HttpResponseMessage r, string url)
    {
        Assert.True(r.Headers.TryGetValues("Content-Security-Policy", out var csp), $"{url}: no CSP");
        Assert.Equal(SecurityHeaders.ContentSecurityPolicy, string.Join(",", csp));
        Assert.True(r.Headers.TryGetValues("X-Content-Type-Options", out var nosniff), $"{url}: no X-Content-Type-Options");
        Assert.Equal("nosniff", nosniff.Single());
        Assert.Equal("DENY", r.Headers.GetValues("X-Frame-Options").Single());
    }

    /// <summary>Records, on every static file response, whether authentication had already run for the request.</summary>
    private static WebApplicationFactory<Program> ObserveStaticFileAuth(HostFactory host) =>
        host.WithWebHostBuilder(b => b.ConfigureTestServices(services => services.PostConfigure<StaticFileOptions>(o =>
        {
            var previous = o.OnPrepareResponse;
            o.OnPrepareResponse = ctx =>
            {
                previous(ctx);
                ctx.Context.Response.Headers[AuthenticatedHeader] = ctx.Context.User.Identity?.IsAuthenticated == true ? "yes" : "no";
            };
        })));

    [MySqlFact]
    public async Task Static_files_run_after_authentication_and_carry_security_headers()
    {
        using var host = new HostFactory(db);
        using var factory = ObserveStaticFileAuth(host);
        using var anonymous = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        using var signedIn = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        signedIn.DefaultRequestHeaders.Add("X-Test-User", "operator");
        signedIn.DefaultRequestHeaders.Add("X-Test-Roles", "Operator");

        foreach (var url in new[] { "/js/api.js", "/admin/index.html", "/admin/js/admin.js", "/lib/jquery/jquery.min.js", "/css/site.css" })
        {
            using var r = await anonymous.GetAsync(url);
            Assert.True(r.StatusCode == HttpStatusCode.OK, $"{url} -> {(int)r.StatusCode}");
            AssertSecurityHeaders(r, url);
            Assert.Equal("no", r.Headers.GetValues(AuthenticatedHeader).Single());

            // The static file middleware sees the authenticated user: authentication runs before it.
            using var authed = await signedIn.GetAsync(url);
            Assert.Equal(HttpStatusCode.OK, authed.StatusCode);
            Assert.Equal("yes", authed.Headers.GetValues(AuthenticatedHeader).Single());
            AssertSecurityHeaders(authed, url);
        }

        // Clean URLs (endpoints) and the 404 page keep their headers too.
        using var page = await anonymous.GetAsync("/explore");
        AssertSecurityHeaders(page, "/explore");
        using var missing = await anonymous.GetAsync("/js/nope.js");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        AssertSecurityHeaders(missing, "/js/nope.js");
    }

    [MySqlFact]
    public async Task Publication_files_keep_cors_and_security_headers()
    {
        using var factory = new HostFactory(db);
        using var client = factory.CreateClient();
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var outcome = await scope.ServiceProvider.GetRequiredService<PublicationService>().PublishAsync(CancellationToken.None, force: true);
            Assert.True(outcome.Published, outcome.Error);
        }

        foreach (var url in new[] { "/repo.json", "/repo.sidestore.json", "/sources.json", "/manifest.json" })
        {
            using var r = await client.GetAsync(url);
            Assert.True(r.StatusCode == HttpStatusCode.OK, $"{url} -> {(int)r.StatusCode}");
            Assert.Equal("application/json", r.Content.Headers.ContentType?.MediaType);
            Assert.Equal("*", r.Headers.GetValues("Access-Control-Allow-Origin").Single());
            AssertSecurityHeaders(r, url);
            using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync());
            Assert.Equal(JsonValueKind.Object, doc.RootElement.ValueKind);
        }
    }

    [MySqlFact]
    public async Task Health_and_status_report_the_running_commit()
    {
        using var host = new HostFactory(db);
        using var factory = host.WithWebHostBuilder(b => b.UseSetting("APP_COMMIT", "0123456789ab"));
        using var client = factory.CreateClient();

        using var ready = JsonDocument.Parse(await client.GetStringAsync("/health/ready"));
        Assert.Equal("0123456789ab", ready.RootElement.GetProperty("commit").GetString());
        Assert.Equal("ok", ready.RootElement.GetProperty("db").GetString());

        foreach (var url in new[] { "/api/v1/status", "/status.json" })
        {
            using var r = await client.GetAsync(url);
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
            Assert.Equal("public, max-age=60", r.Headers.CacheControl?.ToString());
            using var status = JsonDocument.Parse(await r.Content.ReadAsStringAsync());
            Assert.Equal("0123456789ab", status.RootElement.GetProperty("commit").GetString());
            // The StatusDto fields are unchanged.
            Assert.Equal("ok", status.RootElement.GetProperty("database").GetString());
            Assert.True(status.RootElement.TryGetProperty("queueDepth", out _));
            Assert.True(status.RootElement.TryGetProperty("generatedAt", out _));
        }

        // Unset: reported as null, never invented.
        using var unsetFactory = host.WithWebHostBuilder(b => b.UseSetting("APP_COMMIT", ""));
        using var unset = unsetFactory.CreateClient();
        using var unsetReady = JsonDocument.Parse(await unset.GetStringAsync("/health/ready"));
        Assert.Equal(JsonValueKind.Null, unsetReady.RootElement.GetProperty("commit").ValueKind);
        using var unsetStatus = JsonDocument.Parse(await unset.GetStringAsync("/api/v1/status"));
        Assert.Equal(JsonValueKind.Null, unsetStatus.RootElement.GetProperty("commit").ValueKind);
    }

    [MySqlFact]
    public async Task Placeholder_icon_is_a_128px_png()
    {
        using var factory = new HostFactory(db);
        using var client = factory.CreateClient();
        using var r = await client.GetAsync(IPAHub.Application.Publication.Exporters.ExportJson.PlaceholderIconPath);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Equal("image/png", r.Content.Headers.ContentType?.MediaType);
        AssertSecurityHeaders(r, "placeholder");
        var bytes = await r.Content.ReadAsByteArrayAsync();
        Assert.Equal(new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A }, bytes[..8]);
        Assert.Equal("IHDR", System.Text.Encoding.ASCII.GetString(bytes, 12, 4));
        Assert.Equal(128u, BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(16)));
        Assert.Equal(128u, BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(20)));
    }

    [MySqlFact]
    public async Task Forwarded_proto_is_trusted_only_from_known_networks()
    {
        using var host = new HostFactory(db);
        using var factory = host.WithWebHostBuilder(b => b.UseSetting("ForwardedHeaders:KnownNetworks:0", "172.31.250.0/24"));
        _ = factory.CreateClient(); // starts the server

        async Task<HttpContext> SendAsync(string remoteIp) => await factory.Server.SendAsync(ctx =>
        {
            ctx.Request.Method = HttpMethods.Get;
            ctx.Request.Scheme = "http";
            ctx.Request.Path = "/health/live";
            ctx.Connection.RemoteIpAddress = IPAddress.Parse(remoteIp);
            ctx.Request.Headers["X-Forwarded-Proto"] = "https";
            ctx.Request.Headers["X-Forwarded-For"] = "203.0.113.7";
        });

        // From cloudflared on the compose network: the request is https (HSTS is only sent on https requests).
        var trusted = await SendAsync("172.31.250.9");
        Assert.Equal(StatusCodes.Status200OK, trusted.Response.StatusCode);
        Assert.Equal(SecurityHeaders.StrictTransportSecurity, trusted.Response.Headers.StrictTransportSecurity.ToString());

        // From anywhere else the headers are ignored.
        var untrusted = await SendAsync("192.0.2.10");
        Assert.Equal(StatusCodes.Status200OK, untrusted.Response.StatusCode);
        Assert.Equal(0, untrusted.Response.Headers.StrictTransportSecurity.Count);
    }

    [MySqlFact]
    public async Task Several_hosts_start_at_the_same_time()
    {
        // Program.cs must not share a process-wide logger between hosts (WebApplicationFactory runs them in one process).
        var factories = Enumerable.Range(0, 4).Select(_ => new HostFactory(db)).ToList();
        try
        {
            var results = await Task.WhenAll(factories.Select(f => Task.Run(async () =>
            {
                using var client = f.CreateClient();
                return (await client.GetAsync("/health/live")).StatusCode;
            })));
            Assert.All(results, s => Assert.Equal(HttpStatusCode.OK, s));
        }
        finally
        {
            foreach (var f in factories) await f.DisposeAsync();
        }

        // A host started after others were disposed still logs and serves.
        using var after = new HostFactory(db);
        using var c = after.CreateClient();
        Assert.Equal(HttpStatusCode.OK, (await c.GetAsync("/health/live")).StatusCode);
    }

    [Fact]
    public void Compose_trusts_forwarded_headers_from_its_own_subnet()
    {
        var compose = File.ReadAllText(RepoPaths.File("deploy", "compose.yml"));
        // The app trusts exactly the subnet the compose network is created with: one variable, one default.
        Assert.Contains("ForwardedHeaders__KnownNetworks__0: ${SIDELOAD_SUBNET:-172.31.250.0/24}", compose, StringComparison.Ordinal);
        Assert.Contains("- subnet: ${SIDELOAD_SUBNET:-172.31.250.0/24}", compose, StringComparison.Ordinal);
        Assert.DoesNotContain("IPAHUB_SUBNET", compose, StringComparison.Ordinal);
    }
}
