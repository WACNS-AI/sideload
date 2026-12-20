using System.Globalization;
using Dapper;
using IPAHub.Application.Ports;
using IPAHub.Contracts;
using IPAHub.Contracts.Admin;
using IPAHub.Domain;
using IPAHub.Infrastructure.Persistence;
using IPAHub.Infrastructure.ReadModels;
using MySqlConnector;

namespace IPAHub.Infrastructure.Admin;

/// <summary>
/// Catalog moderation (spec §8, §10): listing eligibility (exclude/include/takedown/restore), reversible merge and
/// split, metadata correction, reports and download health. Every change marks the catalog dirty so the next
/// publication reflects it; a takedown also queues an immediate publication. The change, the moderation record, the
/// revision bump, the publish job and the audit row commit in one transaction (<see cref="AdminTransactional"/>).
/// </summary>
public sealed class AdminCatalogService(Db db, IAuditLog audit, TimeProvider clock)
{
    /// <summary>Publication job key shared with the scheduler, so a takedown and a scheduled publish coalesce.</summary>
    public const string PublishKey = "publish";
    public const int PublishPriority = 0;
    public const int PublishMaxAttempts = 3;

    /// <summary>The job queue and catalog state are written inside each change's transaction (they share the
    /// database), so these ports are not called; this overload keeps the dependency-injection and direct-construction
    /// shape of earlier versions.</summary>
    public AdminCatalogService(Db db, IJobQueue jobs, ICatalogState catalog, IAuditLog audit, TimeProvider clock) : this(db, audit, clock)
    {
        ArgumentNullException.ThrowIfNull(jobs);
        ArgumentNullException.ThrowIfNull(catalog);
    }

    // ------------------------------------------------------------------ moderation

    public async Task<AdminResult<ModerationResultView>> ModerateAsync(ModerationRequest req, AdminActor actor, CancellationToken ct)
    {
        if (AdminValidation.CheckReason(req.Reason) is { } reasonError) return AdminResult<ModerationResultView>.Invalid(reasonError);
        var target = req.TargetType?.Trim().ToLowerInvariant();
        if (target is null || !ModerationTargetTypes.All.Contains(target))
            return AdminResult<ModerationResultView>.Invalid($"targetType must be one of: {string.Join(", ", ModerationTargetTypes.All)}.");
        var action = req.Action?.Trim().ToLowerInvariant();
        if (action is null || !ModerationActions.All.Contains(action))
            return AdminResult<ModerationResultView>.Invalid($"action must be one of: {string.Join(", ", ModerationActions.All)}.");
        if (req.TargetId <= 0) return AdminResult<ModerationResultView>.Invalid("targetId is required.");

        var now = clock.GetUtcNow();
        // A takedown must reach the published files promptly (spec §10, §11): queue a publication now rather than
        // waiting for the scheduler's coalescing window.
        var publish = action == ModerationActions.Takedown;
        int affected;
        try
        {
            affected = await db.InTransactionAsync(async (c, tx) =>
            {
                if (!await TargetExistsAsync(c, tx, target, req.TargetId, ct))
                    throw AdminRejection.NotFound($"No {target} with id {req.TargetId}.");
                if (req.ReportId is { } reportId && await c.ExecuteScalarAsync<long?>(new CommandDefinition(
                        "SELECT Id FROM Reports WHERE Id = @reportId", new { reportId }, tx, cancellationToken: ct)) is null)
                    throw AdminRejection.NotFound($"Report {reportId} not found.");

                // A restore locks its taken-down rows before it reverses anything (see ModerationRestore).
                var restoring = action == ModerationActions.Restore
                    ? await ModerationRestore.LockTakenDownAsync(c, tx, target == ModerationTargetTypes.Observation ? ObservationJoin : string.Empty,
                        ScopeWhere(target), req.TargetId, ct)
                    : null;

                // Include/restore reverse the earlier exclusions/takedowns of the same target.
                if (action is ModerationActions.Include or ModerationActions.Restore)
                    await c.ExecuteAsync(new CommandDefinition("""
                        UPDATE ModerationActions SET ReversedAt = @now
                        WHERE TargetType = @target AND TargetId = @id AND Action = @reversed AND ReversedAt IS NULL
                        """, new
                    {
                        now = now.UtcDateTime,
                        target,
                        id = req.TargetId,
                        reversed = action == ModerationActions.Include ? ModerationActions.Exclude : ModerationActions.Takedown,
                    }, tx, cancellationToken: ct));

                await RecordModerationAsync(c, tx, actor, action, target, req.TargetId, req.Reason, req.ReportId, now, ct);

                int n;
                if (restoring is not null)
                {
                    // Only the takedowns just reversed are lifted; what other actions still impose stays (finding: a
                    // restore of a source must not re-publish an excluded observation or another scope's takedown).
                    n = await ModerationRestore.ApplyAsync(c, tx, restoring, ct);
                }
                else
                {
                    var (from, to) = EligibilityChange(action);
                    var include = action == ModerationActions.Include;
                    n = await c.ExecuteAsync(new CommandDefinition($"""
                        UPDATE VersionSources vs
                        {(include ? IncludeJoin(target) : ScopeJoin(target))}
                        SET vs.Eligibility = @to
                        WHERE {ScopeWhere(target)} AND vs.Eligibility IN @from{(include ? " AND " + IncludePlaceholderGuard : string.Empty)}
                        """, new { id = req.TargetId, to = to.ToString(), from = from.Select(e => e.ToString()).ToArray() }, tx, cancellationToken: ct));
                }

                await AdminTransactional.MarkCatalogDirtyAsync(c, tx, now, ct);
                if (publish) await AdminTransactional.EnqueuePublishAsync(c, tx, now, ct);
                await audit.AuditAsync(c, tx, actor, "catalog." + action, Capitalize(target), Id(req.TargetId), req.Reason, null,
                    new { Action = action, Affected = n, req.ReportId }, now);
                return n;
            }, ct);
        }
        catch (AdminRejection r)
        {
            return r.ToResult<ModerationResultView>();
        }

        return AdminResult<ModerationResultView>.Ok(new ModerationResultView(target, req.TargetId, action, affected, publish));
    }

