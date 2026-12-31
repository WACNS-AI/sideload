using System.Globalization;
using Dapper;
using IPAHub.Application.Ports;
using IPAHub.Application.Sources;
using IPAHub.Contracts;
using IPAHub.Contracts.Admin;
using IPAHub.Domain;
using IPAHub.Infrastructure.Icons;
using IPAHub.Infrastructure.Persistence;

namespace IPAHub.Infrastructure.Admin;

/// <summary>The app files found in project releases (ADR 0017) and the decision on an app that was held back. A decision is
/// about one app of one source, so it also covers its later files.</summary>
public sealed class AdminAppFileService(Db db, IAuditLog audit, TimeProvider clock)
{
    private sealed class Row
    {
        public long Id { get; set; }
        public long SourceId { get; set; }
        public string SourceName { get; set; } = "";
        public string? SettingsJson { get; set; }
        public string FileName { get; set; } = "";
        public string Url { get; set; } = "";
        public string ReleaseTag { get; set; } = "";
        public long? SizeBytes { get; set; }
        public DateTime? PublishedAt { get; set; }
        public string? BundleId { get; set; }
        public string? AppKey { get; set; }
        public string? AppName { get; set; }
        public string? AppVersion { get; set; }
        public string State { get; set; } = "";
        public string? Reason { get; set; }
        public string? Sign { get; set; }
        public bool InList { get; set; }
        public DateTime FirstSeenAt { get; set; }
        public DateTime UpdatedAt { get; set; }

        public bool OwnApp => BundleId is not null && AppKey is null && AdapterContext.FromSettings(SettingsJson).BundleId is { } own
            && BundleIdentifier.Canonical(own) == BundleIdentifier.Canonical(BundleId);
    }

    private const string Columns = """
        SELECT f.Id, f.SourceId, s.Name AS SourceName, s.SettingsJson, f.FileName, f.Url, f.ReleaseTag, f.SizeBytes, f.PublishedAt, f.BundleId, f.AppKey, f.AppName,
               f.AppVersion, f.State, f.Reason, IF(f.BundleId IS NULL, NULL, f.Doubt) AS Sign, f.InList, f.FirstSeenAt, f.UpdatedAt
        FROM SourceAppFiles f JOIN Sources s ON s.Id = f.SourceId
        """;

    private static AppFileDto ToDto(Row r) => new(r.Id, r.SourceId, r.SourceName, r.FileName, UrlCanonicalizer.Redact(r.Url), r.ReleaseTag, r.SizeBytes,
        AdminSupport.Utc(r.PublishedAt), r.BundleId, r.AppName, r.AppVersion, r.State, r.Reason, r.InList, r.OwnApp, AdminSupport.Utc(r.FirstSeenAt),
        AdminSupport.Utc(r.UpdatedAt), r.Sign);

    public async Task<AdminResult<Page<AppFileDto>>> ListAsync(string? state, long? source, bool? signs, string? cursor, int? limit, CancellationToken ct)
    {
        if (AdminCursor.TryCreate(cursor, limit, out var page) is { } pageError) return AdminResult<Page<AppFileDto>>.Invalid(pageError);
        if (!AdminValidation.TryParseFilter<AppFileState>(state, out var st)) return AdminResult<Page<AppFileDto>>.Invalid("Unknown file state.");
        await using var c = await db.OpenAsync(ct);
        var rows = (await c.QueryAsync<Row>(new CommandDefinition(Columns + """

            WHERE (@before IS NULL OR f.Id < @before) AND (@st IS NULL OR f.State = @st) AND (@source IS NULL OR f.SourceId = @source)
              AND (@signs IS NULL OR (f.BundleId IS NOT NULL AND f.Doubt IS NOT NULL) = @signs)
            ORDER BY f.Id DESC LIMIT @take
            """, new { before = page.BeforeId, st = st?.ToString(), source, signs, take = page.Limit + 1 }, cancellationToken: ct))).ToList();
        var (items, next) = AdminCursor.Slice(rows, page, r => r.Id);
        return AdminResult<Page<AppFileDto>>.Ok(new Page<AppFileDto>(items.Select(ToDto).ToList(), next, await AdminSupport.CatalogRevisionAsync(c, ct)));
    }

    public async Task<AdminResult<AppFileDto>> DecideAsync(long id, DecideAppFileRequest req, AdminActor actor, CancellationToken ct)
    {
        if (req?.Approve is not { } approve) return AdminResult<AppFileDto>.Invalid("approve must be true or false.");
        if (AdminValidation.CheckReason(req.Reason) is { } reasonError) return AdminResult<AppFileDto>.Invalid(reasonError);
        try
        {
            return AdminResult<AppFileDto>.Ok(await db.InTransactionAsync(async (c, tx) =>
            {
                var file = await c.QuerySingleOrDefaultAsync<Row>(new CommandDefinition(Columns + " WHERE f.Id = @id", new { id }, tx, cancellationToken: ct))
                    ?? throw AdminRejection.NotFound($"App file {id} not found.");
                if (file.BundleId is null) throw AdminRejection.Conflict("The app in this file is not known, so there is nothing to decide.");
                if (file.OwnApp) throw AdminRejection.Conflict("This is the source's own app. Change the source or moderate the app instead.");
                var now = clock.GetUtcNow();
                var app = file.AppKey ?? BundleIdentifier.Canonical(file.BundleId);
                var decision = (approve ? AppFileState.Listed : AppFileState.Rejected).ToString();
                await c.ExecuteAsync(new CommandDefinition("""
                    INSERT INTO SourceApps (SourceId, AppKey, Verdict, CheckedAt, Decision, DecisionReason, DecidedBy, DecidedAt)
                    VALUES (@SourceId, @app, 'Waiting', @now, @decision, @reason, @by, @now)
                    ON DUPLICATE KEY UPDATE Decision = @decision, DecisionReason = @reason, DecidedBy = @by, DecidedAt = @now
                    """, new { file.SourceId, app, now = now.UtcDateTime, decision, reason = req.Reason.Trim(), by = actor.Name.Length <= 200 ? actor.Name : actor.Name[..200] },
                    tx, cancellationToken: ct));
                if (!approve)
                {
                    // At once, without waiting for the fetch, and not after the days a removed listing stays.
                    var urls = (await c.QueryAsync<string>(new CommandDefinition("SELECT Url FROM SourceAppFiles WHERE SourceId = @SourceId AND AppKey = @app",
                        new { file.SourceId, app }, tx, cancellationToken: ct))).ToList();
                    await AppFileReader.WithdrawAsync(c, tx, file.SourceId, urls, now.UtcDateTime, ct);
                }

                // The next fetch must sort the files again although the project did not change.
                await c.ExecuteAsync(new CommandDefinition("DELETE FROM SourceParseState WHERE SourceId = @SourceId", new { file.SourceId }, tx, cancellationToken: ct));
                await AdminTransactional.EnqueueRequestAsync(c, tx, JobType.FetchSource, file.SourceId, AdminSourceService.FetchKey(file.SourceId), now,
                    AdminSourceService.RefreshPriority, AdminSourceService.FetchMaxAttempts, ct);
                await audit.AuditAsync(c, tx, actor, approve ? "app-file.approve" : "app-file.reject", "AppFile", id.ToString(CultureInfo.InvariantCulture),
                    req.Reason, new { file.State }, new { file.SourceId, file.BundleId, Decision = decision }, now);
                return ToDto(file);
            }, ct));
        }
        catch (AdminRejection r)
        {
            return r.ToResult<AppFileDto>();
        }
    }
}
