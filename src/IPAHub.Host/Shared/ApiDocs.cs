using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using IPAHub.Application.Normalization;
using IPAHub.Application.Publication.Custom;
using IPAHub.Contracts;
using IPAHub.Contracts.Admin;
using IPAHub.Domain;
using IPAHub.Host.Security;
using IPAHub.Infrastructure.Admin;
using IPAHub.Infrastructure.ReadModels;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace IPAHub.Host.Shared;

/// <summary>
/// What the OpenAPI document (/api/openapi/v1.json, shown on /api-docs) says beyond the routes themselves: section order,
/// how to authenticate, who may call an operation (read from its authorization policy, so it cannot drift), and a
/// description for every parameter. Summaries and response types stand next to each route (<see cref="Doc{T}"/>).
/// ApiDocumentationTests fails when an operation or parameter is left undescribed.
/// </summary>
public static partial class ApiDocs
{
    public const string BearerScheme = "ApiKeyBearer";
    public const string HeaderScheme = "ApiKeyHeader";
    public const string SessionScheme = "Session";

    public const string CustomTag = "Custom repositories";
    public const string AdminSourcesTag = "Admin: sources";
    public const string AdminCatalogTag = "Admin: catalog and reports";
    public const string AdminOperationsTag = "Admin: publishing and operations";
    public const string AdminSystemTag = "Admin: settings and connections";
    public const string AdminIdentityTag = "Admin: users and API keys";

    /// <summary>Sections in reading order: the public API first.</summary>
    private static readonly (string Name, string Description)[] Sections =
    [
        ("Catalog", "Published apps, their versions and download links. No key needed."),
        ("Sources", "The public sources directory. No key needed."),
        (CustomTag, "Repository files for an installer app, filtered the way you ask. No key needed."),
        ("Publication", "The published repository files. No key needed."),
        ("Status", "Service status and catalog counts. No key needed."),
        ("Submissions", "Suggest a source or report a problem. No key needed."),
        ("Auth", "Browser sign-in for the admin pages. Scripts use an API key instead."),
        (AdminSourcesTag, "Add, approve, change and check sources."),
        (AdminCatalogTag, "Correct, merge, split and moderate apps, and handle reports."),
        (AdminOperationsTag, "Publications, background jobs, audit log, incidents and backups."),
        (AdminSystemTag, "Settings, notification channels, outbound proxies, GitHub tokens and Telegram."),
        (AdminIdentityTag, "Accounts and API keys. Owner only."),
    ];

    /// <summary>Marks an operation that only a signed-in user can call although no policy says so (the handler refuses API keys).</summary>
    internal sealed class SessionOnlyMetadata;

    /// <summary>Summary, success body and the problem statuses (RFC 9457) the operation can answer besides 401 and 403.</summary>
    public static RouteHandlerBuilder Doc<T>(this RouteHandlerBuilder b, string summary, int status = StatusCodes.Status200OK, params int[] problems) =>
        b.WithSummary(summary).Produces<T>(status).Problems(problems);

    /// <summary>As <see cref="Doc{T}"/> for an operation that answers 204 without a body.</summary>
    public static RouteHandlerBuilder DocNoContent(this RouteHandlerBuilder b, string summary, params int[] problems) =>
        b.WithSummary(summary).Produces(StatusCodes.Status204NoContent).Problems(problems);

    private static RouteHandlerBuilder Problems(this RouteHandlerBuilder b, int[] problems)
    {
        foreach (var p in problems) b.ProducesProblem(p);
        return b;
    }

    public static void Configure(OpenApiOptions o)
    {
        o.AddDocumentTransformer((doc, _, _) =>
        {
            DescribeDocument(doc);
            return Task.CompletedTask;
        });
        o.AddOperationTransformer((op, ctx, _) =>
        {
            DescribeOperation(op, ctx);
            return Task.CompletedTask;
        });
    }

