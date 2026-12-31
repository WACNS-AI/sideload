using IPAHub.Contracts.Admin;
using IPAHub.Infrastructure.Telegram;

namespace IPAHub.UnitTests.Telegram;

public class TelegramPaceTests
{
    private const int Calm = 20;
    private readonly Clock _clock = new();
    private readonly TelegramPace _pace;
    private readonly TelegramOptions _smart = new() { RestAfterWaits = 0, MaxReadsPerDay = 0 };

    public TelegramPaceTests() => _pace = new TelegramPace(_clock);

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 12, 31, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private void Steps(int n)
    {
        for (var i = 0; i < n; i++) _pace.Done(_smart, 0);
    }

    [Fact]
    public void Smart_starts_at_three_seconds_and_goes_down_to_the_smallest_pause()
    {
        Assert.Equal(3, _pace.Seconds(_smart));
        Steps(Calm - 1);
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
        _smart.SmartRemember = false;
        _pace.Done(_smart, 1);
        Assert.Equal(6, _pace.Seconds(_smart));
        Steps(2 * Calm);
        Assert.Equal(3.375, _pace.Seconds(_smart));
        // The next step would be below the 3 seconds at which Telegram asked.
        Steps(Calm * TelegramPace.Doubt - 1);
        Assert.Equal(3.375, _pace.Seconds(_smart));
        Steps(1);
        Assert.Equal(2.53125, _pace.Seconds(_smart));

        for (var i = 0; i < 20; i++) _pace.Done(_smart, 1);
        Assert.Equal(_smart.SmartMaxSeconds, _pace.Seconds(_smart));
        Assert.Equal(21, _pace.Waits);
    }

    [Fact]
    public async Task Fixed_and_rapid_do_not_change()
    {
        var set = new TelegramOptions { Pace = TelegramPaces.Fixed, PauseSeconds = 7 };
        _pace.Done(set, 1);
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

    [Fact]
    public void Smart_stays_above_the_pause_that_led_to_a_wait_also_after_a_restart_until_it_is_old()
    {
        _pace.Done(_smart, 1);
        // A second wait right after says nothing about the slower pace.
        _pace.Done(_smart, 1);
        Assert.Equal((12, 3.75), (_pace.Seconds(_smart), _pace.SafeSeconds(_smart)));
        Steps(50 * Calm);
        Assert.Equal(3.75, _pace.Seconds(_smart));

        var next = new TelegramPace(_clock);
        next.Restore(System.Text.Json.JsonSerializer.Deserialize<TelegramPaceState>(System.Text.Json.JsonSerializer.Serialize(_pace.State)));
        Assert.Equal((3.75, 2), (next.Seconds(_smart), next.Waits));

        // A wait at the safe pause makes that one unsafe.
        next.Done(_smart, 1);
        Assert.Equal(3.75 * 1.25, next.SafeSeconds(_smart));

        _clock.Now += TimeSpan.FromDays(8);
        Assert.Null(_pace.SafeSeconds(_smart));
        Steps(50 * Calm);
        Assert.Equal(1, _pace.Seconds(_smart));
    }

    [Fact]
    public void The_numbers_of_smart_are_settings()
    {
        var o = new TelegramOptions { SmartStartSeconds = 10, SmartCalmSteps = 2, SmartFasterPercent = 50, SmartSlowerPercent = 50, SmartMaxSeconds = 12, SmartMarginPercent = 0 };
        Assert.Equal(10, _pace.Seconds(o));
        _pace.Done(o, 0);
        _pace.Done(o, 0);
        Assert.Equal(5, _pace.Seconds(o));
        _pace.Done(o, 1);
        Assert.Equal((7.5, 5), (_pace.Seconds(o), _pace.SafeSeconds(o)));
        for (var i = 0; i < 5; i++) _pace.Done(o, 1);
        Assert.Equal(12, _pace.Seconds(o));
    }

    [Fact]
    public void A_day_has_a_most_number_of_steps_and_the_last_part_is_for_new_posts()
    {
        var o = new TelegramOptions { MaxReadsPerDay = 20, MaxCopiesPerDay = 1 };
        for (var i = 0; i < 18; i++) _pace.Done(o, 0);
        Assert.Equal((false, true, true), (_pace.MayRead(o), _pace.MayRead(o, newPosts: true), _pace.MayCopy(o)));
        _pace.Done(o, 0);
        _pace.Done(o, 0);
        _pace.Done(o, 0, copy: true);
        Assert.Equal((false, false, (20, 1)), (_pace.MayRead(o, newPosts: true), _pace.MayCopy(o), _pace.Today));
        Assert.True(_pace.MayRead(new TelegramOptions { MaxReadsPerDay = 0 }));

        _clock.Now += TimeSpan.FromHours(12);
        Assert.Equal((true, true, (0, 0)), (_pace.MayRead(o), _pace.MayCopy(o), _pace.Today));
    }

    [Theory]
    [InlineData(TelegramPaces.Smart)]
    [InlineData(TelegramPaces.Rapid)]
    public void Several_waits_in_a_short_time_lead_to_a_rest(string speed)
    {
        var o = new TelegramOptions { Pace = speed };
        _pace.Waited(o);
        _clock.Now += TimeSpan.FromMinutes(31);
        _pace.Waited(o);
        _pace.Waited(o);
        Assert.Null(_pace.RestUntil(o));
        _pace.Waited(o);
        Assert.Equal(_clock.Now.AddHours(6), _pace.RestUntil(o));
        Assert.Equal((false, false), (_pace.MayRead(o, newPosts: true), _pace.MayCopy(o)));
        Assert.Null(_pace.RestUntil(new TelegramOptions { RestAfterWaits = 0 }));

        // Ended early: the waits before do not count again.
        _clock.Now += TimeSpan.FromMinutes(1);
        _pace.Resume();
        Assert.True(_pace.MayRead(o));
        _clock.Now += TimeSpan.FromMinutes(1);
        _pace.Waited(o);
        _clock.Now += TimeSpan.FromMinutes(1);
        _pace.Waited(o);
        Assert.True(_pace.MayRead(o));
        _pace.Waited(o);
        Assert.False(_pace.MayRead(o));
        _clock.Now += TimeSpan.FromHours(6);
        Assert.True(_pace.MayRead(o));
    }

    [Fact]
    public void Every_wait_of_one_step_counts()
    {
        var o = new TelegramOptions();
        _pace.Done(o, 3);
        Assert.Equal((3, 6, false), (_pace.Waits, _pace.Seconds(o), _pace.MayRead(o)));
    }
}
