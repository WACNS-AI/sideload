using System.Text.Json;
using IPAHub.Application;
using IPAHub.Host;
using IPAHub.Host.Shared;
using IPAHub.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Serilog;

namespace IPAHub.IntegrationTests.Api;

/// <summary>
/// The OpenAPI document behind /api-docs is complete: a new route or parameter without a description fails here. Built
/// from the real host pipeline without a database, which the document does not need.
/// </summary>
public sealed class ApiDocumentationTests(ApiDocumentationTests.DocumentFixture fx) : IClassFixture<ApiDocumentationTests.DocumentFixture>
{
    public sealed class DocumentFixture : IAsyncLifetime
    {
        private JsonDocument? _doc;

        public JsonElement Root => _doc!.RootElement;

        public IEnumerable<(string Id, string Path, string Method, JsonElement Op)> Operations =>
            from path in Root.GetProperty("paths").EnumerateObject()
            from op in path.Value.EnumerateObject()
            select ($"{op.Name.ToUpperInvariant()} {path.Name}", path.Name, op.Name, op.Value);

        public JsonElement Operation(string method, string path) => Root.GetProperty("paths").GetProperty(path).GetProperty(method);

        public async Task InitializeAsync()
        {
            var storage = Path.Combine(Path.GetTempPath(), "ipahub-docs-" + Guid.NewGuid().ToString("N")[..8]);
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
            builder.WebHost.UseTestServer();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Storage:Root"] = storage,
                ["Worker:Enabled"] = "false",
                ["Database:ConnectionString"] = "Server=127.0.0.1;Port=1;Database=none;User ID=none", // never contacted
            });
            builder.Services.AddSerilog();
            builder.Services.AddIpaHubApplication(builder.Configuration);
            builder.Services.AddIpaHubInfrastructure(builder.Configuration);
            builder.Services.AddIpaHubHost(builder.Configuration, builder.Environment);
            await using var app = builder.Build();
            app.UseIpaHubPipeline();
            await app.StartAsync();
            try
            {
                using var client = app.GetTestClient();
                _doc = JsonDocument.Parse(await client.GetStringAsync("/api/openapi/v1.json"));
            }
            finally
            {
                await app.StopAsync();
                try { Directory.Delete(storage, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        }

        public Task DisposeAsync()
        {
            _doc?.Dispose();
            return Task.CompletedTask;
        }
    }

    private static string? Text(JsonElement e, string name) => e.TryGetProperty(name, out var v) ? v.GetString() : null;

    private static IEnumerable<JsonElement> Parameters(JsonElement op) =>
        op.TryGetProperty("parameters", out var p) ? p.EnumerateArray() : [];

    private static string[] Schemes(JsonElement op) =>
        op.TryGetProperty("security", out var s) ? s.EnumerateArray().SelectMany(r => r.EnumerateObject()).Select(r => r.Name).ToArray() : [];

    [Fact]
    public void Every_operation_has_a_summary_and_a_known_section()
    {
        var sections = fx.Root.GetProperty("tags").EnumerateArray().Select(t => t.GetProperty("name").GetString()).ToHashSet();
        Assert.All(fx.Root.GetProperty("tags").EnumerateArray(), t => Assert.False(string.IsNullOrWhiteSpace(Text(t, "description"))));
        var bad = fx.Operations.Where(o => string.IsNullOrWhiteSpace(Text(o.Op, "summary"))
            || !o.Op.GetProperty("tags").EnumerateArray().All(t => sections.Contains(t.GetString()))).Select(o => o.Id);
        Assert.Empty(bad);
    }

    [Fact]
    public void Every_parameter_is_described_and_spelled_in_camel_case()
    {
        var bad = from o in fx.Operations
                  from p in Parameters(o.Op)
                  let name = p.GetProperty("name").GetString()!
                  where string.IsNullOrWhiteSpace(Text(p, "description")) || !char.IsAsciiLetterLower(name[0])
                  select $"{o.Id} {name}";
        Assert.Empty(bad);
    }

    [Fact]
    public void Every_operation_names_its_success_body_or_says_there_is_none()
    {
        // The installer files of /custom have a format of their own per installer, not a schema of this API.
        var bad = fx.Operations.Where(o => !o.Path.StartsWith("/custom/", StringComparison.Ordinal)).Where(o =>
        {
            var ok = o.Op.GetProperty("responses").EnumerateObject().Where(r => r.Name[0] == '2').ToList();
            return ok.Count != 1 || (ok[0].Name != "204" && !ok[0].Value.TryGetProperty("content", out _));
        }).Select(o => o.Id);
        Assert.Empty(bad);
    }

    [Fact]
    public void Operation_ids_are_present_and_unique()
    {
        var ids = fx.Operations.Select(o => Text(o.Op, "operationId")).ToList();
        Assert.All(ids, id => Assert.Matches("^[A-Za-z][A-Za-z0-9]*$", id));
        Assert.Equal(ids.Count, ids.Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public void Access_is_stated_from_the_authorization_policy()
    {
        Assert.Equal([ApiDocs.BearerScheme, ApiDocs.HeaderScheme, ApiDocs.SessionScheme],
            fx.Root.GetProperty("components").GetProperty("securitySchemes").EnumerateObject().Select(s => s.Name).Order(StringComparer.Ordinal));

        // Public: no key. Read and operate: a key works. Owner and the caller's own account: a signed-in session only.
        Assert.Empty(Schemes(fx.Operation("get", "/api/v1/apps")));
        var create = fx.Operation("post", "/api/v1/admin/sources");
        Assert.Contains(ApiDocs.BearerScheme, Schemes(create));
        Assert.Contains("admin.operate scope", Text(create, "description"), StringComparison.Ordinal);
        Assert.Contains(ApiDocs.BearerScheme, Schemes(fx.Operation("get", "/api/v1/admin/sources")));
        var settings = fx.Operation("put", "/api/v1/admin/settings");
        Assert.Contains(ApiDocs.BearerScheme, Schemes(settings));
        Assert.Contains("admin.settings scope", Text(settings, "description"), StringComparison.Ordinal);
        Assert.Equal([ApiDocs.SessionScheme], Schemes(fx.Operation("post", "/api/v1/admin/system/restart")));
        Assert.Equal([ApiDocs.SessionScheme], Schemes(fx.Operation("post", "/api/v1/admin/apikeys")));
        Assert.Equal([ApiDocs.SessionScheme], Schemes(fx.Operation("post", "/api/v1/auth/password")));

        // Every admin operation says who may call it and that it can answer 401 and 403.
        Assert.All(fx.Operations.Where(o => o.Path.StartsWith("/api/v1/admin/", StringComparison.Ordinal)), o =>
        {
            Assert.NotEmpty(Schemes(o.Op));
            Assert.Contains("Access: ", Text(o.Op, "description"), StringComparison.Ordinal);
            Assert.True(o.Op.GetProperty("responses").TryGetProperty("401", out _), o.Id);
            Assert.True(o.Op.GetProperty("responses").TryGetProperty("403", out _), o.Id);
        });
    }

    [Fact]
    public void Source_paging_and_bulk_update_document_their_rules()
    {
        var list = fx.Operation("get", "/api/v1/admin/sources");
        var parameters = Parameters(list).ToDictionary(p => p.GetProperty("name").GetString()!, p => Text(p, "description"));
        Assert.Contains("1 to 1000. Default 200", parameters["limit"], StringComparison.Ordinal);
        Assert.Contains("nextCursor", parameters["cursor"], StringComparison.Ordinal);
        Assert.Contains("offset is not supported", Text(list, "description"), StringComparison.Ordinal);

        var bulk = fx.Operation("post", "/api/v1/admin/sources/bulk-update");
        Assert.Contains("admin.operate scope", Text(bulk, "description"), StringComparison.Ordinal);
        Assert.Contains("expectedCount", Text(bulk.GetProperty("responses").GetProperty("409"), "description"), StringComparison.Ordinal);
        Assert.Contains("admin.operate", Text(bulk.GetProperty("responses").GetProperty("403"), "description"), StringComparison.Ordinal);
        var examples = bulk.GetProperty("requestBody").GetProperty("content").GetProperty("application/json").GetProperty("examples");
        Assert.True(examples.GetProperty("dryRun").GetProperty("value").GetProperty("dryRun").GetBoolean());
        Assert.Equal(42, examples.GetProperty("realRun").GetProperty("value").GetProperty("expectedCount").GetInt32());
        var request = fx.Root.GetProperty("components").GetProperty("schemas").GetProperty("SourceBulkUpdateRequest").GetProperty("properties");
        Assert.Contains("409", Text(request.GetProperty("expectedCount"), "description"), StringComparison.Ordinal);
    }

    [Fact]
    public void Custom_repositories_document_their_filters()
    {
        var names = Parameters(fx.Operation("get", "/custom/{installer}.json")).Select(p => p.GetProperty("name").GetString()!);
        Assert.Equal(IPAHub.Application.Publication.Custom.CustomRepoQueryParser.KnownParameters.Append("installer").Order(StringComparer.Ordinal),
            names.Order(StringComparer.Ordinal));
    }
}
