using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using IPAHub.Application.Ports;
using IPAHub.Contracts;
using IPAHub.Contracts.Admin;
using IPAHub.Domain;
using IPAHub.Infrastructure.Http;
using IPAHub.Infrastructure.Persistence;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MySqlConnector;

namespace IPAHub.Infrastructure.Admin;

/// <summary>
/// Source registry administration and the discovery review queue (spec §5, §13). New sources always wait for
/// approval; approval never happens automatically. Refreshes are queued as FetchSource jobs, never fetched here.
/// A source is Listed or Unlisted (<see cref="SourceVisibility"/>): chosen on create and approve (default Listed) and
/// changed by PATCH, whose side effects (design section 8) commit with the change; the private feed token of an unlisted
/// source is managed by <see cref="AdminFeedTokenService"/>.
/// </summary>
public sealed partial class AdminSourceService(
    Db db,
    ISourceRepository sources,
    IJobQueue jobs,
    IAuditLog audit,
    IOptions<FetcherOptions> fetcher,
    TimeProvider clock,
    ILogger<AdminSourceService>? logger = null)
{
    private readonly ILogger _log = (ILogger?)logger ?? NullLogger.Instance;

    private static readonly JsonSerializerOptions AuditJson = new(JsonSerializerDefaults.Web);

    /// <summary>The error of an unknown <c>visibility</c> in a filter or a request.</summary>
    public const string UnknownVisibility = "Unknown visibility.";

    /// <summary>Manual refreshes and approvals jump ahead of scheduled fetches (priority 100).</summary>
    public const int RefreshPriority = 10;

    /// <summary>Attempt budget of a requested fetch: the job queue's default.</summary>
    public const int FetchMaxAttempts = 5;

    internal const string FetchKeyPrefix = "fetch:";

    public static string FetchKey(long sourceId) => $"{FetchKeyPrefix}{sourceId}";

    // ------------------------------------------------------------------ sources

    /// <summary>Page size of <see cref="ListAsync"/> when none is asked for, and the largest one.</summary>
    public const int ListDefaultLimit = 200;
    public const int ListMaxLimit = 1000;

    /// <summary>The filter of <see cref="ListAsync"/>, shared by the page and its total.</summary>
    private const string ListFilterSql = """
        (@status IS NULL OR Status = @status)
          AND (@trust IS NULL OR TrustState = @trust)
          AND (@rights IS NULL OR RightsState = @rights)
          AND (@visibility IS NULL OR Visibility = @visibility)
          AND (@like IS NULL OR Name LIKE @like OR CanonicalUrl LIKE @like)
        """;

    /// <summary>A page of sources by id: ascending, or descending for <paramref name="order"/> "desc". The cursor is the id of
    /// the last source of the previous page, so a page never repeats or skips a source while others are added.</summary>
    public async Task<AdminResult<AdminSourcePageDto>> ListAsync(string? q, string? status, string? trust, string? rights, string? visibility,
        string? cursor, int? limit, string? order, CancellationToken ct)
    {
        var take = limit ?? ListDefaultLimit;
        if (take is < 1 or > ListMaxLimit) return AdminResult<AdminSourcePageDto>.Invalid($"limit must be between 1 and {ListMaxLimit}.");
        long? after = null;
        if (!string.IsNullOrEmpty(cursor))
        {
            if (!long.TryParse(cursor, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id < 1)
                return AdminResult<AdminSourcePageDto>.Invalid("The cursor is not valid.");
            after = id;
        }

        if (!AdminValidation.TryOneOf(order, ["asc", "desc"], out var direction)) return AdminResult<AdminSourcePageDto>.Invalid("order must be asc or desc.");
        if (!AdminValidation.TryParseFilter<SourceStatus>(status, out var st)) return AdminResult<AdminSourcePageDto>.Invalid("Unknown status.");
        if (!AdminValidation.TryParseFilter<TrustState>(trust, out var tr)) return AdminResult<AdminSourcePageDto>.Invalid("Unknown trust state.");
        if (!AdminValidation.TryParseFilter<RightsState>(rights, out var rs)) return AdminResult<AdminSourcePageDto>.Invalid("Unknown rights state.");
        if (!AdminValidation.TryParseFilter<SourceVisibility>(visibility, out var vis)) return AdminResult<AdminSourcePageDto>.Invalid(UnknownVisibility);
        var term = q?.Trim();
        if (term is { Length: > 200 }) return AdminResult<AdminSourcePageDto>.Invalid("q must be at most 200 characters.");

        await using var c = await db.OpenAsync(ct);
        var args = new
        {
            after,
            status = st?.ToString(),
            trust = tr?.ToString(),
            rights = rs?.ToString(),
            visibility = vis?.ToString(),
            like = string.IsNullOrEmpty(term) ? null : AdminValidation.LikeContains(term),
            take = take + 1,
        };
        var keyset = direction == "desc" ? "(@after IS NULL OR Id < @after) ORDER BY Id DESC" : "(@after IS NULL OR Id > @after) ORDER BY Id";
        var rows = (await c.QueryAsync<SourceRepository.Row>(new CommandDefinition(
            $"SELECT {SourceRepository.Columns} FROM Sources WHERE {ListFilterSql} AND {keyset} LIMIT @take", args, cancellationToken: ct))).ToList();
        var total = await c.ExecuteScalarAsync<long>(new CommandDefinition($"SELECT COUNT(*) FROM Sources WHERE {ListFilterSql}", args, cancellationToken: ct));
        // The extra row only says that there is a next page.
        var items = rows.Take(take).ToList();
        var next = rows.Count > take ? Id(items[^1].Id) : null;
        var ids = items.Select(r => r.Id).ToArray();
        var settings = ids.Length == 0
            ? new Dictionary<long, string?>()
            : (await c.QueryAsync<(long Id, string? SettingsJson)>(new CommandDefinition(
                "SELECT Id, SettingsJson FROM Sources WHERE Id IN @ids", new { ids }, cancellationToken: ct))).ToDictionary(r => r.Id, r => r.SettingsJson);
        var revision = await AdminSupport.CatalogRevisionAsync(c, ct);
        return AdminResult<AdminSourcePageDto>.Ok(new AdminSourcePageDto(
            items.Select(r => AdminSupport.ToDto(r.ToRecord(), settings.GetValueOrDefault(r.Id))).ToList(), next, total, revision));
    }

    public async Task<AdminResult<AdminSourceDto>> GetAsync(long id, CancellationToken ct)
    {
        if (await sources.GetAsync(id, ct) is not { } s) return AdminResult<AdminSourceDto>.NotFound($"Source {id} not found.");
        await using var c = await db.OpenAsync(ct);
        return AdminResult<AdminSourceDto>.Ok(AdminSupport.ToDto(s, await AdminSupport.SettingsJsonAsync(c, id, null, ct)));
    }

    /// <summary>The visibility of a create or approve request: blank means Listed; anything else must be a
    /// <see cref="SourceVisibility"/> name. False for an unknown value.</summary>
    public static bool TryParseRequestedVisibility(string? value, out SourceVisibility visibility)
    {
        visibility = SourceVisibility.Listed;
        return string.IsNullOrWhiteSpace(value) || AdminValidation.TryParseName(value, out visibility);
    }

    /// <summary>Adds a source directly. It enters PendingApproval with unknown rights and unreviewed trust, Listed unless
    /// the request asks for Unlisted.</summary>
    public async Task<AdminResult<AdminSourceDto>> CreateAsync(CreateSourceRequest req, AdminActor actor, CancellationToken ct)
    {
        if (AdminValidation.CheckReason(req.Reason) is { } reasonError) return AdminResult<AdminSourceDto>.Invalid(reasonError);
        if (!UrlCanonicalizer.TryCanonicalize(req.Url, out var canonical, fetcher.Value.AllowHttp))
            return AdminResult<AdminSourceDto>.Invalid("The URL must be an absolute https URL without user info.");
        if (PrivateFeedUrlGuard.CarriesFeedToken(req.Url) || PrivateFeedUrlGuard.CarriesFeedToken(canonical))
            return AdminResult<AdminSourceDto>.Invalid(PrivateFeedUrlGuard.Refusal);
        var format = SourceFormat.Unknown;
        if (!string.IsNullOrWhiteSpace(req.Format) && !AdminValidation.TryParseName(req.Format, out format))
            return AdminResult<AdminSourceDto>.Invalid("Unknown format.");
        // A Telegram channel is one source however its address is written, and nothing else can have its format (ADR 0016).
        var telegram = TelegramChannelUrl.TryParse(canonical, out var channelUrl, out var channelName);
        if (!telegram && TelegramChannelUrl.TryParsePrivate(canonical, out channelUrl, out var privateId))
            (telegram, channelName) = (true, $"Private Telegram channel {Id(privateId)}");
        if (!telegram && (TelegramChannelUrl.IsTelegramHost(canonical) || format == SourceFormat.Telegram))
            return AdminResult<AdminSourceDto>.Invalid("Enter the address of a public Telegram channel, such as https://t.me/name. Add a private one on the Telegram page.");
        if (telegram && format is not (SourceFormat.Unknown or SourceFormat.Telegram))
            return AdminResult<AdminSourceDto>.Invalid("A Telegram address needs the format Telegram.");
        if (telegram) (canonical, format) = (channelUrl, SourceFormat.Telegram);
        if (!TryParseRequestedVisibility(req.Visibility, out var visibility)) return AdminResult<AdminSourceDto>.Invalid(UnknownVisibility);
        var name = string.IsNullOrWhiteSpace(req.Name) ? telegram ? channelName : new Uri(canonical).Host : req.Name.Trim();
        if (AdminValidation.CheckName(name) is { } nameError) return AdminResult<AdminSourceDto>.Invalid(nameError);
        var settings = SourceSettings.Check(req.SettingsJson);
        if (settings.Error is { } settingsError) return AdminResult<AdminSourceDto>.Invalid(settingsError);

        await using (var lookup = await db.OpenAsync(ct))
            if (await SourceDuplicates.FindByUrlAsync(lookup, null, canonical, ct) is { } existing)
                return AdminResult<AdminSourceDto>.Conflict($"This URL is already registered as source {existing}.");

        // The source, its settings and the audit row commit together.
        var now = clock.GetUtcNow();
        try
        {
            var (created, storedSettings) = await db.InTransactionAsync(async (c, tx) =>
            {
                var id = await c.ExecuteScalarAsync<long>(new CommandDefinition("""
                    INSERT INTO Sources (Name, CanonicalUrl, UrlHash, Format, Status, TrustState, RightsState, ActivityTier, SettingsJson, Visibility,
                      CreatedAt, UpdatedAt)
                    VALUES (@name, @canonical, @hash, @format, @status, @trust, @rights, @tier, @settings, @visibility, @now, @now);
                    SELECT LAST_INSERT_ID();
                    """, new
                {
                    name,
                    canonical,
                    hash = UrlCanonicalizer.Hash(canonical),
                    format = format.ToString(),
                    status = nameof(SourceStatus.PendingApproval),
                    trust = nameof(TrustState.Unreviewed),
                    rights = nameof(RightsState.Unknown),
                    tier = nameof(ActivityTier.Normal),
                    settings = settings.Json,
                    visibility = visibility.ToString(),
                    now = now.UtcDateTime,
                }, tx, cancellationToken: ct));
                var record = await LoadSourceAsync(c, tx, id, ct);
                var stored = await AdminSupport.SettingsJsonAsync(c, id, tx, ct);
                await audit.AuditAsync(c, tx, actor, "source.create", "Source", Id(id), req.Reason, null, AdminSupport.AuditView(record, stored), now);
                return (record, stored);
            }, ct);
            return AdminResult<AdminSourceDto>.Ok(AdminSupport.ToDto(created, storedSettings));
        }
        catch (MySqlException ex) when (AdminSupport.IsDuplicateKey(ex))
        {
            return AdminResult<AdminSourceDto>.Conflict("This URL is already registered.");
        }
    }

    private static async Task<SourceRecord> LoadSourceAsync(MySqlConnection c, MySqlTransaction tx, long id, CancellationToken ct) =>
        (await c.QuerySingleAsync<SourceRepository.Row>(new CommandDefinition(
            $"SELECT {SourceRepository.Columns} FROM Sources WHERE Id = @id", new { id }, tx, cancellationToken: ct))).ToRecord();

    public async Task<AdminResult<AdminSourceDto>> UpdateAsync(long id, UpdateSourceRequest req, AdminActor actor, CancellationToken ct)
    {
        if (AdminValidation.CheckReason(req.Reason) is { } reasonError) return AdminResult<AdminSourceDto>.Invalid(reasonError);
        if (req.Name is null && req.Status is null && req.Trust is null && req.Rights is null && req.RightsEvidence is null && req.Format is null
            && req.PollOverrideMinutes is null && req.ClearPollOverride is not true && req.SettingsJson is null && req.Visibility is null)
            return AdminResult<AdminSourceDto>.Invalid("Nothing to change.");
        var settings = SourceSettings.Check(req.SettingsJson);
        if (settings.Error is { } settingsError) return AdminResult<AdminSourceDto>.Invalid(settingsError);

        // Validate everything that does not depend on the current row before taking a lock.
        if (req.Name is not null && AdminValidation.CheckName(req.Name) is { } nameError) return AdminResult<AdminSourceDto>.Invalid(nameError);
        SourceStatus? newStatus = null;
        if (req.Status is not null)
        {
            if (!AdminValidation.TryParseName<SourceStatus>(req.Status, out var s)) return AdminResult<AdminSourceDto>.Invalid("Unknown status.");
            newStatus = s;
        }

        TrustState? newTrust = null;
        if (req.Trust is not null)
        {
            if (!AdminValidation.TryParseName<TrustState>(req.Trust, out var t)) return AdminResult<AdminSourceDto>.Invalid("Unknown trust state.");
            newTrust = t;
        }

        RightsState? newRights = null;
        if (req.Rights is not null)
        {
            if (!AdminValidation.TryParseName<RightsState>(req.Rights, out var r)) return AdminResult<AdminSourceDto>.Invalid("Unknown rights state.");
            newRights = r;
        }

        SourceFormat? newFormat = null;
        if (req.Format is not null)
        {
            if (!AdminValidation.TryParseName<SourceFormat>(req.Format, out var f)) return AdminResult<AdminSourceDto>.Invalid("Unknown format.");
            newFormat = f;
        }

        SourceVisibility? newVisibility = null;
        if (req.Visibility is not null)
        {
            if (!AdminValidation.TryParseName<SourceVisibility>(req.Visibility, out var v)) return AdminResult<AdminSourceDto>.Invalid(UnknownVisibility);
            newVisibility = v;
        }

        if (req.RightsEvidence is { Length: > 2000 }) return AdminResult<AdminSourceDto>.Invalid("rightsEvidence must be at most 2000 characters.");
        if (req.PollOverrideMinutes is not null && req.ClearPollOverride is true)
            return AdminResult<AdminSourceDto>.Invalid("Set pollOverrideMinutes or clearPollOverride, not both.");
        if (req.PollOverrideMinutes is { } poll && (poll < AdminValidation.PollOverrideMin || poll > AdminValidation.PollOverrideMax))
            return AdminResult<AdminSourceDto>.Invalid(
                $"pollOverrideMinutes must be between {AdminValidation.PollOverrideMin} and {AdminValidation.PollOverrideMax}.");

        var now = clock.GetUtcNow();
        string? settingsAfter;
        bool visibilityChanged;
        try
        {
            (visibilityChanged, settingsAfter) = await db.InTransactionAsync(async (c, tx) =>
            {
                var row = await c.QuerySingleOrDefaultAsync<SourceRepository.Row>(new CommandDefinition(
                    $"SELECT {SourceRepository.Columns} FROM Sources WHERE Id = @id FOR UPDATE", new { id }, tx, cancellationToken: ct))
                    ?? throw AdminRejection.NotFound($"Source {id} not found.");
                var b = row.ToRecord();
                if (newStatus is { } to && to != b.Status && !SourceLifecycle.CanTransitionByAdmin(b.Status, to))
                    throw AdminRejection.Conflict($"A source cannot move from {b.Status} to {to}.");

                if (newFormat is { } nf && (nf == SourceFormat.Telegram) != (b.Format == SourceFormat.Telegram))
                    throw AdminRejection.Conflict("The format of a Telegram source, and only of one, is Telegram.");

                var evidence = req.RightsEvidence is null ? b.RightsEvidence : req.RightsEvidence.Trim() is { Length: > 0 } e ? e : null;
                var a = b with
                {
                    Name = req.Name?.Trim() ?? b.Name,
                    Status = newStatus ?? b.Status,
                    TrustState = newTrust ?? b.TrustState,
                    RightsState = newRights ?? b.RightsState,
                    RightsEvidence = evidence,
                    Format = newFormat ?? b.Format,
                    PollOverrideMinutes = req.ClearPollOverride is true ? null : req.PollOverrideMinutes ?? b.PollOverrideMinutes,
                    // Approving or re-enabling a source schedules its next fetch immediately.
                    NextRunAt = newStatus == SourceStatus.Active && b.Status != SourceStatus.Active ? now : b.NextRunAt,
                    Visibility = newVisibility ?? b.Visibility,
                    UpdatedAt = now,
                };
                await c.ExecuteAsync(new CommandDefinition("""
                    UPDATE Sources SET Name = @Name, Status = @Status, TrustState = @Trust, RightsState = @Rights, RightsEvidence = @Evidence,
                      Format = @Format, PollOverrideMinutes = @Poll, NextRunAt = @NextRunAt, UpdatedAt = @now, RowVersion = RowVersion + 1
                    WHERE Id = @id
                    """, new
                {
                    a.Name,
                    Status = a.Status.ToString(),
                    Trust = a.TrustState.ToString(),
                    Rights = a.RightsState.ToString(),
                    Evidence = a.RightsEvidence,
                    Format = a.Format.ToString(),
                    Poll = a.PollOverrideMinutes,
                    NextRunAt = a.NextRunAt?.UtcDateTime,
                    now = now.UtcDateTime,
                    id,
                }, tx, cancellationToken: ct));

                // A visibility change (design section 8): the transition itself (visibility, parse fingerprint, revision;
                // Unlisted to Listed also the token, the stated metadata and the held listings), then the jobs it needs.
                var transition = await SourceVisibilityTransitions.ApplyAsync(c, tx, id, b.Visibility, a.Visibility, now.UtcDateTime, ct);
                if (transition.Changed)
                {
                    // Taking a source off the public surfaces publishes at once, as a takedown does.
                    if (b.Visibility == SourceVisibility.Listed && a.Visibility == SourceVisibility.Unlisted)
                        await AdminTransactional.EnqueuePublishAsync(c, tx, now, ct);
                    // The next fetch applies the document again (its fingerprint is gone): it writes the stated metadata
                    // (now Unlisted) or adopts the placeholders and promotes the held listings (now Listed).
                    if (SourceLifecycle.IsPolled(a.Status))
                        await AdminTransactional.EnqueueRequestAsync(c, tx, JobType.FetchSource, id, FetchKey(id), now, RefreshPriority, FetchMaxAttempts,
                            ct);
                    if (transition.TokenCleared) a = a with { FeedTokenPrefix = null, FeedTokenCreatedAt = null };
                }

                // Granting rights publishes what was already observed. Ingestion only promotes PendingReview listings
                // when it applies new content, so an unchanged upstream (304 or same hash) would otherwise keep them
                // unpublished. Moderation decisions (Excluded, TakenDown) are left alone, as the writer does.
                if (RightsGrantPromotionSql(b, a) is { } promote)
                    await c.ExecuteAsync(new CommandDefinition(promote, new { ids = new[] { id } }, tx, cancellationToken: ct));

                var oldSettings = await AdminSupport.SettingsJsonAsync(c, id, tx, ct);
                var newSettings = oldSettings;
                if (settings.Provided && !SourceSettings.SameSettings(oldSettings, settings.Json))
                {
                    await c.ExecuteAsync(new CommandDefinition("UPDATE Sources SET SettingsJson = @json WHERE Id = @id", new { json = settings.Json, id }, tx,
                        cancellationToken: ct));
                    newSettings = await AdminSupport.SettingsJsonAsync(c, id, tx, ct);
                }

                if (AffectsPublication(b, a)) await AdminTransactional.MarkCatalogDirtyAsync(c, tx, now, ct);
                var afterView = AdminSupport.AuditView(a, newSettings);
                await audit.AuditAsync(c, tx, actor, "source.update", "Source", Id(id), req.Reason, AdminSupport.AuditView(b, oldSettings),
                    transition.TokenCleared ? WithTokenRevoked(afterView) : afterView, now);
                return (transition.Changed, newSettings);
            }, ct);
        }
        catch (AdminRejection r)
        {
            return r.ToResult<AdminSourceDto>();
        }

        // What the source supplied under its old visibility is re-evaluated now rather than at its next observation: the
        // display fields it filled under another provider and its published tags (SourcePublicationSweep). After the commit,
        // never inside the transaction (the sweep locks bundle ids first, as the writer does). The change is committed
        // either way. A failed or lost sweep (an error, a restart) is repeated in effect by the observation the change
        // queued above, inside its transaction: it applies the document again (the parse fingerprint is gone), and the
        // writer then withholds the display fields an Unlisted source filled and removes its tags, as the sweep would.
        if (visibilityChanged)
        {
            try
            {
                await SourcePublicationSweep.ApplyAsync(db, id, now, CancellationToken.None);
            }
#pragma warning disable CA1031 // The visibility change is committed; the sweep is a best-effort follow-up.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                _log.LogWarning(ex, "The publication sweep of source {SourceId} after its visibility change failed; its next observation applies the same rule.",
                    id);
            }
        }

        return AdminResult<AdminSourceDto>.Ok(AdminSupport.ToDto((await sources.GetAsync(id, CancellationToken.None))!, settingsAfter));
    }

    /// <summary>
    /// The statement that promotes a source's PendingReview listings when an update grants its rights, or null when none
    /// runs. Not a grant: null. A grant in a request that moves the source from Unlisted to Listed: null, its rows wait for
    /// the forced observation that adopts their placeholders first (design section 8). A grant to a source that is Listed
    /// after the update: only rows whose application, variant and version are not placeholders
    /// (<see cref="SourceVisibilityTransitions.NoPlaceholderSql"/>). A grant to a source that is Unlisted after the update:
    /// every PendingReview row, as before (nothing it lists is public; the private feed shows them).
    /// The statement takes one parameter, <c>@ids</c> (the sources).
    /// </summary>
    public static string? RightsGrantPromotionSql(SourceRecord before, SourceRecord after)
    {
        if (after.RightsState != RightsState.Permitted || before.RightsState == RightsState.Permitted) return null;
        if (before.Visibility == SourceVisibility.Unlisted && after.Visibility == SourceVisibility.Listed) return null;
        return after.Visibility == SourceVisibility.Listed ? PromoteNonPlaceholderSql : PromoteAllSql;
    }

    /// <summary>Promotes every PendingReview row of the source (an unlisted source after a rights grant).</summary>
    public const string PromoteAllSql =
        "UPDATE VersionSources SET Eligibility = 'Eligible' WHERE SourceId IN @ids AND Eligibility = 'PendingReview'";

    /// <summary>Promotes the PendingReview rows of the source whose application, variant and version are not placeholders
    /// (a listed source after a rights grant).</summary>
    public const string PromoteNonPlaceholderSql = $"""
        UPDATE VersionSources vs
        JOIN Versions ver ON ver.Id = vs.VersionId
        JOIN Variants v ON v.Id = ver.VariantId
        JOIN Applications a ON a.Id = v.ApplicationId
        SET vs.Eligibility = 'Eligible'
        WHERE vs.SourceId IN @ids AND vs.Eligibility = 'PendingReview' AND {SourceVisibilityTransitions.NoPlaceholderSql}
        """;

    /// <summary>The audit After view of a source update that cleared the private feed token (Unlisted to Listed): the
    /// view (web-cased, as the audit log writes it) with <c>tokenRevoked: true</c>.</summary>
    public static JsonObject WithTokenRevoked(object view)
    {
        var node = JsonSerializer.SerializeToNode(view, view.GetType(), AuditJson) as JsonObject ?? new JsonObject();
        node["tokenRevoked"] = true;
        return node;
    }

    /// <summary>True when the change can alter what is published: eligibility flips, a quarantine/block, any rights change,
    /// or any visibility change (Listed to Unlisted takes the source out of every public surface; the other way starts
    /// it contributing).</summary>
    public static bool AffectsPublication(SourceRecord before, SourceRecord after) =>
        PublicationPolicy.SourceIsPublishable(before.Status, before.TrustState, before.RightsState, before.Visibility)
        != PublicationPolicy.SourceIsPublishable(after.Status, after.TrustState, after.RightsState, after.Visibility)
        || (after.TrustState != before.TrustState && after.TrustState is TrustState.Quarantined or TrustState.Blocked)
        || after.RightsState != before.RightsState
        || after.Visibility != before.Visibility;

    public async Task<AdminResult<BulkResultDto>> BulkAsync(BulkSourceRequest req, AdminActor actor, CancellationToken ct)
    {
        if (AdminValidation.CheckReason(req.Reason) is { } reasonError) return AdminResult<BulkResultDto>.Invalid(reasonError);
        var action = req.Action?.Trim().ToLowerInvariant();
        if (action is null || !SourceBulkActions.All.Contains(action))
            return AdminResult<BulkResultDto>.Invalid($"action must be one of: {string.Join(", ", SourceBulkActions.All)}.");
        var ids = (req.Ids ?? []).Where(i => i > 0).Distinct().ToArray();
        if (ids.Length == 0) return AdminResult<BulkResultDto>.Invalid("ids must contain at least one source id.");
        if (ids.Length > AdminValidation.BulkMax) return AdminResult<BulkResultDto>.Invalid($"At most {AdminValidation.BulkMax} sources per bulk action.");
        if (SourceBulkActions.WithValue.Contains(action)) return await BulkSetAsync(ids, action, req, actor, ct);
        if (req.Value is not null || req.RightsEvidence is not null)
            return AdminResult<BulkResultDto>.Invalid($"value and rightsEvidence go only with {string.Join(", ", SourceBulkActions.WithValue)}.");

        SourceStatus? target = action switch
        {
            SourceBulkActions.Enable => SourceStatus.Active,
            SourceBulkActions.Disable => SourceStatus.Disabled,
            SourceBulkActions.Quarantine => SourceStatus.Quarantined,
            SourceBulkActions.Retire => SourceStatus.Retired,
            _ => null,
        };

        bool Applies(SourceRecord s) => target is { } t
            ? s.Status != t && SourceLifecycle.CanTransitionByAdmin(s.Status, t)
            : SourceLifecycle.IsPolled(s.Status);

        var now = clock.GetUtcNow();
        if (req.Preview)
        {
            await using var c = await db.OpenAsync(ct);
            var rows = await c.QueryAsync<SourceRepository.Row>(new CommandDefinition(
                $"SELECT {SourceRepository.Columns} FROM Sources WHERE Id IN @ids", new { ids }, cancellationToken: ct));
            return AdminResult<BulkResultDto>.Ok(new BulkResultDto(rows.Select(r => r.ToRecord()).Count(Applies), false));
        }

        var affected = await db.InTransactionAsync(async (c, tx) =>
        {
            var rows = (await c.QueryAsync<SourceRepository.Row>(new CommandDefinition(
                $"SELECT {SourceRepository.Columns} FROM Sources WHERE Id IN @ids ORDER BY Id FOR UPDATE", new { ids }, tx, cancellationToken: ct)))
                .Select(r => r.ToRecord()).Where(Applies).ToList();
            if (target is { } t && rows.Count > 0)
                await c.ExecuteAsync(new CommandDefinition("""
                    UPDATE Sources SET Status = @status,
                      NextRunAt = CASE WHEN @activate THEN @now ELSE NextRunAt END,
                      UpdatedAt = @now, RowVersion = RowVersion + 1
                    WHERE Id IN @ids
                    """, new { status = t.ToString(), activate = t == SourceStatus.Active, now = now.UtcDateTime, ids = rows.Select(r => r.Id).ToArray() }, tx,
                    cancellationToken: ct));

            // The status change, the dirty catalog, the queued refreshes and the audit row commit together.
            if (target is { } status)
            {
                if (rows.Any(s => AffectsPublication(s, s with { Status = status }))) await AdminTransactional.MarkCatalogDirtyAsync(c, tx, now, ct);
            }
            else
            {
                foreach (var s in rows)
                    await AdminTransactional.EnqueueRequestAsync(c, tx, JobType.FetchSource, s.Id, FetchKey(s.Id), now, RefreshPriority, FetchMaxAttempts, ct);
            }

            await audit.AuditAsync(c, tx, actor, "source.bulk." + action, "Source", "bulk", req.Reason,
                new { Sources = rows.Select(s => new { s.Id, Status = s.Status.ToString() }).ToList() },
                new { Action = action, Status = target?.ToString(), Ids = rows.Select(s => s.Id).ToList() }, now);
            return rows;
        }, ct);

        return AdminResult<BulkResultDto>.Ok(new BulkResultDto(affected.Count, true));
    }

    /// <summary>
    /// The set-rights, set-trust and set-visibility bulk actions. Each selected source whose value would change goes
    /// through <see cref="UpdateAsync"/>, so every rule of a single edit holds in bulk: the rights-grant promotion, the
    /// visibility transition and its publication sweep, the dirty catalog and one source.update audit row per source with
    /// the bulk reason. One more audit row (source.bulk.&lt;action&gt;) records the request. Each source is its own
    /// transaction (a visibility sweep must run after its commit), so a source that fails is counted in Failed and the
    /// others still change.
    /// </summary>
    private async Task<AdminResult<BulkResultDto>> BulkSetAsync(long[] ids, string action, BulkSourceRequest req, AdminActor actor, CancellationToken ct)
    {
        var raw = req.Value?.Trim();
        if (string.IsNullOrEmpty(raw)) return AdminResult<BulkResultDto>.Invalid($"value is required for {action}.");
        if (action != SourceBulkActions.SetRights && req.RightsEvidence is not null)
            return AdminResult<BulkResultDto>.Invalid($"rightsEvidence goes only with {SourceBulkActions.SetRights}.");

        string? evidence = null;
        Func<SourceRecord, bool> applies;
        string? trust = null, rights = null, visibility = null;
        switch (action)
        {
            case SourceBulkActions.SetRights:
            {
                if (!AdminValidation.TryParseName<RightsState>(raw, out var r)) return AdminResult<BulkResultDto>.Invalid("Unknown rights state.");
                if (req.RightsEvidence is { Length: > 2000 }) return AdminResult<BulkResultDto>.Invalid("rightsEvidence must be at most 2000 characters.");
                evidence = req.RightsEvidence?.Trim() is { Length: > 0 } e ? e : null;
                // A single edit can leave the evidence empty; granting many sources at once cannot.
                if (r == RightsState.Permitted && evidence is null)
                    return AdminResult<BulkResultDto>.Invalid("rightsEvidence is required to set many sources to Permitted.");
                rights = r.ToString();
                applies = s => s.RightsState != r || (evidence is not null && evidence != s.RightsEvidence);
                break;
            }
            case SourceBulkActions.SetTrust:
            {
                if (!AdminValidation.TryParseName<TrustState>(raw, out var t)) return AdminResult<BulkResultDto>.Invalid("Unknown trust state.");
                trust = t.ToString();
                applies = s => s.TrustState != t;
                break;
            }
            default:
            {
                if (!AdminValidation.TryParseName<SourceVisibility>(raw, out var v)) return AdminResult<BulkResultDto>.Invalid(UnknownVisibility);
                visibility = v.ToString();
                applies = s => s.Visibility != v;
                break;
            }
        }

        List<long> targets;
        await using (var c = await db.OpenAsync(ct))
        {
            var rows = await c.QueryAsync<SourceRepository.Row>(new CommandDefinition(
                $"SELECT {SourceRepository.Columns} FROM Sources WHERE Id IN @ids ORDER BY Id", new { ids }, cancellationToken: ct));
            targets = rows.Select(r => r.ToRecord()).Where(applies).Select(s => s.Id).ToList();
        }

        if (req.Preview) return AdminResult<BulkResultDto>.Ok(new BulkResultDto(targets.Count, false));

        var changed = new List<long>();
        var failed = new List<long>();
        var update = new UpdateSourceRequest(Name: null, Status: null, Trust: trust, Rights: rights, RightsEvidence: evidence, Format: null,
            PollOverrideMinutes: null, ClearPollOverride: null, Reason: req.Reason, SettingsJson: null, Visibility: visibility);
        try
        {
            foreach (var id in targets)
            {
                // Cancellation is honoured between sources only: a source that has started is finished.
                ct.ThrowIfCancellationRequested();
                try
                {
                    var result = await UpdateAsync(id, update, actor, CancellationToken.None);
                    if (result.IsOk) changed.Add(id);
                    else failed.Add(id);
                }
#pragma warning disable CA1031 // One source's failure (a deadlock, a lock timeout) must not stop the others or lose the summary.
                catch (Exception ex)
#pragma warning restore CA1031
                {
                    _log.LogWarning(ex, "Bulk {Action} could not change source {SourceId}.", action, id);
                    failed.Add(id);
                }
            }
        }
        finally
        {
            // The summary row is written whatever happened, so the audit log always says which sources changed.
            await audit.AuditAsync(actor, "source.bulk." + action, "Source", "bulk", req.Reason, null,
                new { Action = action, Value = rights ?? trust ?? visibility, Ids = changed, Failed = failed }, clock.GetUtcNow());
        }

        if (failed.Count > 0)
            _log.LogWarning("Bulk {Action} could not change {Failed} of {Total} sources: {Ids}.", action, failed.Count, targets.Count, failed);

        return AdminResult<BulkResultDto>.Ok(new BulkResultDto(changed.Count, true, failed.Count));
    }

    /// <summary>Queues an immediate fetch. The job queue de-duplicates by key, so repeated clicks are harmless.</summary>
    public async Task<AdminResult<QueuedView>> RefreshAsync(long id, string? reason, AdminActor actor, CancellationToken ct)
    {
        if (AdminValidation.CheckReason(reason) is { } reasonError) return AdminResult<QueuedView>.Invalid(reasonError);
        var s = await sources.GetAsync(id, ct);
        if (s is null) return AdminResult<QueuedView>.NotFound($"Source {id} not found.");
        if (!SourceLifecycle.IsPolled(s.Status))
            return AdminResult<QueuedView>.Conflict($"Source {id} is {s.Status}; only approved, polled sources can be refreshed.");
        var now = clock.GetUtcNow();
        var created = await jobs.EnqueueAsync(JobType.FetchSource, id, FetchKey(id), now, RefreshPriority, null, CancellationToken.None);
        await audit.AuditAsync(actor, "source.refresh", "Source", Id(id), reason!, null, new { Queued = FetchKey(id) }, now);
        return AdminResult<QueuedView>.Ok(new QueuedView(nameof(JobType.FetchSource), id, created));
    }

    /// <summary>Fetch history of one source, newest first, with the content hash of each received document (admin only;
    /// the public health API returns <see cref="FetchSampleDto"/> without it).</summary>
    public async Task<AdminResult<IReadOnlyList<AdminFetchSampleDto>>> HistoryAsync(long id, int? limit, CancellationToken ct)
    {
        var take = limit ?? 100;
        if (take is < 1 or > 500) return AdminResult<IReadOnlyList<AdminFetchSampleDto>>.Invalid("limit must be between 1 and 500.");
        await using var c = await db.OpenAsync(ct);
        if (await c.ExecuteScalarAsync<long?>(new CommandDefinition("SELECT Id FROM Sources WHERE Id = @id", new { id }, cancellationToken: ct)) is null)
            return AdminResult<IReadOnlyList<AdminFetchSampleDto>>.NotFound($"Source {id} not found.");
        var rows = await c.QueryAsync<(DateTime StartedAt, int DurationMs, int? HttpStatus, string Result, long? Bytes, string? ErrorCode, int? EntryCount,
            string? ContentHash)>(
            new CommandDefinition("""
                SELECT StartedAt, DurationMs, HttpStatus, Result, Bytes, ErrorCode, EntryCount, ContentHash
                FROM SourceFetchHistory WHERE SourceId = @id ORDER BY StartedAt DESC, Id DESC LIMIT @take
                """, new { id, take }, cancellationToken: ct));
        return AdminResult<IReadOnlyList<AdminFetchSampleDto>>.Ok(rows
            .Select(r => new AdminFetchSampleDto(AdminSupport.Utc(r.StartedAt), r.DurationMs, r.HttpStatus, r.Result, r.Bytes, r.ErrorCode, r.EntryCount,
                string.IsNullOrWhiteSpace(r.ContentHash) ? null : r.ContentHash))
            .ToList());
    }

    // ------------------------------------------------------------------ discovery candidates

    private sealed class CandidateRow
    {
        public long Id { get; set; }
        public string Url { get; set; } = "";
        public string State { get; set; } = "";
        public string? DiscoveredFrom { get; set; }
        public long? DiscoveredFromSourceId { get; set; }
        public string? SubmittedBy { get; set; }
        public string? DetectedFormat { get; set; }
        public string? DetectedName { get; set; }
        public int? DetectedEntryCount { get; set; }
        public string? Evidence { get; set; }
        public string? ReviewNote { get; set; }
        public long? ApprovedSourceId { get; set; }
        public DateTime FirstSeenAt { get; set; }
        public DateTime LastSeenAt { get; set; }

        public CandidateDto ToDto() => new(Id, UrlCanonicalizer.Redact(Url), State,
            DiscoveredFrom is null ? null : UrlCanonicalizer.Redact(DiscoveredFrom), SubmittedBy, DetectedFormat, DetectedName, DetectedEntryCount,
            Evidence, ReviewNote, AdminSupport.Utc(FirstSeenAt), AdminSupport.Utc(LastSeenAt));
    }

    private const string CandidateColumns = """
        Id, Url, State, DiscoveredFrom, DiscoveredFromSourceId, SubmittedBy, DetectedFormat, DetectedName, DetectedEntryCount, Evidence,
        ReviewNote, ApprovedSourceId, FirstSeenAt, LastSeenAt
        """;

    /// <summary>States still waiting for a decision.</summary>
    public static bool IsReviewable(CandidateState s) => s is CandidateState.Discovered or CandidateState.Validating or CandidateState.PendingReview;

    public async Task<AdminResult<Page<CandidateDto>>> ListCandidatesAsync(string? state, string? cursor, int? limit, CancellationToken ct)
    {
        if (AdminCursor.TryCreate(cursor, limit, out var page) is { } pageError) return AdminResult<Page<CandidateDto>>.Invalid(pageError);
        if (!AdminValidation.TryParseFilter<CandidateState>(state, out var st)) return AdminResult<Page<CandidateDto>>.Invalid("Unknown candidate state.");
        await using var c = await db.OpenAsync(ct);
        var rows = (await c.QueryAsync<CandidateRow>(new CommandDefinition($"""
            SELECT {CandidateColumns} FROM DiscoveryCandidates
            WHERE (@before IS NULL OR Id < @before) AND (@state IS NULL OR State = @state)
            ORDER BY Id DESC LIMIT @take
            """, new { before = page.BeforeId, state = st?.ToString(), take = page.Limit + 1 }, cancellationToken: ct))).ToList();
        var (items, next) = AdminCursor.Slice(rows, page, r => r.Id);
        return AdminResult<Page<CandidateDto>>.Ok(new Page<CandidateDto>(items.Select(r => r.ToDto()).ToList(), next,
            await AdminSupport.CatalogRevisionAsync(c, ct)));
    }

    /// <summary>ApproveCandidateRequest.Trust: empty means Unreviewed; otherwise it must be one of
    /// <see cref="ApprovalTrustStates.All"/>. Returns the error message, or null when <paramref name="trust"/> is set.</summary>
    public static string? CheckApprovalTrust(string? value, out TrustState trust)
    {
        trust = TrustState.Unreviewed;
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (!AdminValidation.TryParseName(value, out trust)) return "Unknown trust state.";
        return ApprovalTrustStates.All.Contains(trust.ToString())
            ? null
            : "A quarantined or blocked source cannot be approved; reject the candidate instead.";
    }

    /// <summary>Approval creates the source as Active with the stated rights and queues its first fetch (spec §5).</summary>
    public async Task<AdminResult<AdminSourceDto>> ApproveCandidateAsync(long id, ApproveCandidateRequest req, AdminActor actor, CancellationToken ct)
    {
        if (AdminValidation.CheckReason(req.Reason) is { } reasonError) return AdminResult<AdminSourceDto>.Invalid(reasonError);
        if (!AdminValidation.TryParseName<RightsState>(req.Rights, out var rights))
            return AdminResult<AdminSourceDto>.Invalid("rights is required: Unknown, Permitted, Restricted or Revoked.");
        if (req.RightsEvidence is { Length: > 2000 }) return AdminResult<AdminSourceDto>.Invalid("rightsEvidence must be at most 2000 characters.");
        if (CheckApprovalTrust(req.Trust, out var trust) is { } trustError) return AdminResult<AdminSourceDto>.Invalid(trustError);
        if (req.Name is not null && AdminValidation.CheckName(req.Name) is { } nameError) return AdminResult<AdminSourceDto>.Invalid(nameError);
        if (!TryParseRequestedVisibility(req.Visibility, out var visibility)) return AdminResult<AdminSourceDto>.Invalid(UnknownVisibility);

        var now = clock.GetUtcNow();
        SourceRecord created;
        try
        {
            created = await db.InTransactionAsync(async (c, tx) =>
            {
                var cand = await c.QuerySingleOrDefaultAsync<CandidateRow>(new CommandDefinition(
                    $"SELECT {CandidateColumns} FROM DiscoveryCandidates WHERE Id = @id FOR UPDATE", new { id }, tx, cancellationToken: ct))
                    ?? throw AdminRejection.NotFound($"Candidate {id} not found.");
                if (!IsReviewable(EnumText.Parse<CandidateState>(cand.State)))
                    throw AdminRejection.Conflict($"Candidate {id} is {cand.State}; only a candidate awaiting review can be approved.");
                if (!UrlCanonicalizer.TryCanonicalize(cand.Url, out var canonical, fetcher.Value.AllowHttp))
                    throw AdminRejection.Conflict("The candidate URL is not an acceptable source URL.");
                // A candidate stored before submissions and discovery refused private feed URLs.
                if (PrivateFeedUrlGuard.CarriesFeedToken(cand.Url) || PrivateFeedUrlGuard.CarriesFeedToken(canonical))
                    throw AdminRejection.Conflict(PrivateFeedUrlGuard.Refusal);
                var hash = UrlCanonicalizer.Hash(canonical);
                var existing = await SourceDuplicates.FindByUrlAsync(c, tx, canonical, ct);
                if (existing is not null) throw AdminRejection.Conflict($"This URL is already registered as source {existing}.");

                var name = req.Name?.Trim() is { Length: > 0 } n ? n
                    : cand.DetectedName?.Trim() is { Length: > 0 } d ? (d.Length > AdminValidation.NameMax ? d[..AdminValidation.NameMax] : d)
                    : new Uri(canonical).Host;
                var format = AdminValidation.TryParseName<SourceFormat>(cand.DetectedFormat, out var f) ? f : SourceFormat.Unknown;
                var newId = await c.ExecuteScalarAsync<long>(new CommandDefinition("""
                    INSERT INTO Sources (Name, CanonicalUrl, UrlHash, Format, Status, TrustState, RightsState, RightsEvidence, ParentSourceId,
                      DiscoveredFrom, ActivityTier, NextRunAt, Visibility, CreatedAt, UpdatedAt)
                    VALUES (@name, @canonical, @hash, @format, 'Active', @trust, @rights, @evidence,
                      (SELECT p.Id FROM Sources p WHERE p.Id = @parent), @from, 'Normal', @now, @visibility, @now, @now);
                    SELECT LAST_INSERT_ID();
                    """, new
                {
                    name,
                    canonical,
                    hash,
                    format = format.ToString(),
                    trust = trust.ToString(),
                    rights = rights.ToString(),
                    evidence = req.RightsEvidence?.Trim() is { Length: > 0 } e ? e : null,
                    parent = cand.DiscoveredFromSourceId,
                    from = cand.DiscoveredFrom,
                    visibility = visibility.ToString(),
                    now = now.UtcDateTime,
                }, tx, cancellationToken: ct));
                await c.ExecuteAsync(new CommandDefinition("""
                    UPDATE DiscoveryCandidates SET State = 'Approved', ApprovedSourceId = @newId, ReviewedBy = @by, ReviewedAt = @now, ReviewNote = @note
                    WHERE Id = @id
                    """, new { newId, by = actor.UserId, now = now.UtcDateTime, note = Cap(req.Reason.Trim(), 2000), id }, tx, cancellationToken: ct));

                // The first fetch and the audit row commit with the approval.
                await AdminTransactional.EnqueueRequestAsync(c, tx, JobType.FetchSource, newId, FetchKey(newId), now, RefreshPriority, FetchMaxAttempts, ct);
                var source = await LoadSourceAsync(c, tx, newId, ct);
                await audit.AuditAsync(c, tx, actor, "candidate.approve", "DiscoveryCandidate", Id(id), req.Reason,
                    new { cand.State, Url = UrlCanonicalizer.Redact(cand.Url) },
                    new { State = nameof(CandidateState.Approved), SourceId = newId, Source = AdminSupport.AuditView(source) }, now);
                return source;
            }, ct);
        }
        catch (AdminRejection r)
        {
            return r.ToResult<AdminSourceDto>();
        }
        catch (MySqlException ex) when (AdminSupport.IsDuplicateKey(ex))
        {
            return AdminResult<AdminSourceDto>.Conflict("This URL is already registered.");
        }

        return AdminResult<AdminSourceDto>.Ok(AdminSupport.ToDto(created));
    }

    public async Task<AdminResult<CandidateDto>> RejectCandidateAsync(long id, RejectCandidateRequest req, AdminActor actor, CancellationToken ct)
    {
        if (AdminValidation.CheckReason(req.Reason) is { } reasonError) return AdminResult<CandidateDto>.Invalid(reasonError);
        var now = clock.GetUtcNow();
        CandidateRow after;
        try
        {
            after = await db.InTransactionAsync(async (c, tx) =>
            {
                var cand = await c.QuerySingleOrDefaultAsync<CandidateRow>(new CommandDefinition(
                    $"SELECT {CandidateColumns} FROM DiscoveryCandidates WHERE Id = @id FOR UPDATE", new { id }, tx, cancellationToken: ct))
                    ?? throw AdminRejection.NotFound($"Candidate {id} not found.");
                if (!IsReviewable(EnumText.Parse<CandidateState>(cand.State)))
                    throw AdminRejection.Conflict($"Candidate {id} is {cand.State}; only a candidate awaiting review can be rejected.");
                await c.ExecuteAsync(new CommandDefinition("""
                    UPDATE DiscoveryCandidates SET State = 'Rejected', ReviewedBy = @by, ReviewedAt = @now, ReviewNote = @note WHERE Id = @id
                    """, new { by = actor.UserId, now = now.UtcDateTime, note = Cap(req.Reason.Trim(), 2000), id }, tx, cancellationToken: ct));
                await audit.AuditAsync(c, tx, actor, "candidate.reject", "DiscoveryCandidate", Id(id), req.Reason, new { cand.State },
                    new { State = nameof(CandidateState.Rejected) }, now);
                return await c.QuerySingleAsync<CandidateRow>(new CommandDefinition(
                    $"SELECT {CandidateColumns} FROM DiscoveryCandidates WHERE Id = @id", new { id }, tx, cancellationToken: ct));
            }, ct);
        }
        catch (AdminRejection r)
        {
            return r.ToResult<CandidateDto>();
        }

        return AdminResult<CandidateDto>.Ok(after.ToDto());
    }

    private static string Id(long id) => id.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static string Cap(string s, int max) => s.Length <= max ? s : s[..max];
}
