using IPAHub.Contracts.Admin;
using IPAHub.Host.Shared;
using IPAHub.Infrastructure.Admin;

namespace IPAHub.Host.Admin;

/// <summary>Outbound proxy routes under /api/v1/admin/proxies. Reading needs admin.read; every change needs admin.owner,
/// because an import carries logins and decides where fetches go.</summary>
internal static class AdminProxyEndpoints
{
    public const string Proxies = "/proxies";

    internal static void MapProxies(RouteGroupBuilder g)
    {
        g.MapGet(Proxies, async (AdminProxyService svc, CancellationToken ct) => Results.Ok(await svc.PageAsync(ct)));

        var owner = g.MapGroup(Proxies).RequireAuthorization(Policies.Owner);
        owner.MapPost("/import", (ImportProxiesRequest body, AdminProxyService svc, HttpContext ctx) =>
            AdminHttp.ToHttp(svc.StartImport(body, AdminHttp.Actor(ctx)), AdminHttp.Accepted));
        owner.MapPost("/check", (ReasonRequest body, AdminProxyService svc, HttpContext ctx) =>
            AdminHttp.ToHttp(svc.StartCheck(body?.Reason, AdminHttp.Actor(ctx)), AdminHttp.Accepted));
        owner.MapPost("/prune", (ReasonRequest body, AdminProxyService svc, HttpContext ctx) =>
            AdminHttp.ToHttp(svc.StartPrune(body?.Reason, AdminHttp.Actor(ctx)), AdminHttp.Accepted));
        // Stopping changes nothing stored, so it takes no reason; the run itself is audited.
        owner.MapPost("/stop", (AdminProxyService svc) =>
        {
            svc.Stop();
            return Results.NoContent();
        });
        owner.MapDelete("", async (string? reason, AdminProxyService svc, HttpContext ctx, CancellationToken ct) =>
            AdminHttp.ToHttp(await svc.RemoveAllAsync(reason, AdminHttp.Actor(ctx), ct), _ => Results.NoContent()));
        owner.MapDelete("/{id:long}", async (long id, string? reason, AdminProxyService svc, HttpContext ctx, CancellationToken ct) =>
            AdminHttp.ToHttp(await svc.RemoveAsync(id, reason, AdminHttp.Actor(ctx), ct), _ => Results.NoContent()));
    }
}
