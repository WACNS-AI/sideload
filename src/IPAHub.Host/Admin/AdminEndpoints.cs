using IPAHub.Contracts.Admin;
using IPAHub.Host.Shared;
using IPAHub.Infrastructure.Admin;

namespace IPAHub.Host.Admin;

/// <summary>
/// Routes of the admin API (docs/api-contract.md). Every route needs an admin role (admin.read); mutations add the
/// stricter policy of their area. Handlers are thin: validation, transactions, audit and job queuing live in the
/// admin services of the infrastructure layer.
/// </summary>
public static class AdminEndpoints
{
    public const string Prefix = "/api/v1/admin";

    public static IEndpointRouteBuilder MapAdminApi(this IEndpointRouteBuilder app)
    {
        var admin = app.MapGroup(Prefix).WithTags("Admin").RequireAuthorization(Policies.AdminRead);
        MapSources(admin);
        MapCatalog(admin);
        MapOperations(admin);
        AdminSettingsEndpoints.MapSettings(admin); // GET/PUT /settings, POST /settings/reset, POST /system/restart, POST /sources/{id}/accept-shrink
        return app;
    }

    private static void MapSources(RouteGroupBuilder g)
    {
        g.MapGet("/sources", async (string? q, string? status, string? trust, string? rights, string? visibility, string? cursor, int? limit,
            AdminSourceService svc, CancellationToken ct) => AdminHttp.ToHttp(await svc.ListAsync(q, status, trust, rights, visibility, cursor, limit, ct)));

        g.MapPost("/sources", async (CreateSourceRequest body, HttpContext ctx, AdminSourceService svc, CancellationToken ct) =>
                AdminHttp.ToHttp(await svc.CreateAsync(body, AdminHttp.Actor(ctx), ct),
                    dto => Results.Created($"{Prefix}/sources/{dto.Id}", dto)))
            .RequireAuthorization(Policies.Operate);

        g.MapGet("/sources/{id:long}", async (long id, AdminSourceService svc, CancellationToken ct) => AdminHttp.ToHttp(await svc.GetAsync(id, ct)));

        g.MapPatch("/sources/{id:long}", async (long id, UpdateSourceRequest body, HttpContext ctx, AdminSourceService svc, CancellationToken ct) =>
                AdminHttp.ToHttp(await svc.UpdateAsync(id, body, AdminHttp.Actor(ctx), ct)))
            .RequireAuthorization(Policies.Operate);

        g.MapPost("/sources/bulk", async (BulkSourceRequest body, HttpContext ctx, AdminSourceService svc, CancellationToken ct) =>
                AdminHttp.ToHttp(await svc.BulkAsync(body, AdminHttp.Actor(ctx), ct)))
            .RequireAuthorization(Policies.Operate);

        g.MapPost("/sources/{id:long}/refresh", async (long id, ReasonRequest body, HttpContext ctx, AdminSourceService svc, CancellationToken ct) =>
                AdminHttp.ToHttp(await svc.RefreshAsync(id, body.Reason, AdminHttp.Actor(ctx), ct), AdminHttp.Accepted))
            .RequireAuthorization(Policies.Operate);

        g.MapGet("/sources/{id:long}/history", async (long id, int? limit, AdminSourceService svc, CancellationToken ct) =>
            AdminHttp.ToHttp(await svc.HistoryAsync(id, limit, ct)));

        // The private feed token of an unlisted source (design section 7). Only an owner creates or rotates one, and no API
        // key ever satisfies Policies.Owner. The answer is the only place the token is ever shown: never stored by a cache,
        // and 200 rather than 201, so no Location header carries anything about it.
        g.MapPost("/sources/{id:long}/feed-token", async (long id, ReasonRequest body, HttpContext ctx, AdminFeedTokenService svc, CancellationToken ct) =>
            {
                ctx.Response.Headers.CacheControl = "no-store";
                return AdminHttp.ToHttp(await svc.CreateAsync(id, body.Reason, AdminHttp.Actor(ctx), ct));
            })
            .RequireAuthorization(Policies.Owner);

        g.MapPost("/sources/{id:long}/feed-token/revoke", async (long id, ReasonRequest body, HttpContext ctx, AdminFeedTokenService svc,
                CancellationToken ct) => AdminHttp.ToHttp(await svc.RevokeAsync(id, body.Reason, AdminHttp.Actor(ctx), ct)))
            .RequireAuthorization(Policies.Operate);

        g.MapGet("/candidates", async (string? state, string? cursor, int? limit, AdminSourceService svc, CancellationToken ct) =>
            AdminHttp.ToHttp(await svc.ListCandidatesAsync(state, cursor, limit, ct)));

        // Source approval is an operator decision (spec §12: separate permission for source approval).
        g.MapPost("/candidates/{id:long}/approve", async (long id, ApproveCandidateRequest body, HttpContext ctx, AdminSourceService svc,
                CancellationToken ct) => AdminHttp.ToHttp(await svc.ApproveCandidateAsync(id, body, AdminHttp.Actor(ctx), ct)))
            .RequireAuthorization(Policies.Operate);

        g.MapPost("/candidates/{id:long}/reject", async (long id, RejectCandidateRequest body, HttpContext ctx, AdminSourceService svc,
                CancellationToken ct) => AdminHttp.ToHttp(await svc.RejectCandidateAsync(id, body, AdminHttp.Actor(ctx), ct)))
            .RequireAuthorization(Policies.Operate);
    }

