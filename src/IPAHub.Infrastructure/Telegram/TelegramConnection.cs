using Dapper;
using IPAHub.Infrastructure.Persistence;
using Microsoft.Extensions.Logging;

namespace IPAHub.Infrastructure.Telegram;

/// <summary>What the account's last use ended with, for the admin page. Kept in memory.</summary>
public sealed record TelegramProblem(string Message, DateTimeOffset At, DateTimeOffset PausedUntil, string AccountRevision, bool IsWait);

/// <summary>
/// The one connection to Telegram, shared by the sync and all downloads: opened when it is needed, closed after
/// <see cref="IdleLimit"/> without use, and replaced when another account signs in. After a problem with the account nobody
/// connects until the pause is over, so that visitors cannot make Sideload hammer Telegram.
/// </summary>
public sealed class TelegramConnection(Db db, ITelegramGateway gateway, IntegrationSecretStore secrets, TimeProvider clock, ILogger<TelegramConnection> log) : IAsyncDisposable
{
    public static readonly TimeSpan IdleLimit = TimeSpan.FromMinutes(10);

    private sealed class Shared(ITelegramReader reader, TelegramAccount account, string revision)
    {
        public ITelegramReader Reader { get; } = reader;
        public TelegramAccount Account { get; } = account;
        public string Revision { get; } = revision;
        public int Users { get; set; }
        public DateTimeOffset LastUsed { get; set; }
        /// <summary>Closed by its last user; new users get another connection.</summary>
        public bool Retired { get; set; }
    }

    private readonly SemaphoreSlim _gate = new(1, 1);
    private Shared? _shared;
    private volatile TelegramProblem? _problem;

    /// <summary>The problem that keeps Sideload from using this account, or null.</summary>
    public TelegramProblem? ProblemOf(string? accountRevision) => _problem is { } p && p.AccountRevision == accountRevision ? p : null;