    private static void DescribeDocument(OpenApiDocument doc)
    {
        doc.Info ??= new();
        doc.Info.Title = HostSetup.OpenApiTitle;
        doc.Info.Description =
            "Read the catalog without a key. Admin operations need an API key, sent as `Authorization: Bearer <key>`, or a signed-in session. " +
            "Errors are RFC 9457 problem details. Lists are paged: pass `nextCursor` back as `cursor`.";

        doc.Tags = new HashSet<OpenApiTag>(Sections.Select(s => new OpenApiTag { Name = s.Name, Description = s.Description }));
        doc.Components ??= new();
        doc.Components.SecuritySchemes = new Dictionary<string, IOpenApiSecurityScheme>
        {
            [BearerScheme] = new OpenApiSecurityScheme
            {
                Type = SecuritySchemeType.Http, Scheme = "bearer",
                Description = "An API key created by an owner under Users and API keys. Its scopes decide what it may do.",
            },
            [HeaderScheme] = new OpenApiSecurityScheme
            {
                Type = SecuritySchemeType.ApiKey, In = ParameterLocation.Header, Name = ApiKeyAuthenticationHandler.HeaderName,
                Description = "The same API key in its own header.",
            },
            [SessionScheme] = new OpenApiSecurityScheme
            {
                Type = SecuritySchemeType.ApiKey, In = ParameterLocation.Cookie, Name = "__Host-ipahub",
                Description = $"The cookie set by POST /api/v1/auth/login. Every POST, PUT, PATCH and DELETE also needs the {CsrfProtection.HeaderName} " +
                    "header with the token from GET /api/v1/auth/csrf.",
            },
        };

        // Security requirements refer to the schemes, so they are written once the document exists.
        foreach (var op in doc.Paths.Values.SelectMany(p => p.Operations?.Values ?? Enumerable.Empty<OpenApiOperation>()))
        {
            if (op.Metadata?.TryGetValue(AccessKey, out var access) != true) continue;
            string[] schemes = (Access)access! == Access.Session ? [SessionScheme] : [BearerScheme, HeaderScheme, SessionScheme];
            op.Security = schemes.Select(s => new OpenApiSecurityRequirement { [new OpenApiSecuritySchemeReference(s, doc)] = [] }).ToList();
        }
    }

    private const string AccessKey = "sideload-access";

    private enum Access { KeyOrSession, Session }

    [GeneratedRegex(@":[^{}/]+\}", RegexOptions.CultureInvariant)]
    private static partial Regex RouteConstraint();

    private static void DescribeOperation(OpenApiOperation op, OpenApiOperationTransformerContext ctx)
    {
        var method = ctx.Description.HttpMethod ?? "GET";
        // "sources/{id:long}" is "sources/{id}" in the document.
        var path = "/" + RouteConstraint().Replace((ctx.Description.RelativePath ?? "").TrimStart('/'), "}");
        op.OperationId ??= OperationId(method, path);
        // Success first, then the errors, instead of the order the metadata was added in.
        if (op.Responses is { Count: > 1 } responses)
        {
            var sorted = new OpenApiResponses();
            foreach (var (status, response) in responses.OrderBy(r => r.Key, StringComparer.Ordinal)) sorted[status] = response;
            op.Responses = sorted;
        }

        DescribeAccess(op, ctx.Description.ActionDescriptor.EndpointMetadata);
        foreach (var (status, text) in Errors.GetValueOrDefault(method + " " + path, []))
            if (op.Responses?.GetValueOrDefault(status) is OpenApiResponse error) error.Description = text;
        if (path == "/api/v1/admin/sources/bulk-update" && op.RequestBody?.Content is { } content && content.TryGetValue("application/json", out var json))
            json.Examples = BulkUpdateExamples();
        if (path.StartsWith("/custom/", StringComparison.Ordinal)) DescribeCustom(op, path.Contains("{filters}", StringComparison.Ordinal));

        foreach (var p in (op.Parameters ?? []).OfType<OpenApiParameter>())
        {
            // [AsParameters] records give property names ("MinOS"); binding ignores case and the documented spelling is camelCase.
            if (p.In == ParameterLocation.Query && p.Name is { Length: > 0 } name) p.Name = char.ToLowerInvariant(name[0]) + name[1..];
            p.Description ??= DescribeParameter(path, p.Name ?? "");
        }
    }