    /// <summary>Which eligibilities an action changes, and into what. Takedown wins over exclusion; include never
    /// lifts a takedown (only restore does). A restore changes only TakenDown rows; the state each one returns to is
    /// decided by the actions that still cover it (<see cref="ModerationRestore"/>), Eligible being the common case.</summary>
    public static (Eligibility[] From, Eligibility To) EligibilityChange(string action) => action switch
    {
        ModerationActions.Exclude => ([Eligibility.Eligible, Eligibility.PendingReview, Eligibility.Absent], Eligibility.Excluded),
        ModerationActions.Include => ([Eligibility.Excluded, Eligibility.PendingReview], Eligibility.Eligible),
        ModerationActions.Takedown => ([Eligibility.Eligible, Eligibility.PendingReview, Eligibility.Absent, Eligibility.Excluded], Eligibility.TakenDown),
        ModerationActions.Restore => ([Eligibility.TakenDown], Eligibility.Eligible),
        _ => throw new ArgumentOutOfRangeException(nameof(action), action, "Unknown moderation action."),
    };

    /// <summary>Joins from <c>VersionSources vs</c> that <see cref="ScopeWhere"/> needs, for the eligibility UPDATE.</summary>
    internal static string ScopeJoin(string target) => target switch
    {
        ModerationTargetTypes.Observation => ObservationJoin,
        ModerationTargetTypes.Variant => "JOIN Versions ver ON ver.Id = vs.VersionId",
        ModerationTargetTypes.Application => "JOIN Versions ver ON ver.Id = vs.VersionId JOIN Variants v ON v.Id = ver.VariantId",
        _ => string.Empty,
    };

    /// <summary>Joins from <c>VersionSources vs</c> for an include: the scope's joins plus the version, variant, application
    /// and source rows that <see cref="IncludePlaceholderGuard"/> reads.</summary>
    internal static string IncludeJoin(string target) =>
        (target == ModerationTargetTypes.Observation ? ObservationJoin + " " : string.Empty)
        + "JOIN Versions ver ON ver.Id = vs.VersionId JOIN Variants v ON v.Id = ver.VariantId "
        + "JOIN Applications a ON a.Id = v.ApplicationId JOIN Sources s ON s.Id = vs.SourceId";

    /// <summary>
    /// An include never makes a Listed source's row that points at a placeholder (<c>UnlistedOnly = 1</c>) Eligible. After an
    /// Unlisted to Listed change the source's rows are PendingReview and may still point at placeholders until its next
    /// observation; that observation promotes them. An Unlisted source's own rows may become Eligible: the private feed needs them.
    /// </summary>
    internal const string IncludePlaceholderGuard =
        "NOT (s.Visibility = 'Listed' AND NOT (" + SourceVisibilityTransitions.NoPlaceholderSql + "))";

    /// <summary>The variants an application owns itself (not those merged into it).</summary>
    private const string OwnVariants = "v.ApplicationId = @id";

    private const string ObservationJoin = "JOIN DownloadLinks l ON l.VersionId = vs.VersionId AND l.SourceId = vs.SourceId";

    /// <summary>The rows a target covers (aliases <c>vs</c>, <c>ver</c>, <c>v</c>, <c>l</c>). An application covers its
    /// merge group: its own variants and those of applications merged into it, which are published under it
    /// (<see cref="PublishedFilter.VariantListedUnder"/>), so a takedown of a merge target removes everything listed under it.</summary>
    internal static string ScopeWhere(string target) => target switch
    {
        ModerationTargetTypes.Observation => "l.Id = @id",
        ModerationTargetTypes.Version => "vs.VersionId = @id",
        ModerationTargetTypes.Variant => "ver.VariantId = @id",
        ModerationTargetTypes.Application => PublishedFilter.VariantListedUnder("v", "@id", "mg_"),
        ModerationTargetTypes.Source => "vs.SourceId = @id",
        _ => throw new ArgumentOutOfRangeException(nameof(target), target, "Unknown moderation target."),
    };

    private static async Task<bool> TargetExistsAsync(MySqlConnection c, MySqlTransaction tx, string target, long id, CancellationToken ct)
    {
        var sql = target switch
        {
            ModerationTargetTypes.Observation => "SELECT Id FROM DownloadLinks WHERE Id = @id",
            ModerationTargetTypes.Version => "SELECT Id FROM Versions WHERE Id = @id",
            ModerationTargetTypes.Variant => "SELECT Id FROM Variants WHERE Id = @id",
            ModerationTargetTypes.Application => "SELECT Id FROM Applications WHERE Id = @id",
            ModerationTargetTypes.Source => "SELECT Id FROM Sources WHERE Id = @id",
            _ => throw new ArgumentOutOfRangeException(nameof(target), target, "Unknown moderation target."),
        };
        return await c.ExecuteScalarAsync<long?>(new CommandDefinition(sql, new { id }, tx, cancellationToken: ct)) is not null;
    }

    private static Task<int> RecordModerationAsync(MySqlConnection c, MySqlTransaction tx, AdminActor actor, string action, string targetType, long targetId,
        string reason, long? reportId, DateTimeOffset now, CancellationToken ct) =>
        c.ExecuteAsync(new CommandDefinition("""
            INSERT INTO ModerationActions (At, ActorUserId, Action, TargetType, TargetId, Reason, ReportId)
            VALUES (@now, @user, @action, @targetType, @targetId, @reason, @reportId)
            """, new { now = now.UtcDateTime, user = actor.UserId, action, targetType, targetId, reason = Cap(reason.Trim(), 2000), reportId }, tx,
            cancellationToken: ct));

    // ------------------------------------------------------------------ merge / unmerge / split

    private sealed class AppRow
    {
        public long Id { get; set; }
        public string CanonicalBundleId { get; set; } = "";
        public long? DeveloperId { get; set; }
        public string Name { get; set; } = "";
        public string? Subtitle { get; set; }
        public string? Description { get; set; }
        public string? IconUrl { get; set; }
        public string Category { get; set; } = "";
        public bool CategoryLocked { get; set; }
        public long? MergedIntoId { get; set; }
        /// <summary>The source that supplied the display metadata and screenshots (null: unknown, legacy).</summary>
        public long? DisplaySourceId { get; set; }
        public DateTime UpdatedAt { get; set; }
        public int VariantCount { get; set; }
        /// <summary>A placeholder an Unlisted source created (named by its bundle id) that no Listed source adopted yet.</summary>
        public bool UnlistedOnly { get; set; }

