using IPAHub.Contracts;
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
        var admin = app.MapGroup(Prefix).RequireAuthorization(Policies.AdminRead)
            .ProducesProblem(StatusCodes.Status401Unauthorized).ProducesProblem(StatusCodes.Status403Forbidden);
        MapSources(admin.MapGroup("").WithTags(ApiDocs.AdminSourcesTag));
        MapCatalog(admin.MapGroup("").WithTags(ApiDocs.AdminCatalogTag));
        MapOperations(admin.MapGroup("").WithTags(ApiDocs.AdminOperationsTag));
        var system = admin.MapGroup("").WithTags(ApiDocs.AdminSystemTag);
        AdminNotificationEndpoints.MapNotifications(system);
        AdminProxyEndpoints.MapProxies(system);
        AdminGitHubTokenEndpoints.MapGitHubTokens(system);
        AdminTelegramEndpoints.MapTelegram(system);
        AdminSettingsEndpoints.MapSettings(system); // GET/PUT /settings, POST /settings/reset, POST /system/restart, POST /sources/{id}/accept-shrink
        return app;
    }

    private static void MapSources(RouteGroupBuilder g)
    {
        g.MapGet("/sources", async (string? q, string? status, string? trust, string? rights, string? visibility, string? cursor, int? limit,
            string? order, HttpContext ctx, AdminSourceService svc, CancellationToken ct) =>
            {
                ctx.Response.Headers.CacheControl = "no-store";
                // Ignoring it would answer the first page again and again.
                if (ctx.Request.Query.ContainsKey("offset"))
                    return AdminHttp.ToHttp(AdminResult<AdminSourcePageDto>.Invalid("offset is not supported. Pass nextCursor of the previous page as cursor."));
                return AdminHttp.ToHttp(await svc.ListAsync(q, status, trust, rights, visibility, cursor, limit, order, ct));
            })
            .Doc<AdminSourcePageDto>("List every source by id, whatever its status or visibility, with the number that match.", problems: [400])
            .WithDescription("Pass nextCursor back as cursor, with the same filters, until it is null. offset is not supported and answers 400.");

        g.MapPost("/sources", async (CreateSourceRequest body, HttpContext ctx, AdminSourceService svc, CancellationToken ct) =>
                AdminHttp.ToHttp(await svc.CreateAsync(body, AdminHttp.Actor(ctx), ct),
                    dto => Results.Created($"{Prefix}/sources/{dto.Id}", dto)))
            .RequireAuthorization(Policies.Operate)
            .Doc<AdminSourceDto>("Add a source. It starts as PendingApproval with Unknown rights, so nothing is shown until it is approved.", StatusCodes.Status201Created, [400, 409]);

        g.MapGet("/sources/{id:long}", async (long id, AdminSourceService svc, CancellationToken ct) => AdminHttp.ToHttp(await svc.GetAsync(id, ct)))
            .Doc<AdminSourceDto>("One source with its settings.", problems: [404]);

        g.MapPatch("/sources/{id:long}", async (long id, UpdateSourceRequest body, HttpContext ctx, AdminSourceService svc, CancellationToken ct) =>
                AdminHttp.ToHttp(await svc.UpdateAsync(id, body, AdminHttp.Actor(ctx), ct)))
            .RequireAuthorization(Policies.Operate)
            .Doc<AdminSourceDto>("Change or approve a source. Fields left out or null stay as they are.", problems: [400, 404, 409]);

        g.MapPost("/sources/bulk", async (BulkSourceRequest body, HttpContext ctx, AdminSourceService svc, CancellationToken ct) =>
                AdminHttp.ToHttp(await svc.BulkAsync(body, AdminHttp.Actor(ctx), ct)))
            .RequireAuthorization(Policies.Operate)
            .Doc<BulkResultDto>("Apply one action to several sources. Send preview: true to count them without changing anything.", problems: [400]);

        g.MapPost("/sources/bulk-update", async (SourceBulkUpdateRequest body, HttpContext ctx, AdminSourceService svc, CancellationToken ct) =>
                AdminHttp.ToHttp(await svc.BulkUpdateAsync(body, AdminHttp.Actor(ctx), ct)))
            .RequireAuthorization(Policies.Operate)
            .Doc<SourceBulkUpdateResultDto>("Set the same values on every source that matches a filter. Only counts them unless dryRun is false, which also needs expectedCount.",
                problems: [400, 409])
            .WithDescription("Works like PATCH on each matched source: the same rules, side effects and audit entry with the reason and previous values. "
                + "Sources already in the target state are skipped. Applied in groups of sources, so if the request fails midway, do a dry run again to see what is left.");

        g.MapPost("/sources/{id:long}/refresh", async (long id, ReasonRequest body, HttpContext ctx, AdminSourceService svc, CancellationToken ct) =>
                AdminHttp.ToHttp(await svc.RefreshAsync(id, body.Reason, AdminHttp.Actor(ctx), ct), AdminHttp.Accepted))
            .RequireAuthorization(Policies.Operate)
            .Doc<QueuedView>("Queue a fetch of the source now.", StatusCodes.Status202Accepted, [400, 404, 409]);

        g.MapGet("/sources/{id:long}/history", async (long id, int? limit, AdminSourceService svc, CancellationToken ct) =>
            AdminHttp.ToHttp(await svc.HistoryAsync(id, limit, ct)))
            .Doc<IReadOnlyList<AdminFetchSampleDto>>("Recent fetches of the source, newest first, with their errors.", problems: [400, 404]);

        // The private feed token of an unlisted source (design section 7). Only an owner creates or rotates one, and no API
        // key ever satisfies Policies.Owner. The answer is the only place the token is ever shown: never stored by a cache,
        // and 200 rather than 201, so no Location header carries anything about it.
        g.MapPost("/sources/{id:long}/feed-token", async (long id, ReasonRequest body, HttpContext ctx, AdminFeedTokenService svc, CancellationToken ct) =>
            {
                ctx.Response.Headers.CacheControl = "no-store";
                return AdminHttp.ToHttp(await svc.CreateAsync(id, body.Reason, AdminHttp.Actor(ctx), ct));
            })
            .RequireAuthorization(Policies.Owner)
            .Doc<PrivateFeedCreatedDto>("Create or replace the private feed token of an unlisted source. The token is shown only in this answer.", problems: [400, 404, 409]);

        g.MapPost("/sources/{id:long}/feed-token/revoke", async (long id, ReasonRequest body, HttpContext ctx, AdminFeedTokenService svc,
                CancellationToken ct) => AdminHttp.ToHttp(await svc.RevokeAsync(id, body.Reason, AdminHttp.Actor(ctx), ct)))
            .RequireAuthorization(Policies.Operate)
            .Doc<AdminSourceDto>("Revoke the private feed token. The old address stops working at once.", problems: [400, 404, 409]);

        g.MapGet("/app-files", async (string? state, long? source, bool? signs, string? cursor, int? limit, AdminAppFileService svc, CancellationToken ct) =>
            AdminHttp.ToHttp(await svc.ListAsync(state, source, signs, cursor, limit, ct)))
            .Doc<Page<AppFileDto>>("Every app file found in the releases of GitHub and GitLab sources, newest first, listed or not, with the reason.", problems: [400]);

        g.MapPost("/app-files/{id:long}/decision", async (long id, DecideAppFileRequest body, HttpContext ctx, AdminAppFileService svc, CancellationToken ct) =>
                AdminHttp.ToHttp(await svc.DecideAsync(id, body, AdminHttp.Actor(ctx), ct)))
            .RequireAuthorization(Policies.Operate)
            .Doc<AppFileDto>("Approve or reject the app in a file, for all its files in that source. The source is read again at once.", problems: [400, 404, 409]);

        g.MapGet("/candidates", async (string? state, string? cursor, int? limit, AdminSourceService svc, CancellationToken ct) =>
            AdminHttp.ToHttp(await svc.ListCandidatesAsync(state, cursor, limit, ct)))
            .Doc<Page<CandidateDto>>("List submitted and discovered addresses waiting for review.", problems: [400]);

        // Source approval is an operator decision (spec §12: separate permission for source approval).
        g.MapPost("/candidates/{id:long}/approve", async (long id, ApproveCandidateRequest body, HttpContext ctx, AdminSourceService svc,
                CancellationToken ct) => AdminHttp.ToHttp(await svc.ApproveCandidateAsync(id, body, AdminHttp.Actor(ctx), ct)))
            .RequireAuthorization(Policies.Operate)
            .Doc<AdminSourceDto>("Approve a candidate and create its source.", problems: [400, 404, 409]);

        g.MapPost("/candidates/{id:long}/reject", async (long id, RejectCandidateRequest body, HttpContext ctx, AdminSourceService svc,
                CancellationToken ct) => AdminHttp.ToHttp(await svc.RejectCandidateAsync(id, body, AdminHttp.Actor(ctx), ct)))
            .RequireAuthorization(Policies.Operate)
            .Doc<CandidateDto>("Reject a candidate.", problems: [400, 404, 409]);
    }

    private static void MapCatalog(RouteGroupBuilder g)
    {
        g.MapPost("/catalog/moderate", async (ModerationRequest body, HttpContext ctx, AdminCatalogService svc, CancellationToken ct) =>
                AdminHttp.ToHttp(await svc.ModerateAsync(body, AdminHttp.Actor(ctx), ct)))
            .RequireAuthorization(Policies.Moderate)
            .Doc<ModerationResultView>("Exclude, include, take down or restore an app, variant, version, link or whole source.", problems: [400, 404]);

        g.MapPost("/catalog/merge", async (MergeApplicationsRequest body, HttpContext ctx, AdminCatalogService svc, CancellationToken ct) =>
                AdminHttp.ToHttp(await svc.MergeAsync(body, AdminHttp.Actor(ctx), ct)))
            .RequireAuthorization(Policies.Moderate)
            .Doc<AdminApplicationView>("Merge one app into another. Can be undone with unmerge.", problems: [400, 404, 409]);

        g.MapPost("/catalog/unmerge", async (UnmergeApplicationRequest body, HttpContext ctx, AdminCatalogService svc, CancellationToken ct) =>
                AdminHttp.ToHttp(await svc.UnmergeAsync(body, AdminHttp.Actor(ctx), ct)))
            .RequireAuthorization(Policies.Moderate)
            .Doc<AdminApplicationView>("Undo a merge. Send the id of the app that was merged away.", problems: [400, 404, 409]);

        g.MapPost("/catalog/split", async (SplitApplicationRequest body, HttpContext ctx, AdminCatalogService svc, CancellationToken ct) =>
                AdminHttp.ToHttp(await svc.SplitAsync(body, AdminHttp.Actor(ctx), ct)))
            .RequireAuthorization(Policies.Moderate)
            .Doc<AdminApplicationView>("Move variants out of an app into a new app.", problems: [400, 404, 409]);

        g.MapGet("/catalog/apps/{id:long}", async (long id, AdminCatalogService svc, CancellationToken ct) =>
            AdminHttp.ToHttp(await svc.GetApplicationAsync(id, ct)))
            .Doc<AdminCatalogAppDto>("One app, published or not, with its variants and sources.", problems: [404]);

        g.MapPatch("/catalog/apps/{id:long}", async (long id, CorrectApplicationRequest body, HttpContext ctx, AdminCatalogService svc,
                CancellationToken ct) => AdminHttp.ToHttp(await svc.CorrectApplicationAsync(id, body, AdminHttp.Actor(ctx), ct)))
            .RequireAuthorization(Policies.Moderate)
            .Doc<AdminApplicationView>("Correct an app's name, description, icon or category. Fields left out or null stay as they are.", problems: [400, 404]);

        g.MapPatch("/catalog/variants/{id:long}", async (long id, UpdateVariantRequest body, HttpContext ctx, AdminCatalogService svc,
                CancellationToken ct) => AdminHttp.ToHttp(await svc.UpdateVariantAsync(id, body, AdminHttp.Actor(ctx), ct)))
            .RequireAuthorization(Policies.Moderate)
            .Doc<AdminVariantView>("Correct a variant's label, modification type or provenance.", problems: [400, 404]);

        g.MapGet("/reports", async (string? state, string? kind, string? cursor, int? limit, AdminCatalogService svc, CancellationToken ct) =>
            AdminHttp.ToHttp(await svc.ListReportsAsync(state, kind, cursor, limit, ct)))
            .Doc<Page<ReportDto>>("List reports sent by visitors, newest first.", problems: [400]);

        g.MapPost("/reports/{id:long}/resolve", async (long id, ResolveReportRequest body, HttpContext ctx, AdminCatalogService svc,
                CancellationToken ct) => AdminHttp.ToHttp(await svc.ResolveReportAsync(id, body, AdminHttp.Actor(ctx), ct)))
            .RequireAuthorization(Policies.Moderate)
            .Doc<ReportDto>("Close an open report as Resolved, Dismissed or Duplicate.", problems: [400, 404, 409]);

        g.MapGet("/downloads", async (string? state, string? cursor, int? limit, AdminCatalogService svc, CancellationToken ct) =>
            AdminHttp.ToHttp(await svc.ListDownloadsAsync(state, cursor, limit, ct)))
            .Doc<Page<DownloadHealthDto>>("List download links and whether they work.", problems: [400]);
    }

    private static void MapOperations(RouteGroupBuilder g)
    {
        g.MapGet("/overview", async (AdminOperationsService svc, CancellationToken ct) => Results.Ok(await svc.OverviewAsync(ct)))
            .Doc<AdminOverviewDto>("Server load, queue and the counts shown on the admin home page.");

        g.MapGet("/publications", async (int? limit, AdminOperationsService svc, CancellationToken ct) =>
            Results.Ok(await svc.ListPublicationsAsync(limit, ct)))
            .Doc<IReadOnlyList<PublicationDto>>("List publications, newest first.");

        g.MapGet("/publications/pin", async (AdminOperationsService svc, CancellationToken ct) => Results.Ok(await svc.GetPinAsync(ct)))
            .Doc<PublicationPinDto>("Whether a rollback is holding an older publication in place.");

        g.MapGet("/publications/{id:long}/files", async (long id, AdminOperationsService svc, CancellationToken ct) =>
            AdminHttp.ToHttp(await svc.PublicationFilesAsync(id, ct)))
            .Doc<IReadOnlyList<PublicationFileDto>>("Files of one publication.", problems: [404]);

        g.MapPost("/publications/generate", async (ReasonRequest body, HttpContext ctx, AdminOperationsService svc, CancellationToken ct) =>
                AdminHttp.ToHttp(await svc.GenerateAsync(body.Reason, AdminHttp.Actor(ctx), ct), AdminHttp.Accepted))
            .RequireAuthorization(Policies.Publish)
            .Doc<QueuedView>("Queue a new publication, even when nothing changed. Ends a rollback pin.", StatusCodes.Status202Accepted, 400);

        g.MapPost("/publications/unpin", async (ReasonRequest body, HttpContext ctx, AdminOperationsService svc, CancellationToken ct) =>
                AdminHttp.ToHttp(await svc.UnpinAsync(body.Reason, AdminHttp.Actor(ctx), ct), AdminHttp.Accepted)).RequireAuthorization(Policies.Publish)
            .Doc<QueuedView>("End a rollback pin and publish the live catalog again.", StatusCodes.Status202Accepted, [400, 409]);

        g.MapPost("/publications/{id:long}/rollback", async (long id, ReasonRequest body, HttpContext ctx, AdminOperationsService svc,
                CancellationToken ct) => AdminHttp.ToHttp(await svc.RollbackAsync(id, body.Reason, AdminHttp.Actor(ctx), ct)))
            .RequireAuthorization(Policies.Publish)
            .Doc<RollbackView>("Go back to an earlier publication and pin it.", problems: [400, 404, 409]);

        g.MapGet("/jobs", async (string? state, string? type, string? cursor, int? limit, AdminOperationsService svc, CancellationToken ct) =>
            AdminHttp.ToHttp(await svc.ListJobsAsync(state, type, cursor, limit, ct)))
            .Doc<Page<JobDto>>("List background jobs.", problems: [400]);

        g.MapPost("/jobs/{id:long}/retry", async (long id, ReasonRequest body, HttpContext ctx, AdminOperationsService svc, CancellationToken ct) =>
                AdminHttp.ToHttp(await svc.RetryJobAsync(id, body.Reason, AdminHttp.Actor(ctx), ct)))
            .RequireAuthorization(Policies.Operate)
            .Doc<JobDto>("Run a job again now.", problems: [400, 404, 409]);

        g.MapPost("/jobs/{id:long}/cancel", async (long id, ReasonRequest body, HttpContext ctx, AdminOperationsService svc, CancellationToken ct) =>
                AdminHttp.ToHttp(await svc.CancelJobAsync(id, body.Reason, AdminHttp.Actor(ctx), ct)))
            .RequireAuthorization(Policies.Operate)
            .Doc<JobDto>("Cancel a job that is not running.", problems: [400, 404, 409]);

        g.MapGet("/audit", async (string? actor, string? action, string? targetType, string? targetId, DateTimeOffset? from, DateTimeOffset? to,
                string? cursor, int? limit, AdminOperationsService svc, CancellationToken ct) =>
            AdminHttp.ToHttp(await svc.ListAuditAsync(actor, action, targetType, targetId, from, to, cursor, limit, ct)))
            .Doc<Page<AuditDto>>("Search the audit log, newest first.", problems: [400]);

        g.MapGet("/incidents", async (string? state, int? limit, AdminOperationsService svc, CancellationToken ct) =>
            AdminHttp.ToHttp(await svc.ListIncidentsAsync(state, limit, ct)))
            .Doc<IReadOnlyList<IncidentDto>>("List incidents, open ones first.", problems: [400]);

        g.MapPost("/incidents/{id:long}/resolve", async (long id, ReasonRequest body, HttpContext ctx, AdminOperationsService svc, CancellationToken ct) =>
                AdminHttp.ToHttp(await svc.ResolveIncidentAsync(id, body.Reason, AdminHttp.Actor(ctx), ct)))
            .RequireAuthorization(Policies.Operate)
            .Doc<IncidentDto>("Mark an incident as resolved.", problems: [400, 404, 409]);

        g.MapGet("/backups", async (int? limit, AdminOperationsService svc, CancellationToken ct) => Results.Ok(await svc.ListBackupsAsync(limit, ct)))
            .Doc<IReadOnlyList<BackupDto>>("List database backups and their restore tests.");
    }
}