    private static void MapCatalog(RouteGroupBuilder g)
    {
        g.MapPost("/catalog/moderate", async (ModerationRequest body, HttpContext ctx, AdminCatalogService svc, CancellationToken ct) =>
                AdminHttp.ToHttp(await svc.ModerateAsync(body, AdminHttp.Actor(ctx), ct)))
            .RequireAuthorization(Policies.Moderate);

        g.MapPost("/catalog/merge", async (MergeApplicationsRequest body, HttpContext ctx, AdminCatalogService svc, CancellationToken ct) =>
                AdminHttp.ToHttp(await svc.MergeAsync(body, AdminHttp.Actor(ctx), ct)))
            .RequireAuthorization(Policies.Moderate);

        g.MapPost("/catalog/unmerge", async (UnmergeApplicationRequest body, HttpContext ctx, AdminCatalogService svc, CancellationToken ct) =>
                AdminHttp.ToHttp(await svc.UnmergeAsync(body, AdminHttp.Actor(ctx), ct)))
            .RequireAuthorization(Policies.Moderate);

        g.MapPost("/catalog/split", async (SplitApplicationRequest body, HttpContext ctx, AdminCatalogService svc, CancellationToken ct) =>
                AdminHttp.ToHttp(await svc.SplitAsync(body, AdminHttp.Actor(ctx), ct)))
            .RequireAuthorization(Policies.Moderate);

        g.MapGet("/catalog/apps/{id:long}", async (long id, AdminCatalogService svc, CancellationToken ct) =>
            AdminHttp.ToHttp(await svc.GetApplicationAsync(id, ct)));

        g.MapPatch("/catalog/apps/{id:long}", async (long id, CorrectApplicationRequest body, HttpContext ctx, AdminCatalogService svc,
                CancellationToken ct) => AdminHttp.ToHttp(await svc.CorrectApplicationAsync(id, body, AdminHttp.Actor(ctx), ct)))
            .RequireAuthorization(Policies.Moderate);

        g.MapPatch("/catalog/variants/{id:long}", async (long id, UpdateVariantRequest body, HttpContext ctx, AdminCatalogService svc,
                CancellationToken ct) => AdminHttp.ToHttp(await svc.UpdateVariantAsync(id, body, AdminHttp.Actor(ctx), ct)))
            .RequireAuthorization(Policies.Moderate);

        g.MapGet("/reports", async (string? state, string? kind, string? cursor, int? limit, AdminCatalogService svc, CancellationToken ct) =>
            AdminHttp.ToHttp(await svc.ListReportsAsync(state, kind, cursor, limit, ct)));

        g.MapPost("/reports/{id:long}/resolve", async (long id, ResolveReportRequest body, HttpContext ctx, AdminCatalogService svc,
                CancellationToken ct) => AdminHttp.ToHttp(await svc.ResolveReportAsync(id, body, AdminHttp.Actor(ctx), ct)))
            .RequireAuthorization(Policies.Moderate);

        g.MapGet("/downloads", async (string? state, string? cursor, int? limit, AdminCatalogService svc, CancellationToken ct) =>
            AdminHttp.ToHttp(await svc.ListDownloadsAsync(state, cursor, limit, ct)));
    }