        public AdminApplicationView ToView() => new(Id, CanonicalBundleId, Name, Description, IconUrl, Category, CategoryLocked, MergedIntoId,
            VariantCount, AdminSupport.Utc(UpdatedAt), UnlistedOnly);

        public object Audit() => AuditOf(ToView());
    }

    /// <summary>Audit-safe application view: long descriptions are shortened and icon URLs redacted.</summary>
    private static object AuditOf(AdminApplicationView a) => new
    {
        a.Id,
        a.BundleId,
        a.Name,
        Description = a.Description is { Length: > 300 } d ? d[..300] + "…" : a.Description,
        IconUrl = a.IconUrl is null ? null : UrlCanonicalizer.Redact(a.IconUrl),
        a.Category,
        a.CategoryLocked,
        a.MergedIntoId,
    };

    private const string AppSelect = """
        SELECT a.Id, a.CanonicalBundleId, a.DeveloperId, a.Name, a.Subtitle, a.Description, a.IconUrl, a.Category, a.CategoryLocked, a.MergedIntoId,
               a.DisplaySourceId, a.UpdatedAt, (SELECT COUNT(*) FROM Variants v WHERE v.ApplicationId = a.Id) AS VariantCount, a.UnlistedOnly
        FROM Applications a
        """;

    private static Task<AppRow?> LockAppAsync(MySqlConnection c, MySqlTransaction tx, long id, CancellationToken ct) =>
        c.QuerySingleOrDefaultAsync<AppRow>(new CommandDefinition($"{AppSelect} WHERE a.Id = @id FOR UPDATE", new { id }, tx, cancellationToken: ct));

    private async Task<AdminApplicationView> LoadAppAsync(long id)
    {
        await using var c = await db.OpenAsync(CancellationToken.None);
        return (await c.QuerySingleAsync<AppRow>(new CommandDefinition($"{AppSelect} WHERE a.Id = @id", new { id }))).ToView();
    }

    /// <summary>Merges <c>SourceId</c> into <c>TargetId</c> by recording MergedIntoId; nothing is moved or deleted, so
    /// <see cref="UnmergeAsync"/> fully reverses it (spec §8: reversible manual merge). The target may not be a placeholder
    /// (<c>UnlistedOnly = 1</c>): the merged listings would be published under its name, the bundle id only an Unlisted
    /// source lists, and the writer never adopts a merge target (409; merge the other way round, or wait until a Listed
    /// source lists it).</summary>
    public async Task<AdminResult<AdminApplicationView>> MergeAsync(MergeApplicationsRequest req, AdminActor actor, CancellationToken ct)
    {
        if (AdminValidation.CheckReason(req.Reason) is { } reasonError) return AdminResult<AdminApplicationView>.Invalid(reasonError);
        if (req.SourceId <= 0 || req.TargetId <= 0) return AdminResult<AdminApplicationView>.Invalid("sourceId and targetId are required.");
        if (req.SourceId == req.TargetId) return AdminResult<AdminApplicationView>.Invalid("An application cannot be merged into itself.");
        var now = clock.GetUtcNow();
        AppRow before;
        try
        {
            before = await db.InTransactionAsync(async (c, tx) =>
            {
                // Lock in id order so two concurrent merges of the same pair cannot deadlock.
                var first = Math.Min(req.SourceId, req.TargetId);
                var second = Math.Max(req.SourceId, req.TargetId);
                var a = await LockAppAsync(c, tx, first, ct);
                var b = await LockAppAsync(c, tx, second, ct);
                AppRow?[] locked = [a, b];
                var source = locked.FirstOrDefault(x => x?.Id == req.SourceId) ?? throw AdminRejection.NotFound($"Application {req.SourceId} not found.");
                var target = locked.FirstOrDefault(x => x?.Id == req.TargetId) ?? throw AdminRejection.NotFound($"Application {req.TargetId} not found.");
                if (source.MergedIntoId is not null)
                    throw AdminRejection.Conflict($"Application {source.Id} is already merged into {source.MergedIntoId}.");
                if (target.MergedIntoId is not null)
                    throw AdminRejection.Conflict($"Application {target.Id} is itself merged into {target.MergedIntoId}; merge into that one instead.");
                if (target.UnlistedOnly)
                    throw AdminRejection.Conflict($"Application {target.Id} is a placeholder only unlisted sources list; it cannot be a merge target.");
                var dependants = await c.ExecuteScalarAsync<int>(new CommandDefinition(
                    "SELECT COUNT(*) FROM Applications WHERE MergedIntoId = @id", new { id = source.Id }, tx, cancellationToken: ct));
                if (dependants > 0)
                    throw AdminRejection.Conflict($"{dependants} application(s) are merged into {source.Id}; unmerge them first so merges stay reversible.");

                // The merged application's listings are published under the target from now on, so the target's standing
                // takedown or exclusion covers them too (a merge never lifts anything).
                var rows = await ModerationRestore.LockAsync(c, tx, string.Empty, OwnVariants, source.Id,
                    [Eligibility.Eligible, Eligibility.PendingReview, Eligibility.Absent, Eligibility.Excluded], ct);
                await c.ExecuteAsync(new CommandDefinition(
                    "UPDATE Applications SET MergedIntoId = @target, UpdatedAt = @now WHERE Id = @id",
                    new { target = target.Id, now = now.UtcDateTime, id = source.Id }, tx, cancellationToken: ct));
                var moderated = await ModerationRestore.ImposeAsync(c, tx, rows, ct);
                await RecordModerationAsync(c, tx, actor, "merge", ModerationTargetTypes.Application, source.Id, req.Reason, null, now, ct);
                await AdminTransactional.MarkCatalogDirtyAsync(c, tx, now, ct);
                await audit.AuditAsync(c, tx, actor, "catalog.merge", "Application", Id(source.Id), req.Reason, source.Audit(),
                    new { MergedIntoId = target.Id, Moderated = moderated }, now);
                return source;
            }, ct);
        }
        catch (AdminRejection r)
        {
            return r.ToResult<AdminApplicationView>();
        }

        return AdminResult<AdminApplicationView>.Ok(await LoadAppAsync(before.Id));
    }

