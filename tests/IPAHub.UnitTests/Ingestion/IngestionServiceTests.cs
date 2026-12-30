using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using IPAHub.Application.Ingestion;
using IPAHub.Application.Normalization;
using IPAHub.Application.Ports;
using IPAHub.Application.Sources;
using IPAHub.Domain;
using IPAHub.UnitTests.Adapters;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace IPAHub.UnitTests.Ingestion;

/// <summary>Review findings for IngestionService: unexpected exceptions, BOM, the suspicious-shrink exit, rejected
/// documents and metadata, local queue timeouts, and re-parsing after adapter or settings changes.</summary>
public class IngestionServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    // ------------------------------------------------------------------ fakes

    private sealed class Sources(SourceRecord record) : ISourceRepository, ISourceAliasStore, ISourceContentLookup
    {
        /// <summary>The other source that serves the same document, if any.</summary>
        public long? Twin { get; set; }
        public Task<long?> FindOtherWithContentAsync(long sourceId, string contentHash, CancellationToken ct) => Task.FromResult(Twin);

        public SourceRecord Record { get; set; } = record;
        /// <summary>The source's alias rows, as ReconcileAliasesAsync leaves them.</summary>
        public List<string> Aliases { get; } = [];
        public int ReconcileCalls { get; private set; }
        public Exception? AliasFailure { get; set; }

        public Task<AliasChanges> ReconcileAliasesAsync(long sourceId, IReadOnlyCollection<string> canonicalUrls, DateTimeOffset now, CancellationToken ct)
        {
            ReconcileCalls++;
            if (AliasFailure is not null) return Task.FromException<AliasChanges>(AliasFailure);
            var removed = Aliases.RemoveAll(a => !canonicalUrls.Contains(a));
            var added = 0;
            foreach (var url in canonicalUrls.Where(u => !Aliases.Contains(u)))
            {
                if (Aliases.Count >= SourceAliasRules.MaxAliasesPerSource) break;
                Aliases.Add(url);
                added++;
            }

            return Task.FromResult(new AliasChanges(added, removed));
        }

        public SourceFetchUpdate? Update { get; private set; }
        public FetchHistoryRecord? History { get; private set; }
        public Task<SourceRecord?> GetAsync(long id, CancellationToken ct) => Task.FromResult<SourceRecord?>(Record);
        public Task<SourceRecord?> FindByUrlHashAsync(string urlHash, CancellationToken ct) => throw new NotSupportedException();
        public Task<long> InsertAsync(SourceRecord source, CancellationToken ct) => throw new NotSupportedException();

        /// <summary>Applies the update the way SourceRepository's SQL does, so a second run sees the new state.</summary>
        public Task ApplyFetchAsync(SourceFetchUpdate u, FetchHistoryRecord h, CancellationToken ct)
        {
            Update = u;
            History = h;
            Record = Record with
            {
                Status = u.Status,
                ConsecutiveFailures = u.ConsecutiveFailures,
                ETag = u.ETag,
                LastModified = u.LastModified,
                LastContentHash = u.ContentHash,
                EntryCount = u.EntryCount ?? Record.EntryCount,
                Format = Record.Format == SourceFormat.Unknown && u.DetectedFormat is { } f ? f : Record.Format,
                Description = Record.Description ?? u.DescriptionFromDocument,
                NextRunAt = u.NextRunAt,
            };
            return Task.CompletedTask;
        }

        public Task<int> CountChangesAsync(long sourceId, TimeSpan window, DateTimeOffset now, CancellationToken ct) => Task.FromResult(0);
        public Task<IReadOnlyList<(long Id, DateTimeOffset DueAt)>> ListDueAsync(DateTimeOffset now, int max, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class Fetcher(Func<FetchRequest, FetchResponse> next) : ISafeFetcher
    {
        public List<FetchRequest> Requests { get; } = [];

        public Task<FetchResponse> GetAsync(FetchRequest request, CancellationToken ct)
        {
            Requests.Add(request);
            return Task.FromResult(next(request));
        }

        public Task<LinkProbeResult> ProbeAsync(string url, TimeSpan deadline, CancellationToken ct) => throw new NotSupportedException();
    }

    /// <summary>Reports the given redirects and then the given response, like SafeFetcher does.</summary>
    private sealed class RedirectingFetcher(IReadOnlyList<FetchRedirect> hops, Func<FetchRequest, FetchResponse> next) : ISafeFetcher, IRedirectReportingFetcher
    {
        public Task<FetchResponse> GetAsync(FetchRequest request, CancellationToken ct) => Task.FromResult(next(request));

        public Task<FetchResponse> GetAsync(FetchRequest request, ICollection<FetchRedirect> redirects, CancellationToken ct)
        {
            foreach (var hop in hops) redirects.Add(hop);
            return Task.FromResult(next(request));
        }

        public Task<LinkProbeResult> ProbeAsync(string url, TimeSpan deadline, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class ThrowingFetcher(Exception ex) : ISafeFetcher
    {
        public Task<FetchResponse> GetAsync(FetchRequest request, CancellationToken ct) => Task.FromException<FetchResponse>(ex);
        public Task<LinkProbeResult> ProbeAsync(string url, TimeSpan deadline, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class Snapshots : ISnapshotStore
    {
        public int Saved { get; private set; }

        public Task<string> SaveAsync(long sourceId, string contentHash, ReadOnlyMemory<byte> body, CancellationToken ct)
        {
            Saved++;
            return Task.FromResult("k");
        }

        public Task<byte[]?> LoadAsync(string storageKey, CancellationToken ct) => Task.FromResult<byte[]?>(null);
    }

    private sealed class Catalog : ICatalogWriter
    {
        public int Applied { get; private set; }
        public IReadOnlyList<NormalizedListing>? Listings { get; private set; }

        /// <summary>Runs inside the apply after it went asynchronous, as the real (database) apply does: by then the
        /// ingestion state machine is suspended and only its fields can keep anything alive.</summary>
        public Action? OnApply { get; set; }

        public Task<ObservationResult> ApplyObservationAsync(SourceRecord source, IReadOnlyList<NormalizedListing> listings, DateTimeOffset observedAt, CancellationToken ct)
        {
            Applied++;
            Listings = listings;
            var result = new ObservationResult(listings.Count, 0, 0, 0, 0, 0, true);
            return OnApply is null ? Task.FromResult(result) : ApplyLaterAsync(OnApply, result);
        }

        private static async Task<ObservationResult> ApplyLaterAsync(Action onApply, ObservationResult result)
        {
            await Task.Yield();
            onApply();
            return result;
        }
    }

    private sealed class State : IIngestionStateStore
    {
        public string? Fingerprint { get; set; }
        public string? SavedAdapterVersion { get; private set; }
        public ShrinkStreak Streak { get; set; } = ShrinkStreak.None;
        public string? Acceptance { get; set; }

        public Task<string?> GetParseFingerprintAsync(long sourceId, CancellationToken ct) => Task.FromResult(Fingerprint);

        public Task SaveParseFingerprintAsync(long sourceId, string fingerprint, string adapterVersion, DateTimeOffset now, CancellationToken ct)
        {
            Fingerprint = fingerprint;
            SavedAdapterVersion = adapterVersion;
            return Task.CompletedTask;
        }

        public Task<ShrinkStreak> GetShrinkStreakAsync(long sourceId, string contentHash, CancellationToken ct) => Task.FromResult(Streak);
        public Task<string?> GetShrinkAcceptanceAsync(long sourceId, CancellationToken ct) => Task.FromResult(Acceptance);
    }

    private sealed class Settings(string? json) : ISourceSettingsReader
    {
        public string? Json { get; set; } = json;
        public Task<string?> GetSettingsJsonAsync(long sourceId, CancellationToken ct) => Task.FromResult(Json);
    }

    private sealed class ThrowingAdapter : ISourceAdapter
    {
        public SourceFormat Format => SourceFormat.AltStore;
        public string Version => "broken/1";
        public int Detect(JsonElement root) => 100;
        public ParsedSource Parse(JsonElement root, ParseLimits limits, AdapterContext? context = null) => throw new KeyNotFoundException("adapter bug: missing key");
    }

    // ------------------------------------------------------------------ helpers

    private static string Doc(int apps, string? description = "A repo") => JsonSerializer.Serialize(new
    {
        name = "Fixture",
        identifier = "com.fixture",
        subtitle = description,
        description,
        iconURL = "https://src.example.com/icon.png",
        apps = Enumerable.Range(1, apps).Select(i => new
        {
            name = $"App {i}",
            bundleIdentifier = $"com.example.app{i}",
            developerName = "Dev",
            versions = new[] { new { version = "1.0", date = "2026-11-20", downloadURL = $"https://dl.example.com/app{i}/1.0.ipa", size = 1000 } },
        }),
    });

    private static FetchResponse Ok(string json, string etag = "\"e2\"") => Ok(Encoding.UTF8.GetBytes(json), etag);

    private static FetchResponse Ok(byte[] body, string etag = "\"e2\"") => new()
    {
        Status = FetchStatus.Ok,
        HttpStatus = 200,
        Body = body,
        ContentHash = Hash(body),
        ETag = etag,
    };

    private static string Hash(byte[] body) => Convert.ToHexStringLower(SHA256.HashData(body));
    private static string Hash(string json) => Hash(Encoding.UTF8.GetBytes(json));

    private static SourceRecord Source(SourceFormat format = SourceFormat.AltStore, int entryCount = 0, int failures = 0,
        SourceStatus status = SourceStatus.Active) => new()
    {
        Id = 5,
        Name = "Fixture",
        CanonicalUrl = "https://src.example.com/repo.json",
        Format = format,
        Status = status,
        ActivityTier = ActivityTier.Normal,
        EntryCount = entryCount,
        ConsecutiveFailures = failures,
        ETag = "\"e1\"",
        LastContentHash = new string('a', 64),
    };

    private sealed record Harness(IngestionService Service, Sources Repo, Catalog Catalog, Snapshots Snapshots, FakeTimeProvider Clock);

    private static Harness Build(SourceRecord source, ISafeFetcher fetcher, IIngestionStateStore? state = null, ISourceSettingsReader? settings = null,
        AdapterRegistry? registry = null, IngestionOptions? options = null)
    {
        var repo = new Sources(source);
        var catalog = new Catalog();
        var snapshots = new Snapshots();
        var clock = new FakeTimeProvider(Now);
        var service = new IngestionService(repo, fetcher, snapshots, catalog, registry ?? AdapterFixtures.Registry(),
            new ListingNormalizer(new Classifier()), Options.Create(options ?? new IngestionOptions()), clock, NullLogger<IngestionService>.Instance,
            settings, state);
        return new Harness(service, repo, catalog, snapshots, clock);
    }

    [Fact]
    public async Task A_document_another_source_already_serves_is_applied_and_noted_in_the_history()
    {
        var h = Build(Source(), new Fetcher(_ => Ok(Doc(2))));
        h.Repo.Twin = 3;
        var r = await h.Service.RunAsync(5, null, CancellationToken.None);
        Assert.Equal(FetchOutcome.Changed, r.Outcome);
        Assert.Equal(1, h.Catalog.Applied);
        Assert.Equal(IngestionService.DuplicateContent, h.Repo.History!.ErrorCode);
        Assert.Contains("source 3", h.Repo.History.ErrorMessage);
        Assert.Equal(0, h.Repo.Update!.ConsecutiveFailures);
        Assert.Equal(SourceStatus.Active, h.Repo.Update.Status);
    }

    // ------------------------------------------------------------------ unexpected exceptions

    [Fact]
    public async Task Fetcher_exception_is_recorded_as_a_transient_failure_and_the_source_rescheduled()
    {
        var h = Build(Source(failures: 1), new ThrowingFetcher(new IOException("The response ended prematurely.")));

        var r = await h.Service.RunAsync(5, "c", CancellationToken.None);

        Assert.Equal(FetchOutcome.TransientFailure, r.Outcome);
        Assert.Equal("fetch_error", r.ErrorCode);
        Assert.NotNull(h.Repo.History);
        Assert.Equal(FetchOutcome.TransientFailure, h.Repo.History!.Result);
        Assert.Equal(2, h.Repo.Update!.ConsecutiveFailures);
        Assert.Equal(SourceStatus.Degraded, h.Repo.Update.Status);
        Assert.True(h.Repo.Update.NextRunAt > Now);
    }

    [Fact]
    public async Task Caller_cancellation_still_propagates()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var h = Build(Source(), new ThrowingFetcher(new OperationCanceledException(cts.Token)));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => h.Service.RunAsync(5, null, cts.Token));
        Assert.Null(h.Repo.Update);
    }

    [Fact]
    public async Task Adapter_exception_is_recorded_as_a_rejected_fetch()
    {
        var h = Build(Source(), new Fetcher(_ => Ok(Doc(3))), registry: new AdapterRegistry([new ThrowingAdapter()]));

        var r = await h.Service.RunAsync(5, null, CancellationToken.None);

        Assert.Equal(FetchOutcome.Rejected, r.Outcome);
        Assert.Equal("adapter_error", r.ErrorCode);
        Assert.Equal(1, h.Repo.Update!.ConsecutiveFailures);
        Assert.Equal(0, h.Catalog.Applied);
    }

    // ------------------------------------------------------------------ BOM

    [Fact]
    public async Task Bom_prefixed_document_is_parsed()
    {
        byte[] body = [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(Doc(3))];
        var h = Build(Source(), new Fetcher(_ => Ok(body)));

        var r = await h.Service.RunAsync(5, null, CancellationToken.None);

        Assert.Equal(FetchOutcome.Changed, r.Outcome);
        Assert.Equal(3, h.Catalog.Listings!.Count);
    }

    // ------------------------------------------------------------------ suspicious shrink

    [Fact]
    public async Task Suspicious_shrink_is_rejected_without_counting_as_a_failure_or_touching_metadata()
    {
        var doc = Doc(5);
        var h = Build(Source(SourceFormat.Unknown, entryCount: 100), new Fetcher(_ => Ok(doc)), new State());

        var r = await h.Service.RunAsync(5, null, CancellationToken.None);

        Assert.Equal(FetchOutcome.Rejected, r.Outcome);
        Assert.Equal(IngestionService.SuspiciousShrink, r.ErrorCode);
        Assert.Equal(0, h.Catalog.Applied);
        Assert.Equal(0, h.Snapshots.Saved);
        var u = h.Repo.Update!;
        Assert.Equal(0, u.ConsecutiveFailures);
        Assert.Equal(SourceStatus.Active, u.Status);
        Assert.False(u.Success);
        Assert.Null(u.DetectedFormat);
        Assert.Null(u.SchemaVersion);
        Assert.Null(u.NameFromDocument);
        Assert.Null(u.DescriptionFromDocument);
        Assert.Null(u.IconFromDocument);
        Assert.Null(u.EntryCount);
        Assert.Equal("\"e1\"", u.ETag);
        Assert.Equal(new string('a', 64), u.ContentHash);
        Assert.Contains("Ingestion:AcceptShrink:5", h.Repo.History!.ErrorMessage);
        Assert.Contains(Hash(doc), h.Repo.History.ErrorMessage);
        Assert.Equal(Hash(doc), h.Repo.History.ContentHash);
        // The history row (not the source) records how many listings the rejected document had, for the accept dialog.
        Assert.Equal(5, h.Repo.History.EntryCount);
    }

    [Fact]
    public async Task Suspicious_shrink_keeps_an_existing_failure_count_unchanged()
    {
        var h = Build(Source(entryCount: 100, failures: 3, status: SourceStatus.Degraded), new Fetcher(_ => Ok(Doc(5))));

        await h.Service.RunAsync(5, null, CancellationToken.None);

        Assert.Equal(3, h.Repo.Update!.ConsecutiveFailures);
        Assert.Equal(SourceStatus.Degraded, h.Repo.Update.Status);
    }

    [Fact]
    public async Task Administrator_acknowledgement_of_the_exact_document_accepts_the_shrink()
    {
        var doc = Doc(5);
        var state = new State { Acceptance = " " + Hash(doc).ToUpperInvariant() + " " };
        var h = Build(Source(entryCount: 100), new Fetcher(_ => Ok(doc)), state);

        var r = await h.Service.RunAsync(5, null, CancellationToken.None);

        Assert.Equal(FetchOutcome.Changed, r.Outcome);
        Assert.Equal(IngestionService.ShrinkAccepted, r.ErrorCode);
        Assert.Equal(1, h.Catalog.Applied);
        Assert.Equal(5, h.Repo.Update!.EntryCount);
        Assert.Equal(Hash(doc), h.Repo.Update.ContentHash);
        Assert.Equal("\"e2\"", h.Repo.Update.ETag);
        Assert.Contains("administrator", h.Repo.History!.ErrorMessage);
    }

    [Fact]
    public void Acceptance_key_is_a_valid_admin_setting_key() =>
        Assert.True(IPAHub.Infrastructure.Admin.AdminValidation.IsValidSettingKey(IIngestionStateStore.AcceptShrinkKey(long.MaxValue)));

    [Fact]
    public async Task Acknowledgement_of_another_document_does_not_accept_the_shrink()
    {
        var state = new State { Acceptance = new string('b', 64) };
        var h = Build(Source(entryCount: 100), new Fetcher(_ => Ok(Doc(5))), state);

        var r = await h.Service.RunAsync(5, null, CancellationToken.None);

        Assert.Equal(FetchOutcome.Rejected, r.Outcome);
        Assert.Equal(0, h.Catalog.Applied);
    }

    [Theory]
    [InlineData(2, 25, 3, true)] // third identical observation, run started 25 h ago
    [InlineData(2, 1, 3, false)] // enough observations, not enough time
    [InlineData(1, 48, 3, false)] // enough time, only two observations
    [InlineData(50, 100, 0, false)] // automatic acceptance disabled
    public async Task Repeated_identical_shrink_is_accepted_after_enough_observations_and_time(int earlier, int hoursAgo, int observations, bool accepted)
    {
        var state = new State { Streak = new ShrinkStreak(earlier, Now.AddHours(-hoursAgo)) };
        var h = Build(Source(entryCount: 100), new Fetcher(_ => Ok(Doc(5))), state,
            options: new IngestionOptions { ShrinkAutoAcceptObservations = observations, ShrinkAutoAcceptHours = 24 });

        var r = await h.Service.RunAsync(5, null, CancellationToken.None);

        Assert.Equal(accepted ? FetchOutcome.Changed : FetchOutcome.Rejected, r.Outcome);
        Assert.Equal(accepted ? 1 : 0, h.Catalog.Applied);
    }

    // ------------------------------------------------------------------ rejected documents and metadata

    [Fact]
    public async Task Document_with_no_valid_entries_does_not_set_format_or_metadata()
    {
        var doc = JsonSerializer.Serialize(new
        {
            name = "Broken",
            identifier = "com.broken",
            description = "should not be stored",
            iconURL = "https://src.example.com/broken.png",
            apps = new[] { new { name = "No bundle", versions = Array.Empty<object>() } },
        });
        var h = Build(Source(SourceFormat.Unknown), new Fetcher(_ => Ok(doc)));

        var r = await h.Service.RunAsync(5, null, CancellationToken.None);

        Assert.Equal(FetchOutcome.Rejected, r.Outcome);
        Assert.Equal("no_valid_entries", r.ErrorCode);
        var u = h.Repo.Update!;
        Assert.Null(u.DetectedFormat);
        Assert.Null(u.SchemaVersion);
        Assert.Null(u.DescriptionFromDocument);
        Assert.Null(u.IconFromDocument);
        Assert.Null(u.NameFromDocument);
    }

    [Fact]
    public async Task Applied_document_still_sets_format_and_metadata()
    {
        var h = Build(Source(SourceFormat.Unknown), new Fetcher(_ => Ok(Doc(3))));

        await h.Service.RunAsync(5, null, CancellationToken.None);

        Assert.Equal(SourceFormat.AltStore, h.Repo.Update!.DetectedFormat);
        Assert.Equal("A repo", h.Repo.Update.DescriptionFromDocument);
    }

    // ------------------------------------------------------------------ local queue timeout

    [Theory]
    [InlineData(FetchErrorCodes.LocalQueueTimeout)]
    [InlineData(FetchErrorCodes.ExitsResting)]
    [InlineData(FetchErrorCodes.ProxyError)]
    public async Task Local_failures_do_not_count_against_the_source(string code)
    {
        var h = Build(Source(failures: 1), new Fetcher(_ => new FetchResponse
        {
            Status = FetchStatus.Failed,
            ErrorCode = code,
            ErrorMessage = "queued",
        }));

        var r = await h.Service.RunAsync(5, null, CancellationToken.None);

        Assert.Equal(FetchOutcome.TransientFailure, r.Outcome);
        Assert.Equal(1, h.Repo.Update!.ConsecutiveFailures);
        Assert.Equal(SourceStatus.Active, h.Repo.Update.Status);
    }

    // ------------------------------------------------------------------ adapter version / settings fingerprint

    [Fact]
    public async Task Adapter_change_reparses_an_unchanged_document_once()
    {
        var doc = Doc(3);
        var state = new State { Fingerprint = new string('0', 64) }; // produced by some older adapter
        var fetcher = new Fetcher(req => req.ETag is null ? Ok(doc, "\"e1\"") : new FetchResponse { Status = FetchStatus.NotModified, HttpStatus = 304 });
        var h = Build(Source() with { LastContentHash = Hash(doc), EntryCount = 3 }, fetcher, state);

        var first = await h.Service.RunAsync(5, null, CancellationToken.None);

        Assert.Null(fetcher.Requests[0].ETag); // no conditional request: the cached copy is not good enough
        Assert.Null(fetcher.Requests[0].LastModified);
        Assert.Equal(FetchOutcome.Unchanged, first.Outcome); // upstream did not change
        Assert.Equal(1, h.Catalog.Applied); // but it was re-applied with the current adapter
        Assert.False(h.Repo.Update!.ContentChanged);
        Assert.Equal(3, h.Repo.Update.EntryCount);
        Assert.Equal("AltStore/altstore/3", state.SavedAdapterVersion);
        Assert.NotEqual(new string('0', 64), state.Fingerprint);

        var second = await h.Service.RunAsync(5, null, CancellationToken.None);

        Assert.Equal("\"e1\"", fetcher.Requests[1].ETag); // fingerprint matches now: back to conditional requests
        Assert.Equal(FetchOutcome.NotModified, second.Outcome);
        Assert.Equal(1, h.Catalog.Applied);
    }

    [Fact]
    public async Task Settings_change_reparses_and_matching_fingerprint_short_circuits()
    {
        var doc = Doc(3);
        var state = new State();
        var settings = new Settings("""{"bundleId":"a"}""");
        var h = Build(Source() with { LastContentHash = Hash(doc), EntryCount = 3, ETag = null }, new Fetcher(_ => Ok(doc)), state, settings);

        await h.Service.RunAsync(5, null, CancellationToken.None); // no fingerprint yet: parsed and recorded
        Assert.Equal(1, h.Catalog.Applied);

        await h.Service.RunAsync(5, null, CancellationToken.None); // same settings, same hash: skipped
        Assert.Equal(1, h.Catalog.Applied);

        settings.Json = """{"bundleId":"b"}""";
        var third = await h.Service.RunAsync(5, null, CancellationToken.None); // settings changed: parsed again
        Assert.Equal(2, h.Catalog.Applied);
        Assert.Equal(FetchOutcome.Unchanged, third.Outcome);
    }

    [Fact]
    public async Task Rejected_reparse_does_not_record_the_new_fingerprint()
    {
        var state = new State { Fingerprint = new string('0', 64) };
        var h = Build(Source(entryCount: 100), new Fetcher(_ => Ok(Doc(5))), state);

        await h.Service.RunAsync(5, null, CancellationToken.None);

        Assert.Equal(new string('0', 64), state.Fingerprint);
    }

    // ------------------------------------------------------------------ permanent failures

    private static FetchResponse Failed(string code, int? status, bool permanent, TimeSpan? retryAfter = null) => new()
    {
        Status = FetchStatus.Failed,
        HttpStatus = status,
        ErrorCode = code,
        ErrorMessage = "Not Found",
        Permanent = permanent,
        RetryAfter = retryAfter,
    };

    [Theory]
    [InlineData("http_401", 401)]
    [InlineData("http_403", 403)]
    [InlineData("http_404", 404)]
    [InlineData("http_410", 410)]
    [InlineData("http_451", 451)]
    [InlineData("blocked_destination", null)]
    public async Task Permanent_failure_waits_a_day_and_flags_the_source(string code, int? status)
    {
        var h = Build(Source(), new Fetcher(_ => Failed(code, status, permanent: true)));

        var r = await h.Service.RunAsync(5, null, CancellationToken.None, jitter01: 0.5);

        Assert.Equal(FetchOutcome.PermanentFailure, r.Outcome);
        Assert.Equal(Now + PollingPolicy.PermanentFailureDelay, r.NextRunAt);
        Assert.Equal(Now + PollingPolicy.PermanentFailureDelay, h.Repo.Update!.NextRunAt);
        // Flagged at once, not after DegradedAfterFailures (2) attempts a day apart.
        Assert.Equal(SourceStatus.Degraded, h.Repo.Update.Status);
        Assert.Equal(1, h.Repo.Update.ConsecutiveFailures);
        Assert.Equal(FetchOutcome.PermanentFailure, h.Repo.History!.Result);
        Assert.Contains(IngestionService.PermanentFailureNote, h.Repo.History.ErrorMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Permanent_failure_ignores_a_short_retry_after_and_never_lowers_an_offline_source()
    {
        var h = Build(Source(failures: 7, status: SourceStatus.Offline),
            new Fetcher(_ => Failed("http_404", 404, permanent: true, retryAfter: TimeSpan.FromMinutes(5))));

        var r = await h.Service.RunAsync(5, null, CancellationToken.None, jitter01: 0);

        Assert.True(r.NextRunAt - Now >= TimeSpan.FromHours(21), $"next run after {r.NextRunAt - Now}");
        Assert.Equal(SourceStatus.Offline, h.Repo.Update!.Status);
    }

    [Fact]
    public async Task Transient_failure_still_uses_the_short_backoff_and_no_flag()
    {
        var h = Build(Source(), new Fetcher(_ => Failed("http_5xx", 500, permanent: false)));

        var r = await h.Service.RunAsync(5, null, CancellationToken.None, jitter01: 0.5);

        Assert.Equal(FetchOutcome.TransientFailure, r.Outcome);
        Assert.True(r.NextRunAt - Now <= TimeSpan.FromHours(6), $"next run after {r.NextRunAt - Now}");
        Assert.Equal(SourceStatus.Active, h.Repo.Update!.Status);
        Assert.DoesNotContain(IngestionService.PermanentFailureNote, h.Repo.History!.ErrorMessage ?? "", StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ redirect aliases

    private const string Canonical = "https://src.example.com/repo.json";

    private static SourceRecord Trusted(TrustState trust = TrustState.PublisherVerified) => Source() with { TrustState = trust };

    [Fact]
    public async Task Permanent_redirects_are_recorded_as_aliases_up_to_the_first_temporary_hop()
    {
        FetchRedirect[] hops =
        [
            new(Canonical, "https://src.example.com/v2/repo.json", 301),
            new("https://src.example.com/v2/repo.json", "https://src.example.com/v3/repo.json", 308),
            new("https://src.example.com/v3/repo.json", "https://cdn.example.com/repo.json?sig=abc", 302),
        ];
        var h = Build(Source(), new RedirectingFetcher(hops, _ => Ok(Doc(3))));

        var r = await h.Service.RunAsync(5, null, CancellationToken.None);

        Assert.Equal(FetchOutcome.Changed, r.Outcome);
        Assert.Equal(["https://src.example.com/v2/repo.json", "https://src.example.com/v3/repo.json"], h.Repo.Aliases);
    }

    [Fact]
    public async Task Final_url_of_an_all_permanent_chain_is_an_alias_and_a_not_modified_fetch_records_it_too()
    {
        FetchRedirect[] hops = [new(Canonical, "https://src.example.com/moved/repo.json", 301)];
        var h = Build(Source(), new RedirectingFetcher(hops, _ => new FetchResponse { Status = FetchStatus.NotModified, HttpStatus = 304 }));

        await h.Service.RunAsync(5, null, CancellationToken.None);

        Assert.Equal(["https://src.example.com/moved/repo.json"], h.Repo.Aliases);
    }

    [Fact]
    public async Task Temporary_redirects_add_no_alias()
    {
        FetchRedirect[] hops = [new(Canonical, "https://cdn.example.com/repo.json?X-Amz-Signature=1", 302)];
        var h = Build(Source(), new RedirectingFetcher(hops, _ => Ok(Doc(3))));

        await h.Service.RunAsync(5, null, CancellationToken.None);

        Assert.Empty(h.Repo.Aliases);
    }

    [Fact]
    public async Task Unreviewed_source_cannot_claim_a_url_on_another_host()
    {
        // Review finding: one 301 from an unreviewed upstream to someone else's repo made that repo a permanent alias, so
        // its submission, discovery and approval all resolved to this source.
        FetchRedirect[] hops =
        [
            new(Canonical, "https://victim.example.org/repo.json", 301),
            new("https://victim.example.org/repo.json", "https://src.example.com/back.json", 301),
        ];
        var h = Build(Source(), new RedirectingFetcher(hops, _ => Ok(Doc(3))));

        await h.Service.RunAsync(5, null, CancellationToken.None);

        Assert.Empty(h.Repo.Aliases);
    }

    [Theory]
    [InlineData(TrustState.PublisherVerified)]
    [InlineData(TrustState.CommunityReviewed)]
    public async Task Trusted_source_records_a_move_to_another_host(TrustState trust)
    {
        FetchRedirect[] hops = [new(Canonical, "https://new-home.example.org/repo.json", 301)];
        var h = Build(Trusted(trust), new RedirectingFetcher(hops, _ => Ok(Doc(3))));

        await h.Service.RunAsync(5, null, CancellationToken.None);

        Assert.Equal(["https://new-home.example.org/repo.json"], h.Repo.Aliases);
    }

    [Fact]
    public async Task Aliases_are_dropped_once_the_redirect_is_no_longer_seen()
    {
        var hops = new List<FetchRedirect> { new(Canonical, "https://src.example.com/moved.json", 301) };
        var h = Build(Source(), new RedirectingFetcher(hops, _ => Ok(Doc(3))));
        await h.Service.RunAsync(5, null, CancellationToken.None);
        Assert.Equal(["https://src.example.com/moved.json"], h.Repo.Aliases);

        hops.Clear(); // the upstream stopped redirecting
        await h.Service.RunAsync(5, null, CancellationToken.None);

        Assert.Empty(h.Repo.Aliases);
        Assert.Equal(2, h.Repo.ReconcileCalls);
    }

    [Fact]
    public async Task Failed_fetch_or_a_fetcher_that_does_not_report_redirects_leaves_aliases_alone()
    {
        var failing = Build(Source(), new RedirectingFetcher([], _ => Failed("http_5xx", 502, permanent: false)));
        failing.Repo.Aliases.Add("https://src.example.com/moved.json");
        await failing.Service.RunAsync(5, null, CancellationToken.None);
        Assert.Equal(["https://src.example.com/moved.json"], failing.Repo.Aliases);
        Assert.Equal(0, failing.Repo.ReconcileCalls);

        // A plain fetcher reports no redirects: an empty list there means "unknown", not "the redirect stopped".
        var plain = Build(Source(), new Fetcher(_ => Ok(Doc(3))));
        plain.Repo.Aliases.Add("https://src.example.com/moved.json");
        await plain.Service.RunAsync(5, null, CancellationToken.None);
        Assert.Equal(["https://src.example.com/moved.json"], plain.Repo.Aliases);
        Assert.Equal(0, plain.Repo.ReconcileCalls);
    }

    [Theory]
    [InlineData(TrustState.Quarantined)]
    [InlineData(TrustState.Blocked)]
    public async Task Quarantined_or_blocked_source_keeps_same_host_aliases_but_claims_no_other_host(TrustState trust)
    {
        // A blocked repo that moved on its own host must stay recognised as blocked, not be submittable afresh.
        FetchRedirect[] sameHost = [new(Canonical, "https://src.example.com/moved.json", 301)];
        var h = Build(Trusted(trust), new RedirectingFetcher(sameHost, _ => Ok(Doc(3))));
        await h.Service.RunAsync(5, null, CancellationToken.None);
        Assert.Equal(["https://src.example.com/moved.json"], h.Repo.Aliases);

        FetchRedirect[] otherHost = [new(Canonical, "https://victim.example.org/repo.json", 301)];
        var o = Build(Trusted(trust), new RedirectingFetcher(otherHost, _ => Ok(Doc(3))));
        await o.Service.RunAsync(5, null, CancellationToken.None);
        Assert.Empty(o.Repo.Aliases);
    }

    [Fact]
    public async Task Rotating_permanent_target_never_accumulates_rows()
    {
        // Review finding: a 301 to a cache-busted or per-request URL was a new alias row on every poll.
        var poll = 0;
        var hops = new List<FetchRedirect>();
        var h = Build(Source(), new RedirectingFetcher(hops, _ => Ok(Doc(3))));
        for (var i = 0; i < 20; i++)
        {
            poll++;
            hops.Clear();
            hops.Add(new(Canonical, $"https://src.example.com/repo.json?v={poll}", 301));
            await h.Service.RunAsync(5, null, CancellationToken.None);
            Assert.Empty(h.Repo.Aliases);
        }

        for (var i = 0; i < 20; i++)
        {
            poll++;
            hops.Clear();
            hops.Add(new(Canonical, $"https://src.example.com/repo-{poll}.json", 308));
            await h.Service.RunAsync(5, null, CancellationToken.None);
            Assert.Equal([$"https://src.example.com/repo-{poll}.json"], h.Repo.Aliases);
        }
    }

    [Fact]
    public async Task Redirect_to_a_failing_or_rejected_document_adds_no_alias()
    {
        FetchRedirect[] hops = [new(Canonical, "https://src.example.com/parked/", 301)];
        var gone = Build(Source(), new RedirectingFetcher(hops, _ => Failed("http_404", 404, permanent: true)));
        await gone.Service.RunAsync(5, null, CancellationToken.None);
        Assert.Empty(gone.Repo.Aliases);

        var html = Build(Source(), new RedirectingFetcher(hops, _ => Ok("<html>parked</html>")));
        await html.Service.RunAsync(5, null, CancellationToken.None);
        Assert.Empty(html.Repo.Aliases);
    }

    [Fact]
    public async Task Alias_store_failure_does_not_fail_the_recorded_fetch()
    {
        FetchRedirect[] hops = [new(Canonical, "https://src.example.com/moved.json", 301)];
        var h = Build(Source(), new RedirectingFetcher(hops, _ => Ok(Doc(3))));
        h.Repo.AliasFailure = new InvalidOperationException("db hiccup");

        var r = await h.Service.RunAsync(5, null, CancellationToken.None);

        Assert.Equal(FetchOutcome.Changed, r.Outcome);
        Assert.NotNull(h.Repo.History);
    }

    [Fact]
    public void Alias_rules_skip_the_source_url_duplicates_overlong_and_query_urls()
    {
        var longUrl = "https://src.example.com/" + new string('a', SourceAliasRules.MaxUrlLength);
        FetchRedirect[] hops =
        [
            new(Canonical, "https://src.example.com/a.json", 301),
            new("https://src.example.com/a.json", Canonical, 301),
            new(Canonical, "https://src.example.com/a.json", 308),
            new("https://src.example.com/a.json", longUrl, 301),
            new(longUrl, "https://src.example.com/a.json?v=2", 301),
            new("https://src.example.com/a.json?v=2", "https://src.example.com/b.json", 301),
        ];

        Assert.Equal(["https://src.example.com/a.json", "https://src.example.com/b.json"], SourceAliasRules.AliasesFor(Source(), hops));
        Assert.Empty(SourceAliasRules.AliasesFor(Source(), []));
    }

    [Fact]
    public void Alias_rules_stop_at_the_first_hop_off_the_source_host_and_cap_the_count()
    {
        FetchRedirect[] offHost =
        [
            new(Canonical, "https://src.example.com/a.json", 301),
            new("https://src.example.com/a.json", "https://other.example.com/a.json", 301),
            new("https://other.example.com/a.json", "https://src.example.com/b.json", 301),
        ];
        Assert.Equal(["https://src.example.com/a.json"], SourceAliasRules.AliasesFor(Source(), offHost));
        Assert.Equal(["https://src.example.com/a.json", "https://other.example.com/a.json", "https://src.example.com/b.json"],
            SourceAliasRules.AliasesFor(Trusted(), offHost));

        var many = Enumerable.Range(0, SourceAliasRules.MaxAliasesPerSource + 5)
            .Select(i => new FetchRedirect(Canonical, $"https://src.example.com/{i}.json", 301)).ToList();
        Assert.Equal(SourceAliasRules.MaxAliasesPerSource, SourceAliasRules.AliasesFor(Source(), many).Count);
    }

    // ------------------------------------------------------------------ memory

    [Fact]
    public async Task Raw_document_is_released_before_the_catalog_apply()
    {
        WeakReference? weak = null;
        var bodyAlive = true;
        var fetcher = new Fetcher(_ =>
        {
            var response = Ok(Doc(3));
            weak = new WeakReference(response.Body);
            return response;
        });
        var h = Build(Source(), fetcher);
        h.Catalog.OnApply = () =>
        {
            // The thread that started the fetch may still be unwinding its (debug-build) frames for a moment after the
            // continuation started on another thread, so give it a little time; a field holding the body never lets go.
            var until = DateTime.UtcNow.AddSeconds(3);
            do
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                bodyAlive = weak!.IsAlive;
                if (bodyAlive) Thread.Sleep(20);
            }
            while (bodyAlive && DateTime.UtcNow < until);
        };

        var r = await h.Service.RunAsync(5, null, CancellationToken.None);

        Assert.Equal(FetchOutcome.Changed, r.Outcome);
        Assert.False(bodyAlive, "the fetched body is still reachable during the catalog apply");
    }

    // ------------------------------------------------------------------ visibility in the parse fingerprint

    [Fact]
    public void A_listed_sources_fingerprint_is_the_one_stored_before_unlisted_sources_existed()
    {
        var legacy = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("AltStore\n2\n{\"a\":1}")));
        Assert.Equal(legacy, IngestionService.Fingerprint(SourceFormat.AltStore, "2", """{"a":1}"""));
        Assert.Equal(legacy, IngestionService.Fingerprint(SourceFormat.AltStore, "2", """{"a":1}""", SourceVisibility.Listed));
        Assert.NotEqual(legacy, IngestionService.Fingerprint(SourceFormat.AltStore, "2", """{"a":1}""", SourceVisibility.Unlisted));
    }

    [Fact]
    public async Task A_visibility_change_during_a_fetch_makes_the_next_fetch_parse_the_document_again()
    {
        var doc = Doc(3);
        var state = new State();
        Sources? repo = null;
        // The admin change commits while the document is being fetched: the source becomes Unlisted and the transition
        // deletes the parse state. The running fetch applies under the old visibility and then saves its fingerprint.
        var changed = false;
        var fetcher = new Fetcher(_ =>
        {
            if (!changed)
            {
                changed = true;
                repo!.Record = repo.Record with { Visibility = SourceVisibility.Unlisted };
                state.Fingerprint = null;
            }

            return Ok(doc);
        });
        var h = Build(Source() with { LastContentHash = Hash(doc), EntryCount = 3, ETag = null }, fetcher, state);
        repo = h.Repo;

        await h.Service.RunAsync(5, null, CancellationToken.None);
        Assert.Equal(1, h.Catalog.Applied);
        Assert.NotNull(state.Fingerprint); // saved again after the transition deleted it

        var second = await h.Service.RunAsync(5, null, CancellationToken.None); // same document: still parsed and applied again
        Assert.Equal(2, h.Catalog.Applied);
        Assert.Equal(FetchOutcome.Unchanged, second.Outcome);

        await h.Service.RunAsync(5, null, CancellationToken.None); // now produced under the current visibility: skipped
        Assert.Equal(2, h.Catalog.Applied);
    }
}
