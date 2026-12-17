using System.Globalization;
using Dapper;
using IPAHub.Application.Ports;
using IPAHub.Application.Publication;
using IPAHub.Contracts;
using IPAHub.Contracts.Admin;
using IPAHub.Domain;
using IPAHub.Infrastructure.Persistence;
using MySqlConnector;

namespace IPAHub.Infrastructure.Admin;

/// <summary>
/// Operations views and actions (spec §13 admin): overview, publications, jobs, audit, incidents, settings,
/// notification channels and backups.
/// </summary>
public sealed class AdminOperationsService(
    Db db,
    IPublicationRepository publications,
    PublicationService publisher,
    SystemMetrics metrics,
    IAuditLog audit,
    TimeProvider clock)
{
    public const string HiddenValue = SettingValues.Hidden;

    // ------------------------------------------------------------------ overview

    public async Task<AdminOverviewDto> OverviewAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var system = await metrics.SampleAsync(ct);
        await using var c = await db.OpenAsync(ct);
        var byStatus = (await c.QueryAsync<(string Status, long Count)>(new CommandDefinition(
                "SELECT Status, COUNT(*) FROM Sources GROUP BY Status ORDER BY Status", cancellationToken: ct)))
            .ToDictionary(r => r.Status, r => (int)r.Count, StringComparer.Ordinal);
        var counts = await c.QuerySingleAsync<(long Candidates, long Reports, long Incidents, long Queue, long Dead, DateTime? OldestDue)>(new CommandDefinition("""
            SELECT
              (SELECT COUNT(*) FROM DiscoveryCandidates WHERE State IN ('Discovered','Validating','PendingReview')),
              (SELECT COUNT(*) FROM Reports WHERE State = 'Open'),
              (SELECT COUNT(*) FROM Incidents WHERE State <> 'Resolved'),
              (SELECT COUNT(*) FROM ScheduledJobs WHERE State = 'Pending'),
              (SELECT COUNT(*) FROM ScheduledJobs WHERE State = 'Dead'),
              (SELECT MIN(DueAt) FROM ScheduledJobs WHERE State = 'Pending' AND DueAt <= @now)
            """, new { now = now.UtcDateTime }, cancellationToken: ct));
        var current = await publications.GetCurrentAsync(ct);
        double? publicationAge = current is null ? null : Math.Max(0, (now - (current.CompletedAt ?? current.CreatedAt)).TotalSeconds);
        double? oldestDue = counts.OldestDue is { } due ? Math.Max(0, (now - AdminSupport.Utc(due)).TotalSeconds) : null;
        return new AdminOverviewDto(system.CpuPercent, system.MemoryUsedBytes, system.MemoryLimitBytes, system.DiskFreeBytes, system.DiskTotalBytes,
            byStatus.Values.Sum(), byStatus, (int)counts.Candidates, (int)counts.Reports, (int)counts.Incidents, publicationAge, (int)counts.Queue, oldestDue,
            (int)counts.Dead);
    }

    // ------------------------------------------------------------------ publications

    public static PublicationDto ToDto(PublicationRecord p) => new(p.Id, p.CatalogRevision, p.State.ToString(), p.Generation, p.ManifestHash, p.EntryCount,
        p.TotalBytes, p.CreatedAt, p.CompletedAt);

    public async Task<IReadOnlyList<PublicationDto>> ListPublicationsAsync(int? limit, CancellationToken ct) =>
        (await publications.ListAsync(Math.Clamp(limit ?? 50, 1, 200), ct)).Select(ToDto).ToList();

    /// <summary>The rollback pin: which publication it holds, since when and by whom. Not pinned → only Pinned (false).</summary>
    public async Task<PublicationPinDto> GetPinAsync(CancellationToken ct)
    {
        var pin = await publisher.GetPinAsync(ct);
        if (pin is null) return NotPinned;
        var pinned = await publications.GetAsync(pin.PublicationId, ct);
        return ToDto(pin, pinned?.Generation);
    }

    private static readonly PublicationPinDto NotPinned = new(false, null, null, null, null);

    private static PublicationPinDto ToDto(PublicationPin pin, string? generation) =>
        new(true, pin.PublicationId, generation, pin.PinnedAt, pin.PinnedBy);

    /// <summary>Reads the publish job's state (locking its row) and reports whether an enqueue on this transaction creates
    /// or re-arms a job (false when one is already pending or running), as <c>IJobQueue.EnqueueAsync</c> reports it.</summary>
    private static async Task<bool> PublishJobWillBeCreatedAsync(MySqlConnection c, MySqlTransaction tx)
    {
        var state = await c.QuerySingleOrDefaultAsync<string?>(new CommandDefinition(
            "SELECT State FROM ScheduledJobs WHERE IdempotencyKey = @key FOR UPDATE", new { key = AdminCatalogService.PublishKey }, tx));
        return state is null || !(state == nameof(JobState.Pending) || state == nameof(JobState.Leased));
    }

    public async Task<AdminResult<IReadOnlyList<PublicationFileDto>>> PublicationFilesAsync(long id, CancellationToken ct)
    {
        if (await publications.GetAsync(id, ct) is null) return AdminResult<IReadOnlyList<PublicationFileDto>>.NotFound($"Publication {id} not found.");
        await using var c = await db.OpenAsync(ct);
        var files = await c.QueryAsync<(string Path, string Format, string FilterKey, long SizeBytes, string Sha256, int EntryCount)>(new CommandDefinition(
            "SELECT Path, Format, FilterKey, SizeBytes, Sha256, EntryCount FROM PublicationFiles WHERE PublicationId = @id ORDER BY Path",
            new { id }, cancellationToken: ct));
        return AdminResult<IReadOnlyList<PublicationFileDto>>.Ok(files
            .Select(f => new PublicationFileDto(f.Path, f.Format, f.FilterKey, f.SizeBytes, f.Sha256, f.EntryCount)).ToList());
    }

    /// <summary>Queues a publication. The catalog is marked dirty so the publisher builds a new generation even when
    /// nothing changed since the last one (an explicit operator request); the dirty mark, the job and the audit row commit
    /// together. While a rollback pins publication this is the runbook's "fix forward, then generate": the pin is removed
    /// (audited) so the queued publication replaces the rolled-back generation.</summary>
    public async Task<AdminResult<QueuedView>> GenerateAsync(string? reason, AdminActor actor, CancellationToken ct)
    {
        if (AdminValidation.CheckReason(reason) is { } reasonError) return AdminResult<QueuedView>.Invalid(reasonError);
        var unpinned = await publisher.UnpinAsync(ct);
        var now = clock.GetUtcNow();
        // Not cancellable: once the pin is gone the publication that replaces the pinned generation must be queued.
        var created = await db.InTransactionAsync(async (c, tx) =>
        {
            // CatalogState before ScheduledJobs: the lock order of every admin change that also publishes (moderation).
            await AdminTransactional.MarkCatalogDirtyAsync(c, tx, now, CancellationToken.None);
            var willCreate = await PublishJobWillBeCreatedAsync(c, tx);
            await AdminTransactional.EnqueuePublishAsync(c, tx, now, CancellationToken.None);
            await audit.AuditAsync(c, tx, actor, "publication.generate", "Publication", null, reason!,
                unpinned is null ? null : new { PinnedId = unpinned.PublicationId }, new { Queued = AdminCatalogService.PublishKey, Unpinned = unpinned is not null },
                now);
            return willCreate;
        }, CancellationToken.None);
        return AdminResult<QueuedView>.Ok(new QueuedView(nameof(JobType.Publish), null, created));
    }

    /// <summary>
    /// Restores an earlier generation and pins it (spec §11 rollback): the scheduler does not republish until an operator
    /// unpins. Refused with 409 when a takedown, exclusion or source revocation was recorded after that generation was
    /// built (an emergency takedown overrides rollback eligibility), while a publication is being generated, or when the
    /// generation was pruned. Nothing is republished by a rollback, so <c>republishQueued</c> is always false.
    /// </summary>
    public async Task<AdminResult<RollbackView>> RollbackAsync(long id, string? reason, AdminActor actor, CancellationToken ct)
    {
        if (AdminValidation.CheckReason(reason) is { } reasonError) return AdminResult<RollbackView>.Invalid(reasonError);
        var previous = await publications.GetCurrentAsync(ct);
        PublicationOutcome outcome;
        try
        {
            outcome = await publisher.RollbackAsync(id, actor.Name, ct);
        }
        catch (KeyNotFoundException ex)
        {
            return AdminResult<RollbackView>.NotFound(ex.Message);
        }
        catch (InvalidOperationException ex)
        {
            return AdminResult<RollbackView>.Conflict(ex.Message);
        }

        var now = clock.GetUtcNow();
        var restored = (await publications.GetAsync(id, CancellationToken.None))!;
        var pin = await publisher.GetPinAsync(CancellationToken.None);
        await db.InTransactionAsync(async (c, tx) =>
        {
            await audit.AuditAsync(c, tx, actor, "publication.rollback", "Publication", id.ToString(CultureInfo.InvariantCulture), reason!,
                new { CurrentId = previous?.Id, CurrentGeneration = previous?.Generation },
                new { CurrentId = outcome.PublicationId, CurrentGeneration = outcome.Generation, Pinned = pin?.PublicationId == id }, now);
            return 0;
        }, CancellationToken.None);
        return AdminResult<RollbackView>.Ok(new RollbackView(ToDto(restored), false,
            pin is not null && pin.PublicationId == id ? ToDto(pin, restored.Generation) : NotPinned));
    }

    /// <summary>Ends a rollback: removes the pin, marks the catalog dirty and queues a publication now, so the live
    /// catalog is published again (generate does the same). 409 when publication is not pinned.</summary>
    public async Task<AdminResult<QueuedView>> UnpinAsync(string? reason, AdminActor actor, CancellationToken ct)
    {
        if (AdminValidation.CheckReason(reason) is { } reasonError) return AdminResult<QueuedView>.Invalid(reasonError);
        var pin = await publisher.UnpinAsync(ct);
        if (pin is null) return AdminResult<QueuedView>.Conflict("Publication is not pinned.");
        var now = clock.GetUtcNow();
        // Not cancellable: the pin is already gone, so the re-publication and its audit row must be recorded.
        var created = await db.InTransactionAsync(async (c, tx) =>
        {
            // CatalogState before ScheduledJobs: the lock order of every admin change that also publishes (moderation).
            await AdminTransactional.MarkCatalogDirtyAsync(c, tx, now, CancellationToken.None);
            var willCreate = await PublishJobWillBeCreatedAsync(c, tx);
            await AdminTransactional.EnqueuePublishAsync(c, tx, now, CancellationToken.None);
            await audit.AuditAsync(c, tx, actor, "publication.unpin", "Publication", pin.PublicationId.ToString(CultureInfo.InvariantCulture), reason!,
                new { PinnedId = pin.PublicationId, pin.PinnedAt, pin.PinnedBy }, new { Queued = AdminCatalogService.PublishKey }, now);
            return willCreate;
        }, CancellationToken.None);
        return AdminResult<QueuedView>.Ok(new QueuedView(nameof(JobType.Publish), null, created));
    }

    // ------------------------------------------------------------------ jobs

    private sealed class JobRow
    {
        public long Id { get; set; }
        public string JobType { get; set; } = "";
        public long? EntityId { get; set; }
        public string State { get; set; } = "";
        public int Priority { get; set; }
        public DateTime DueAt { get; set; }
        public string? LeaseOwner { get; set; }
        public DateTime? LeaseExpiresAt { get; set; }
        public int Attempts { get; set; }
        public int MaxAttempts { get; set; }
        public string? LastError { get; set; }
        public DateTime UpdatedAt { get; set; }

        public JobDto ToDto() => new(Id, JobType, EntityId, State, Priority, AdminSupport.Utc(DueAt), LeaseOwner, AdminSupport.Utc(LeaseExpiresAt), Attempts,
            MaxAttempts, LastError, AdminSupport.Utc(UpdatedAt));
    }

    private const string JobColumns = "Id, JobType, EntityId, State, Priority, DueAt, LeaseOwner, LeaseExpiresAt, Attempts, MaxAttempts, LastError, UpdatedAt";

    public async Task<AdminResult<Page<JobDto>>> ListJobsAsync(string? state, string? type, string? cursor, int? limit, CancellationToken ct)
    {
        if (AdminCursor.TryCreate(cursor, limit, out var page) is { } pageError) return AdminResult<Page<JobDto>>.Invalid(pageError);
        if (!AdminValidation.TryParseFilter<JobState>(state, out var st)) return AdminResult<Page<JobDto>>.Invalid("Unknown job state.");
        if (!AdminValidation.TryParseFilter<JobType>(type, out var jt)) return AdminResult<Page<JobDto>>.Invalid("Unknown job type.");
        await using var c = await db.OpenAsync(ct);
        var rows = (await c.QueryAsync<JobRow>(new CommandDefinition($"""
            SELECT {JobColumns} FROM ScheduledJobs
            WHERE (@before IS NULL OR Id < @before) AND (@st IS NULL OR State = @st) AND (@jt IS NULL OR JobType = @jt)
            ORDER BY Id DESC LIMIT @take
            """, new { before = page.BeforeId, st = st?.ToString(), jt = jt?.ToString(), take = page.Limit + 1 }, cancellationToken: ct))).ToList();
        var (items, next) = AdminCursor.Slice(rows, page, r => r.Id);
        return AdminResult<Page<JobDto>>.Ok(new Page<JobDto>(items.Select(r => r.ToDto()).ToList(), next, await AdminSupport.CatalogRevisionAsync(c, ct)));
    }

    /// <summary>Re-arms a job to run now with a fresh attempt budget. A job a worker currently holds cannot be touched.</summary>
    public Task<AdminResult<JobDto>> RetryJobAsync(long id, string? reason, AdminActor actor, CancellationToken ct) =>
        ChangeJobAsync(id, reason, actor, "job.retry", state =>
            state == JobState.Leased ? "The job is running (leased); wait for it to finish or for its lease to expire." : null,
            """
            UPDATE ScheduledJobs SET State = 'Pending', DueAt = @now, Attempts = 0, LastError = NULL, LeaseOwner = NULL, LeaseExpiresAt = NULL,
              UpdatedAt = @now
            WHERE Id = @id
            """, ct);

    public Task<AdminResult<JobDto>> CancelJobAsync(long id, string? reason, AdminActor actor, CancellationToken ct) =>
        ChangeJobAsync(id, reason, actor, "job.cancel", state => state switch
        {
            JobState.Leased => "The job is running (leased) and cannot be cancelled.",
            JobState.Cancelled or JobState.Succeeded => $"The job is already {state}.",
            _ => null,
        }, "UPDATE ScheduledJobs SET State = 'Cancelled', LeaseOwner = NULL, LeaseExpiresAt = NULL, UpdatedAt = @now WHERE Id = @id", ct);

    private async Task<AdminResult<JobDto>> ChangeJobAsync(long id, string? reason, AdminActor actor, string auditAction, Func<JobState, string?> conflict,
        string sql, CancellationToken ct)
    {
        if (AdminValidation.CheckReason(reason) is { } reasonError) return AdminResult<JobDto>.Invalid(reasonError);
        var now = clock.GetUtcNow();
        JobRow after;
        try
        {
            after = await db.InTransactionAsync(async (c, tx) =>
            {
                var before = await c.QuerySingleOrDefaultAsync<JobRow>(new CommandDefinition(
                    $"SELECT {JobColumns} FROM ScheduledJobs WHERE Id = @id FOR UPDATE", new { id }, tx, cancellationToken: ct))
                    ?? throw AdminRejection.NotFound($"Job {id} not found.");
                if (conflict(EnumText.Parse<JobState>(before.State)) is { } message) throw AdminRejection.Conflict(message);
                await c.ExecuteAsync(new CommandDefinition(sql, new { id, now = now.UtcDateTime }, tx, cancellationToken: ct));
                var changed = await c.QuerySingleAsync<JobRow>(new CommandDefinition(
                    $"SELECT {JobColumns} FROM ScheduledJobs WHERE Id = @id", new { id }, tx, cancellationToken: ct));
                await audit.AuditAsync(c, tx, actor, auditAction, "Job", id.ToString(CultureInfo.InvariantCulture), reason!,
                    new { before.State, before.Attempts, Type = before.JobType, before.EntityId }, new { changed.State, changed.Attempts }, now);
                return changed;
            }, ct);
        }
        catch (AdminRejection r)
        {
            return r.ToResult<JobDto>();
        }

        return AdminResult<JobDto>.Ok(after.ToDto());
    }

    // ------------------------------------------------------------------ audit

    private sealed class AuditRow
    {
        public long Id { get; set; }
        public DateTime At { get; set; }
        public string ActorName { get; set; } = "";
        public string Action { get; set; } = "";
        public string TargetType { get; set; } = "";
        public string? TargetId { get; set; }
        public string? Reason { get; set; }
        public string? BeforeJson { get; set; }
        public string? AfterJson { get; set; }
    }

    public async Task<AdminResult<Page<AuditDto>>> ListAuditAsync(string? actor, string? action, string? targetType, string? targetId, DateTimeOffset? from,
        DateTimeOffset? to, string? cursor, int? limit, CancellationToken ct)
    {
        if (AdminCursor.TryCreate(cursor, limit, out var page) is { } pageError) return AdminResult<Page<AuditDto>>.Invalid(pageError);
        if (actor is { Length: > 100 } || action is { Length: > 100 } || targetType is { Length: > 64 } || targetId is { Length: > 64 })
            return AdminResult<Page<AuditDto>>.Invalid("A filter value is too long.");
        if (from is not null && to is not null && from > to) return AdminResult<Page<AuditDto>>.Invalid("from must not be after to.");
        await using var c = await db.OpenAsync(ct);
        var rows = (await c.QueryAsync<AuditRow>(new CommandDefinition("""
            SELECT Id, At, ActorName, Action, TargetType, TargetId, Reason, BeforeJson, AfterJson FROM AuditLogs
            WHERE (@before IS NULL OR Id < @before)
              AND (@actor IS NULL OR ActorName = @actor)
              AND (@action IS NULL OR Action LIKE @action)
              AND (@targetType IS NULL OR TargetType = @targetType)
              AND (@targetId IS NULL OR TargetId = @targetId)
              AND (@from IS NULL OR At >= @from)
              AND (@to IS NULL OR At <= @to)
            ORDER BY Id DESC LIMIT @take
            """, new
        {
            before = page.BeforeId,
            actor = Blank(actor),
            // Prefix match: "catalog." lists every catalog action.
            action = Blank(action) is { } a ? AdminValidation.LikeContains(a)[1..] : null,
            targetType = Blank(targetType),
            targetId = Blank(targetId),
            from = from?.UtcDateTime,
            to = to?.UtcDateTime,
            take = page.Limit + 1,
        }, cancellationToken: ct))).ToList();
        var (items, next) = AdminCursor.Slice(rows, page, r => r.Id);
        return AdminResult<Page<AuditDto>>.Ok(new Page<AuditDto>(items.Select(r => new AuditDto(r.Id, AdminSupport.Utc(r.At), r.ActorName, r.Action, r.TargetType,
            r.TargetId, r.Reason, r.BeforeJson, r.AfterJson)).ToList(), next, await AdminSupport.CatalogRevisionAsync(c, ct)));
    }

    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    // ------------------------------------------------------------------ incidents

    private sealed class IncidentRow
    {
        public long Id { get; set; }
        public string Kind { get; set; } = "";
        public string Severity { get; set; } = "";
        public string State { get; set; } = "";
        public string Title { get; set; } = "";
        public string? Evidence { get; set; }
        public DateTime OpenedAt { get; set; }
        public DateTime LastSeenAt { get; set; }
        public DateTime? ResolvedAt { get; set; }

        public IncidentDto ToDto() => new(Id, Kind, AdminValidation.Canonical(Severity, IncidentSeverities.All),
            AdminValidation.Canonical(State, IncidentStates.All), Title, Evidence, AdminSupport.Utc(OpenedAt), AdminSupport.Utc(LastSeenAt),
            AdminSupport.Utc(ResolvedAt));
    }

    private const string IncidentColumns = "Id, Kind, Severity, State, Title, Evidence, OpenedAt, LastSeenAt, ResolvedAt";

    public async Task<AdminResult<IReadOnlyList<IncidentDto>>> ListIncidentsAsync(string? state, int? limit, CancellationToken ct)
    {
        var take = limit ?? 200;
        if (take is < 1 or > 500) return AdminResult<IReadOnlyList<IncidentDto>>.Invalid("limit must be between 1 and 500.");
        if (!AdminValidation.TryOneOf(state, IncidentStates.All, out var st))
            return AdminResult<IReadOnlyList<IncidentDto>>.Invalid($"state must be one of: {string.Join(", ", IncidentStates.All)}.");
        await using var c = await db.OpenAsync(ct);
        var rows = await c.QueryAsync<IncidentRow>(new CommandDefinition($"""
            SELECT {IncidentColumns} FROM Incidents WHERE (@st IS NULL OR State = @st)
            ORDER BY (State = @resolved), OpenedAt DESC, Id DESC LIMIT @take
            """, new { st, resolved = IncidentStates.Resolved, take }, cancellationToken: ct));
        return AdminResult<IReadOnlyList<IncidentDto>>.Ok(rows.Select(r => r.ToDto()).ToList());
    }

    public async Task<AdminResult<IncidentDto>> ResolveIncidentAsync(long id, string? reason, AdminActor actor, CancellationToken ct)
    {
        if (AdminValidation.CheckReason(reason) is { } reasonError) return AdminResult<IncidentDto>.Invalid(reasonError);
        var now = clock.GetUtcNow();
        IncidentRow after;
        try
        {
            after = await db.InTransactionAsync(async (c, tx) =>
            {
                var i = await c.QuerySingleOrDefaultAsync<IncidentRow>(new CommandDefinition(
                    $"SELECT {IncidentColumns} FROM Incidents WHERE Id = @id FOR UPDATE", new { id }, tx, cancellationToken: ct))
                    ?? throw AdminRejection.NotFound($"Incident {id} not found.");
                if (i.State == IncidentStates.Resolved) throw AdminRejection.Conflict($"Incident {id} is already resolved.");
                await c.ExecuteAsync(new CommandDefinition("UPDATE Incidents SET State = @resolved, ResolvedAt = @now WHERE Id = @id",
                    new { resolved = IncidentStates.Resolved, now = now.UtcDateTime, id }, tx, cancellationToken: ct));
                await audit.AuditAsync(c, tx, actor, "incident.resolve", "Incident", id.ToString(CultureInfo.InvariantCulture), reason!, new { i.State },
                    new { State = IncidentStates.Resolved }, now);
                return await c.QuerySingleAsync<IncidentRow>(new CommandDefinition(
                    $"SELECT {IncidentColumns} FROM Incidents WHERE Id = @id", new { id }, tx, cancellationToken: ct));
            }, ct);
        }
        catch (AdminRejection r)
        {
            return r.ToResult<IncidentDto>();
        }

        return AdminResult<IncidentDto>.Ok(after.ToDto());
    }

    // ------------------------------------------------------------------ settings

    private sealed class SettingRow
    {
        public string Key { get; set; } = "";
        public string Value { get; set; } = "";
        public int Version { get; set; }
        public DateTime UpdatedAt { get; set; }
        public string? UpdatedBy { get; set; }

        public SettingDto ToDto() => new(Key, AdminValidation.IsSensitiveSettingKey(Key) ? HiddenValue : Value, Version, AdminSupport.Utc(UpdatedAt), UpdatedBy);
    }

    public async Task<IReadOnlyList<SettingDto>> ListSettingsAsync(CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        var rows = await c.QueryAsync<SettingRow>(new CommandDefinition(
            "SELECT `Key`, Value, Version, UpdatedAt, UpdatedBy FROM SystemSettings ORDER BY `Key`", cancellationToken: ct));
        return rows.Select(r => r.ToDto()).ToList();
    }

    /// <summary>Optimistic concurrency: the write succeeds only if the stored version still equals ExpectedVersion
    /// (0 creates a new key).</summary>
    public async Task<AdminResult<SettingDto>> UpdateSettingAsync(UpdateSettingRequest req, AdminActor actor, CancellationToken ct)
    {
        if (AdminValidation.CheckReason(req.Reason) is { } reasonError) return AdminResult<SettingDto>.Invalid(reasonError);
        var key = req.Key?.Trim();
        if (!AdminValidation.IsValidSettingKey(key)) return AdminResult<SettingDto>.Invalid("key must be 1-100 characters of letters, digits and . _ : -");
        if (req.Value is null || req.Value.Length > AdminValidation.SettingValueMax)
            return AdminResult<SettingDto>.Invalid($"value is required (at most {AdminValidation.SettingValueMax} characters).");
        if (req.ExpectedVersion < 0) return AdminResult<SettingDto>.Invalid("expectedVersion must be 0 (new key) or the current version.");

        var now = clock.GetUtcNow();
        var sensitive = AdminValidation.IsSensitiveSettingKey(key!);
        SettingRow after;
        try
        {
            after = await db.InTransactionAsync(async (c, tx) =>
            {
                var current = await c.QuerySingleOrDefaultAsync<SettingRow>(new CommandDefinition(
                    "SELECT `Key`, Value, Version, UpdatedAt, UpdatedBy FROM SystemSettings WHERE `Key` = @key FOR UPDATE", new { key }, tx,
                    cancellationToken: ct));
                var currentVersion = current?.Version ?? 0;
                if (currentVersion != req.ExpectedVersion)
                    throw AdminRejection.Conflict($"Setting '{key}' is at version {currentVersion}, not {req.ExpectedVersion}; reload and retry.");
                if (current is null)
                    await c.ExecuteAsync(new CommandDefinition(
                        "INSERT INTO SystemSettings (`Key`, Value, Version, UpdatedAt, UpdatedBy) VALUES (@key, @value, 1, @now, @by)",
                        new { key, value = req.Value, now = now.UtcDateTime, by = actor.Name }, tx, cancellationToken: ct));
                else
                    await c.ExecuteAsync(new CommandDefinition(
                        "UPDATE SystemSettings SET Value = @value, Version = Version + 1, UpdatedAt = @now, UpdatedBy = @by WHERE `Key` = @key AND Version = @expected",
                        new { key, value = req.Value, now = now.UtcDateTime, by = actor.Name, expected = req.ExpectedVersion }, tx, cancellationToken: ct));
                var written = await c.QuerySingleAsync<SettingRow>(new CommandDefinition(
                    "SELECT `Key`, Value, Version, UpdatedAt, UpdatedBy FROM SystemSettings WHERE `Key` = @key", new { key }, tx, cancellationToken: ct));
                var beforeValue = current?.Value;
                await audit.AuditAsync(c, tx, actor, "settings.update", "Setting", key, req.Reason!,
                    new { Value = sensitive && beforeValue is not null ? HiddenValue : beforeValue, Version = req.ExpectedVersion },
                    new { Value = sensitive ? HiddenValue : req.Value, written.Version }, now);
                return written;
            }, ct);
        }
        catch (AdminRejection r)
        {
            return r.ToResult<SettingDto>();
        }
        catch (MySqlException ex) when (AdminSupport.IsDuplicateKey(ex))
        {
            return AdminResult<SettingDto>.Conflict($"Setting '{key}' was created concurrently; reload and retry.");
        }

        return AdminResult<SettingDto>.Ok(after.ToDto());
    }

    // ------------------------------------------------------------------ notifications and backups (read only)

    public async Task<IReadOnlyList<NotificationChannelDto>> ListNotificationChannelsAsync(CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        var rows = await c.QueryAsync<(long Id, string Kind, string Name, string SecretRef, string? Target, bool IsEnabled)>(new CommandDefinition(
            "SELECT Id, Kind, Name, SecretRef, Target, IsEnabled FROM NotificationChannels ORDER BY Id", cancellationToken: ct));
        return rows.Select(r => new NotificationChannelDto(r.Id, AdminValidation.Canonical(r.Kind, NotificationChannelKinds.All), r.Name, r.SecretRef, r.Target,
            r.IsEnabled)).ToList();
    }

    public async Task<IReadOnlyList<BackupDto>> ListBackupsAsync(int? limit, CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        var rows = await c.QueryAsync<(long Id, DateTime StartedAt, DateTime? FinishedAt, string State, long? SizeBytes, string? Sha256, DateTime? RestoreTestedAt,
            string? RestoreStatus, string? Note)>(new CommandDefinition("""
            SELECT Id, StartedAt, FinishedAt, State, SizeBytes, Sha256, RestoreTestedAt, RestoreStatus, Note
            FROM BackupHistory ORDER BY StartedAt DESC, Id DESC LIMIT @take
            """, new { take = Math.Clamp(limit ?? 100, 1, 500) }, cancellationToken: ct));
        return rows.Select(r => new BackupDto(r.Id, AdminSupport.Utc(r.StartedAt), AdminSupport.Utc(r.FinishedAt),
            AdminValidation.Canonical(r.State, BackupStates.All), r.SizeBytes, r.Sha256, AdminSupport.Utc(r.RestoreTestedAt),
            r.RestoreStatus is null ? null : AdminValidation.Canonical(r.RestoreStatus, RestoreStatuses.All), r.Note)).ToList();
    }
}