    private static void DescribeAccess(OpenApiOperation op, IList<object> metadata)
    {
        if (metadata.OfType<IAllowAnonymous>().Any()) return;
        var policies = metadata.OfType<IAuthorizeData>().ToList();
        if (policies.Count == 0) return;

        // The admin group asks for admin.read and a route adds its own, stricter policy, which includes read access.
        var policy = policies.Select(p => p.Policy).LastOrDefault(p => p is not null && p != Policies.AdminRead)
            ?? policies.Select(p => p.Policy).LastOrDefault(p => p is not null);
        var sessionOnly = policy == Policies.Owner || metadata.OfType<SessionOnlyMetadata>().Any();
        var text = policy == Policies.Owner ? "Access: a signed-in owner. API keys cannot call this."
            : sessionOnly ? "Access: a signed-in user. API keys cannot call this."
            : policy is null ? "Access: any signed-in user or API key."
            : policy == Policies.AdminRead ? "Access: any admin scope or role."
            : $"Access: an API key with the {policy} scope, or a signed-in user whose role allows it.";
        op.Description = string.IsNullOrEmpty(op.Description) ? text : op.Description + " " + text;
        op.Metadata ??= new Dictionary<string, object>();
        op.Metadata[AccessKey] = sessionOnly ? Access.Session : Access.KeyOrSession;
    }

    /// <summary>What an error means on one operation, where its name alone does not say enough.</summary>
    private static readonly Dictionary<string, (string Status, string Text)[]> Errors = new(StringComparer.Ordinal)
    {
        ["GET /api/v1/admin/sources"] =
        [
            ("400", $"limit is not a number from 1 to {AdminSourceService.ListMaxLimit}, cursor is not a nextCursor, a filter or order has an unknown value, or offset was sent."),
        ],
        ["POST /api/v1/admin/sources/bulk-update"] =
        [
            ("400", "filter or set is empty, a field or value is unknown, the reason is missing, or dryRun is false without expectedCount."),
            ("401", "No API key or session, or the key is not valid."),
            ("403", "The key lacks the admin.operate scope, or the user's role does not allow it."),
            ("409", "Nothing was changed: expectedCount is not the current number of matches, or a matched source cannot move to the requested status."),
        ],
    };

    private static Dictionary<string, IOpenApiExample> BulkUpdateExamples()
    {
        static OpenApiExample Example(string summary, string json) => new() { Summary = summary, Value = JsonNode.Parse(json) };
        return new()
        {
            ["dryRun"] = Example("Count the matches", """
                { "filter": { "status": "PendingApproval", "rights": "Unknown" }, "set": { "status": "Active", "rights": "Permitted" },
                  "reason": "Bulk-approved by administrator", "dryRun": true }
                """),
            ["realRun"] = Example("Make the change, with the matched count of the dry run", """
                { "filter": { "status": "PendingApproval", "rights": "Unknown" }, "set": { "status": "Active", "rights": "Permitted" },
                  "reason": "Bulk-approved by administrator", "dryRun": false, "expectedCount": 42 }
                """),
        };
    }

    /// <summary>The filters of /custom are read from the raw query, so the document would not know them.</summary>
    private static void DescribeCustom(OpenApiOperation op, bool pathForm)
    {
        if (pathForm) return;
        op.Parameters ??= [];
        void Add(string name, JsonSchemaType type, string description) => op.Parameters.Add(new OpenApiParameter
        {
            Name = name, In = ParameterLocation.Query, Description = description, Schema = new OpenApiSchema { Type = type },
        });
        Add("categories", JsonSchemaType.String, $"Category slugs separated by commas: {Slugs}.");
        Add("limit", JsonSchemaType.Integer, $"Most apps to include, 1 to {CustomRepoQuery.MaxLimit}. Default {CustomRepoQuery.MaxLimit}.");
        Add("updatedWithin", JsonSchemaType.Integer, $"Only apps updated in the last N days, 1 to {CustomRepoQuery.MaxUpdatedWithinDays}.");
        Add("minScore", JsonSchemaType.Number, "Lowest quality score, 0 to 100.");
        Add("sort", JsonSchemaType.String, "Order of the apps: updated (default, most recently updated first), name or score. The limit keeps the most recently updated apps whatever the order.");
        Add("sources", JsonSchemaType.String, $"Source ids separated by commas, at most {CustomRepoQuery.MaxSources}.");
        Add("verified", JsonSchemaType.Boolean, "true: only verified apps from a verified publisher's source.");
    }

