using IPAHub.Contracts.Admin;

namespace IPAHub.Infrastructure.Telegram;

/// <summary>What <see cref="TelegramPace"/> knows, as it is stored. <c>Limit</c>: the pause at which Telegram last asked for a wait.</summary>
public sealed record TelegramPaceState(double Seconds, double Limit, DateTimeOffset? LimitAt, int Calm, int SinceWait, DateOnly Day, int Reads, int Copies,
    IReadOnlyList<DateTimeOffset> Waits, DateTimeOffset? RestUntil);

/// <summary>
/// Protects the account from Telegram's limits, which Telegram does not publish. The pause between two steps (a page of posts, a file
/// read or a file copied) is set by <see cref="TelegramOptions.Pace"/>: with Smart it shrinks while Telegram does not mind and grows when
/// it asks to wait, and stays above the pause that led to a wait. A day has a most number of steps, and several waits in a short time
/// lead to a rest of hours. One for the account; <see cref="TelegramStore"/> keeps it over a restart.
/// </summary>
public sealed class TelegramPace(TimeProvider clock)
{
    /// <summary>Without a memory (<see cref="TelegramOptions.SmartRemember"/>): how many times longer Smart hesitates before it goes below the pause that led to a wait.</summary>
    public const int Doubt = 10;
    /// <summary>The part of a day's reading steps, one in this many, that only the look for new posts may use.</summary>
    public const int Reserve = 10;
    private const int WaitsKept = 500;
    private readonly Lock _lock = new();
    private readonly Queue<DateTimeOffset> _waits = new();
    private double _seconds; // 0: not started
    private double _limit;
    private DateTimeOffset? _limitAt;
    private int _calm;
    private int _sinceWait;
    private DateOnly _day;
    private int _reads;
    private int _copies;
    private DateTimeOffset? _restUntil;
    private DateTimeOffset _last;

    public bool Loaded { get; private set; }

    public double Seconds(TelegramOptions options)
    {
        if (options.Pace == TelegramPaces.Rapid) return 0;
        if (options.Pace == TelegramPaces.Fixed) return Math.Max(0, options.PauseSeconds);
        lock (_lock) return Clamp(options, _seconds > 0 ? _seconds : options.SmartStartSeconds);
    }

    /// <summary>The pause Smart stays at or above since Telegram asked to wait, or null.</summary>
    public double? SafeSeconds(TelegramOptions options)
    {
        lock (_lock) return options.Pace == TelegramPaces.Smart ? Safe(options) : null;
    }

    private double? Safe(TelegramOptions o) =>
        o.SmartRemember && _limitAt is { } at && (o.SmartForgetDays <= 0 || clock.GetUtcNow() - at < TimeSpan.FromDays(o.SmartForgetDays))
            ? Math.Min(o.SmartMaxSeconds, _limit * (1 + Math.Max(0, o.SmartMarginPercent) / 100d)) : null;

    private double Clamp(TelegramOptions o, double seconds) =>
        Math.Max(Math.Max(o.SmartMinSeconds, Safe(o) ?? 0), Math.Min(o.SmartMaxSeconds, seconds));

    /// <summary>How often Telegram asked for a wait in the last 24 hours.</summary>
    public int Waits
    {
        get
        {
            lock (_lock)
            {
                Forget();
                return _waits.Count;
            }
        }
    }

    private void Forget()
    {
        while (_waits.TryPeek(out var at) && (_waits.Count > WaitsKept || clock.GetUtcNow() - at > TimeSpan.FromHours(24))) _waits.Dequeue();
    }

    /// <summary>The end of the rest that is under way, or null.</summary>
    public DateTimeOffset? RestUntil(TelegramOptions options)
    {
        lock (_lock) return options.RestAfterWaits > 0 && _restUntil is { } until && until > clock.GetUtcNow() ? until : null;
    }

    /// <summary>The steps of today (UTC).</summary>
    public (int Reads, int Copies) Today
    {
        get
        {
            lock (_lock) return _day == Date() ? (_reads, _copies) : (0, 0);
        }
    }

