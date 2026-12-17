using System.Security.Cryptography;
using System.Text;
using IPAHub.Infrastructure.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace IPAHub.UnitTests.Publication;

/// <summary>
/// Which generations /g/{generation}/ may serve (review finding: superseded generations kept serving taken-down
/// content), the switch record the store keeps for it, and content-based ETag hashes.
/// </summary>
public sealed class VersionedGenerationTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "ipahub-vg-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly FakeTimeProvider _clock = new(T0);
    private readonly FilePublicationStore _store;
    private readonly FakeLookup _lookup = new();

    private sealed class FakeLookup : IGenerationRevocationLookup
    {
        public Dictionary<string, DateTimeOffset> Created { get; } = new(StringComparer.Ordinal);
        public DateTimeOffset? LatestRevocation { get; set; }
        public bool Fail { get; set; }
        public int Calls;

        public Task<GenerationRevocationInfo> GetAsync(string generation, CancellationToken ct)
        {
            Calls++;
            if (Fail) throw new InvalidOperationException("database unavailable");
            return Task.FromResult(new GenerationRevocationInfo(Created.TryGetValue(generation, out var c) ? c : null, LatestRevocation));
        }
    }

    public VersionedGenerationTests()
    {
        _store = new FilePublicationStore(Options.Create(new StorageOptions { Root = _root }), _clock);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private void Publish(string generation, string repoJson = "{\"apps\":[]}")
    {
        using var staging = _store.Begin(generation);
        var (_, sha) = staging.WriteFile("repo.json", s => s.Write(Encoding.UTF8.GetBytes(repoJson)));
        staging.WriteFile("manifest.json", s => s.Write(Encoding.UTF8.GetBytes(
            $$"""{"generation":"{{generation}}","files":[{"path":"repo.json","sha256":"{{sha}}"}]}""")));
        staging.Seal();
        _store.Activate(generation);
        _lookup.Created[generation] = _clock.GetUtcNow();
    }

    private VersionedGenerationPolicy Policy(IGenerationRevocationLookup? lookup = null, int graceSeconds = 300) =>
        new(_store, lookup ?? _lookup, _clock, TimeSpan.FromSeconds(graceSeconds), NullLogger.Instance);

    [Fact]
    public void The_store_records_the_generation_each_switch_replaced_including_rollbacks()
    {
        Assert.Null(_store.LastSwitch());
        Publish("g1");
        Assert.Null(_store.LastSwitch()); // first activation replaces nothing

        _clock.Advance(TimeSpan.FromMinutes(1));
        Publish("g2");
        Assert.Equal(new GenerationSwitch("g1", "g2", T0.AddMinutes(1)), _store.LastSwitch());

        _clock.Advance(TimeSpan.FromMinutes(1));
        _store.Activate("g1"); // rollback: "previous" is g2, not the next name in sort order
        Assert.Equal(new GenerationSwitch("g2", "g1", T0.AddMinutes(2)), _store.LastSwitch());

        _store.Activate("g1"); // re-activating the live generation is not a switch
        Assert.Equal(new GenerationSwitch("g2", "g1", T0.AddMinutes(2)), _store.LastSwitch());

        // A second store over the same root (process restart) reads the same record.
        var reopened = new FilePublicationStore(Options.Create(new StorageOptions { Root = _root }), _clock);
        Assert.Equal(_store.LastSwitch(), reopened.LastSwitch());
    }

    [Fact]
    public async Task Current_and_just_replaced_generations_are_served_older_ones_are_not()
    {
        Publish("g1");
        _clock.Advance(TimeSpan.FromMinutes(1));
        Publish("g2");
        _clock.Advance(TimeSpan.FromMinutes(1));
        Publish("g3");
        var policy = Policy();

        var current = await policy.CheckAsync("g3", CancellationToken.None);
        Assert.True(current.Allowed);
        Assert.Equal(TimeSpan.FromSeconds(300), current.MaxAge);

        _clock.Advance(TimeSpan.FromSeconds(100));
        var previous = await policy.CheckAsync("g2", CancellationToken.None);
        Assert.True(previous.Allowed);
        Assert.Equal(TimeSpan.FromSeconds(200), previous.MaxAge); // never cached beyond the grace window

        Assert.False((await policy.CheckAsync("g1", CancellationToken.None)).Allowed); // still on disk, for rollback only
        Assert.True(_store.Exists("g1"));
        Assert.False((await policy.CheckAsync("nope", CancellationToken.None)).Allowed);

        _clock.Advance(TimeSpan.FromSeconds(200));
        Assert.False((await policy.CheckAsync("g2", CancellationToken.None)).Allowed); // grace over
        Assert.True((await policy.CheckAsync("g3", CancellationToken.None)).Allowed);
    }

    [Fact]
    public async Task A_generation_built_before_the_latest_takedown_is_never_served_again()
    {
        Publish("g1");
        _clock.Advance(TimeSpan.FromSeconds(30));
        _lookup.LatestRevocation = _clock.GetUtcNow(); // takedown recorded after g1 was built
        _clock.Advance(TimeSpan.FromSeconds(5));
        Publish("g2"); // the publication that applies it
        var policy = Policy();

        Assert.False((await policy.CheckAsync("g1", CancellationToken.None)).Allowed);
        Assert.True((await policy.CheckAsync("g2", CancellationToken.None)).Allowed);

        // A takedown recorded exactly when a generation started is treated as possibly included in it.
        _lookup.LatestRevocation = null;
        _clock.Advance(TimeSpan.FromSeconds(10));
        Publish("g3");
        _lookup.LatestRevocation = _lookup.Created["g2"];
        Assert.False((await Policy().CheckAsync("g2", CancellationToken.None)).Allowed);
    }

    [Fact]
    public async Task The_previous_generation_is_refused_when_it_cannot_be_checked()
    {
        Publish("g1");
        _clock.Advance(TimeSpan.FromSeconds(10));
        Publish("g2");

        Assert.False((await new VersionedGenerationPolicy(_store, null, _clock, TimeSpan.FromMinutes(5), NullLogger.Instance)
            .CheckAsync("g1", CancellationToken.None)).Allowed);

        _lookup.Fail = true;
        Assert.False((await Policy().CheckAsync("g1", CancellationToken.None)).Allowed);
        Assert.True((await Policy().CheckAsync("g2", CancellationToken.None)).Allowed); // current needs no lookup

        _lookup.Fail = false;
        _lookup.Created.Remove("g1"); // no publication row
        Assert.False((await Policy().CheckAsync("g1", CancellationToken.None)).Allowed);
    }

    [Fact]
    public async Task Revocation_lookups_are_reused_briefly_then_refreshed()
    {
        Publish("g1");
        _clock.Advance(TimeSpan.FromSeconds(10));
        Publish("g2");
        var policy = Policy();

        Assert.True((await policy.CheckAsync("g1", CancellationToken.None)).Allowed);
        Assert.True((await policy.CheckAsync("g1", CancellationToken.None)).Allowed);
        Assert.Equal(1, _lookup.Calls);

        _lookup.LatestRevocation = _clock.GetUtcNow(); // takedown recorded
        _clock.Advance(TimeSpan.FromSeconds(6));
        Assert.False((await policy.CheckAsync("g1", CancellationToken.None)).Allowed);
        Assert.Equal(2, _lookup.Calls);
    }

    [Fact]
    public void File_hashes_come_from_the_manifest_and_match_the_bytes()
    {
        Publish("g1", "{\"apps\":[1]}");
        _clock.Advance(TimeSpan.FromSeconds(10));
        Publish("g2", "{\"apps\":[1]}");
        _clock.Advance(TimeSpan.FromSeconds(10));
        Publish("g3", "{\"apps\":[2]}");
        var hashes = new GenerationFileHashes(_store, NullLogger<GenerationFileHashes>.Instance);

        string Hash(string gen, string file) => hashes.Sha256(gen, file, _store.Resolve(gen, file)!);
        static string Sha(string s) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(s)));

        Assert.Equal(Sha("{\"apps\":[1]}"), Hash("g1", "repo.json"));
        Assert.Equal(Hash("g1", "repo.json"), Hash("g2", "repo.json")); // identical bytes, identical tag
        Assert.Equal(Sha("{\"apps\":[2]}"), Hash("g3", "repo.json"));
        // manifest.json is not listed in itself: hashed from its bytes.
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(_store.Resolve("g3", "manifest.json")!))), Hash("g3", "manifest.json"));
    }

    [Fact]
    public void An_unreadable_manifest_falls_back_to_hashing_the_file()
    {
        using (var staging = _store.Begin("bad"))
        {
            staging.WriteFile("repo.json", s => s.Write("{}"u8));
            staging.WriteFile("manifest.json", s => s.Write("not json"u8));
            staging.Seal();
        }

        _store.Activate("bad");
        var hashes = new GenerationFileHashes(_store, NullLogger<GenerationFileHashes>.Instance);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData("{}"u8)), hashes.Sha256("bad", "repo.json", _store.Resolve("bad", "repo.json")!));
    }
}
