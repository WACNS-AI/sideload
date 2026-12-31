using IPAHub.Contracts.Admin;

namespace IPAHub.Infrastructure.Telegram;

/// <summary>
/// The pause between two steps of the sync: a page of posts, a file that is read or a file that is copied
/// (<see cref="TelegramPaces"/>). Smart starts at <see cref="Start"/> seconds and doubles whenever Telegram asked the account to
/// wait, up to <see cref="Slowest"/>. After <see cref="Calm"/> steps without such a wait it takes a quarter off, down to the
/// smallest pause the settings allow; to go below the pause at which Telegram last asked it needs <see cref="Doubt"/> times as
/// many, so it settles just above the limit. Kept in memory: a restart begins again at the start.
/// </summary>
public sealed class TelegramPace(TimeProvider clock)
{
    public const double Start = 3;
    public const double Slowest = 120;
    public const int Calm = 20;
    public const int Doubt = 10;
    private readonly Lock _lock = new();
    private readonly Queue<DateTimeOffset> _waits = new();
    private double _seconds = Start;
    private double _limit;
    private int _calm;
    private DateTimeOffset _last;

    public double Seconds(TelegramOptions options)
    {
        if (options.Pace == TelegramPaces.Rapid) return 0;
        if (options.Pace == TelegramPaces.Fixed) return Math.Max(0, options.PauseSeconds);
        lock (_lock) return Math.Max(_seconds, options.SmartMinSeconds);
    }

    /// <summary>How often Telegram asked for a wait in the last 24 hours, since the last restart.</summary>
    public int Waits
    {
        get
        {
            lock (_lock)
            {
                while (_waits.TryPeek(out var at) && clock.GetUtcNow() - at > TimeSpan.FromHours(24)) _waits.Dequeue();
                return _waits.Count;
            }
        }
    }

    /// <summary>Waits until the next step may begin. True when that took any time.</summary>
    public async Task<bool> NextAsync(TelegramOptions options, CancellationToken ct)
    {
        TimeSpan left;
        lock (_lock) left = _last + TimeSpan.FromSeconds(Seconds(options)) - clock.GetUtcNow();
        if (left <= TimeSpan.Zero) return false;
        await Task.Delay(left, clock, ct);
        return true;
    }

    /// <summary>A step ended. <paramref name="waited"/>: Telegram asked for a wait on the way.</summary>
    public void Done(TelegramOptions options, bool waited)
    {
        lock (_lock)
        {
            _last = clock.GetUtcNow();
            if (waited)
            {
                _waits.Enqueue(_last);
                if (options.Pace != TelegramPaces.Smart) return;
                _limit = Math.Max(_seconds, options.SmartMinSeconds);
                (_calm, _seconds) = (0, Math.Min(Slowest, _limit * 2));
                return;
            }

            if (options.Pace != TelegramPaces.Smart) return;
            var next = Math.Max(options.SmartMinSeconds, _seconds * 0.75);
            if (++_calm < (next <= _limit ? Calm * Doubt : Calm)) return;
            (_calm, _seconds) = (0, next);
        }
    }
}