    // ---------------------------------------------------------------- parameters

    private static readonly string Slugs = string.Join(", ", Enum.GetValues<AppCategory>().Select(Classifier.Slug));

    private static string Names<T>() where T : struct, Enum => string.Join(", ", Enum.GetNames<T>());

    private static string List(IEnumerable<string> values) => string.Join(", ", values);

    private const string Reason = "Why you are making this change, 3 to 1000 characters. Kept in the audit log.";

    /// <summary>Parameters whose meaning depends on the route: "path name". Checked before <see cref="Common"/>.</summary>
    private static readonly Dictionary<string, string> Specific = new(StringComparer.Ordinal)
    {
        ["/api/v1/sources q"] = "Text in the source's name or address, at most 100 characters.",
        ["/api/v1/sources/summary q"] = "Text in the source's name or address, at most 100 characters.",
        ["/api/v1/search q"] = "Text to search for, required. An exact bundle ID ranks first.",
        ["/api/v1/sources status"] = "Source status: " + List(PublishedFilter.SourceStatuses.Select(s => s.ToString())) + ".",
        ["/api/v1/sources/summary status"] = "Source status: " + List(PublishedFilter.SourceStatuses.Select(s => s.ToString())) + ".",
        ["/api/v1/sources category"] = $"Only sources with a published app in this category: {Slugs}.",
        ["/api/v1/sources/summary category"] = $"Only sources with a published app in this category: {Slugs}.",
        ["/api/v1/sources sort"] = $"Order: {Names<SourceSort>()}. Default Name.",
        ["/api/v1/sources/{id}/apps source"] = "Not accepted here: the source is already in the path.",
        ["/custom/{installer}/{filters}.json filters"] =
            "Filters as name=value pairs joined by an underscore, for example categories=games_limit=100. Same names as the query form.",
        ["/api/v1/admin/sources q"] = "Text in the name or address, at most 200 characters.",
        ["/api/v1/admin/sources status"] = $"Source status: {Names<SourceStatus>()}.",
        ["/api/v1/admin/sources limit"] = $"Sources per page, 1 to {AdminSourceService.ListMaxLimit}. Default {AdminSourceService.ListDefaultLimit}.",
        ["/api/v1/admin/sources cursor"] = "The nextCursor of the previous page: the id of its last source. Leave out for the first page.",
        ["/api/v1/admin/sources order"] = "asc (oldest first) or desc (newest first). Default asc.",
        ["/api/v1/admin/candidates state"] = $"Review state: {Names<CandidateState>()}.",
        ["/api/v1/admin/reports state"] = $"Report state: {List(ReportStates.All)}.",
        ["/api/v1/admin/reports kind"] = $"Report kind: {List(ReportKinds.All)}.",
        ["/api/v1/admin/downloads state"] = $"Link state: {Names<LinkState>()}.",
        ["/api/v1/admin/app-files state"] = $"File state: {Names<AppFileState>()}.",
        ["/api/v1/admin/app-files source"] = "Id of a source: only its files.",
        ["/api/v1/admin/app-files signs"] = "true: only files with a sign that they are copied or modified, listed ones too. false: only those without.",
        ["/api/v1/admin/jobs state"] = $"Job state: {Names<JobState>()}.",
        ["/api/v1/admin/jobs type"] = $"Job type: {Names<JobType>()}.",
        ["/api/v1/admin/incidents state"] = $"Incident state: {List(IncidentStates.All)}.",
        ["/api/v1/admin/incidents limit"] = "Most incidents to return, 1 to 500. Default 200.",
        ["/api/v1/admin/sources/{id}/history limit"] = "Most fetches to return, 1 to 500. Default 100.",
        ["/api/v1/admin/publications limit"] = "Most publications to return, 1 to 200. Default 50.",
        ["/api/v1/admin/backups limit"] = "Most backups to return, 1 to 500. Default 100.",
    };