    public async Task<AdminResult<AdminApplicationView>> UnmergeAsync(UnmergeApplicationRequest req, AdminActor actor, CancellationToken ct)
    {
        if (AdminValidation.CheckReason(req.Reason) is { } reasonError) return AdminResult<AdminApplicationView>.Invalid(reasonError);
        if (req.ApplicationId <= 0) return AdminResult<AdminApplicationView>.Invalid("applicationId is required.");
        var now = clock.GetUtcNow();
        AppRow before;
        try
        {
            before = await db.InTransactionAsync(async (c, tx) =>
            {
                var app = await LockAppAsync(c, tx, req.ApplicationId, ct) ?? throw AdminRejection.NotFound($"Application {req.ApplicationId} not found.");
                if (app.MergedIntoId is null) throw AdminRejection.Conflict($"Application {app.Id} is not merged.");
                // Its moderated listings were covered by the target's actions too; after the unmerge only what still
                // covers them stands (a takedown of the former target no longer applies, its own and its sources' do).
                var rows = await ModerationRestore.LockAsync(c, tx, string.Empty, OwnVariants, app.Id, [Eligibility.TakenDown, Eligibility.Excluded], ct);
                await c.ExecuteAsync(new CommandDefinition(
                    "UPDATE Applications SET MergedIntoId = NULL, UpdatedAt = @now WHERE Id = @id",
                    new { now = now.UtcDateTime, id = app.Id }, tx, cancellationToken: ct));
                var moderated = await ModerationRestore.ApplyAsync(c, tx, rows, ct);
                await c.ExecuteAsync(new CommandDefinition("""
                    UPDATE ModerationActions SET ReversedAt = @now
                    WHERE TargetType = 'application' AND TargetId = @id AND Action = 'merge' AND ReversedAt IS NULL
                    """, new { now = now.UtcDateTime, id = app.Id }, tx, cancellationToken: ct));
                await RecordModerationAsync(c, tx, actor, "unmerge", ModerationTargetTypes.Application, app.Id, req.Reason, null, now, ct);
                await AdminTransactional.MarkCatalogDirtyAsync(c, tx, now, ct);
                await audit.AuditAsync(c, tx, actor, "catalog.unmerge", "Application", Id(app.Id), req.Reason, new { app.MergedIntoId },
                    new { MergedIntoId = (long?)null, Moderated = moderated }, now);
                return app;
            }, ct);
        }
        catch (AdminRejection r)
        {
            return r.ToResult<AdminApplicationView>();
        }

        return AdminResult<AdminApplicationView>.Ok(await LoadAppAsync(before.Id));
    }

    /// <summary>Moves the given variants into a new application with the same bundle id, in one transaction (spec §8:
    /// distinct mods are never merged merely because bundle ids match). Ingestion keeps routing those variants to the
    /// new application because it prefers the application that already owns a variant key. The split of a placeholder
    /// (<c>UnlistedOnly = 1</c>) is a placeholder too: it holds only what Unlisted sources list, so it stays out of every
    /// public surface, can be no merge target and is adopted (a new creation time) by the first Listed source that lists
    /// it, as the original would be.</summary>
    public async Task<AdminResult<AdminApplicationView>> SplitAsync(SplitApplicationRequest req, AdminActor actor, CancellationToken ct)
    {
        if (AdminValidation.CheckReason(req.Reason) is { } reasonError) return AdminResult<AdminApplicationView>.Invalid(reasonError);
        if (req.ApplicationId <= 0) return AdminResult<AdminApplicationView>.Invalid("applicationId is required.");
        if (AdminValidation.CheckName(req.NewName, "newName") is { } nameError) return AdminResult<AdminApplicationView>.Invalid(nameError);
        var variantIds = (req.VariantIds ?? []).Distinct().ToArray();
        if (variantIds.Length == 0 || variantIds.Any(v => v <= 0)) return AdminResult<AdminApplicationView>.Invalid("variantIds must list the variants to move.");
        if (variantIds.Length > AdminValidation.BulkMax) return AdminResult<AdminApplicationView>.Invalid($"At most {AdminValidation.BulkMax} variants per split.");

        var now = clock.GetUtcNow();
        long newId;
        try
        {
            (newId, _) = await db.InTransactionAsync(async (c, tx) =>
            {
                var app = await LockAppAsync(c, tx, req.ApplicationId, ct) ?? throw AdminRejection.NotFound($"Application {req.ApplicationId} not found.");
                if (app.MergedIntoId is not null) throw AdminRejection.Conflict($"Application {app.Id} is merged; unmerge it before splitting.");
                var owned = (await c.QueryAsync<long>(new CommandDefinition(
                    "SELECT Id FROM Variants WHERE ApplicationId = @id FOR UPDATE", new { id = app.Id }, tx, cancellationToken: ct))).ToHashSet();
                var foreign = variantIds.Where(v => !owned.Contains(v)).ToList();
                if (foreign.Count > 0)
                    throw AdminRejection.Invalid($"Variant(s) {string.Join(", ", foreign)} do not belong to application {app.Id}.");
                if (variantIds.Length >= owned.Count)
                    throw AdminRejection.Conflict("A split must leave at least one variant in the original application.");

                var created = await c.ExecuteScalarAsync<long>(new CommandDefinition("""
                    INSERT INTO Applications (CanonicalBundleId, DeveloperId, Name, Subtitle, Description, IconUrl, Category, CategoryLocked,
                      DisplaySourceId, CreatedAt, UpdatedAt, UnlistedOnly)
                    VALUES (@CanonicalBundleId, @DeveloperId, @name, @Subtitle, @Description, @IconUrl, @Category, @CategoryLocked,
                      @DisplaySourceId, @now, @now, @UnlistedOnly);
                    SELECT LAST_INSERT_ID();
                    """, new
                {
                    app.CanonicalBundleId,
                    app.DeveloperId,
                    name = req.NewName.Trim(),
                    app.Subtitle,
                    app.Description,
                    app.IconUrl,
                    app.Category,
                    app.CategoryLocked,
                    // The copied metadata keeps its provider: readers and the writer's display precedence judge it by that
                    // source (a NULL here would make it legacy metadata, shown even when its source lost the right).
                    app.DisplaySourceId,
                    now = now.UtcDateTime,
                    app.UnlistedOnly,
                }, tx, cancellationToken: ct));
                await c.ExecuteAsync(new CommandDefinition(
                    "UPDATE Variants SET ApplicationId = @created, UpdatedAt = @now WHERE Id IN @variantIds AND ApplicationId = @id",
                    new { created, now = now.UtcDateTime, variantIds, id = app.Id }, tx, cancellationToken: ct));
                // Same upstream application metadata: tags and screenshots (with their provider, DisplaySourceId above)
                // apply to both halves.
                await c.ExecuteAsync(new CommandDefinition(
                    "INSERT IGNORE INTO ApplicationTags (ApplicationId, TagId) SELECT @created, TagId FROM ApplicationTags WHERE ApplicationId = @id",
                    new { created, id = app.Id }, tx, cancellationToken: ct));
                await c.ExecuteAsync(new CommandDefinition(
                    "INSERT INTO Screenshots (ApplicationId, Url, SortOrder, SourceId) SELECT @created, Url, SortOrder, SourceId FROM Screenshots WHERE ApplicationId = @id",
                    new { created, id = app.Id }, tx, cancellationToken: ct));
                // Latest release dates follow the versions that actually remain under each application.
                await c.ExecuteAsync(new CommandDefinition("""
                    UPDATE Applications a SET LatestReleaseDate = (
                      SELECT MAX(ver.ReleaseDate) FROM Versions ver JOIN Variants v ON v.Id = ver.VariantId WHERE v.ApplicationId = a.Id)
                    WHERE a.Id IN (@created, @id)
                    """, new { created, id = app.Id }, tx, cancellationToken: ct));
                await RecordModerationAsync(c, tx, actor, "split", ModerationTargetTypes.Application, app.Id, req.Reason, null, now, ct);
                await AdminTransactional.MarkCatalogDirtyAsync(c, tx, now, ct);
                await audit.AuditAsync(c, tx, actor, "catalog.split", "Application", Id(app.Id), req.Reason, app.Audit(),
                    new { NewApplicationId = created, Name = req.NewName.Trim(), VariantIds = variantIds }, now);
                return (created, app);
            }, ct);
        }
        catch (AdminRejection r)
        {
            return r.ToResult<AdminApplicationView>();
        }

        return AdminResult<AdminApplicationView>.Ok(await LoadAppAsync(newId));
    }

