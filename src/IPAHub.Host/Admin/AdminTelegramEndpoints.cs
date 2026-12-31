using IPAHub.Contracts.Admin;
using IPAHub.Domain;
using IPAHub.Host.Shared;
using IPAHub.Infrastructure.Admin;

namespace IPAHub.Host.Admin;

/// <summary>Telegram routes under /api/v1/admin/telegram. Reading needs admin.read, a sync admin.operate; the account and the storage
/// need admin.owner, which no API key has.</summary>
internal static class AdminTelegramEndpoints
{
    public const string Telegram = "/telegram";

    internal static void MapTelegram(RouteGroupBuilder g)
    {
        g.MapGet(Telegram, async (AdminTelegramService svc, CancellationToken ct) => Results.Ok(await svc.GetAsync(ct)))
            .Doc<TelegramPageDto>("The Telegram account, where files are kept and the channels. Secrets are never returned.");
        g.MapGet(Telegram + "/channels/{id:long}/files", async (long id, AdminTelegramService svc, CancellationToken ct) => AdminHttp.ToHttp(await svc.FilesAsync(id, ct)))
            .Doc<IReadOnlyList<TelegramFileDto>>("The newest 200 app files found in a channel, also before the channel is approved.", problems: [404]);
        g.MapPost(Telegram + "/sync", async (AdminTelegramService svc, CancellationToken ct) =>
                Results.Json(new QueuedView(nameof(JobType.TelegramSync), null, await svc.SyncNowAsync(ct)), statusCode: StatusCodes.Status202Accepted))
            .RequireAuthorization(Policies.Operate)
            .Doc<QueuedView>("Look at every channel now.", StatusCodes.Status202Accepted);

        var owner = g.MapGroup(Telegram).RequireAuthorization(Policies.Owner);
        owner.MapPost("/sign-in", async (StartTelegramSignInRequest body, AdminTelegramService svc, HttpContext ctx, CancellationToken ct) =>
            AdminHttp.ToHttp(await svc.StartSignInAsync(body, AdminHttp.Actor(ctx), ct)))
            .Doc<TelegramSignInDto>("Start signing in to a Telegram account. Telegram sends a code to it.", problems: [400]);
        owner.MapPost("/sign-in/continue", async (ContinueTelegramSignInRequest body, AdminTelegramService svc, HttpContext ctx, CancellationToken ct) =>
            AdminHttp.ToHttp(await svc.ContinueSignInAsync(body, AdminHttp.Actor(ctx), ct)))
            .Doc<TelegramSignInDto>("Send the code or password Telegram asked for.", problems: [400, 409]);
        owner.MapDelete("/sign-in", async (AdminTelegramService svc, CancellationToken ct) =>
            {
                await svc.CancelSignInAsync(ct);
                return Results.NoContent();
            })
            .DocNoContent("Give up an unfinished sign-in.");
        owner.MapPost("/resume", async (ResumeTelegramRequest body, AdminTelegramService svc, HttpContext ctx, CancellationToken ct) =>
            await svc.ResumeAsync(body, AdminHttp.Actor(ctx), ct) is { IsOk: false } failed ? AdminHttp.ToHttp(failed) : Results.NoContent())
            .DocNoContent("End the rest after repeated waits and go on reading and copying.", 400, 409);
        owner.MapGet("/account/phone", async (AdminTelegramService svc, CancellationToken ct) => AdminHttp.ToHttp(await svc.PhoneAsync(ct)))
            .Doc<TelegramPhoneDto>("The full phone number of the signed-in account.", problems: [404]);
        owner.MapDelete("/account", async (string? reason, AdminTelegramService svc, HttpContext ctx, CancellationToken ct) =>
            AdminHttp.ToHttp(await svc.SignOutAsync(reason, AdminHttp.Actor(ctx), ct)))
            .Doc<TelegramSignedOutDto>("Sign out of the Telegram account and forget it.", problems: [400, 404]);
        owner.MapGet("/private-channels", async (AdminTelegramService svc, CancellationToken ct) => AdminHttp.ToHttp(await svc.PrivateChannelsAsync(ct)))
            .Doc<IReadOnlyList<TelegramPrivateChannelDto>>("The private channels the account has joined. Add one as a source with its url.", problems: [409]);
        owner.MapPost("/private-channels/join", async (JoinTelegramChannelRequest body, AdminTelegramService svc, HttpContext ctx, CancellationToken ct) =>
            AdminHttp.ToHttp(await svc.JoinAsync(body, AdminHttp.Actor(ctx), ct)))
            .Doc<TelegramJoinDto>("Join a private channel with its invitation link, or ask its admins to be let in.", problems: [400, 409]);
        owner.MapPut("/cloud", async (SaveTelegramCloudRequest body, AdminTelegramService svc, HttpContext ctx, CancellationToken ct) =>
            AdminHttp.ToHttp(await svc.SaveCloudAsync(body, AdminHttp.Actor(ctx), ct)))
            .Doc<TelegramCloudDto>("Test and save the Cloudflare R2 bucket for files of channels.", problems: [400, 409]);
        owner.MapDelete("/cloud", async (string? reason, AdminTelegramService svc, HttpContext ctx, CancellationToken ct) =>
            await svc.RemoveCloudAsync(reason, AdminHttp.Actor(ctx), ct) is { IsOk: false } failed ? AdminHttp.ToHttp(failed) : Results.NoContent())
            .DocNoContent("Forget the Cloudflare bucket. Refused while files are kept in it.", 400, 404, 409);
        owner.MapPut("/channels/{id:long}/storage", async (long id, SetTelegramChannelStorageRequest body, AdminTelegramService svc, HttpContext ctx, CancellationToken ct) =>
            await svc.SetChannelStorageAsync(id, body, AdminHttp.Actor(ctx), ct) is { IsOk: false } failed ? AdminHttp.ToHttp(failed) : Results.NoContent())
            .DocNoContent("Choose where one channel's files are kept, or null to follow the setting for all channels.", 400, 404, 409);
    }
}