    private DateOnly Date() => DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);

    /// <summary>False during a rest or when today's steps are used up. The last part of them is for <paramref name="newPosts"/>, so that a
    /// big channel does not stop the updates of the others.</summary>
    public bool MayRead(TelegramOptions options, bool newPosts = false) => RestUntil(options) is null
        && (options.MaxReadsPerDay <= 0 || Today.Reads < options.MaxReadsPerDay - (newPosts ? 0 : options.MaxReadsPerDay / Reserve));

    public bool MayCopy(TelegramOptions options) => RestUntil(options) is null && (options.MaxCopiesPerDay <= 0 || Today.Copies < options.MaxCopiesPerDay);

    /// <summary>Waits until the next step may begin. True when that took any time.</summary>
    public async Task<bool> NextAsync(TelegramOptions options, CancellationToken ct)
    {
        TimeSpan left;
        lock (_lock) left = _last + TimeSpan.FromSeconds(Seconds(options)) - clock.GetUtcNow();
        if (left <= TimeSpan.Zero) return false;
        await Task.Delay(left, clock, ct);
        return true;
    }

    /// <summary>A step ended. <paramref name="waits"/>: how often Telegram asked for a wait on the way.</summary>
    public void Done(TelegramOptions options, int waits, bool copy = false)
    {
        lock (_lock)
        {
            if (_day != Date()) (_day, _reads, _copies) = (Date(), 0, 0);
            if (copy) _copies++;
            else _reads++;
            if (waits > 0)
            {
                Waited(options, waits);
                return;
            }

            _last = clock.GetUtcNow();
            _sinceWait++;
            if (options.Pace != TelegramPaces.Smart) return;
            var now = Seconds(options);
            var next = Clamp(options, now * (1 - Math.Clamp(options.SmartFasterPercent, 0, 90) / 100d));
            if (++_calm < Math.Max(1, options.SmartCalmSteps) * (!options.SmartRemember && next <= _limit ? Doubt : 1)) return;
            (_calm, _seconds) = (0, next);
        }
    }

    /// <summary>Telegram asked for a wait, or for several in one step, which slow Smart down once.</summary>
    public void Waited(TelegramOptions options, int waits = 1)
    {
        lock (_lock)
        {
            var at = _last = clock.GetUtcNow();
            for (var i = 0; i < waits; i++) _waits.Enqueue(at);
            Forget();
            if (options.Pace == TelegramPaces.Smart)
            {
                var now = Seconds(options);
                // Another wait soon after the last one still comes from the pace before it, and says nothing about the slower one.
                if (_limitAt is null || _sinceWait >= options.SmartCalmSteps) _limit = now;
                _limitAt = at;
                _seconds = Math.Min(options.SmartMaxSeconds, now * (1 + Math.Max(0, options.SmartSlowerPercent) / 100d));
            }

            (_calm, _sinceWait) = (0, 0);
            var from = at - TimeSpan.FromMinutes(options.RestWindowMinutes);
            if (options.RestAfterWaits > 0 && RestUntil(options) is null && _waits.Count(w => w > from && !(w <= _restUntil)) >= options.RestAfterWaits)
                _restUntil = at + TimeSpan.FromHours(options.RestHours);
        }
    }

    /// <summary>Ends the rest. The waits before it no longer lead to another one.</summary>
    public void Resume()
    {
        lock (_lock) _restUntil = clock.GetUtcNow();
    }

    /// <summary>For another account: nothing is known about it.</summary>
    public void Reset() => Restore(null);

    public TelegramPaceState State
    {
        get
        {
            lock (_lock) return new TelegramPaceState(_seconds, _limit, _limitAt, _calm, _sinceWait, _day, _reads, _copies, _waits.ToList(), _restUntil);
        }
    }

    public void Restore(TelegramPaceState? s)
    {
        lock (_lock)
        {
            Loaded = true;
            _waits.Clear();
            foreach (var at in s?.Waits ?? []) _waits.Enqueue(at);
            (_seconds, _limit, _limitAt, _calm, _sinceWait, _day, _reads, _copies, _restUntil) = s is null ? (0, 0, null, 0, 0, default, 0, 0, null)
                : (s.Seconds, s.Limit, s.LimitAt, s.Calm, s.SinceWait, s.Day, s.Reads, s.Copies, s.RestUntil);
        }
    }
}