    // ------------------------------------------------------------------ admin read of one application

    private sealed class DetailAppRow
    {
        public long Id { get; set; }
        public string CanonicalBundleId { get; set; } = "";
        public string? Developer { get; set; }
        public string Name { get; set; } = "";
        public string? Subtitle { get; set; }
        public string? Description { get; set; }
        public string? IconUrl { get; set; }
        public string Category { get; set; } = "";
        public bool CategoryLocked { get; set; }
        public long? MergedIntoId { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime UpdatedAt { get; set; }
    }

    private sealed class DetailVariantRow
    {
        public long Id { get; set; }
        public string VariantKey { get; set; } = "";
        public string Label { get; set; } = "";
        public string ModificationType { get; set; } = "";
        public string ProvenanceState { get; set; } = "";
        public int VersionCount { get; set; }
        public string? LatestVersion { get; set; }
        public DateTime? LatestReleaseDate { get; set; }
        public DateTime UpdatedAt { get; set; }
    }

    private sealed class ObservationGroupRow
    {
        public long VariantId { get; set; }
        public long SourceId { get; set; }
        public string Eligibility { get; set; } = "";
        public string Status { get; set; } = "";
        public string TrustState { get; set; } = "";
        public string RightsState { get; set; } = "";
        public string? Visibility { get; set; }
        public int N { get; set; }

        /// <summary>Publicly publishable: never for an Unlisted source, whose listings leave only through its private feed.</summary>
        public bool Publishable => Eligibility == ListingEligibilities.Eligible
                                   && PublicationPolicy.SourceIsPublishable(EnumText.Parse<SourceStatus>(Status), EnumText.Parse<TrustState>(TrustState),
                                       EnumText.Parse<RightsState>(RightsState), SourceVisibilityText.Parse(Visibility));
    }

    private sealed class DetailSourceRow
    {
        public long SourceId { get; set; }
        public string SourceName { get; set; } = "";
        public string CanonicalUrl { get; set; } = "";
        public string Status { get; set; } = "";
        public string TrustState { get; set; } = "";
        public string RightsState { get; set; } = "";
        public string? Visibility { get; set; }
        public int VersionCount { get; set; }
        public DateTime FirstSeenAt { get; set; }
        public DateTime LastSeenAt { get; set; }
        public int Present { get; set; }
    }

    /// <summary>Counts by eligibility name, every name present (zero included).</summary>
    public static IReadOnlyDictionary<string, int> EligibilityCounts(IEnumerable<(string Eligibility, int Count)> groups)
    {
        var counts = ListingEligibilities.All.ToDictionary(e => e, _ => 0, StringComparer.Ordinal);
        foreach (var (e, n) in groups)
            if (counts.ContainsKey(e)) counts[e] += n;
        return counts;
    }

