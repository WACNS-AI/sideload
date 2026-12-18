using System.Net;
using IPAHub.Application;
using IPAHub.Application.Publication;
using IPAHub.Application.Publication.Custom;
using IPAHub.Domain;
using IPAHub.Host;
using IPAHub.Host.Api;
using IPAHub.Infrastructure;
using IPAHub.Infrastructure.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Serilog;

namespace IPAHub.IntegrationTests.Exporters;

/// <summary>
/// The endpoint mapped directly on the application, as the public API module will map it, inside the real host
/// pipeline but without a database: it must build, appear in the OpenAPI document and validate requests before
/// touching the catalog.
/// </summary>
public sealed class CustomRepoMappingTests
{
    private const string Route = "/custom/{installer}.json";
    private const string PathRoute = "/custom/{installer}/{filters}.json";

    [Fact]
    public async Task Maps_on_the_application_and_is_described_in_openapi()
    {
        var storage = Path.Combine(Path.GetTempPath(), "ipahub-map-" + Guid.NewGuid().ToString("N")[..8]);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Storage:Root"] = storage,
            ["Worker:Enabled"] = "false",
            // Never contacted: validation and the no-publication answer do not read the catalog.
            ["Database:ConnectionString"] = "Server=127.0.0.1;Port=1;Database=none;User ID=none",
        });
        builder.Services.AddSerilog();
        builder.Services.AddIpaHubApplication(builder.Configuration);
        builder.Services.AddIpaHubInfrastructure(builder.Configuration);
        builder.Services.AddIpaHubHost(builder.Configuration, builder.Environment);
        builder.Services.AddCustomRepos();

        await using var app = builder.Build();
        app.UseIpaHubPipeline();
        // Once the public API module maps the route itself, do not map it twice.
        var mapped = ((IEndpointRouteBuilder)app).DataSources.SelectMany(d => d.Endpoints).OfType<RouteEndpoint>()
            .Any(e => e.RoutePattern.RawText == Route);
        if (!mapped) app.MapCustomRepos();

        await app.StartAsync();
        try
        {
            using var client = app.GetTestClient();
            var openApi = await client.GetStringAsync("/api/openapi/v1.json");
            Assert.Contains(Route, openApi, StringComparison.Ordinal);

            Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/custom/esign.json?limit=0")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/custom/unknown.json")).StatusCode);
            // Empty storage root: nothing published yet, so 503 without reading the catalog.
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("/custom/esign.json")).StatusCode);

            // The path form (canonical URL): same validation, a dotted value and ';' route to it, a query on top is refused.
            Assert.Contains(PathRoute, openApi, StringComparison.Ordinal);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("/custom/esign/categories=games,developer-tools;minScore=72.5;limit=10.json")).StatusCode);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("/custom/altstore/limit=1000.json")).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/custom/esign/limit=0.json")).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/custom/esign/limit=10;;verified=true.json")).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/custom/esign/limit=10.json?limit=5")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/custom/unknown/limit=10.json")).StatusCode);
        }
        finally
        {
            await app.StopAsync();
            try { Directory.Delete(storage, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public async Task Published_snapshot_files_open_the_plain_file_or_its_gz_sibling()
    {
        var root = Path.Combine(Path.GetTempPath(), "ipahub-psf-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var store = new FilePublicationStore(Options.Create(new StorageOptions { Root = root }), TimeProvider.System);
            var app = new ExportApp
            {
                ApplicationId = 1,
                VariantId = 1,
                Name = "One",
                BundleId = "com.example.one",
                Category = AppCategory.Games,
                Versions = [new ExportVersion(10, "1.0", null, DateTimeOffset.UnixEpoch, "https://dl.example.com/1.ipa", null, null, null, null, 1)],
            };
            using (var staging = store.Begin("g1"))
            {
                PublishedCatalogSnapshot.WriteTo(staging, new CatalogSnapshot(3, DateTimeOffset.UnixEpoch, [app], []));
                staging.Seal();
            }

            var files = new PublishedSnapshotFiles(store);
            Assert.Null(files.Open("missing"));
            await using (var plain = files.Open("g1")!)
                Assert.Equal("One", Assert.Single((await PublishedCatalogSnapshot.ReadAsync(plain, CancellationToken.None)).Apps).Name);

            File.Delete(store.Resolve("g1", PublishedCatalogSnapshot.RelativePath)!);
            await using (var compressed = files.Open("g1")!)
                Assert.Equal(3, (await PublishedCatalogSnapshot.ReadAsync(compressed, CancellationToken.None)).CatalogRevision);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
