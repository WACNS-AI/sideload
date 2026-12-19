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

    /* ---------- GetOrStaleAsync: readers do not wait for a newer computation once there is an answer ---------- */

    private static readonly TimeSpan MaxStale = TimeSpan.FromSeconds(600);

    [Fact]
    public async Task The_first_answer_is_waited_for_and_then_served_like_any_cached_one()
    {
        var cache = Cache();
        var gate = new TaskCompletionSource<string>();
        var first = cache.GetOrStaleAsync("facets", 1, () => gate.Task, MaxStale, CancellationToken.None);
        Assert.False(first.IsCompleted); // nothing to serve yet: the caller waits
        gate.SetResult("v1");
        Assert.Equal("v1", await first);

        var calls = 0;
        Assert.Equal("v1", await cache.GetOrStaleAsync("facets", 1, () => Task.FromResult("v" + ++calls), MaxStale, CancellationToken.None));
        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task A_new_revision_serves_the_previous_answer_at_once_and_computes_the_next_one_in_the_background()
    {
        var cache = Cache();
        Assert.Equal("v1", await cache.GetOrStaleAsync("facets", 1, () => Task.FromResult("v1"), MaxStale, CancellationToken.None));

        var gate = new TaskCompletionSource<string>();
        var calls = 0;
        Task<string> Slow() { calls++; return gate.Task; }

        // The catalog changed: the reader gets the previous answer without waiting for the slow computation.
        var served = cache.GetOrStaleAsync("facets", 2, Slow, MaxStale, CancellationToken.None);
        Assert.True(served.IsCompletedSuccessfully);
        Assert.Equal("v1", await served);
        Assert.Equal(1, calls);

        // Readers that arrive while it runs get the same answer and start nothing, also when the revision has moved
        // again: computations never stack up behind a revision that changes faster than one of them takes.
        Assert.Equal("v1", await cache.GetOrStaleAsync("facets", 2, Slow, MaxStale, CancellationToken.None));
        Assert.Equal("v1", await cache.GetOrStaleAsync("facets", 3, Slow, MaxStale, CancellationToken.None));
        Assert.Equal(1, calls);

        gate.SetResult("v2");
        Assert.Equal("v2", await cache.GetOrStaleAsync("facets", 2, Slow, MaxStale, CancellationToken.None));
        Assert.Equal(1, calls);

        // The revision that moved meanwhile is computed next, again behind the answer that is there.
        var third = cache.GetOrStaleAsync("facets", 3, () => Task.FromResult("v3"), MaxStale, CancellationToken.None);
        Assert.Equal("v2", await third);
        Assert.Equal("v3", await cache.GetOrStaleAsync("facets", 3, Slow, MaxStale, CancellationToken.None));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task An_expired_answer_is_refreshed_behind_itself_but_one_older_than_the_limit_is_waited_for()
    {
        var cache = Cache(seconds: 60);
        var calls = 0;
        Task<string> Factory() => Task.FromResult("v" + ++calls);
        Assert.Equal("v1", await cache.GetOrStaleAsync("facets", 1, Factory, MaxStale, CancellationToken.None));

        // The TTL passed at the same revision (a listing's grace period can end without a revision change).
        _clock.Advance(TimeSpan.FromSeconds(61));
        Assert.Equal("v1", await cache.GetOrStaleAsync("facets", 1, Factory, MaxStale, CancellationToken.None));
        Assert.Equal("v2", await cache.GetOrStaleAsync("facets", 1, Factory, MaxStale, CancellationToken.None));

        // Nobody asked for longer than the limit: the kept answer is too old to show, so the caller waits.
        _clock.Advance(TimeSpan.FromSeconds(601));
        var gate = new TaskCompletionSource<string>();
        var waited = cache.GetOrStaleAsync("facets", 1, () => gate.Task, MaxStale, CancellationToken.None);
        Assert.False(waited.IsCompleted);
        gate.SetResult("v3");
        Assert.Equal("v3", await waited);
    }

    [Fact]
    public async Task A_failed_background_computation_keeps_the_previous_answer_and_the_next_reader_starts_another()
    {
        var cache = Cache();
        Assert.Equal("v1", await cache.GetOrStaleAsync("facets", 1, () => Task.FromResult("v1"), MaxStale, CancellationToken.None));

        var calls = 0;
        Task<string> Flaky() => ++calls == 1 ? Task.FromException<string>(new InvalidOperationException("db down")) : Task.FromResult("v2");
        Assert.Equal("v1", await cache.GetOrStaleAsync("facets", 2, Flaky, MaxStale, CancellationToken.None)); // fails behind the reader
        Assert.Equal("v1", await cache.GetOrStaleAsync("facets", 2, Flaky, MaxStale, CancellationToken.None)); // starts the next one
        Assert.Equal("v2", await cache.GetOrStaleAsync("facets", 2, Flaky, MaxStale, CancellationToken.None));
        Assert.Equal(2, calls);

        // With no answer to fall back on, the error reaches the caller, as with GetAsync.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Cache().GetOrStaleAsync("facets", 1, () => Task.FromException<string>(new InvalidOperationException("db down")), MaxStale, CancellationToken.None));
    }

    [Theory]
    [InlineData(60, 0)]  // no stale answers wanted: read-your-writes
    [InlineData(0, 600)] // cache disabled
    public async Task Without_a_stale_limit_or_a_cache_every_reader_waits_for_the_current_answer(int cacheSeconds, int maxStaleSeconds)
    {
        var cache = Cache(seconds: cacheSeconds);
        var maxStale = TimeSpan.FromSeconds(maxStaleSeconds);
        Assert.Equal("v1", await cache.GetOrStaleAsync("facets", 1, () => Task.FromResult("v1"), maxStale, CancellationToken.None));

        var gate = new TaskCompletionSource<string>();
        var next = cache.GetOrStaleAsync("facets", 2, () => gate.Task, maxStale, CancellationToken.None);
        Assert.False(next.IsCompleted);
        gate.SetResult("v2");
        Assert.Equal("v2", await next);
    }
}
