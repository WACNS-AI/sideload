using IPAHub.Infrastructure.ReadModels;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace IPAHub.UnitTests.ReadModels;

public class ReadModelCacheTests
{
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero));

    private ReadModelCache Cache(int seconds = 60, int max = 512) =>
        new(Options.Create(new ReadModelOptions { CacheSeconds = seconds, CacheMaxEntries = max }), _clock);

    [Fact]
    public async Task Same_revision_is_computed_once_and_a_new_revision_recomputes()
    {
        var cache = Cache();
        var calls = 0;
        Task<string> Factory() => Task.FromResult("v" + ++calls);

        Assert.Equal("v1", await cache.GetAsync("stats", 7, Factory, CancellationToken.None));
        Assert.Equal("v1", await cache.GetAsync("stats", 7, Factory, CancellationToken.None));
        Assert.Equal("v2", await cache.GetAsync("stats", 8, Factory, CancellationToken.None));
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task Entries_expire_after_the_ttl_even_at_the_same_revision()
    {
        var cache = Cache(seconds: 60);
        var calls = 0;
        Task<string> Factory() => Task.FromResult("v" + ++calls);

        await cache.GetAsync("tags", 1, Factory, CancellationToken.None);
        _clock.Advance(TimeSpan.FromSeconds(59));
        Assert.Equal("v1", await cache.GetAsync("tags", 1, Factory, CancellationToken.None));
        _clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal("v2", await cache.GetAsync("tags", 1, Factory, CancellationToken.None));
    }

    [Fact]
    public async Task Concurrent_misses_share_one_computation()
    {
        var cache = Cache();
        var calls = 0;
        var gate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<string> Factory()
        {
            Interlocked.Increment(ref calls);
            return gate.Task;
        }

        var waiting = Enumerable.Range(0, 20).Select(_ => cache.GetAsync("categories", 3, Factory, CancellationToken.None)).ToList();
        gate.SetResult("shared");
        var results = await Task.WhenAll(waiting);
        Assert.All(results, r => Assert.Equal("shared", r));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task A_failed_computation_is_not_cached()
    {
        var cache = Cache();
        var calls = 0;
        Task<string> Factory() => ++calls == 1 ? Task.FromException<string>(new InvalidOperationException("db down")) : Task.FromResult("ok");

        await Assert.ThrowsAsync<InvalidOperationException>(() => cache.GetAsync("stats", 1, Factory, CancellationToken.None));
        Assert.Equal("ok", await cache.GetAsync("stats", 1, Factory, CancellationToken.None));
    }

    [Fact]
    public async Task Disabled_cache_always_computes()
    {
        var cache = Cache(seconds: 0);
        var calls = 0;
        Task<string> Factory() => Task.FromResult("v" + ++calls);
        await cache.GetAsync("stats", 1, Factory, CancellationToken.None);
        await cache.GetAsync("stats", 1, Factory, CancellationToken.None);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task The_number_of_entries_is_bounded()
    {
        var cache = Cache(max: 10);
        for (var i = 0; i < 50; i++)
        {
            _clock.Advance(TimeSpan.FromMilliseconds(1));
            await cache.GetAsync("k" + i, 1, () => Task.FromResult("v"), CancellationToken.None);
        }

        Assert.True(cache.Count <= 10, $"{cache.Count} entries");
    }
}
