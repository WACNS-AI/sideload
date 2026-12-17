using Dapper;
using IPAHub.Contracts.Admin;
using IPAHub.Domain;
using IPAHub.Infrastructure.Admin;
using IPAHub.Infrastructure.Persistence;
using IPAHub.IntegrationTests.Infrastructure;
using static IPAHub.IntegrationTests.Admin.AdminTestData;

namespace IPAHub.IntegrationTests.Admin;

/// <summary>
/// Moderation integrity (spec §10, §11): a restore lifts only its own takedowns, an application covers its merge group,
/// and the change, its moderation record, the revision bump, the publish job and the audit row commit or roll back together.
/// </summary>
public sealed class AdminModerationIntegrityTests(MySqlFixture db) : IClassFixture<MySqlFixture>
{
    private static readonly AdminActor Actor = new("moderator", null, "corr-1");

    private AdminCatalogService Service => new(db.Db, new AuditLog(db.Db), TimeProvider.System);

    private async Task<ModerationResultView> ModerateAsync(string targetType, long targetId, string action)
    {
        var r = await Service.ModerateAsync(new ModerationRequest(targetType, targetId, action, $"{action} for test", null), Actor, CancellationToken.None);
        Assert.True(r.IsOk, r.Error);
        return r.Value!;
    }

    private Task<string> EligibilityAsync(long versionId, long sourceId) => ScalarAsync<string>(db.Db,
        "SELECT Eligibility FROM VersionSources WHERE VersionId = @versionId AND SourceId = @sourceId", new { versionId, sourceId });

    [MySqlFact]
    public async Task Restoring_a_source_keeps_an_observation_excluded_before_the_takedown()
    {
        var (sourceId, _, variantId, versionId, linkId) = await ListingAsync(db.Db, Unique("com.restore.excl."));
        var (other, _) = await ObservationAsync(db.Db, variantId, sourceId, "2.0");

        await ModerateAsync(ModerationTargetTypes.Observation, linkId, ModerationActions.Exclude);
        await ModerateAsync(ModerationTargetTypes.Source, sourceId, ModerationActions.Takedown);
        Assert.Equal("TakenDown", await EligibilityAsync(versionId, sourceId));

        var restored = await ModerateAsync(ModerationTargetTypes.Source, sourceId, ModerationActions.Restore);
        Assert.Equal(2, restored.Affected);
        Assert.Equal("Excluded", await EligibilityAsync(versionId, sourceId)); // the bad build stays out
        Assert.Equal("Eligible", await EligibilityAsync(other, sourceId));
    }

    [MySqlFact]
    public async Task Restoring_one_scope_never_lifts_another_scopes_takedown()
    {
        var (sourceId, appId, variantId, versionId, _) = await ListingAsync(db.Db, Unique("com.restore.other."));

        await ModerateAsync(ModerationTargetTypes.Source, sourceId, ModerationActions.Takedown);
        await ModerateAsync(ModerationTargetTypes.Application, appId, ModerationActions.Takedown);
        var app = await ModerateAsync(ModerationTargetTypes.Application, appId, ModerationActions.Restore);
        Assert.Equal(0, app.Affected);
        Assert.Equal("TakenDown", await EligibilityAsync(versionId, sourceId)); // the source takedown still stands

        // An earlier restore of another scope does not lift a later takedown retroactively either.
        await ModerateAsync(ModerationTargetTypes.Variant, variantId, ModerationActions.Takedown);
        await ModerateAsync(ModerationTargetTypes.Variant, variantId, ModerationActions.Restore);
        Assert.Equal("TakenDown", await EligibilityAsync(versionId, sourceId));

        var source = await ModerateAsync(ModerationTargetTypes.Source, sourceId, ModerationActions.Restore);
        Assert.Equal(1, source.Affected);
        Assert.Equal("Eligible", await EligibilityAsync(versionId, sourceId));
    }

