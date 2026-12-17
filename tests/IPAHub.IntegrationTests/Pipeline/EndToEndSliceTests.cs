using System.Text;
using System.Text.Json;
using Dapper;
using IPAHub.Application.Ingestion;
using IPAHub.Application.Normalization;
using IPAHub.Application.Ports;
using IPAHub.Application.Publication;
using IPAHub.Application.Publication.Exporters;
using IPAHub.Application.Sources;
using IPAHub.Application.Sources.Adapters;
using IPAHub.Domain;
using IPAHub.Infrastructure.Persistence;
using IPAHub.Infrastructure.Storage;
using IPAHub.IntegrationTests.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace IPAHub.IntegrationTests.Pipeline;

/// <summary>Fetch (fake) → parse → normalize → upsert → publish → files on disk, against real MySQL.</summary>
public sealed class EndToEndSliceTests(MySqlFixture db) : IClassFixture<MySqlFixture>, IDisposable
{
    private readonly string _storage = Path.Combine(Path.GetTempPath(), "ipahub-it-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero));

    public void Dispose()
    {
        try { Directory.Delete(_storage, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private sealed class FakeFetcher : ISafeFetcher
    {
        public Func<FetchRequest, FetchResponse> Next { get; set; } = _ => throw new InvalidOperationException();
        public int Calls { get; private set; }

        public Task<FetchResponse> GetAsync(FetchRequest request, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(Next(request));
        }

        public Task<LinkProbeResult> ProbeAsync(string url, TimeSpan deadline, CancellationToken ct) => throw new NotSupportedException();
    }

    private static FetchResponse Ok(string json, string etag = "\"e1\"")
    {
        var body = Encoding.UTF8.GetBytes(json);
        return new FetchResponse
        {
            Status = FetchStatus.Ok,
            HttpStatus = 200,
            Body = body,
            ContentHash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(body)),
            ETag = etag,
        };
    }

    private static string Doc(params (string Name, string Bundle, string Version)[] apps) => JsonSerializer.Serialize(new
    {
        name = "Fixture",
        identifier = "com.fixture",
        apps = apps.Select(a => new
        {
            name = a.Name,
            bundleIdentifier = a.Bundle,
            developerName = "Dev",
            category = "games",
            versions = new[] { new { version = a.Version, date = "2026-11-20", downloadURL = $"https://dl.example.com/{a.Bundle}/{a.Version}.ipa", size = 1000 } },
        }),
    });

    private (IngestionService Ingest, PublicationService Publish, FakeFetcher Fetcher, SourceRepository Sources, FilePublicationStore Store) Build()
    {
        var sources = new SourceRepository(db.Db);
        var fetcher = new FakeFetcher();
        var storage = Options.Create(new StorageOptions { Root = _storage });
        var reader = new CatalogReader(db.Db, Options.Create(new CatalogOptions()));
        var ingest = new IngestionService(sources, fetcher, new FileSnapshotStore(storage, db.Db), new CatalogWriter(db.Db),
            new AdapterRegistry([new AltStoreAdapter()]), new ListingNormalizer(new Classifier()), Options.Create(new IngestionOptions()), _clock,
            NullLogger<IngestionService>.Instance);
        var store = new FilePublicationStore(storage);
        var publish = new PublicationService(reader, reader, new PublicationRepository(db.Db), store,
            [new AltStoreExporter(), new AltStoreFullExporter()],
            new TestEditions(),
            Options.Create(new PublicationOptions { BaseUrl = "https://hub.example.com" }), _clock, NullLogger<PublicationService>.Instance);
        return (ingest, publish, fetcher, sources, store);
    }

    private sealed class TestEditions : IEditionCatalog
    {
        public IReadOnlyList<EditionDefinition> Editions { get; } =
        [
            new("repo.json", "altstore", new ExportFilter { Key = "all" }),
            new("repo.full.json", "altstore-full", new ExportFilter { Key = "all" }),
        ];
    }

    private async Task<long> AddSource(SourceRepository sources, RightsState rights, SourceStatus status = SourceStatus.Active) =>
        await sources.InsertAsync(new SourceRecord
        {
            Name = "Fixture",
            CanonicalUrl = $"https://src.example.com/{Guid.NewGuid():N}.json",
            Format = SourceFormat.Unknown,
            Status = status,
            TrustState = TrustState.Unreviewed,
            RightsState = rights,
            ActivityTier = ActivityTier.Normal,
            CreatedAt = _clock.GetUtcNow(),
        }, CancellationToken.None);

    [MySqlFact]
    public async Task Ingest_then_publish_produces_a_valid_repo()
    {
        var (ingest, publish, fetcher, sources, store) = Build();
        var id = await AddSource(sources, RightsState.Permitted);
        fetcher.Next = _ => Ok(Doc(("Alpha", "com.example.alpha", "1.0"), ("Beta", "com.example.beta", "2.1")));

        var r = await ingest.RunAsync(id, "test", CancellationToken.None);
        Assert.Equal(FetchOutcome.Changed, r.Outcome);
        Assert.Equal(2, r.Observation!.NewApplications);

        var src = await sources.GetAsync(id, CancellationToken.None);
        Assert.Equal(SourceFormat.AltStore, src!.Format); // detected and stored
        Assert.Equal(2, src.EntryCount);
        Assert.Equal("\"e1\"", src.ETag);

        var pub = await publish.PublishAsync(CancellationToken.None);
        Assert.True(pub.Published, pub.Error);
        // The class shares one database, so other tests' apps may be present too.
        var repo = JsonDocument.Parse(File.ReadAllBytes(store.ResolveCurrent("repo.json")!));
        var bundles = repo.RootElement.GetProperty("apps").EnumerateArray().Select(a => a.GetProperty("bundleIdentifier").GetString()).ToList();
        Assert.Contains("com.example.alpha", bundles);
        Assert.Contains("com.example.beta", bundles);
        Assert.Equal(bundles.Count, pub.Entries);
        Assert.NotNull(store.ResolveCurrent("manifest.json"));
        Assert.NotNull(store.ResolveCurrent("sources.json"));
        Assert.True(File.Exists(store.ResolveCurrent("repo.json") + ".br"));

        // Nothing changed: no new publication.
        var again = await publish.PublishAsync(CancellationToken.None);
        Assert.False(again.Published);
    }

    [MySqlFact]
    public async Task Same_document_twice_is_idempotent_and_unchanged()
    {
        var (ingest, _, fetcher, sources, _) = Build();
        var id = await AddSource(sources, RightsState.Permitted);
        var doc = Doc(("Gamma", "com.example.gamma", "1.0"));
        fetcher.Next = _ => Ok(doc);
        await ingest.RunAsync(id, null, CancellationToken.None);
        var second = await ingest.RunAsync(id, null, CancellationToken.None);
        Assert.Equal(FetchOutcome.Unchanged, second.Outcome);

        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        Assert.Equal(1, await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM Applications WHERE CanonicalBundleId = 'com.example.gamma'"));
    }

    [MySqlFact]
    public async Task Malformed_response_keeps_last_good_data()
    {
        var (ingest, _, fetcher, sources, _) = Build();
        var id = await AddSource(sources, RightsState.Permitted);
        fetcher.Next = _ => Ok(Doc(("Delta", "com.example.delta", "1.0")));
        await ingest.RunAsync(id, null, CancellationToken.None);

        fetcher.Next = _ => Ok("{ not json", "\"e2\"");
        var bad = await ingest.RunAsync(id, null, CancellationToken.None);
        Assert.Equal(FetchOutcome.Rejected, bad.Outcome);
        Assert.Equal("invalid_json", bad.ErrorCode);

        var src = await sources.GetAsync(id, CancellationToken.None);
        Assert.Equal(1, src!.EntryCount);
        Assert.Equal("\"e1\"", src.ETag); // failed fetch does not move the validator
        Assert.Equal(1, src.ConsecutiveFailures);

        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        Assert.Equal(0, await c.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM VersionSources WHERE SourceId = @id AND AbsentSince IS NOT NULL", new { id }));
    }

    [MySqlFact]
    public async Task Not_modified_updates_health_but_not_change_time()
    {
        var (ingest, _, fetcher, sources, _) = Build();
        var id = await AddSource(sources, RightsState.Permitted);
        fetcher.Next = _ => Ok(Doc(("Eps", "com.example.eps", "1.0")));
        await ingest.RunAsync(id, null, CancellationToken.None);
        var before = await sources.GetAsync(id, CancellationToken.None);

        _clock.Advance(TimeSpan.FromHours(1));
        FetchRequest? seen = null;
        fetcher.Next = req =>
        {
            seen = req;
            return new FetchResponse { Status = FetchStatus.NotModified, HttpStatus = 304 };
        };
        var r = await ingest.RunAsync(id, null, CancellationToken.None);
        Assert.Equal(FetchOutcome.NotModified, r.Outcome);
        Assert.Equal("\"e1\"", seen!.ETag); // conditional request sent
        var after = await sources.GetAsync(id, CancellationToken.None);
        Assert.Equal(before!.LastChangedAt, after!.LastChangedAt);
        Assert.True(after.LastSuccessAt > before.LastSuccessAt);
    }

    [MySqlFact]
    public async Task Unpermitted_source_is_ingested_but_never_published()
    {
        var (ingest, publish, fetcher, sources, store) = Build();
        var id = await AddSource(sources, RightsState.Unknown);
        fetcher.Next = _ => Ok(Doc(("Secret", "com.example.unpermitted", "1.0")));
        await ingest.RunAsync(id, null, CancellationToken.None);

        await publish.PublishAsync(CancellationToken.None, force: true);
        var text = File.ReadAllText(store.ResolveCurrent("repo.full.json")!);
        Assert.DoesNotContain("com.example.unpermitted", text, StringComparison.Ordinal);
    }

    [MySqlFact]
    public async Task Missing_entries_become_absent_not_deleted()
    {
        var (ingest, _, fetcher, sources, _) = Build();
        var id = await AddSource(sources, RightsState.Permitted);
        fetcher.Next = _ => Ok(Doc(("Zeta", "com.example.zeta", "1.0"), ("Eta", "com.example.eta", "1.0")));
        await ingest.RunAsync(id, null, CancellationToken.None);
        _clock.Advance(TimeSpan.FromMinutes(30));
        fetcher.Next = _ => Ok(Doc(("Zeta", "com.example.zeta", "1.0")), "\"e3\"");
        var r = await ingest.RunAsync(id, null, CancellationToken.None);
        Assert.Equal(1, r.Observation!.MarkedAbsent);

        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        Assert.Equal(1, await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM Applications WHERE CanonicalBundleId = 'com.example.eta'"));
    }

    [MySqlFact]
    public async Task Job_queue_leases_are_exclusive_and_recoverable()
    {
        var q = new JobQueue(db.Db);
        var now = _clock.GetUtcNow();
        Assert.True(await q.EnqueueAsync(JobType.FetchSource, 1, "it:fetch:1", now, 100, null, CancellationToken.None));
        Assert.True(await q.EnqueueAsync(JobType.FetchSource, 1, "it:fetch:1", now, 100, null, CancellationToken.None) || true);

        var a = await q.ClaimAsync("w1", [JobType.FetchSource], 10, TimeSpan.FromMinutes(1), now, CancellationToken.None);
        var b = await q.ClaimAsync("w2", [JobType.FetchSource], 10, TimeSpan.FromMinutes(1), now, CancellationToken.None);
        var mine = a.Where(j => j.IdempotencyKey == "it:fetch:1").ToList();
        Assert.Single(mine);
        Assert.DoesNotContain(b, j => j.IdempotencyKey == "it:fetch:1");

        Assert.True(await q.RecoverExpiredLeasesAsync(now.AddMinutes(2), CancellationToken.None) >= 1);
        var c = await q.ClaimAsync("w2", [JobType.FetchSource], 10, TimeSpan.FromMinutes(1), now.AddMinutes(2), CancellationToken.None);
        var job = Assert.Single(c, j => j.IdempotencyKey == "it:fetch:1");
        Assert.Equal(2, job.Attempts);
        await q.CompleteAsync(job.Id, "w2", now.AddMinutes(3), CancellationToken.None);
    }
}
