using System.Text.Json;
using System.Text.RegularExpressions;
using IPAHub.Host;
using IPAHub.IntegrationTests.Infrastructure;

namespace IPAHub.IntegrationTests.Host;

/// <summary>
/// The product is "Sideload" (Sideload by WACNS) wherever people see it: the OpenAPI document, the logo, the README
/// and the operator documents. Internal .NET names (IPAHub.*), IPAHUB_TEST_* variables and the MySQL database "ipahub"
/// keep their names.
/// </summary>
public sealed class ProductNameTests(MySqlFixture db) : IClassFixture<MySqlFixture>
{
    [MySqlFact]
    public async Task OpenApi_document_is_titled_with_the_product_name()
    {
        using var factory = new HostFactory(db);
        using var client = factory.CreateClient();
        using var doc = JsonDocument.Parse(await client.GetStringAsync("/api/openapi/v1.json"));
        Assert.Equal("Sideload public API", doc.RootElement.GetProperty("info").GetProperty("title").GetString());
        Assert.Equal(HostSetup.OpenApiTitle, doc.RootElement.GetProperty("info").GetProperty("title").GetString());
    }

    [Fact]
    public void Logo_is_labelled_sideload()
    {
        var svg = File.ReadAllText(RepoPaths.File("src", "IPAHub.Host", "wwwroot", "img", "logo.svg"));
        Assert.Contains(@"role=""img"" aria-label=""Sideload""", svg, StringComparison.Ordinal);
        Assert.DoesNotContain("IPAHub", svg, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("README.md")]
    [InlineData("docs/runbooks.md")]
    [InlineData("docs/operations.md")]
    [InlineData("docs/api-contract.md")]
    public void Documents_use_the_renamed_deployment_paths(string file)
    {
        var text = File.ReadAllText(RepoPaths.File(file.Split('/')));
        foreach (var old in new[] { "/opt/ipahub", "wacns-ai/ipahub", "WACNS-AI/ipahub", "IPAHUB_SUBNET", "compose project ipahub", "-p ipahub" })
            Assert.DoesNotContain(old, text, StringComparison.Ordinal);
    }

    [Fact]
    public void Readme_presents_sideload_and_its_public_address()
    {
        var readme = File.ReadAllText(RepoPaths.File("README.md"));
        Assert.StartsWith("# Sideload", readme, StringComparison.Ordinal);
        Assert.Contains("https://sideload.wacns.com", readme, StringComparison.Ordinal);
        Assert.Contains("ghcr.io/wacns-ai/sideload", readme, StringComparison.Ordinal);
        Assert.Contains("/opt/sideload", readme, StringComparison.Ordinal);
        Assert.Contains("--unlock-user", readme, StringComparison.Ordinal);

        // "IPAHub" only as a code identifier (IPAHub.Host, IPAHub.slnx, src/IPAHub.*), never as the product's name.
        var prose = Regex.Replace(readme, @"IPAHub(\.[A-Za-z]+|_TEST)", "");
        prose = Regex.Replace(prose, @"`[^`\n]*`", "");
        Assert.DoesNotContain("IPAHub", prose, StringComparison.Ordinal);
    }

    [Fact]
    public void Runbook_explains_the_out_of_band_unlock()
    {
        var runbooks = File.ReadAllText(RepoPaths.File("docs", "runbooks.md"));
        Assert.Contains("## Locked out of the admin UI", runbooks, StringComparison.Ordinal);
        Assert.Contains("--unlock-user", runbooks, StringComparison.Ordinal);
        Assert.Contains(UnlockUserCommand.AuditAction, runbooks, StringComparison.Ordinal);
    }
}