    [MySqlFact]
    public async Task Restore_replays_includes_and_respects_source_rights()
    {
        var (sourceId, appId, variantId, versionId, _) = await ListingAsync(db.Db, Unique("com.restore.incl."));
        await ModerateAsync(ModerationTargetTypes.Source, sourceId, ModerationActions.Exclude);
        await ModerateAsync(ModerationTargetTypes.Variant, variantId, ModerationActions.Include);
        Assert.Equal("Eligible", await EligibilityAsync(versionId, sourceId));
        await ModerateAsync(ModerationTargetTypes.Application, appId, ModerationActions.Takedown);
        await ModerateAsync(ModerationTargetTypes.Application, appId, ModerationActions.Restore);
        Assert.Equal("Eligible", await EligibilityAsync(versionId, sourceId)); // the narrower include still lifts the source exclusion

        // A listing of a source without permitted rights was never approved: a restore does not approve it.
        var unknownRights = await SourceAsync(db.Db, rights: RightsState.Unknown);
        var (pending, _) = await ObservationAsync(db.Db, variantId, unknownRights, "3.0", Eligibility.PendingReview);
        await ModerateAsync(ModerationTargetTypes.Version, pending, ModerationActions.Takedown);
        await ModerateAsync(ModerationTargetTypes.Version, pending, ModerationActions.Restore);
        Assert.Equal("PendingReview", await EligibilityAsync(pending, unknownRights));
    }

    [MySqlFact]
    public async Task Application_moderation_covers_applications_merged_into_it()
    {
        var bundle = Unique("com.mergegroup.");
        var (sourceId, target, _, targetVersion, _) = await ListingAsync(db.Db, bundle);
        var merged = await AppAsync(db.Db, bundle + ".alt", "Merged");
        var mergedVariant = await VariantAsync(db.Db, merged, "default");
        var (mergedVersion, _) = await ObservationAsync(db.Db, mergedVariant, sourceId, "1.0");
        var m = await Service.MergeAsync(new MergeApplicationsRequest(merged, target, "same app"), Actor, CancellationToken.None);
        Assert.True(m.IsOk, m.Error);

        var down = await ModerateAsync(ModerationTargetTypes.Application, target, ModerationActions.Takedown);
        Assert.Equal(2, down.Affected);
        Assert.Equal("TakenDown", await EligibilityAsync(mergedVersion, sourceId)); // published under the target, so taken down with it
        Assert.Equal("TakenDown", await EligibilityAsync(targetVersion, sourceId));

        var up = await ModerateAsync(ModerationTargetTypes.Application, target, ModerationActions.Restore);
        Assert.Equal(2, up.Affected);
        Assert.Equal("Eligible", await EligibilityAsync(mergedVersion, sourceId));

        await ModerateAsync(ModerationTargetTypes.Application, target, ModerationActions.Exclude);
        Assert.Equal("Excluded", await EligibilityAsync(mergedVersion, sourceId));
        await ModerateAsync(ModerationTargetTypes.Application, target, ModerationActions.Include);
        Assert.Equal("Eligible", await EligibilityAsync(mergedVersion, sourceId));
    }

    [MySqlFact]
    public async Task Merging_into_a_taken_down_application_takes_the_merged_listings_down_and_unmerge_releases_them()
    {
        var bundle = Unique("com.mergeinto.");
        var (sourceId, target, _, targetVersion, _) = await ListingAsync(db.Db, bundle);
        await ModerateAsync(ModerationTargetTypes.Application, target, ModerationActions.Takedown);

        var merged = await AppAsync(db.Db, bundle + ".alt", "Merged later");
        var variant = await VariantAsync(db.Db, merged, "default");
        var (eligible, _) = await ObservationAsync(db.Db, variant, sourceId, "1.0");
        var (ownTakedown, _) = await ObservationAsync(db.Db, variant, sourceId, "2.0");
        await ModerateAsync(ModerationTargetTypes.Version, ownTakedown, ModerationActions.Takedown);

        // Listed under the taken-down target from now on: the merge must not bring the application back.
        var m = await Service.MergeAsync(new MergeApplicationsRequest(merged, target, "same app"), Actor, CancellationToken.None);
        Assert.True(m.IsOk, m.Error);
        Assert.Equal("TakenDown", await EligibilityAsync(eligible, sourceId));
        Assert.Equal("TakenDown", await EligibilityAsync(targetVersion, sourceId));

        // Unmerged, only what still covers a listing stands: its own version takedown does, the former target's does not.
        var u = await Service.UnmergeAsync(new UnmergeApplicationRequest(merged, "different apps"), Actor, CancellationToken.None);
        Assert.True(u.IsOk, u.Error);
        Assert.Equal("Eligible", await EligibilityAsync(eligible, sourceId));
        Assert.Equal("TakenDown", await EligibilityAsync(ownTakedown, sourceId));
        Assert.Equal("TakenDown", await EligibilityAsync(targetVersion, sourceId));
    }