    /// <summary>The moderation view of one application, published or not (spec §13: moderators act on unpublished listings too).</summary>
    public async Task<AdminResult<AdminCatalogAppDto>> GetApplicationAsync(long id, CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        var app = await c.QuerySingleOrDefaultAsync<DetailAppRow>(new CommandDefinition("""
            SELECT a.Id, a.CanonicalBundleId, d.Name AS Developer, a.Name, a.Subtitle, a.Description, a.IconUrl, a.Category, a.CategoryLocked,
                   a.MergedIntoId, a.CreatedAt, a.UpdatedAt
            FROM Applications a LEFT JOIN Developers d ON d.Id = a.DeveloperId
            WHERE a.Id = @id
            """, new { id }, cancellationToken: ct));
        if (app is null) return AdminResult<AdminCatalogAppDto>.NotFound($"Application {id} not found.");

        var mergedFrom = (await c.QueryAsync<long>(new CommandDefinition(
            "SELECT Id FROM Applications WHERE MergedIntoId = @id ORDER BY Id", new { id }, cancellationToken: ct))).ToList();
        var variants = (await c.QueryAsync<DetailVariantRow>(new CommandDefinition("""
            SELECT v.Id, v.VariantKey, v.Label, v.ModificationType, v.ProvenanceState, v.UpdatedAt,
                   (SELECT COUNT(*) FROM Versions ver WHERE ver.VariantId = v.Id) AS VersionCount,
                   (SELECT ver.VersionRaw FROM Versions ver WHERE ver.VariantId = v.Id
                    ORDER BY ver.ReleaseDate IS NULL, ver.ReleaseDate DESC, ver.Id DESC LIMIT 1) AS LatestVersion,
                   (SELECT MAX(ver.ReleaseDate) FROM Versions ver WHERE ver.VariantId = v.Id) AS LatestReleaseDate
            FROM Variants v WHERE v.ApplicationId = @id ORDER BY v.Id
            """, new { id }, cancellationToken: ct))).ToList();
        var groups = (await c.QueryAsync<ObservationGroupRow>(new CommandDefinition("""
            SELECT ver.VariantId, vs.SourceId, vs.Eligibility, s.Status, s.TrustState, s.RightsState, s.Visibility, COUNT(*) AS N
            FROM VersionSources vs
            JOIN Versions ver ON ver.Id = vs.VersionId
            JOIN Variants v ON v.Id = ver.VariantId
            JOIN Sources s ON s.Id = vs.SourceId
            WHERE v.ApplicationId = @id
            GROUP BY ver.VariantId, vs.SourceId, vs.Eligibility, s.Status, s.TrustState, s.RightsState, s.Visibility
            """, new { id }, cancellationToken: ct))).ToList();
        var sources = (await c.QueryAsync<DetailSourceRow>(new CommandDefinition("""
            SELECT s.Id AS SourceId, s.Name AS SourceName, s.CanonicalUrl, s.Status, s.TrustState, s.RightsState, s.Visibility,
                   COUNT(DISTINCT vs.VersionId) AS VersionCount, MIN(vs.FirstSeenAt) AS FirstSeenAt, MAX(vs.LastSeenAt) AS LastSeenAt,
                   CAST(SUM(vs.AbsentSince IS NULL) AS SIGNED) AS Present
            FROM VersionSources vs
            JOIN Versions ver ON ver.Id = vs.VersionId
            JOIN Variants v ON v.Id = ver.VariantId
            JOIN Sources s ON s.Id = vs.SourceId
            WHERE v.ApplicationId = @id
            GROUP BY s.Id, s.Name, s.CanonicalUrl, s.Status, s.TrustState, s.RightsState, s.Visibility
            ORDER BY s.Id
            """, new { id }, cancellationToken: ct))).ToList();

        var variantDtos = variants.Select(v =>
        {
            var mine = groups.Where(g => g.VariantId == v.Id).ToList();
            return new AdminCatalogVariantDto(v.Id, v.VariantKey, v.Label, v.ModificationType, v.ProvenanceState, v.VersionCount, v.LatestVersion,
                AdminSupport.Utc(v.LatestReleaseDate), EligibilityCounts(mine.Select(g => (g.Eligibility, g.N))), mine.Where(g => g.Publishable).Sum(g => g.N),
                AdminSupport.Utc(v.UpdatedAt));
        }).ToList();
        var sourceDtos = sources.Select(s => new AdminCatalogSourceDto(s.SourceId, s.SourceName, UrlCanonicalizer.Redact(s.CanonicalUrl), s.Status, s.TrustState,
            s.RightsState,
            PublicationPolicy.SourceIsPublishable(EnumText.Parse<SourceStatus>(s.Status), EnumText.Parse<TrustState>(s.TrustState),
                EnumText.Parse<RightsState>(s.RightsState), SourceVisibilityText.Parse(s.Visibility)),
            s.VersionCount, EligibilityCounts(groups.Where(g => g.SourceId == s.SourceId).Select(g => (g.Eligibility, g.N))),
            AdminSupport.Utc(s.FirstSeenAt), AdminSupport.Utc(s.LastSeenAt), s.Present == 0)).ToList();

        return AdminResult<AdminCatalogAppDto>.Ok(new AdminCatalogAppDto(app.Id, app.CanonicalBundleId, app.Name, app.Developer, app.Subtitle,
            app.Description, app.IconUrl, app.Category, app.CategoryLocked, app.MergedIntoId, mergedFrom,
            app.MergedIntoId is null && variantDtos.Any(v => v.PublishableObservations > 0), variantDtos, sourceDtos, AdminSupport.Utc(app.CreatedAt),
            AdminSupport.Utc(app.UpdatedAt)));
    }

    // ------------------------------------------------------------------ corrections

    /// <summary>Corrects application metadata. Setting a category locks it against upstream updates; an empty string
    /// clears description or icon (unknown is valid).</summary>
    public async Task<AdminResult<AdminApplicationView>> CorrectApplicationAsync(long id, CorrectApplicationRequest req, AdminActor actor,
        CancellationToken ct)
    {
        if (AdminValidation.CheckReason(req.Reason) is { } reasonError) return AdminResult<AdminApplicationView>.Invalid(reasonError);
        if (req.Name is null && req.Description is null && req.IconUrl is null && req.Category is null && req.UnlockCategory is not true)
            return AdminResult<AdminApplicationView>.Invalid("Nothing to change.");
        if (req.Name is not null && AdminValidation.CheckName(req.Name) is { } nameError) return AdminResult<AdminApplicationView>.Invalid(nameError);
        if (req.Description is { Length: > AdminValidation.DescriptionMax })
            return AdminResult<AdminApplicationView>.Invalid($"description must be at most {AdminValidation.DescriptionMax} characters.");
        string? icon = null;
        if (req.IconUrl is { Length: > 0 } && !UrlCanonicalizer.TryCanonicalize(req.IconUrl, out icon))
            return AdminResult<AdminApplicationView>.Invalid("iconUrl must be an absolute https URL.");
        AppCategory? category = null;
        if (req.Category is not null)
        {
            if (!AdminValidation.TryParseName<AppCategory>(req.Category, out var cat)) return AdminResult<AdminApplicationView>.Invalid("Unknown category.");
            category = cat;
        }

        if (category is not null && req.UnlockCategory is true)
            return AdminResult<AdminApplicationView>.Invalid("Set category or unlockCategory, not both.");

        var now = clock.GetUtcNow();
        AdminApplicationView after;
        try
        {
            after = await db.InTransactionAsync(async (c, tx) =>
            {
                var app = await LockAppAsync(c, tx, id, ct) ?? throw AdminRejection.NotFound($"Application {id} not found.");
                await c.ExecuteAsync(new CommandDefinition("""
                    UPDATE Applications SET
                      Name = COALESCE(@name, Name),
                      Description = CASE WHEN @setDescription THEN @description ELSE Description END,
                      IconUrl = CASE WHEN @setIcon THEN @icon ELSE IconUrl END,
                      Category = COALESCE(@category, Category),
                      CategoryLocked = CASE WHEN @category IS NOT NULL THEN 1 WHEN @unlock THEN 0 ELSE CategoryLocked END,
                      UpdatedAt = @now
                    WHERE Id = @id
                    """, new
                {
                    name = req.Name?.Trim(),
                    setDescription = req.Description is not null,
                    description = req.Description is { Length: > 0 } d ? d : null,
                    setIcon = req.IconUrl is not null,
                    icon,
                    category = category?.ToString(),
                    unlock = req.UnlockCategory is true,
                    now = now.UtcDateTime,
                    id,
                }, tx, cancellationToken: ct));
                var updated = (await c.QuerySingleAsync<AppRow>(new CommandDefinition($"{AppSelect} WHERE a.Id = @id", new { id }, tx,
                    cancellationToken: ct))).ToView();
                await AdminTransactional.MarkCatalogDirtyAsync(c, tx, now, ct);
                await audit.AuditAsync(c, tx, actor, "catalog.app.correct", "Application", Id(id), req.Reason, app.Audit(), AuditOf(updated), now);
                return updated;
            }, ct);
        }
        catch (AdminRejection r)
        {
            return r.ToResult<AdminApplicationView>();
        }

        return AdminResult<AdminApplicationView>.Ok(after);
    }

