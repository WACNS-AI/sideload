using System.Text;
using Dapper;
using IPAHub.Application.Ingestion;
using IPAHub.Application.Normalization;
using IPAHub.Application.Ports;
using IPAHub.Application.Sources;
using IPAHub.Application.Sources.Adapters;
using IPAHub.Domain;
using IPAHub.Infrastructure.Persistence;
using IPAHub.Infrastructure.Storage;
using IPAHub.IntegrationTests.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace IPAHub.IntegrationTests.Adapters;

/// <summary>ESign, Scarlet and GitHub-releases documents detected, parsed and stored in real MySQL.</summary>
public sealed class AdapterIngestionTests(MySqlFixture db) : IClassFixture<MySqlFixture>, IDisposable
{
    private readonly string _storage = Path.Combine(Path.GetTempPath(), "ipahub-adapters-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero));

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

    /// <summary>What the Infrastructure implementation of the port is expected to do.</summary>
    private sealed class DbSettingsReader(Db database) : ISourceSettingsReader
    {
        public async Task<string?> GetSettingsJsonAsync(long sourceId, CancellationToken ct)
        {
            await using var c = await database.OpenAsync(ct);
            return await c.ExecuteScalarAsync<string?>(new CommandDefinition("SELECT SettingsJson FROM Sources WHERE Id = @sourceId",
                new { sourceId }, cancellationToken: ct));
        }
    }

    private IngestionService Build(string body, ISourceSettingsReader? settings = null) =>
        new(new SourceRepository(db.Db), new FixedFetcher(body), new FileSnapshotStore(Options.Create(new StorageOptions { Root = _storage }), db.Db),
            new CatalogWriter(db.Db), new AdapterRegistry([new AltStoreAdapter(), new ESignAdapter(), new ScarletAdapter(), new GitHubReleasesAdapter()]),
            new ListingNormalizer(new Classifier()), Options.Create(new IngestionOptions()), _clock, NullLogger<IngestionService>.Instance, settings);

    private async Task<long> AddSource(string name, string? settingsJson = null)
    {
        var id = await new SourceRepository(db.Db).InsertAsync(new SourceRecord
        {
            Name = name,
            CanonicalUrl = $"https://src.example.com/{Guid.NewGuid():N}.json",
            Format = SourceFormat.Unknown,
            Status = SourceStatus.Active,
            TrustState = TrustState.Unreviewed,
            RightsState = RightsState.Permitted,
            ActivityTier = ActivityTier.Normal,
            CreatedAt = _clock.GetUtcNow(),
        }, CancellationToken.None);
        if (settingsJson is not null)
        {
            await using var c = await db.Db.OpenAsync(CancellationToken.None);
            await c.ExecuteAsync("UPDATE Sources SET SettingsJson = @settingsJson WHERE Id = @id", new { settingsJson, id });
        }

        return id;
    }

    private async Task<(string Modification, string? Url, long? Size)> Stored(string bundle, string version)
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        return await c.QuerySingleAsync<(string, string?, long?)>("""
            SELECT va.ModificationType, dl.Url, dl.SizeBytes
            FROM Applications a JOIN Variants va ON va.ApplicationId = a.Id JOIN Versions v ON v.VariantId = va.Id
            LEFT JOIN DownloadLinks dl ON dl.VersionId = v.Id
            WHERE a.CanonicalBundleId = @bundle AND v.VersionRaw = @version
            """, new { bundle, version });
    }

    [MySqlFact]
    public async Task Esign_document_is_detected_and_stored()
    {
        var id = await AddSource("ESign fixture");
        const string doc = """
            {"name":"E","identifier":"org.example.it-esign","sourceURL":"https://e.example.org/r.json","apps":[
              {"name":"It ESign App","bundleIdentifier":"org.example.it-esign.app","version":"4.0","versionDate":"2026-10-01",
               "size":"2048","down":"https://e.example.org/app-4.0.ipa?sig=1","type":"Utilities","lock":"0"},
              {"name":"Bad","bundleIdentifier":"org.example.it-esign.bad","version":"1","down":"javascript:alert(1)"}]}
            """;
        var r = await Build(doc).RunAsync(id, null, CancellationToken.None);
        Assert.Equal(FetchOutcome.Changed, r.Outcome);
        Assert.Equal(SourceFormat.ESign, (await new SourceRepository(db.Db).GetAsync(id, CancellationToken.None))!.Format);
        var (mod, url, size) = await Stored("org.example.it-esign.app", "4.0");
        Assert.Equal("Unknown", mod);
        Assert.Equal("https://e.example.org/app-4.0.ipa?sig=1", url);
        Assert.Equal(2048, size);
    }

