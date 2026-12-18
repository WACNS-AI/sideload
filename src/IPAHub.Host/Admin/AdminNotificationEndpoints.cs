using IPAHub.Contracts.Admin;
using IPAHub.Host.Shared;
using IPAHub.Infrastructure.Admin;
using IPAHub.Infrastructure.Notifications;

namespace IPAHub.Host.Admin;

/// <summary>
/// Notification channel routes under /api/v1/admin/notifications. Listing and reading one channel need admin.read; every write and the test
/// send need admin.owner, because they carry the channel secret (bot token or webhook URL) or send to it. Cookie
/// mutations need the CSRF header (CsrfProtection). Every mutation takes a reason and is audited without the secret.
/// </summary>
internal static class AdminNotificationEndpoints
{
    public const string Channels = "/notifications/channels";

    private static readonly ObjectFactory<NotificationChannelService> Create = ActivatorUtilities.CreateFactory<NotificationChannelService>([]);

    /// <summary>The registered service, or one built from the registered dependencies when the module does not register it.</summary>
    private static NotificationChannelService Service(HttpContext ctx) =>
        ctx.RequestServices.GetService<NotificationChannelService>() ?? Create(ctx.RequestServices, null);

    internal static void MapNotifications(RouteGroupBuilder g)
    {
        // The original read-only route, kept as an alias of the channel list.
        g.MapGet("/notifications", async (HttpContext ctx, CancellationToken ct) => Results.Ok(await Service(ctx).ListAsync(ct)));

        g.MapGet(Channels, async (HttpContext ctx, CancellationToken ct) => Results.Ok(await Service(ctx).ListAsync(ct)));

        // One channel, the target of the Location header that POST returns. Read access like the list (the group's admin.read).
        g.MapGet(Channels + "/{id:long}", async (long id, HttpContext ctx, CancellationToken ct) =>
            AdminHttp.ToHttp(await Service(ctx).GetAsync(id, ct)));

        g.MapPost(Channels, async (CreateChannelRequest body, HttpContext ctx, CancellationToken ct) =>
                AdminHttp.ToHttp(await Service(ctx).CreateAsync(body, AdminHttp.Actor(ctx), ct),
                    dto => Results.Created($"{AdminEndpoints.Prefix}{Channels}/{dto.Id}", dto)))
            .RequireAuthorization(Policies.Owner);

        g.MapPatch(Channels + "/{id:long}", async (long id, UpdateChannelRequest body, HttpContext ctx, CancellationToken ct) =>
                AdminHttp.ToHttp(await Service(ctx).UpdateAsync(id, body, AdminHttp.Actor(ctx), ct)))
            .RequireAuthorization(Policies.Owner);

        g.MapDelete(Channels + "/{id:long}", async (long id, string? reason, HttpContext ctx, CancellationToken ct) =>
                AdminHttp.ToHttp(await Service(ctx).DeleteAsync(id, reason, AdminHttp.Actor(ctx), ct), _ => Results.NoContent()))
            .RequireAuthorization(Policies.Owner);

        g.MapPost(Channels + "/{id:long}/test", async (long id, ReasonRequest body, HttpContext ctx, CancellationToken ct) =>
                AdminHttp.ToHttp(await Service(ctx).TestAsync(id, body?.Reason, AdminHttp.Actor(ctx), ct)))
            .RequireAuthorization(Policies.Owner);
    }
}