    private sealed class VariantRow
    {
        public long Id { get; set; }
        public long ApplicationId { get; set; }
        public string VariantKey { get; set; } = "";
        public string Label { get; set; } = "";
        public string ModificationType { get; set; } = "";
        public string ProvenanceState { get; set; } = "";
        public DateTime UpdatedAt { get; set; }

        public AdminVariantView ToView() => new(Id, ApplicationId, VariantKey, Label, ModificationType, ProvenanceState, AdminSupport.Utc(UpdatedAt));
    }

    public async Task<AdminResult<AdminVariantView>> UpdateVariantAsync(long id, UpdateVariantRequest req, AdminActor actor, CancellationToken ct)
    {
        if (AdminValidation.CheckReason(req.Reason) is { } reasonError) return AdminResult<AdminVariantView>.Invalid(reasonError);
        if (req.Label is null && req.Modification is null && req.Provenance is null) return AdminResult<AdminVariantView>.Invalid("Nothing to change.");
        if (req.Label is not null && AdminValidation.CheckName(req.Label, "label") is { } labelError) return AdminResult<AdminVariantView>.Invalid(labelError);
        ModificationType? mod = null;
        if (req.Modification is not null)
        {
            if (!AdminValidation.TryParseName<ModificationType>(req.Modification, out var m)) return AdminResult<AdminVariantView>.Invalid("Unknown modification type.");
            mod = m;
        }

        ProvenanceState? prov = null;
        if (req.Provenance is not null)
        {
            if (!AdminValidation.TryParseName<ProvenanceState>(req.Provenance, out var p)) return AdminResult<AdminVariantView>.Invalid("Unknown provenance state.");
            prov = p;
        }

        var now = clock.GetUtcNow();
        const string select = "SELECT Id, ApplicationId, VariantKey, Label, ModificationType, ProvenanceState, UpdatedAt FROM Variants WHERE Id = @id";
        AdminVariantView after;
        try
        {
            after = await db.InTransactionAsync(async (c, tx) =>
            {
                var v = await c.QuerySingleOrDefaultAsync<VariantRow>(new CommandDefinition(select + " FOR UPDATE", new { id }, tx, cancellationToken: ct))
                        ?? throw AdminRejection.NotFound($"Variant {id} not found.");
                await c.ExecuteAsync(new CommandDefinition("""
                    UPDATE Variants SET Label = COALESCE(@label, Label), ModificationType = COALESCE(@mod, ModificationType),
                      ProvenanceState = COALESCE(@prov, ProvenanceState), UpdatedAt = @now
                    WHERE Id = @id
                    """, new { label = req.Label?.Trim(), mod = mod?.ToString(), prov = prov?.ToString(), now = now.UtcDateTime, id }, tx,
                    cancellationToken: ct));
                var updated = (await c.QuerySingleAsync<VariantRow>(new CommandDefinition(select, new { id }, tx, cancellationToken: ct))).ToView();
                await AdminTransactional.MarkCatalogDirtyAsync(c, tx, now, ct);
                await audit.AuditAsync(c, tx, actor, "catalog.variant.update", "Variant", Id(id), req.Reason,
                    new { v.Label, Modification = v.ModificationType, Provenance = v.ProvenanceState },
                    new { updated.Label, updated.Modification, updated.Provenance }, now);
                return updated;
            }, ct);
        }
        catch (AdminRejection r)
        {
            return r.ToResult<AdminVariantView>();
        }

        return AdminResult<AdminVariantView>.Ok(after);
    }

    // ------------------------------------------------------------------ reports

    private sealed class ReportRow
    {
        public long Id { get; set; }
        public string Kind { get; set; } = "";
        public string TargetType { get; set; } = "";
        public long? TargetId { get; set; }
        public string Message { get; set; } = "";
        public string? Contact { get; set; }
        public string State { get; set; } = "";
        public DateTime CreatedAt { get; set; }
        public DateTime? ResolvedAt { get; set; }
        public string? Resolution { get; set; }

        public ReportDto ToDto() => new(Id, Kind, TargetType, TargetId, Message, Contact, State, AdminSupport.Utc(CreatedAt), AdminSupport.Utc(ResolvedAt),
            Resolution);
    }

    private const string ReportColumns = "Id, Kind, TargetType, TargetId, Message, Contact, State, CreatedAt, ResolvedAt, Resolution";