    [MySqlFact]
    public async Task Takedown_records_dirty_catalog_publish_job_and_audit_in_its_transaction()
    {
        var (sourceId, appId, _, versionId, _) = await ListingAsync(db.Db, Unique("com.atomic."));
        var revision = await ScalarAsync<long>(db.Db, "SELECT Revision FROM CatalogState WHERE Id = 1");
        var publishJobs = await ScalarAsync<int>(db.Db, "SELECT COUNT(*) FROM ScheduledJobs WHERE IdempotencyKey = 'publish'");

        // Another session holds the catalog state row: the takedown blocks on its revision bump and is then cancelled.
        await using (var blocker = await db.Db.OpenAsync(CancellationToken.None))
        await using (var hold = await blocker.BeginTransactionAsync())
        {
            await blocker.ExecuteAsync("SELECT Revision FROM CatalogState WHERE Id = 1 FOR UPDATE", transaction: hold);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Service.ModerateAsync(
                new ModerationRequest(ModerationTargetTypes.Application, appId, ModerationActions.Takedown, "DMCA notice", null), Actor, cts.Token));
            await hold.RollbackAsync();
        }

        // Nothing of it is left: the listing, the moderation record, the revision, the job and the audit all rolled back.
        Assert.Equal("Eligible", await EligibilityAsync(versionId, sourceId));
        Assert.Equal(0, await ScalarAsync<int>(db.Db, "SELECT COUNT(*) FROM ModerationActions WHERE TargetType = 'application' AND TargetId = @appId",
            new { appId }));
        Assert.Equal(revision, await ScalarAsync<long>(db.Db, "SELECT Revision FROM CatalogState WHERE Id = 1"));
        Assert.Equal(publishJobs, await ScalarAsync<int>(db.Db, "SELECT COUNT(*) FROM ScheduledJobs WHERE IdempotencyKey = 'publish'"));
        // Audit target ids are text shared by every target type, so count this application's rows only.
        const string appAudits = "SELECT COUNT(*) FROM AuditLogs WHERE Action = 'catalog.takedown' AND TargetType = 'Application' AND TargetId = @appText";
        var appText = appId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(0, await ScalarAsync<int>(db.Db, appAudits, new { appText }));

