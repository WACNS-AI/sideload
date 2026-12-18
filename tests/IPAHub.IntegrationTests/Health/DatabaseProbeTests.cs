using System.Reflection;
using System.Runtime.CompilerServices;
using IPAHub.Host.Health;
using Microsoft.Extensions.Time.Testing;

namespace IPAHub.IntegrationTests.Health;

/// <summary>The shared database check of /health/ready: one consistent result per <see cref="DatabaseProbe.CacheFor"/>.</summary>
public sealed class DatabaseProbeTests
{
    [Fact]
    public void The_cached_result_is_one_immutable_reference_published_volatile()
    {
        // A nullable (bool, DateTimeOffset) value is ~24 bytes and is written non-atomically: a reader outside the gate
        // could see the new time with the old state. The cache must be a single reference to an immutable result.
        var fields = typeof(DatabaseProbe).GetFields(BindingFlags.Instance | BindingFlags.NonPublic)
            .Where(f => f.FieldType != typeof(SemaphoreSlim) && f.FieldType != typeof(TimeProvider)
                        && !typeof(Delegate).IsAssignableFrom(f.FieldType))
            .ToList();
        var cache = Assert.Single(fields);
        Assert.False(cache.FieldType.IsValueType, $"{cache.Name} is a {cache.FieldType}");
        Assert.Contains(typeof(IsVolatile), cache.GetRequiredCustomModifiers());
        foreach (var property in cache.FieldType.GetProperties(BindingFlags.Instance | BindingFlags.Public))
            Assert.True(property.SetMethod is null || property.SetMethod.ReturnParameter.GetRequiredCustomModifiers().Contains(typeof(IsExternalInit)),
                $"{property.Name} can be changed after construction");
    }

    [Fact]
    public async Task One_check_is_shared_for_the_cache_period_then_the_database_is_checked_again()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero));
        var checks = 0;
        var up = true;
        using var probe = new DatabaseProbe(_ =>
        {
            checks++;
            return Task.FromResult(up);
        }, clock);

        Assert.True(await probe.IsUpAsync(CancellationToken.None));
        up = false;
        clock.Advance(DatabaseProbe.CacheFor - TimeSpan.FromMilliseconds(1));
        Assert.True(await probe.IsUpAsync(CancellationToken.None));
        Assert.Equal(1, checks);

        // Past the cache period: checked again, and the new state and its time are read together.
        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.False(await probe.IsUpAsync(CancellationToken.None));
        Assert.Equal(2, checks);
        up = true;
        Assert.False(await probe.IsUpAsync(CancellationToken.None));
        Assert.Equal(2, checks);
    }

    [Fact]
    public async Task Concurrent_requests_wait_for_one_check()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero));
        var checks = 0;
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var probe = new DatabaseProbe(_ =>
        {
            Interlocked.Increment(ref checks);
            return release.Task;
        }, clock);

        var waiting = Enumerable.Range(0, 20).Select(_ => probe.IsUpAsync(CancellationToken.None)).ToList();
        release.SetResult(false);
        Assert.All(await Task.WhenAll(waiting), Assert.False);
        Assert.Equal(1, checks);
    }
}