    private static readonly Dictionary<string, string> Common = new(StringComparer.Ordinal)
    {
        ["cursor"] = "The nextCursor of the previous page. Leave out for the first page.",
        ["limit"] = $"Items per page, 1 to {QueryParams.MaxLimit}. Default {QueryParams.DefaultLimit}.",
        ["q"] = "Text to search for in names, bundle IDs and descriptions.",
        ["category"] = $"Category slug: {Slugs}.",
        ["tag"] = "Tag slug from GET /api/v1/tags.",
        ["source"] = "Id of a source: only apps it lists.",
        ["modification"] = $"Kind of build: {Names<ModificationType>()}.",
        ["minOS"] = "Your iOS version, for example 16.4: only apps with a version known to run on it.",
        ["updatedWithin"] = $"Only apps updated in the last N days, 1 to {AppListQuery.MaxUpdatedWithinDays}.",
        ["minScore"] = "Lowest quality score, 0 to 100.",
        ["verified"] = "true: only verified apps from a verified publisher's source.",
        ["sort"] = $"Order by: {List(AppListQuery.SortNames)}. Default updated.",
        ["order"] = "asc or desc. Default desc, or asc when sorting by name.",
        ["days"] = $"Only releases from the last N days, 1 to {UpdatesQuery.MaxDays}.",
        ["variant"] = "Id of a variant of this app: only its versions.",
        ["trust"] = $"Trust state: {Names<TrustState>()}.",
        ["rights"] = $"Rights state: {Names<RightsState>()}.",
        ["visibility"] = $"{List(SourceVisibilities.All)}.",
        ["installer"] = $"Installer app: {List(InstallerKeys.All)}.",
        ["reason"] = Reason,
        ["actor"] = "Exact name of the user or API key.",
        ["action"] = "Start of the action name: catalog. finds every catalog action.",
        ["targetType"] = "Exact target type, for example Source.",
        ["targetId"] = "Exact target id.",
        ["from"] = "Earliest time, ISO 8601 in UTC.",
        ["to"] = "Latest time, ISO 8601 in UTC.",
    };

    /// <summary>What an {id} is, by the longest matching path start.</summary>
    private static readonly (string Prefix, string Description)[] Ids =
    [
        ("/api/v1/apps/", "App id."),
        ("/api/v1/sources/", "Source id."),
        ("/api/v1/admin/sources/", "Source id."),
        ("/api/v1/admin/candidates/", "Candidate id."),
        ("/api/v1/admin/catalog/apps/", "App id."),
        ("/api/v1/admin/catalog/variants/", "Variant id."),
        ("/api/v1/admin/reports/", "Report id."),
        ("/api/v1/admin/publications/", "Publication id."),
        ("/api/v1/admin/jobs/", "Job id."),
        ("/api/v1/admin/incidents/", "Incident id."),
        ("/api/v1/admin/notifications/channels/", "Notification channel id."),
        ("/api/v1/admin/proxies/", "Proxy id."),
        ("/api/v1/admin/github-tokens/", "GitHub token id."),
        ("/api/v1/admin/telegram/channels/", "Source id of the channel."),
        ("/api/v1/admin/app-files/", "App file id."),
        ("/api/v1/admin/users/", "User id."),
        ("/api/v1/admin/apikeys/", "API key id."),
    ];

    private static string? DescribeParameter(string path, string name) =>
        Specific.TryGetValue(path + " " + name, out var specific) ? specific
        : name == "id" ? Ids.FirstOrDefault(i => path.StartsWith(i.Prefix, StringComparison.Ordinal)).Description
        : Common.GetValueOrDefault(name);

    /// <summary>A stable, unique id for client generators, e.g. "PatchAdminSourcesId", for routes without a name.</summary>
    private static string OperationId(string method, string path)
    {
        var words = path.Replace("/api/v1/", "/", StringComparison.Ordinal).Split(['/', '{', '}', '-', '.'], StringSplitOptions.RemoveEmptyEntries);
        return string.Concat(words.Prepend(method.ToLowerInvariant()).Select(w => char.ToUpperInvariant(w[0]) + w[1..]));
    }
}
