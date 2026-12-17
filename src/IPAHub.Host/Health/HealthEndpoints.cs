using Dapper;
using IPAHub.Application.Ports;
using IPAHub.Infrastructure.Persistence;

namespace IPAHub.Host.Health;

/// <summary>/health/live (process up) and /health/ready (database reachable, publication present). Minimal public
/// details (spec §12).</summary>
public static class HealthEndpoints
{
    public static IServiceCollection AddHealthEndpoints(this IServiceCollection services) => services;

    public static IEndpointRouteBuilder MapHealthEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/health/live", () => Results.Ok(new { status = "ok" })).ExcludeFromDescription();
        app.MapGet("/health/ready", async (Db db, IPublicationStore store, CancellationToken ct) =>
        {
            var dbOk = false;
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(3));
                await using var c = await db.OpenAsync(cts.Token);
                dbOk = await c.ExecuteScalarAsync<int>(new CommandDefinition("SELECT 1", cancellationToken: cts.Token)) == 1;
            }
            catch (Exception)
            {
                dbOk = false;
            }

            var published = store.CurrentGeneration() is not null;
            var body = new { status = dbOk ? "ok" : "degraded", db = dbOk ? "ok" : "down", publication = published ? "ok" : "none" };
            return dbOk ? Results.Ok(body) : Results.Json(body, statusCode: 503);
        }).ExcludeFromDescription();
        return app;
    }
}
