using System.Text;
using Dapper;
using IPAHub.Application;
using IPAHub.Application.Ingestion;
using IPAHub.Application.Ports;
using IPAHub.Application.Sources;
using IPAHub.Domain;
using IPAHub.Infrastructure;
using IPAHub.Infrastructure.Persistence;
using IPAHub.IntegrationTests.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace IPAHub.IntegrationTests.Catalog;

/// <summary>GitHub-releases sources work end to end with the production registrations: the settings reader is
/// registered by <c>AddIpaHubInfrastructure</c> and ingestion picks it up.</summary>
public sealed class SourceSettingsReaderTests(MySqlFixture db) : IClassFixture<MySqlFixture>, IDisposable
{
    private readonly string _storage = Path.Combine(Path.GetTempPath(), "ipahub-settings-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        try { Directory.Delete(_storage, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private sealed class FixedFetcher(string body) : ISafeFetcher
    {
        public Task<FetchResponse> GetAsync(FetchRequest request, CancellationToken ct)
        {
            var bytes = Encoding.UTF8.GetBytes(body);
            return Task.FromResult(new FetchResponse
            {
                Status = FetchStatus.Ok,
                HttpStatus = 200,
                Body = bytes,
                ContentHash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)),
            });
        }

        public Task<LinkProbeResult> ProbeAsync(string url, TimeSpan deadline, CancellationToken ct) => throw new NotSupportedException();
    }

    private ServiceProvider Services(string body)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Database:ConnectionString"] = db.ConnectionString,
            ["Storage:Root"] = _storage,
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddIpaHubApplication(config);
        services.AddIpaHubInfrastructure(config);
        services.AddSingleton<ISafeFetcher>(new FixedFetcher(body)); // no network in tests
        return services.BuildServiceProvider();
    }

    private async Task<long> AddSourceAsync(IServiceProvider sp, string? settingsJson)
    {
        var id = await sp.GetRequiredService<ISourceRepository>().InsertAsync(new SourceRecord
        {
            Name = "Settings fixture",
            CanonicalUrl = $"https://api.github.com/repos/example-org/{Guid.NewGuid():N}/releases",
            Format = SourceFormat.GitHubReleases,
            Status = SourceStatus.Active,
            TrustState = TrustState.Unreviewed,
            RightsState = RightsState.Permitted,
            ActivityTier = ActivityTier.Normal,
            CreatedAt = DateTimeOffset.UtcNow,
        }, CancellationToken.None);
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        await c.ExecuteAsync("UPDATE Sources SET SettingsJson = @settingsJson WHERE Id = @id", new { settingsJson, id });
        return id;
    }

    [MySqlFact]
    public async Task Reader_returns_the_stored_settings_or_null()
    {
        await using var sp = Services("[]");
        var reader = sp.GetRequiredService<ISourceSettingsReader>();
        Assert.IsType<SourceSettingsReader>(reader);

        var with = await AddSourceAsync(sp, """{"bundleId":"org.example.settings"}""");
        var without = await AddSourceAsync(sp, null);
        using (var json = System.Text.Json.JsonDocument.Parse((await reader.GetSettingsJsonAsync(with, CancellationToken.None))!))
            Assert.Equal("org.example.settings", json.RootElement.GetProperty("bundleId").GetString());
        Assert.Null(await reader.GetSettingsJsonAsync(without, CancellationToken.None));
        Assert.Null(await reader.GetSettingsJsonAsync(long.MaxValue, CancellationToken.None));
    }

    [MySqlFact]
    public async Task Github_releases_source_ingests_through_the_registered_services()
    {
        const string doc = """
            [{"tag_name":"v5.0.0","draft":false,"prerelease":false,"published_at":"2026-11-11T11:00:00Z","body":"Notes",
              "assets":[{"name":"Di.ipa","state":"uploaded","size":8192,
                         "browser_download_url":"https://github.com/example-org/di/releases/download/v5.0.0/Di.ipa"}]}]
            """;
        await using var sp = Services(doc);
        var id = await AddSourceAsync(sp, """{"bundleId":"org.example.it-di-github","name":"Di GitHub App"}""");

        await using var scope = sp.CreateAsyncScope();
        var r = await scope.ServiceProvider.GetRequiredService<IngestionService>().RunAsync(id, null, CancellationToken.None);
        Assert.Equal(FetchOutcome.Changed, r.Outcome);
        Assert.Equal(1, r.Observation!.NewApplications);

        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        Assert.Equal("https://github.com/example-org/di/releases/download/v5.0.0/Di.ipa", await c.ExecuteScalarAsync<string>("""
            SELECT dl.Url FROM Applications a JOIN Variants va ON va.ApplicationId = a.Id JOIN Versions v ON v.VariantId = va.Id
            JOIN DownloadLinks dl ON dl.VersionId = v.Id WHERE a.CanonicalBundleId = 'org.example.it-di-github' AND v.VersionRaw = 'v5.0.0'
            """));
    }
}
