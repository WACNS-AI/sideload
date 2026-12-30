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
        g.MapGet(Proxies, async (AdminProxyService svc, CancellationToken ct) => Results.Ok(await svc.PageAsync(ct)))
            .Doc<ProxyPageDto>("Stored outbound proxies, their last check and the current run. Logins are never returned.");

        var owner = g.MapGroup(Proxies).RequireAuthorization(Policies.Owner);
        owner.MapPost("/import", (ImportProxiesRequest body, AdminProxyService svc, HttpContext ctx) =>
            AdminHttp.ToHttp(svc.StartImport(body, AdminHttp.Actor(ctx)), AdminHttp.Accepted))
            .Doc<ProxyRunDto>("Check a list of proxies in the background and add the ones that work.", StatusCodes.Status202Accepted, [400, 409]);
        owner.MapPost("/check", (ReasonRequest body, AdminProxyService svc, HttpContext ctx) =>
            AdminHttp.ToHttp(svc.StartCheck(body?.Reason, AdminHttp.Actor(ctx)), AdminHttp.Accepted))
            .Doc<ProxyRunDto>("Check every stored proxy in the background.", StatusCodes.Status202Accepted, [400, 409]);
        owner.MapPost("/prune", (ReasonRequest body, AdminProxyService svc, HttpContext ctx) =>
            AdminHttp.ToHttp(svc.StartPrune(body?.Reason, AdminHttp.Actor(ctx)), AdminHttp.Accepted))
            .Doc<ProxyRunDto>("Check every stored proxy and remove the ones that do not work.", StatusCodes.Status202Accepted, [400, 409]);
        // Stopping changes nothing stored, so it takes no reason; the run itself is audited.
        owner.MapPost("/stop", (AdminProxyService svc) =>
        {
            svc.Stop();
            return Results.NoContent();
        })
            .DocNoContent("Stop the current import or check.");
        owner.MapDelete("", async (string? reason, AdminProxyService svc, HttpContext ctx, CancellationToken ct) =>
            AdminHttp.ToHttp(await svc.RemoveAllAsync(reason, AdminHttp.Actor(ctx), ct), _ => Results.NoContent()))
            .DocNoContent("Remove every proxy.", 400, 409);
        owner.MapDelete("/{id:long}", async (long id, string? reason, AdminProxyService svc, HttpContext ctx, CancellationToken ct) =>
            AdminHttp.ToHttp(await svc.RemoveAsync(id, reason, AdminHttp.Actor(ctx), ct), _ => Results.NoContent()))
            .DocNoContent("Remove one proxy.", 400, 404, 409);
    }
}
