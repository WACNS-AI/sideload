using System.Text;
using IPAHub.Application.Ingestion;
using IPAHub.Application.Normalization;
using IPAHub.Application.Ports;
using IPAHub.Application.Sources;
using IPAHub.Domain;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace IPAHub.UnitTests.Adapters;

/// <summary>IngestionService passes the source's settings to adapters, and works without a settings reader.</summary>
public class IngestionContextTests
{
    private sealed class Sources(SourceRecord record) : ISourceRepository
    {
        public SourceFetchUpdate? Update { get; private set; }
        public FetchHistoryRecord? History { get; private set; }
        public SourceRecord Stored { get; set; } = record;
        public Task<SourceRecord?> GetAsync(long id, CancellationToken ct) => Task.FromResult<SourceRecord?>(Stored);
        public Task<SourceRecord?> FindByUrlHashAsync(string urlHash, CancellationToken ct) => throw new NotSupportedException();
        public Task<long> InsertAsync(SourceRecord source, CancellationToken ct) => throw new NotSupportedException();

        public Task ApplyFetchAsync(SourceFetchUpdate update, FetchHistoryRecord history, CancellationToken ct)
        {
            Update = update;
            History = history;
            return Task.CompletedTask;
        }

        public Task<int> CountChangesAsync(long sourceId, TimeSpan window, DateTimeOffset now, CancellationToken ct) => Task.FromResult(0);
        public Task<IReadOnlyList<(long Id, DateTimeOffset DueAt)>> ListDueAsync(DateTimeOffset now, int max, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class Fetcher(string body) : ISafeFetcher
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

    private sealed class Snapshots : ISnapshotStore
    {
        public Task<string> SaveAsync(long sourceId, string contentHash, ReadOnlyMemory<byte> body, CancellationToken ct) => Task.FromResult("k");
        public Task<byte[]?> LoadAsync(string storageKey, CancellationToken ct) => Task.FromResult<byte[]?>(null);
    }

    private sealed class Catalog : ICatalogWriter
    {
        public IReadOnlyList<NormalizedListing>? Listings { get; private set; }

        public Task<ObservationResult> ApplyObservationAsync(SourceRecord source, IReadOnlyList<NormalizedListing> listings, DateTimeOffset observedAt, CancellationToken ct)
        {
            Listings = listings;
            return Task.FromResult(new ObservationResult(listings.Count, listings.Count, 0, 0, 0, 0, true));
        }
    }

    private sealed class Settings(string? json) : ISourceSettingsReader
    {
        public long? AskedFor { get; private set; }

        public Task<string?> GetSettingsJsonAsync(long sourceId, CancellationToken ct)
        {
            AskedFor = sourceId;
            return Task.FromResult(json);
        }
    }

    private static SourceRecord Record(SourceFormat format) => new()
    {
        Id = 77,
        Name = "Sample App Releases",
        CanonicalUrl = "https://api.github.com/repos/example-org/sample-app/releases",
        Format = format,
        Status = SourceStatus.Active,
    };

    private static (IngestionService Service, Sources Repo, Catalog Catalog) Build(SourceFormat format, ISourceSettingsReader? settings,
        IAppIconReader? icons = null, IIngestionStateStore? state = null)
    {
        var repo = new Sources(Record(format));
        var catalog = new Catalog();
        var service = new IngestionService(repo, new Fetcher(AdapterFixtures.Text("github", "releases.json")), new Snapshots(), catalog,
            AdapterFixtures.Registry(), new ListingNormalizer(new Classifier()), Options.Create(new IngestionOptions()),
            new FakeTimeProvider(new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero)), NullLogger<IngestionService>.Instance, settings, state, icons);
        return (service, repo, catalog);
    }

