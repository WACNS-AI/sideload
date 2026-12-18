using Dapper;
using IPAHub.Application.Ports;
using IPAHub.Host.Shared;
using IPAHub.Infrastructure.Persistence;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace IPAHub.Host.Health;

/// <summary>/health/live (process up) and /health/ready (database reachable, publication present, running commit).
/// Minimal public details (spec §12). /health/ready is internet-facing through the tunnel, so it is rate-limited per
/// client network (<see cref="RateLimits.Probe"/>) and its database check is shared for <see cref="DatabaseProbe.CacheFor"/>.</summary>
public static class HealthEndpoints
{
    /// <summary>Environment variable (set by the Docker image from the GIT_SHA build argument) naming the commit the
    /// running build came from.</summary>
    public const string CommitKey = "APP_COMMIT";

    /// <summary>The running commit from <see cref="CommitKey"/> (environment variables are a configuration source), or
    /// null when it is not set. Never invented.</summary>
    public static string? RunningCommit(IConfiguration config) =>
        config[CommitKey]?.Trim() is { Length: > 0 } commit ? commit : null;

    public static IServiceCollection AddHealthEndpoints(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<DatabaseProbe>();
        return services;
    }

    public static IEndpointRouteBuilder MapHealthEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/health/live", () => Results.Ok(new { status = "ok" })).ExcludeFromDescription();
        app.MapGet("/health/ready", async (DatabaseProbe probe, IPublicationStore store, IConfiguration config, CancellationToken ct) =>
        {
            var dbOk = await probe.IsUpAsync(ct);
            var published = store.CurrentGeneration() is not null;
            var body = new
            {
                status = dbOk ? "ok" : "degraded",
                db = dbOk ? "ok" : "down",
                publication = published ? "ok" : "none",
                commit = RunningCommit(config),
            };
            return dbOk ? Results.Ok(body) : Results.Json(body, statusCode: 503);
        }).RequireRateLimiting(RateLimits.Probe).ExcludeFromDescription();
        return app;
    }
}

/// <summary>
/// The database check of /health/ready: open a pooled connection and run SELECT 1 within 3 s. One result is shared by
/// every request for <see cref="CacheFor"/>, and concurrent requests wait for one check instead of each taking a pool
/// connection, so a flood of readiness probes cannot compete with real traffic for the pool.
/// <para>The shared result is an immutable <see cref="Probe"/> published through a volatile reference: readers outside the
/// gate always see a state and the time it was checked from the same check, never a torn mix of two.</para>
/// </summary>
public sealed class DatabaseProbe : IDisposable
{
    public static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(3);

    private readonly Func<CancellationToken, Task<bool>> _check;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile Probe? _last;

    public DatabaseProbe(Db db, TimeProvider clock)
        : this(ct => CheckAsync(db, ct), clock)
    {
    }

    /// <summary>With the check itself given (tests).</summary>
    internal DatabaseProbe(Func<CancellationToken, Task<bool>> check, TimeProvider clock)
    {
        _check = check;
        _clock = clock;
    }

    public async Task<bool> IsUpAsync(CancellationToken ct)
    {
        if (Fresh() is { } cached) return cached;
        await _gate.WaitAsync(ct);
        try
        {
            if (Fresh() is { } again) return again;
            var up = await _check(ct);
            _last = new Probe(up, _clock.GetUtcNow());
            return up;
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose() => _gate.Dispose();

    private bool? Fresh() => _last is { } last && _clock.GetUtcNow() - last.At < CacheFor ? last.Up : null;

    private static async Task<bool> CheckAsync(Db db, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(Timeout);
            await using var c = await db.OpenAsync(cts.Token);
            return await c.ExecuteScalarAsync<int>(new CommandDefinition("SELECT 1", cancellationToken: cts.Token)) == 1;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return false;
        }
    }

    /// <summary>One check: its result and when it was made. Immutable, replaced as a whole after each check.</summary>
    private sealed record Probe(bool Up, DateTimeOffset At);
}
