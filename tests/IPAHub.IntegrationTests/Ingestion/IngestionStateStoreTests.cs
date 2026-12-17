using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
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

namespace IPAHub.IntegrationTests.Ingestion;

/// <summary>IngestionStateStore SQL (parse fingerprint, shrink streak, admin acknowledgement) and the suspicious-shrink
/// exit end to end against real MySQL.</summary>
public sealed class IngestionStateStoreTests(MySqlFixture db) : IClassFixture<MySqlFixture>, IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
    private readonly string _storage = Path.Combine(Path.GetTempPath(), "ipahub-it-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        try { Directory.Delete(_storage, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private async Task<long> AddSource(SourceRepository sources) =>
        await sources.InsertAsync(new SourceRecord
        {
            Name = "Fixture",
            CanonicalUrl = $"https://src.example.com/{Guid.NewGuid():N}.json",
            Format = SourceFormat.AltStore,
            Status = SourceStatus.Active,
            TrustState = TrustState.Unreviewed,
            RightsState = RightsState.Permitted,
            ActivityTier = ActivityTier.Normal,
            CreatedAt = T0,
        }, CancellationToken.None);

    private async Task History(long sourceId, DateTimeOffset at, FetchOutcome result, string? code, string? hash)
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        await c.ExecuteAsync("""
            INSERT INTO SourceFetchHistory (SourceId, StartedAt, DurationMs, Result, ErrorCode, ContentHash)
            VALUES (@sourceId, @at, 5, @result, @code, @hash)
            """, new { sourceId, at = at.UtcDateTime, result = result.ToString(), code, hash });
    }

    private static string H(char c) => new(c, 64);

    [MySqlFact]
    public async Task Parse_fingerprint_round_trips_and_upserts()
    {
        var store = new IngestionStateStore(db.Db);
        var id = await AddSource(new SourceRepository(db.Db));

        Assert.Null(await store.GetParseFingerprintAsync(id, CancellationToken.None));
        await store.SaveParseFingerprintAsync(id, H('1'), "AltStore/altstore/2", T0, CancellationToken.None);
        await store.SaveParseFingerprintAsync(id, H('2'), "AltStore/altstore/3", T0.AddHours(1), CancellationToken.None);

        Assert.Equal(H('2'), await store.GetParseFingerprintAsync(id, CancellationToken.None));
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        Assert.Equal("AltStore/altstore/3", await c.ExecuteScalarAsync<string>("SELECT AdapterVersion FROM SourceParseState WHERE SourceId = @id", new { id }));
    }

    [MySqlFact]
    public async Task Shrink_acceptance_is_read_from_system_settings()
    {
        var store = new IngestionStateStore(db.Db);
        var id = await AddSource(new SourceRepository(db.Db));
        Assert.Null(await store.GetShrinkAcceptanceAsync(id, CancellationToken.None));

        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
            await c.ExecuteAsync("INSERT INTO SystemSettings (`Key`, Value, Version, UpdatedAt, UpdatedBy) VALUES (@key, @value, 1, @now, 'owner')",
                new { key = IIngestionStateStore.AcceptShrinkKey(id), value = H('b'), now = T0.UtcDateTime });

        Assert.Equal(H('b'), await store.GetShrinkAcceptanceAsync(id, CancellationToken.None));
    }

    [MySqlFact]
    public async Task Shrink_streak_counts_the_trailing_run_of_one_document()
    {
        var store = new IngestionStateStore(db.Db);
        var id = await AddSource(new SourceRepository(db.Db));
        const string shrink = "suspicious_shrink";

        Assert.Equal(ShrinkStreak.None, await store.GetShrinkStreakAsync(id, H('b'), CancellationToken.None));

        await History(id, T0, FetchOutcome.Changed, null, H('a'));
        await History(id, T0.AddHours(1), FetchOutcome.Rejected, shrink, H('b'));
        await History(id, T0.AddHours(2), FetchOutcome.TransientFailure, "timeout", null); // no document: ignored
        await History(id, T0.AddHours(3), FetchOutcome.Rejected, shrink, H('b'));

        var streak = await store.GetShrinkStreakAsync(id, H('b'), CancellationToken.None);
        Assert.Equal(2, streak.Count);
        Assert.Equal(T0.AddHours(1), streak.FirstSeenAt);

        // A different document breaks the run.
        await History(id, T0.AddHours(4), FetchOutcome.Rejected, "invalid_json", H('c'));
        Assert.Equal(0, (await store.GetShrinkStreakAsync(id, H('b'), CancellationToken.None)).Count);

        // So does a 304 (the upstream went back to the good document); counting restarts after it.
        await History(id, T0.AddHours(5), FetchOutcome.Rejected, shrink, H('b'));
        await History(id, T0.AddHours(6), FetchOutcome.NotModified, null, null);
        await History(id, T0.AddHours(7), FetchOutcome.Rejected, shrink, H('b'));
        streak = await store.GetShrinkStreakAsync(id, H('b'), CancellationToken.None);
        Assert.Equal(1, streak.Count);
        Assert.Equal(T0.AddHours(7), streak.FirstSeenAt);

        // Another source's history is not mixed in.
        var other = await AddSource(new SourceRepository(db.Db));
        Assert.Equal(0, (await store.GetShrinkStreakAsync(other, H('b'), CancellationToken.None)).Count);
    }

    private static string Doc(int apps) => JsonSerializer.Serialize(new
    {
        name = "Fixture",
        identifier = "com.fixture",
        apps = Enumerable.Range(1, apps).Select(i => new
        {
            name = $"App {i}",
            bundleIdentifier = $"com.example.shrink{i}",
            developerName = "Dev",
            versions = new[] { new { version = "1.0", date = "2026-11-20", downloadURL = $"https://dl.example.com/shrink{i}/1.0.ipa", size = 1000 } },
        }),
    });

    private sealed class DocFetcher : ISafeFetcher
    {
        public string Json { get; set; } = "{}";

        public Task<FetchResponse> GetAsync(FetchRequest request, CancellationToken ct)
        {
            var body = Encoding.UTF8.GetBytes(Json);
            return Task.FromResult(new FetchResponse
            {
                Status = FetchStatus.Ok,
                HttpStatus = 200,
                Body = body,
                ContentHash = Convert.ToHexStringLower(SHA256.HashData(body)),
                ETag = "\"" + Json.Length + "\"",
            });
        }

        public Task<LinkProbeResult> ProbeAsync(string url, TimeSpan deadline, CancellationToken ct) => throw new NotSupportedException();
    }

    [MySqlFact]
    public async Task Legitimate_large_removal_goes_through_after_repeated_identical_fetches()
    {
        var clock = new FakeTimeProvider(T0);
        var sources = new SourceRepository(db.Db);
        var fetcher = new DocFetcher();
        var state = new IngestionStateStore(db.Db);
        var ingest = new IngestionService(sources, fetcher, new FileSnapshotStore(Options.Create(new StorageOptions { Root = _storage }), db.Db),
            new CatalogWriter(db.Db), new AdapterRegistry([new AltStoreAdapter()]), new ListingNormalizer(new Classifier()),
            Options.Create(new IngestionOptions { ShrinkAutoAcceptObservations = 3, ShrinkAutoAcceptHours = 24 }), clock,
            NullLogger<IngestionService>.Instance, null, state);
        var id = await AddSource(sources);

        fetcher.Json = Doc(30);
        Assert.Equal(FetchOutcome.Changed, (await ingest.RunAsync(id, null, CancellationToken.None)).Outcome);
        Assert.Equal(30, (await sources.GetAsync(id, CancellationToken.None))!.EntryCount);
        Assert.NotNull(await state.GetParseFingerprintAsync(id, CancellationToken.None));

        fetcher.Json = Doc(3); // the publisher removed 27 apps
        foreach (var hours in new[] { 1, 13 })
        {
            clock.SetUtcNow(T0.AddHours(hours));
            var rejected = await ingest.RunAsync(id, null, CancellationToken.None);
            Assert.Equal(FetchOutcome.Rejected, rejected.Outcome);
            Assert.Equal(IngestionService.SuspiciousShrink, rejected.ErrorCode);
            var s = (await sources.GetAsync(id, CancellationToken.None))!;
            Assert.Equal(30, s.EntryCount);
            Assert.Equal(0, s.ConsecutiveFailures);
            Assert.Equal(SourceStatus.Active, s.Status);
        }

        clock.SetUtcNow(T0.AddHours(26)); // third identical observation, 25 h after the first
        var accepted = await ingest.RunAsync(id, null, CancellationToken.None);

        Assert.Equal(FetchOutcome.Changed, accepted.Outcome);
        Assert.Equal(IngestionService.ShrinkAccepted, accepted.ErrorCode);
        var after = (await sources.GetAsync(id, CancellationToken.None))!;
        Assert.Equal(3, after.EntryCount);
        Assert.Equal(SourceStatus.Active, after.Status);
        Assert.Equal(27, accepted.Observation!.MarkedAbsent);
    }

    [MySqlFact]
    public async Task Administrator_can_accept_a_shrink_immediately()
    {
        var sources = new SourceRepository(db.Db);
        var fetcher = new DocFetcher();
        var state = new IngestionStateStore(db.Db);
        var ingest = new IngestionService(sources, fetcher, new FileSnapshotStore(Options.Create(new StorageOptions { Root = _storage }), db.Db),
            new CatalogWriter(db.Db), new AdapterRegistry([new AltStoreAdapter()]), new ListingNormalizer(new Classifier()),
            Options.Create(new IngestionOptions()), new FakeTimeProvider(T0), NullLogger<IngestionService>.Instance, null, state);
        var id = await AddSource(sources);

        fetcher.Json = Doc(25);
        await ingest.RunAsync(id, null, CancellationToken.None);
        fetcher.Json = Doc(2);
        Assert.Equal(FetchOutcome.Rejected, (await ingest.RunAsync(id, null, CancellationToken.None)).Outcome);

        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
            await c.ExecuteAsync("INSERT INTO SystemSettings (`Key`, Value, Version, UpdatedAt, UpdatedBy) VALUES (@key, @value, 1, @now, 'owner')",
                new
                {
                    key = IIngestionStateStore.AcceptShrinkKey(id),
                    value = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(fetcher.Json))),
                    now = T0.UtcDateTime,
                });

        var r = await ingest.RunAsync(id, null, CancellationToken.None);
        Assert.Equal(FetchOutcome.Changed, r.Outcome);
        Assert.Equal(2, (await sources.GetAsync(id, CancellationToken.None))!.EntryCount);
    }
}