    [Fact]
    public async Task Github_source_uses_settings_from_the_reader()
    {
        var settings = new Settings("""{"bundleId":"org.example.sampleapp","name":"Sample App","assetPattern":"SampleApp.ipa"}""");
        var (service, repo, catalog) = Build(SourceFormat.GitHubReleases, settings);

        var result = await service.RunAsync(77, "corr", CancellationToken.None);

        Assert.Equal(FetchOutcome.Changed, result.Outcome);
        Assert.Equal(77, settings.AskedFor);
        Assert.NotNull(catalog.Listings);
        Assert.Equal(2, catalog.Listings!.Count); // stable + beta variant
        Assert.All(catalog.Listings, l => Assert.Equal("org.example.sampleapp", l.CanonicalBundleId));
        Assert.Contains(catalog.Listings, l => l.VariantLabel.Contains("beta", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Detected_github_document_is_parsed_with_settings_and_format_recorded()
    {
        var (service, repo, _) = Build(SourceFormat.Unknown, new Settings("""{"bundleId":"org.example.sampleapp"}"""));
        var result = await service.RunAsync(77, null, CancellationToken.None);
        Assert.Equal(FetchOutcome.Changed, result.Outcome);
        Assert.Equal(SourceFormat.GitHubReleases, repo.Update!.DetectedFormat);
    }

    [Fact]
    public async Task Without_a_reader_github_source_is_rejected_with_a_clear_reason()
    {
        var (service, repo, catalog) = Build(SourceFormat.GitHubReleases, null);
        var result = await service.RunAsync(77, null, CancellationToken.None);
        Assert.Equal(FetchOutcome.Rejected, result.Outcome);
        Assert.Equal("unsupported_format", result.ErrorCode);
        Assert.Contains("bundle ID", repo.History!.ErrorMessage);
        Assert.Null(catalog.Listings);
    }

    private sealed class Icons(params AppIconResult[] answers) : IAppIconReader
    {
        public List<string?> Asked { get; } = [];

        public Task<AppIconResult> ReadAsync(long sourceId, ParsedVersion newest, CancellationToken ct)
        {
            Asked.Add(newest.DownloadUrl);
            return Task.FromResult(answers[Math.Min(Asked.Count, answers.Length) - 1]);
        }
    }

    private sealed class State : IIngestionStateStore
    {
        private string? _fingerprint;
        public Task<string?> GetParseFingerprintAsync(long sourceId, CancellationToken ct) => Task.FromResult(_fingerprint);

        public Task SaveParseFingerprintAsync(long sourceId, string fingerprint, string adapterVersion, DateTimeOffset now, CancellationToken ct)
        {
            _fingerprint = fingerprint;
            return Task.CompletedTask;
        }

        public Task<ShrinkStreak> GetShrinkStreakAsync(long sourceId, string contentHash, CancellationToken ct) => Task.FromResult(ShrinkStreak.None);
        public Task<string?> GetShrinkAcceptanceAsync(long sourceId, CancellationToken ct) => Task.FromResult<string?>(null);
    }

    private const string Icon = "https://sideload.example/icons/a.png";

    [Fact]
    public async Task Github_source_without_an_icon_setting_gets_the_icon_of_its_newest_app_file()
    {
        var icons = new Icons(new AppIconResult(Icon, false));
        var (service, repo, catalog) = Build(SourceFormat.GitHubReleases, new Settings("""{"bundleId":"org.example.sampleapp"}"""), icons);

        await service.RunAsync(77, null, CancellationToken.None);

        Assert.Equal("https://github.com/example-org/sample-app/releases/download/v2.0.0/SampleApp-NoExtensions.IPA", Assert.Single(icons.Asked));
        Assert.Equal(2, catalog.Listings!.Count);
        Assert.All(catalog.Listings, l => Assert.Equal(Icon, l.IconUrl));
        Assert.Equal(Icon, repo.Update!.IconFromDocument);
    }

    [Fact]
    public async Task An_icon_in_the_settings_wins_and_the_app_file_is_not_read()
    {
        var icons = new Icons(new AppIconResult(Icon, false));
        var (service, _, catalog) = Build(SourceFormat.GitHubReleases,
            new Settings("""{"bundleId":"org.example.sampleapp","iconUrl":"https://example.org/own.png"}"""), icons);

        await service.RunAsync(77, null, CancellationToken.None);

        Assert.Empty(icons.Asked);
        Assert.All(catalog.Listings!, l => Assert.Equal("https://example.org/own.png", l.IconUrl));
    }

    [Fact]
    public async Task An_app_file_that_could_not_be_reached_is_asked_again_although_the_document_did_not_change()
    {
        var icons = new Icons(new AppIconResult(null, true), new AppIconResult(Icon, false));
        var state = new State();
        var settings = new Settings("""{"bundleId":"org.example.sampleapp"}""");
        var (service, repo, _) = Build(SourceFormat.GitHubReleases, settings, icons, state);
        var first = await service.RunAsync(77, null, CancellationToken.None);
        Assert.Equal(FetchOutcome.Changed, first.Outcome); // a missing icon never fails the fetch

        // The source as stored after a fetch: the same document is only parsed again while the icon is pending.
        repo.Stored = Record(SourceFormat.GitHubReleases) with { LastContentHash = repo.Update!.ContentHash };
        await service.RunAsync(77, null, CancellationToken.None);
        await service.RunAsync(77, null, CancellationToken.None);

        Assert.Equal(2, icons.Asked.Count);
    }

    [Fact]
    public void Di_resolves_ingestion_without_a_settings_reader()
    {
        var services = new ServiceCollection();
        services.AddSingleton<ISourceRepository>(new Sources(Record(SourceFormat.AltStore)));
        services.AddSingleton<ISafeFetcher>(new Fetcher("{}"));
        services.AddSingleton<ISnapshotStore>(new Snapshots());
        services.AddSingleton<ICatalogWriter>(new Catalog());
        services.AddSingleton(AdapterFixtures.Registry());
        services.AddSingleton(new ListingNormalizer(new Classifier()));
        services.AddSingleton(Options.Create(new IngestionOptions()));
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddScoped<IngestionService>();
        using var sp = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
        using var scope = sp.CreateScope();
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<IngestionService>());
    }
}