        // Unblocked, everything commits together.
        await ClearDirtyAsync(db.Db);
        var done = await ModerateAsync(ModerationTargetTypes.Application, appId, ModerationActions.Takedown);
        Assert.True(done.PublishQueued);
        Assert.Equal("TakenDown", await EligibilityAsync(versionId, sourceId));
        Assert.True(await ScalarAsync<long>(db.Db, "SELECT Revision FROM CatalogState WHERE Id = 1") > revision);
        Assert.NotNull(await DirtySinceAsync(db.Db));
        var job = await JobByKeyAsync(db.Db, AdminCatalogService.PublishKey);
        Assert.Equal("Pending", job!.Value.State);
        Assert.Equal(AdminCatalogService.PublishPriority, job.Value.Priority);
        Assert.Equal(1, await ScalarAsync<int>(db.Db, appAudits, new { appText }));
    }

    [MySqlFact]
    public async Task Requested_enqueue_in_a_transaction_follows_the_job_queue_rules()
    {
        var now = DateTimeOffset.UtcNow;
        Task Enqueue(string key) => db.Db.InTransactionAsync(async (c, tx) =>
        {
            await AdminTransactional.EnqueueRequestAsync(c, tx, JobType.FetchSource, 42, key, now, 10, 5, CancellationToken.None);
            return 0;
        }, CancellationToken.None);

        // None: a pending job is created.
        var fresh = Unique("fresh:");
        await Enqueue(fresh);
        var created = await JobByKeyAsync(db.Db, fresh);
        Assert.Equal(("Pending", 10), (created!.Value.State, created.Value.Priority));
        Assert.Equal(42, await ScalarAsync<long>(db.Db, "SELECT EntityId FROM ScheduledJobs WHERE IdempotencyKey = @fresh", new { fresh }));

        // Pending (due in an hour, priority 100): coalesced to now and the higher priority, attempts kept.
        var pending = Unique("pending:");
        await JobAsync(db.Db, JobState.Pending, pending, attempts: 2);
        await Enqueue(pending);
        var coalesced = await JobByKeyAsync(db.Db, pending);
        Assert.Equal(("Pending", 10), (coalesced!.Value.State, coalesced.Value.Priority));
        Assert.True(coalesced.Value.DueAt <= now.UtcDateTime.AddSeconds(1));
        Assert.Equal(2, await ScalarAsync<int>(db.Db, "SELECT Attempts FROM ScheduledJobs WHERE IdempotencyKey = @pending", new { pending }));

        // Leased: left alone.
        var leased = Unique("leased:");
        await JobAsync(db.Db, JobState.Leased, leased);
        await Enqueue(leased);
        var running = await JobByKeyAsync(db.Db, leased);
        Assert.Equal(("Leased", 100), (running!.Value.State, running.Value.Priority));
        Assert.Equal("worker-1", await ScalarAsync<string>(db.Db, "SELECT LeaseOwner FROM ScheduledJobs WHERE IdempotencyKey = @leased", new { leased }));

        // Dead: re-armed with a fresh attempt budget.
        var dead = Unique("dead:");
        await JobAsync(db.Db, JobState.Dead, dead, attempts: 5);
        await Enqueue(dead);
        var rearmed = await JobByKeyAsync(db.Db, dead);
        Assert.Equal(("Pending", 10), (rearmed!.Value.State, rearmed.Value.Priority));
        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
            Assert.Equal((0, (string?)null), await c.QuerySingleAsync<(int, string?)>(
                "SELECT Attempts, LastError FROM ScheduledJobs WHERE IdempotencyKey = @dead", new { dead }));
    }

    [MySqlFact]
    public async Task Audit_written_in_a_transaction_rolls_back_with_it()
    {
        var target = Unique("t");
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.Db.InTransactionAsync<int>(async (c, tx) =>
        {
            await new AuditLog(db.Db).AuditAsync(c, tx, Actor, "test.rollback", "Test", target, "rolled back", null, new { X = 1 }, DateTimeOffset.UtcNow);
            throw new InvalidOperationException("change failed");
        }, CancellationToken.None));
        Assert.Equal(0, await AuditCountAsync(db.Db, "test.rollback", target));

        await db.Db.InTransactionAsync(async (c, tx) =>
        {
            await new AuditLog(db.Db).AuditAsync(c, tx, Actor, "test.commit", "Test", target, "  committed  ", null, new { X = 1 }, DateTimeOffset.UtcNow);
            return 0;
        }, CancellationToken.None);
        Assert.Equal(1, await AuditCountAsync(db.Db, "test.commit", target));
        await using var conn = await db.Db.OpenAsync(CancellationToken.None);
        Assert.Equal(("committed", "corr-1"), await conn.QuerySingleAsync<(string, string)>(
            "SELECT Reason, CorrelationId FROM AuditLogs WHERE Action = 'test.commit' AND TargetId = @target", new { target }));
    }
}
