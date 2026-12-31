using IPAHub.Contracts.Admin;
using IPAHub.Infrastructure.Telegram;

namespace IPAHub.UnitTests.Telegram;

public class TelegramPaceTests
{
    private readonly TelegramPace _pace = new(TimeProvider.System);
    private readonly TelegramOptions _smart = new();

    private void Steps(int n)
    {
        for (var i = 0; i < n; i++) _pace.Done(_smart, waited: false);
    }

    [Fact]
    public void Smart_starts_at_three_seconds_and_goes_down_to_the_smallest_pause()
    {
        Assert.Equal(3, _pace.Seconds(_smart));
        Steps(TelegramPace.Calm - 1);
        Assert.Equal(3, _pace.Seconds(_smart));
        Steps(1);
        Assert.Equal(2.25, _pace.Seconds(_smart));
        Steps(200);
        Assert.Equal(1, _pace.Seconds(_smart));
        _smart.SmartMinSeconds = 5;
        Assert.Equal(5, _pace.Seconds(_smart));
    }

    [Fact]
    public void Smart_slows_down_when_asked_to_wait_and_is_slow_to_try_that_pace_again()
    {
        _pace.Done(_smart, waited: true);
        Assert.Equal(6, _pace.Seconds(_smart));
        Steps(2 * TelegramPace.Calm);
        Assert.Equal(3.375, _pace.Seconds(_smart));
        // The next step would be below the 3 seconds at which Telegram asked.
        Steps(TelegramPace.Calm * TelegramPace.Doubt - 1);
        Assert.Equal(3.375, _pace.Seconds(_smart));
        Steps(1);
        Assert.Equal(2.53125, _pace.Seconds(_smart));

        for (var i = 0; i < 20; i++) _pace.Done(_smart, waited: true);
        Assert.Equal(TelegramPace.Slowest, _pace.Seconds(_smart));
        Assert.Equal(21, _pace.Waits);
    }

    [Fact]
    public async Task Fixed_and_rapid_do_not_change()
    {
        var set = new TelegramOptions { Pace = TelegramPaces.Fixed, PauseSeconds = 7 };
        _pace.Done(set, waited: true);
        Assert.Equal(7, _pace.Seconds(set));
        Assert.Equal(1, _pace.Waits);
        var rapid = new TelegramOptions { Pace = TelegramPaces.Rapid };
        Assert.Equal(0, _pace.Seconds(rapid));
        Assert.False(await _pace.NextAsync(rapid, CancellationToken.None));
    }

    [Fact]
    public async Task A_short_wait_is_kept_and_counted_and_a_long_one_is_reported()
    {
        var (calls, waits) = (0, 0);
        Task<int> Call(int seconds) => ++calls == 1 ? throw new TL.RpcException(420, "FLOOD_WAIT_X", seconds) : Task.FromResult(7);
        Assert.Equal(7, await WTelegramGateway.CallAsync(() => Call(1), CancellationToken.None, () => waits++));
        Assert.Equal((2, 1), (calls, waits));

        calls = 0;
        var ex = await Assert.ThrowsAsync<TelegramException>(() => WTelegramGateway.CallAsync(() => Call(29), CancellationToken.None, () => waits++));
        Assert.Equal((TimeSpan.FromSeconds(30), 1, 1), (ex.RetryAfter, calls, waits));
    }
}
