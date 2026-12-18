using System.Text;
using IPAHub.Application.Publication;
using IPAHub.Infrastructure.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace IPAHub.UnitTests.Storage;

/// <summary>
/// Review finding: /g/{previous}/ treated Sources.UpdatedAt as a revocation time, so every fetch of a trust- or
/// rights-revoked source refused the previous generation. Source revocation is now decided by the sources the
/// generation was built with (its sources.json); only a generation without one falls back to the time-based rule.
/// </summary>
public sealed class VersionedGenerationSourceTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "ipahub-vgs-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly FakeTimeProvider _clock = new(T0);
    private readonly FilePublicationStore _store;
    private readonly FakeLookup _lookup = new();

    /// <summary>Answers like the MySQL lookup: <see cref="UpdatedAtOfRevokedSources"/> only counts when the sources are
    /// unknown; with them, a source is revoked when it is in <see cref="Unpublishable"/>.</summary>
    private sealed class FakeLookup : IGenerationRevocationLookup
    {
        public Dictionary<string, DateTimeOffset> Created { get; } = new(StringComparer.Ordinal);
        public DateTimeOffset? LatestModeration { get; set; }
        public DateTimeOffset? UpdatedAtOfRevokedSources { get; set; }
        public HashSet<long> Unpublishable { get; } = [];
        public List<IReadOnlyCollection<long>?> Calls { get; } = [];

        public Task<GenerationRevocationInfo> GetAsync(string generation, CancellationToken ct)
        {
            Calls.Add(null);
            var latest = (LatestModeration, UpdatedAtOfRevokedSources) switch
            {
                ({ } m, { } s) => m > s ? m : s,
                (var m, var s) => m ?? s,
            };
            return Task.FromResult(new GenerationRevocationInfo(CreatedAt(generation), latest));
        }

        public Task<GenerationRevocationInfo> GetAsync(string generation, IReadOnlyCollection<long> sourceIds, CancellationToken ct)
        {
            Calls.Add(sourceIds);
            return Task.FromResult(new GenerationRevocationInfo(CreatedAt(generation), LatestModeration, sourceIds.Any(Unpublishable.Contains)));
        }

        private DateTimeOffset? CreatedAt(string generation) => Created.TryGetValue(generation, out var c) ? c : null;
    }

    /// <summary>Implements only the time-based lookup, like an older or simpler implementation.</summary>
    private sealed class TimeOnlyLookup(DateTimeOffset created, DateTimeOffset? revoked) : IGenerationRevocationLookup
    {
        public int Calls;

        public Task<GenerationRevocationInfo> GetAsync(string generation, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(new GenerationRevocationInfo(created, revoked));
        }
    }

    public VersionedGenerationSourceTests()
    {
        _store = new FilePublicationStore(Options.Create(new StorageOptions { Root = _root }), _clock);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private void Publish(string generation, string? sourcesJson)
    {
        using (var staging = _store.Begin(generation))
        {
            staging.WriteFile("repo.json", s => s.Write("{\"apps\":[]}"u8));
            if (sourcesJson is not null) staging.WriteFile(PublicationService.SourcesFile, s => s.Write(Encoding.UTF8.GetBytes(sourcesJson)));
            staging.Seal();
        }

        _store.Activate(generation);
        _lookup.Created[generation] = _clock.GetUtcNow();
    }

    private static string Sources(params long[] ids) =>
        "{\"catalogRevision\":1,\"sources\":[" + string.Join(',', ids.Select(id => $"{{\"id\":{id},\"name\":\"s{id}\"}}")) + "]}";

    private VersionedGenerationPolicy Policy(IGenerationRevocationLookup? lookup = null) =>
        new(_store, lookup ?? _lookup, _clock, TimeSpan.FromMinutes(5), NullLogger.Instance);

    [Fact]
    public async Task A_fetch_of_a_source_revoked_before_the_build_does_not_refuse_the_previous_generation()
    {
        // Source 3 was quarantined before g1 was built, so it is not in g1's sources.json; it keeps being fetched.
        _lookup.Unpublishable.Add(3);
        Publish("g1", Sources(1, 2));
        _clock.Advance(TimeSpan.FromMinutes(1));
        _lookup.UpdatedAtOfRevokedSources = _clock.GetUtcNow(); // the routine poll that used to count as a revocation
        _clock.Advance(TimeSpan.FromSeconds(10));
        Publish("g2", Sources(1, 2));

        var access = await Policy().CheckAsync("g1", CancellationToken.None);

        Assert.True(access.Allowed);
        Assert.Equal([1L, 2L], Assert.Single(_lookup.Calls)!);
    }

    [Fact]
    public async Task A_source_the_generation_was_built_with_that_is_now_revoked_refuses_it()
    {
        Publish("g1", Sources(1, 2));
        _clock.Advance(TimeSpan.FromMinutes(1));
        Publish("g2", Sources(1));
        _lookup.Unpublishable.Add(2); // revoked (or deleted) after g1 was built

        Assert.False((await Policy().CheckAsync("g1", CancellationToken.None)).Allowed);
        Assert.True((await Policy().CheckAsync("g2", CancellationToken.None)).Allowed); // current: no lookup needed
    }

    [Fact]
    public async Task A_listing_takedown_after_the_build_still_refuses_it()
    {
        Publish("g1", Sources(1));
        _clock.Advance(TimeSpan.FromSeconds(30));
        _lookup.LatestModeration = _clock.GetUtcNow();
        _clock.Advance(TimeSpan.FromSeconds(30));
        Publish("g2", Sources(1));

        Assert.False((await Policy().CheckAsync("g1", CancellationToken.None)).Allowed);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not json")]
    [InlineData("{\"sources\":[{\"name\":\"no id\"}]}")]
    [InlineData("[1,2]")]
    public async Task Without_a_readable_source_list_the_conservative_time_rule_applies(string? sourcesJson)
    {
        Publish("g1", sourcesJson);
        _clock.Advance(TimeSpan.FromMinutes(1));
        _lookup.UpdatedAtOfRevokedSources = _clock.GetUtcNow();
        _clock.Advance(TimeSpan.FromSeconds(10));
        Publish("g2", Sources(1));

        Assert.False((await Policy().CheckAsync("g1", CancellationToken.None)).Allowed);
        Assert.Null(Assert.Single(_lookup.Calls));
    }

    [Fact]
    public async Task A_lookup_without_the_source_overload_falls_back_to_the_time_rule()
    {
        Publish("g1", Sources(1));
        _clock.Advance(TimeSpan.FromMinutes(1));
        Publish("g2", Sources(1));

        var allowed = new TimeOnlyLookup(T0, null);
        Assert.True((await Policy(allowed).CheckAsync("g1", CancellationToken.None)).Allowed);
        Assert.Equal(1, allowed.Calls);

        var refused = new TimeOnlyLookup(T0, T0.AddSeconds(1));
        Assert.False((await Policy(refused).CheckAsync("g1", CancellationToken.None)).Allowed);
    }

    [Fact]
    public void The_source_list_is_read_from_the_generation()
    {
        Publish("g1", Sources(5, 7, 5));
        Publish("g2", "{\"sources\":[]}");

        Assert.Equal([5L, 7L, 5L], GenerationSources.Read(_store, "g1"));
        Assert.Empty(GenerationSources.Read(_store, "g2")!);
        Assert.Null(GenerationSources.Read(_store, "missing"));
    }
}