    [MySqlFact]
    public async Task Scarlet_tweaked_section_is_stored_as_modified_variant()
    {
        var id = await AddSource("Scarlet fixture");
        const string doc = """
            {"META":{"repoName":"S","repoIcon":"https://s.example.org/i.png"},
             "Tweaked":[{"name":"It Chat","version":"2.0","down":"https://s.example.org/chat-mod.ipa","dev":"T","bundleID":"org.example.it-scarlet.chat","banner":"https://s.example.org/b.png"}],
             "Apps":[{"name":"It Chat","version":"2.0","down":"https://s.example.org/chat.ipa","dev":"T","bundleID":"org.example.it-scarlet.chat"}]}
            """;
        var r = await Build(doc).RunAsync(id, null, CancellationToken.None);
        Assert.Equal(FetchOutcome.Changed, r.Outcome);
        Assert.Equal(SourceFormat.Scarlet, (await new SourceRepository(db.Db).GetAsync(id, CancellationToken.None))!.Format);

        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        var mods = (await c.QueryAsync<string>("""
            SELECT va.ModificationType FROM Applications a JOIN Variants va ON va.ApplicationId = a.Id
            WHERE a.CanonicalBundleId = 'org.example.it-scarlet.chat' ORDER BY va.ModificationType
            """)).ToList();
        Assert.Equal(["Modified", "Unknown"], mods); // same bundle ID, two variants, never merged
    }

    [MySqlFact]
    public async Task Github_releases_use_source_settings_from_the_database()
    {
        var id = await AddSource("It GitHub App", """{"bundleId":"org.example.it-github","name":"It GitHub App","modification":"OpenSource"}""");
        const string doc = """
            [{"tag_name":"v3.1.0","draft":false,"prerelease":false,"published_at":"2026-11-11T11:00:00Z","body":"Notes",
              "assets":[{"name":"It.ipa","state":"uploaded","size":4096,"digest":"sha256:cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc",
                         "browser_download_url":"https://github.com/example-org/it/releases/download/v3.1.0/It.ipa"}]},
             {"tag_name":"v3.2.0-rc1","draft":true,"prerelease":true,"assets":[]}]
            """;
        var r = await Build(doc, new DbSettingsReader(db.Db)).RunAsync(id, null, CancellationToken.None);
        Assert.Equal(FetchOutcome.Changed, r.Outcome);
        Assert.Equal(SourceFormat.GitHubReleases, (await new SourceRepository(db.Db).GetAsync(id, CancellationToken.None))!.Format);
        var (mod, url, size) = await Stored("org.example.it-github", "v3.1.0");
        Assert.Equal("OpenSource", mod);
        Assert.Equal("https://github.com/example-org/it/releases/download/v3.1.0/It.ipa", url);
        Assert.Equal(4096, size);
    }

    [MySqlFact]
    public async Task Github_releases_without_settings_are_rejected_and_store_nothing()
    {
        var id = await AddSource("It GitHub No Settings");
        const string doc = """
            [{"tag_name":"v1","assets":[{"name":"x.ipa","browser_download_url":"https://github.com/example-org/none/releases/download/v1/x.ipa"}]}]
            """;
        var r = await Build(doc, new DbSettingsReader(db.Db)).RunAsync(id, null, CancellationToken.None);
        Assert.Equal(FetchOutcome.Rejected, r.Outcome);
        Assert.Equal("unsupported_format", r.ErrorCode);
        Assert.Equal(0, (await new SourceRepository(db.Db).GetAsync(id, CancellationToken.None))!.EntryCount);
    }
}