    private static void MapOperations(RouteGroupBuilder g)
    {
        g.MapGet("/overview", async (AdminOperationsService svc, CancellationToken ct) => Results.Ok(await svc.OverviewAsync(ct)));

        g.MapGet("/publications", async (int? limit, AdminOperationsService svc, CancellationToken ct) =>
            Results.Ok(await svc.ListPublicationsAsync(limit, ct)));

        g.MapGet("/publications/pin", async (AdminOperationsService svc, CancellationToken ct) => Results.Ok(await svc.GetPinAsync(ct)));

        g.MapGet("/publications/{id:long}/files", async (long id, AdminOperationsService svc, CancellationToken ct) =>
            AdminHttp.ToHttp(await svc.PublicationFilesAsync(id, ct)));

        g.MapPost("/publications/generate", async (ReasonRequest body, HttpContext ctx, AdminOperationsService svc, CancellationToken ct) =>
                AdminHttp.ToHttp(await svc.GenerateAsync(body.Reason, AdminHttp.Actor(ctx), ct), AdminHttp.Accepted))
            .RequireAuthorization(Policies.Publish);

        g.MapPost("/publications/unpin", async (ReasonRequest body, HttpContext ctx, AdminOperationsService svc, CancellationToken ct) =>
                AdminHttp.ToHttp(await svc.UnpinAsync(body.Reason, AdminHttp.Actor(ctx), ct), AdminHttp.Accepted)).RequireAuthorization(Policies.Publish);

        g.MapPost("/publications/{id:long}/rollback", async (long id, ReasonRequest body, HttpContext ctx, AdminOperationsService svc,
                CancellationToken ct) => AdminHttp.ToHttp(await svc.RollbackAsync(id, body.Reason, AdminHttp.Actor(ctx), ct)))
            .RequireAuthorization(Policies.Publish);

        g.MapGet("/jobs", async (string? state, string? type, string? cursor, int? limit, AdminOperationsService svc, CancellationToken ct) =>
            AdminHttp.ToHttp(await svc.ListJobsAsync(state, type, cursor, limit, ct)));

        g.MapPost("/jobs/{id:long}/retry", async (long id, ReasonRequest body, HttpContext ctx, AdminOperationsService svc, CancellationToken ct) =>
                AdminHttp.ToHttp(await svc.RetryJobAsync(id, body.Reason, AdminHttp.Actor(ctx), ct)))
            .RequireAuthorization(Policies.Operate);

        g.MapPost("/jobs/{id:long}/cancel", async (long id, ReasonRequest body, HttpContext ctx, AdminOperationsService svc, CancellationToken ct) =>
                AdminHttp.ToHttp(await svc.CancelJobAsync(id, body.Reason, AdminHttp.Actor(ctx), ct)))
            .RequireAuthorization(Policies.Operate);

        g.MapGet("/audit", async (string? actor, string? action, string? targetType, string? targetId, DateTimeOffset? from, DateTimeOffset? to,
                string? cursor, int? limit, AdminOperationsService svc, CancellationToken ct) =>
            AdminHttp.ToHttp(await svc.ListAuditAsync(actor, action, targetType, targetId, from, to, cursor, limit, ct)));

        g.MapGet("/incidents", async (string? state, int? limit, AdminOperationsService svc, CancellationToken ct) =>
            AdminHttp.ToHttp(await svc.ListIncidentsAsync(state, limit, ct)));

        g.MapPost("/incidents/{id:long}/resolve", async (long id, ReasonRequest body, HttpContext ctx, AdminOperationsService svc, CancellationToken ct) =>
                AdminHttp.ToHttp(await svc.ResolveIncidentAsync(id, body.Reason, AdminHttp.Actor(ctx), ct)))
            .RequireAuthorization(Policies.Operate);

        AdminNotificationEndpoints.MapNotifications(g);
        AdminProxyEndpoints.MapProxies(g);
        AdminGitHubTokenEndpoints.MapGitHubTokens(g);

        g.MapGet("/backups", async (int? limit, AdminOperationsService svc, CancellationToken ct) => Results.Ok(await svc.ListBackupsAsync(limit, ct)));
    }
}