    /// <exception cref="TelegramException">No account, a pause, or Telegram did not accept the connection.</exception>
    public async Task<Lease> UseAsync(CancellationToken ct)
    {
        var stored = await secrets.GetAsync<TelegramAccount>(IntegrationSecretStore.Telegram, ct);
        if (stored?.Value is not { } account) throw new TelegramException("telegram_no_account", "No Telegram account is signed in.");
        await _gate.WaitAsync(ct);
        try
        {
            var now = clock.GetUtcNow();
            if (ProblemOf(stored.Revision) is { } p && p.PausedUntil > now) throw new TelegramException("telegram_paused", p.Message, retryAfter: p.PausedUntil - now);
            if (_shared is { } old && old.Revision != stored.Revision) await RetireAsync(old);
            if (_shared is null)
            {
                try
                {
                    var reader = await gateway.OpenAsync(account, ct);
                    var current = account with { Phone = reader.Phone ?? account.Phone };
                    _shared = new Shared(reader, current, stored.Revision);
                    if (current.Phone != account.Phone) await secrets.ReplaceAsync(IntegrationSecretStore.Telegram, stored.Revision, current, ct);
                    _problem = null;
                }
                catch (TelegramException ex)
                {
                    SetProblem(ex, stored.Revision);
                    throw;
                }
            }

            _shared.Users++;
            _shared.LastUsed = now;
            return new Lease(this, _shared.Reader, _shared.Account, _shared);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Closes the connection when nobody used it for a while.</summary>
    public async Task CloseIdleAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_shared is { Users: 0 } s && clock.GetUtcNow() - s.LastUsed >= IdleLimit) await RetireAsync(s);
        }
        finally
        {
            _gate.Release();
        }
    }

    private void SetProblem(TelegramException ex, string revision)
    {
        var now = clock.GetUtcNow();
        var pause = ex.SignedOut ? TimeSpan.FromHours(6) : ex.RetryAfter ?? TimeSpan.FromMinutes(5);
        _problem = new TelegramProblem(ex.Message, now, now + pause, revision, ex.RetryAfter is not null);
        log.LogWarning("Telegram is paused until {Until:o}: {Code}", now + pause, ex.Code);
    }

    /// <summary>Call with the gate held.</summary>
    private async Task RetireAsync(Shared s)
    {
        s.Retired = true;
        if (_shared == s) _shared = null;
        if (s.Users == 0) await CloseAsync(s);
    }

    private async Task CloseAsync(Shared s)
    {
        try
        {
            await secrets.ReplaceAsync(IntegrationSecretStore.Telegram, s.Revision, s.Account with { Session = s.Reader.Session }, CancellationToken.None);
        }
        finally
        {
            await s.Reader.DisposeAsync();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (_shared is { } s)
            {
                _shared = null;
                await CloseAsync(s);
            }
        }
        catch (Exception ex) when (ex is System.Data.Common.DbException or InvalidOperationException)
        {
            // Shutting down without the database: the session saved before still works.
            log.LogInformation("The Telegram session was not saved: {Error}", ex.GetType().Name);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>One user of the connection.</summary>
    public sealed class Lease : IAsyncDisposable
    {
        private readonly TelegramConnection _owner;
        private readonly Shared _shared;
        private int _done;

        internal Lease(TelegramConnection owner, ITelegramReader reader, TelegramAccount account, object shared) =>
            (_owner, Reader, Account, _shared) = (owner, reader, account, (Shared)shared);

        public ITelegramReader Reader { get; }
        public TelegramAccount Account { get; }

        /// <summary>Reports a problem with the account or the connection: the connection is given up and nobody uses the
        /// account until the pause is over.</summary>
        public async Task ReportAsync(TelegramException ex)
        {
            await _owner._gate.WaitAsync();
            try
            {
                // Several reads of one connection can fail together.
                if (_shared.Retired) return;
                _owner.SetProblem(ex, _shared.Revision);
                await _owner.RetireAsync(_shared);
            }
            finally
            {
                _owner._gate.Release();
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _done, 1) == 1) return;
            await _owner._gate.WaitAsync();
            try
            {
                _shared.Users--;
                _shared.LastUsed = _owner.Now();
                if (_shared is { Retired: true, Users: 0 }) await _owner.CloseAsync(_shared);
            }
            finally
            {
                _owner._gate.Release();
            }
        }
    }

    private DateTimeOffset Now() => clock.GetUtcNow();

    // ------------------------------------------------------------------ the storage channel

    public async Task<TelegramStorage?> StorageAsync(CancellationToken ct) => (await secrets.GetAsync<TelegramStorage>(IntegrationSecretStore.Storage, ct))?.Value;

    /// <summary>The account's storage channel, created when it has none or it was deleted. Files kept in another one can no
    /// longer be read, so they count as not copied from then on; their sources are returned.</summary>
    public async Task<(TelegramStorage Storage, IReadOnlyList<long> Lost)> EnsureStorageAsync(Lease lease, CancellationToken ct)
    {
        var known = await StorageAsync(ct);
        if (known is not null && known.UserId == lease.Account.UserId && await lease.Reader.StorageExistsAsync(known, ct)) return (known, []);
        var created = await lease.Reader.CreateStorageAsync(ct);
        return await db.InTransactionAsync(async (c, tx) =>
        {
            await secrets.SetAsync(c, tx, IntegrationSecretStore.Storage, created, clock.GetUtcNow(), ct);
            var lost = (await c.QueryAsync<long>(new CommandDefinition("SELECT DISTINCT SourceId FROM TelegramFiles WHERE StorageMessageId IS NOT NULL", transaction: tx, cancellationToken: ct))).ToList();
            await c.ExecuteAsync(new CommandDefinition("UPDATE TelegramFiles SET StorageMessageId = NULL WHERE StorageMessageId IS NOT NULL", transaction: tx, cancellationToken: ct));
            return (created, (IReadOnlyList<long>)lost);
        }, ct);
    }
}
