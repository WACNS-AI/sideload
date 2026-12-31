using IPAHub.Contracts.Admin;
using IPAHub.Host.Shared;
using IPAHub.Infrastructure.Admin;
using IPAHub.Infrastructure.Settings;

namespace IPAHub.Host.Admin;

/// <summary>
/// Settings, restart and shrink acceptance routes of the admin API (mapped under /api/v1/admin by
/// <see cref="AdminEndpoints"/>): reading needs admin.read; saving and resetting need admin.settings (a key is
/// refused the owner-only ones with 403); restarting and accepting a shrink need admin.owner. Cookie sessions send the CSRF header like every
/// admin mutation (enforced by the security module). A 400 is a validation problem whose <c>code</c> extension is
/// <see cref="SettingErrorCodes.InvalidSetting"/> and whose <c>errors</c> name the offending field.
/// </summary>
public static class AdminSettingsEndpoints
{
    public static void MapSettings(RouteGroupBuilder g)
    {
        g.MapGet("/settings", async (SettingsService svc, CancellationToken ct) => Results.Ok(await svc.GetPageAsync(ct)))
            .Doc<SettingsPageDto>("Every setting with its current value, limits and version. Secrets are hidden.");

        g.MapPut("/settings", async (SaveSettingRequest body, HttpContext ctx, SettingsService svc, CancellationToken ct) =>
                ToHttp(await svc.SaveAsync(body, AdminHttp.Actor(ctx), Policies.IsOwner(ctx.User), ct)))
            .RequireAuthorization(Policies.Settings)
            .Doc<SettingDefinitionDto>("Save one setting. expectedVersion must match its current version. An API key cannot change a setting with ownerOnly.", problems: [400, 404, 409]);

        g.MapPost("/settings/reset", async (ResetSettingRequest body, HttpContext ctx, SettingsService svc, CancellationToken ct) =>
                ToHttp(await svc.ResetAsync(body, AdminHttp.Actor(ctx), Policies.IsOwner(ctx.User), ct)))
            .RequireAuthorization(Policies.Settings)
            .Doc<SettingDefinitionDto>("Put one setting back to its default. An API key cannot reset a setting with ownerOnly.", problems: [400, 404, 409]);

        // The only write path of the internal shrink acceptance row (not a registry setting).
        g.MapPost("/sources/{id:long}/accept-shrink", async (long id, AcceptShrinkRequest body, HttpContext ctx, ShrinkAcceptanceService svc,
                CancellationToken ct) => ToHttp(await svc.AcceptAsync(id, body, AdminHttp.Actor(ctx), ct)))
            .RequireAuthorization(Policies.Owner)
            .Doc<ShrinkAcceptanceDto>("Accept a source file that suddenly lists far fewer apps, by the contentHash from its history.", problems: [400, 404, 409])
            .WithTags(ApiDocs.AdminSourcesTag);

        g.MapPost("/system/restart", async (RestartRequest body, HttpContext ctx, SettingsService svc, CancellationToken ct) =>
                ToHttp(await svc.RestartAsync(body, AdminHttp.Actor(ctx), ct), r => Results.Json(r, statusCode: StatusCodes.Status202Accepted)))
            .RequireAuthorization(Policies.Owner)
            .Doc<RestartResponse>("Restart the service so saved settings take effect.", StatusCodes.Status202Accepted, 400);
    }

    internal static IResult ToHttp<T>(SettingsResult<T> result, Func<T, IResult>? ok = null) => result.Status switch
    {
        AdminStatus.Ok => ok is null ? Results.Ok(result.Value) : ok(result.Value!),
        AdminStatus.Invalid => Results.ValidationProblem(
            new Dictionary<string, string[]> { [result.Field ?? "value"] = [result.Error ?? "Invalid value."] },
            detail: result.Error,
            title: "Invalid setting",
            extensions: new Dictionary<string, object?> { ["code"] = SettingErrorCodes.InvalidSetting }),
        AdminStatus.NotFound => Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "Not found", detail: result.Error),
        AdminStatus.Forbidden => Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Owner only", detail: result.Error),
        AdminStatus.Conflict => Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "Conflict", detail: result.Error),
        _ => Results.Problem(statusCode: StatusCodes.Status500InternalServerError, title: "Unexpected outcome"),
    };
}