    /// <summary>Lists reports newest first. <c>state</c> (one of <see cref="ReportStates.All"/>) and <c>kind</c> (one of
    /// <see cref="ReportKinds.All"/>) are optional, case-insensitive filters.</summary>
    public async Task<AdminResult<Page<ReportDto>>> ListReportsAsync(string? state, string? kind, string? cursor, int? limit, CancellationToken ct)
    {
        if (AdminCursor.TryCreate(cursor, limit, out var page) is { } pageError) return AdminResult<Page<ReportDto>>.Invalid(pageError);
        if (!AdminValidation.TryOneOf(state, ReportStates.All, out var st))
            return AdminResult<Page<ReportDto>>.Invalid($"state must be one of: {string.Join(", ", ReportStates.All)}.");
        if (!AdminValidation.TryOneOf(kind, ReportKinds.All, out var kd))
            return AdminResult<Page<ReportDto>>.Invalid($"kind must be one of: {string.Join(", ", ReportKinds.All)}.");

        await using var c = await db.OpenAsync(ct);
        var rows = (await c.QueryAsync<ReportRow>(new CommandDefinition($"""
            SELECT {ReportColumns} FROM Reports
            WHERE (@before IS NULL OR Id < @before) AND (@st IS NULL OR State = @st) AND (@kd IS NULL OR Kind = @kd)
            ORDER BY Id DESC LIMIT @take
            """, new { before = page.BeforeId, st, kd, take = page.Limit + 1 }, cancellationToken: ct))).ToList();
        var (items, next) = AdminCursor.Slice(rows, page, r => r.Id);
        return AdminResult<Page<ReportDto>>.Ok(new Page<ReportDto>(items.Select(r => r.ToDto()).ToList(), next, await AdminSupport.CatalogRevisionAsync(c, ct)));
    }

    public async Task<AdminResult<ReportDto>> ResolveReportAsync(long id, ResolveReportRequest req, AdminActor actor, CancellationToken ct)
    {
        if (AdminValidation.CheckReason(req.Reason) is { } reasonError) return AdminResult<ReportDto>.Invalid(reasonError);
        var state = ReportStates.Closed.FirstOrDefault(s => s.Equals(req.State?.Trim(), StringComparison.OrdinalIgnoreCase));
        if (state is null) return AdminResult<ReportDto>.Invalid($"state must be one of: {string.Join(", ", ReportStates.Closed)}.");
        var resolution = req.Resolution?.Trim();
        if (string.IsNullOrEmpty(resolution) || resolution.Length > 2000)
            return AdminResult<ReportDto>.Invalid("resolution is required (at most 2000 characters).");

        var now = clock.GetUtcNow();
        ReportRow after;
        try
        {
            after = await db.InTransactionAsync(async (c, tx) =>
            {
                var r = await c.QuerySingleOrDefaultAsync<ReportRow>(new CommandDefinition(
                    $"SELECT {ReportColumns} FROM Reports WHERE Id = @id FOR UPDATE", new { id }, tx, cancellationToken: ct))
                    ?? throw AdminRejection.NotFound($"Report {id} not found.");
                if (r.State != ReportStates.Open) throw AdminRejection.Conflict($"Report {id} is already {r.State}.");
                await c.ExecuteAsync(new CommandDefinition(
                    "UPDATE Reports SET State = @state, Resolution = @resolution, ResolvedAt = @now WHERE Id = @id",
                    new { state, resolution, now = now.UtcDateTime, id }, tx, cancellationToken: ct));
                await audit.AuditAsync(c, tx, actor, "report.resolve", "Report", Id(id), req.Reason, new { r.State },
                    new { State = state, Resolution = resolution }, now);
                return await c.QuerySingleAsync<ReportRow>(new CommandDefinition($"SELECT {ReportColumns} FROM Reports WHERE Id = @id", new { id }, tx,
                    cancellationToken: ct));
            }, ct);
        }
        catch (AdminRejection r)
        {
            return r.ToResult<ReportDto>();
        }

        return AdminResult<ReportDto>.Ok(after.ToDto());
    }

    // ------------------------------------------------------------------ download health

    private sealed class DownloadRow
    {
        public long LinkId { get; set; }
        public long VersionId { get; set; }
        public string AppName { get; set; } = "";
        public string Version { get; set; } = "";
        public long SourceId { get; set; }
        public string SourceName { get; set; } = "";
        public string Url { get; set; } = "";
        public string State { get; set; } = "";
        public DateTime? LastCheckedAt { get; set; }
        public int ConsecutiveFailures { get; set; }
    }

    public async Task<AdminResult<Page<DownloadHealthDto>>> ListDownloadsAsync(string? state, string? cursor, int? limit, CancellationToken ct)
    {
        if (AdminCursor.TryCreate(cursor, limit, out var page) is { } pageError) return AdminResult<Page<DownloadHealthDto>>.Invalid(pageError);
        if (!AdminValidation.TryParseFilter<LinkState>(state, out var st)) return AdminResult<Page<DownloadHealthDto>>.Invalid("Unknown link state.");
        await using var c = await db.OpenAsync(ct);
        var rows = (await c.QueryAsync<DownloadRow>(new CommandDefinition("""
            SELECT l.Id AS LinkId, l.VersionId, a.Name AS AppName, ver.VersionRaw AS Version, l.SourceId, s.Name AS SourceName, l.Url, l.State,
                   l.LastCheckedAt, l.ConsecutiveFailures
            FROM DownloadLinks l
            JOIN Versions ver ON ver.Id = l.VersionId
            JOIN Variants v ON v.Id = ver.VariantId
            JOIN Applications a ON a.Id = v.ApplicationId
            JOIN Sources s ON s.Id = l.SourceId
            WHERE (@before IS NULL OR l.Id < @before) AND (@st IS NULL OR l.State = @st)
            ORDER BY l.Id DESC LIMIT @take
            """, new { before = page.BeforeId, st = st?.ToString(), take = page.Limit + 1 }, cancellationToken: ct))).ToList();
        var (items, next) = AdminCursor.Slice(rows, page, r => r.LinkId);
        return AdminResult<Page<DownloadHealthDto>>.Ok(new Page<DownloadHealthDto>(items.Select(r => new DownloadHealthDto(r.LinkId, r.VersionId, r.AppName,
            r.Version, r.SourceId, r.SourceName, UrlCanonicalizer.Redact(r.Url), r.State, AdminSupport.Utc(r.LastCheckedAt), r.ConsecutiveFailures)).ToList(),
            next, await AdminSupport.CatalogRevisionAsync(c, ct)));
    }

    private static string Id(long id) => id.ToString(CultureInfo.InvariantCulture);

    private static string Cap(string s, int max) => s.Length <= max ? s : s[..max];

    private static string Capitalize(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];
}
