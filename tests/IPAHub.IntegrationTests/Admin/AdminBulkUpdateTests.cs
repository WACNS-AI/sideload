using System.Net;
using System.Text.Json;
using Dapper;
using IPAHub.Domain;
using IPAHub.Infrastructure.Admin;
using IPAHub.IntegrationTests.Api;
using IPAHub.IntegrationTests.Infrastructure;
using static IPAHub.IntegrationTests.Admin.AdminTestData;

namespace IPAHub.IntegrationTests.Admin;

/// <summary>POST /admin/sources/bulk-update through the real host and MySQL. The filters match the whole table, so every
/// test starts from an empty one.</summary>
public sealed class AdminBulkUpdateTests(MySqlFixture db) : IClassFixture<MySqlFixture>
{
    private const string Path = "/sources/bulk-update";

    private static readonly object Approve = new { status = "Active", rights = "Permitted", verificationStatus = "Verified", published = true };

    private async Task ResetAsync()
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        await c.ExecuteAsync("DELETE FROM Sources; DELETE FROM ScheduledJobs; DELETE FROM AuditLogs;");
    }

    private Task<long> Unknown(SourceStatus status = SourceStatus.PendingApproval) => SourceAsync(db.Db, status, RightsState.Unknown);

    private async Task<string> SnapshotAsync()
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        return string.Join('\n', (await c.QueryAsync("SELECT * FROM Sources ORDER BY Id")).Select(r => JsonSerializer.Serialize((IDictionary<string, object?>)r)))
            + await c.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM AuditLogs") + "/" + await c.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM ScheduledJobs");
    }

    [MySqlFact]
    public async Task A_dry_run_is_the_default_counts_by_state_and_changes_nothing()
    {
        await ResetAsync();
        using var factory = new HostFactory(db);
        using var op = factory.ClientAs("op", "Operator");
        await Unknown();
        await Unknown();
        await Unknown(SourceStatus.Quarantined);
        await Unknown(SourceStatus.Retired);
        await SourceAsync(db.Db);
        var before = await SnapshotAsync();

        foreach (var body in new object[]
                 {
                     new { filter = new { rights = "Unknown" }, set = Approve, reason = "look first" },
                     new { filter = new { rights = "Unknown" }, set = Approve, reason = "look first", dryRun = true, expectedCount = (int?)null },
                 })
        {
            var r = await (await op.PostJson(Path, body)).JsonAsync(HttpStatusCode.OK);
            Assert.Equal(4, r.GetProperty("matched").GetInt32());
            Assert.Equal(3, r.GetProperty("wouldUpdate").GetInt32());
            Assert.Equal(1, r.GetProperty("notAllowed").GetInt32());
            Assert.False(r.TryGetProperty("updated", out _));
            Assert.Equal("""{"PendingApproval":2,"Quarantined":1,"Retired":1}""", r.GetProperty("byStatus").GetRawText());
            Assert.Equal("""{"Unknown":4}""", r.GetProperty("byRights").GetRawText());
            Assert.Equal("""{"Unreviewed":4}""", r.GetProperty("byVerificationStatus").GetRawText());
        }

        Assert.Equal(before, await SnapshotAsync());
    }

    [MySqlFact]
    public async Task A_real_run_needs_the_exact_count_and_a_status_every_match_can_take()
    {
        await ResetAsync();
        using var factory = new HostFactory(db);
        using var op = factory.ClientAs("op", "Operator");
        await Unknown();
        await Unknown(SourceStatus.Retired);
        var before = await SnapshotAsync();
        object Body(int? expected) => new { filter = new { rights = "Unknown" }, set = Approve, reason = "approve them", dryRun = false, expectedCount = expected };

        await (await op.PostJson(Path, Body(null))).AssertProblemAsync(HttpStatusCode.BadRequest);
        await (await op.PostJson(Path, Body(1))).AssertProblemAsync(HttpStatusCode.Conflict);
        await (await op.PostJson(Path, Body(3))).AssertProblemAsync(HttpStatusCode.Conflict);
        // The count is right, but a retired source cannot become Active, as in a single edit.
        await (await op.PostJson(Path, Body(2))).AssertProblemAsync(HttpStatusCode.Conflict);
        Assert.Equal(before, await SnapshotAsync());
    }

    [MySqlFact]
    public async Task A_real_run_over_several_batches_updates_only_what_differs_and_audits_each_source()
    {
        await ResetAsync();
        using var factory = new HostFactory(db);
        using var op = factory.ClientAs("op", "Operator");
        const int count = AdminSourceService.BulkUpdateBatch + 5;
        for (var i = 0; i < count; i++) await Unknown();
        var done = await SourceAsync(db.Db, SourceStatus.PendingApproval, RightsState.Permitted);
        var other = await SourceAsync(db.Db, SourceStatus.Disabled, RightsState.Unknown);
        await ClearDirtyAsync(db.Db);

        var body = new { filter = new { status = "PendingApproval" }, set = new { rights = "Permitted" }, reason = "  owner decided  ", dryRun = false, expectedCount = count + 1 };
        var r = await (await op.PostJson(Path, body)).JsonAsync(HttpStatusCode.OK);
        Assert.Equal($$"""{"matched":{{count + 1}},"updated":{{count}}}""", r.GetRawText());

        Assert.Equal(count + 1, await ScalarAsync<int>(db.Db, "SELECT COUNT(*) FROM Sources WHERE Status = 'PendingApproval' AND RightsState = 'Permitted'"));
        Assert.Equal("Unknown", await ScalarAsync<string>(db.Db, "SELECT RightsState FROM Sources WHERE Id = @other", new { other }));
        Assert.Equal(0, await ScalarAsync<int>(db.Db, "SELECT RowVersion FROM Sources WHERE Id = @done", new { done }));
        Assert.NotNull(await DirtySinceAsync(db.Db));
        Assert.Equal(count, await ScalarAsync<int>(db.Db, """
            SELECT COUNT(DISTINCT TargetId) FROM AuditLogs WHERE Action = 'source.update' AND TargetType = 'Source' AND Reason = 'owner decided'
              AND ActorName = 'op' AND BeforeJson->>'$.rights' = 'Unknown' AND AfterJson->>'$.rights' = 'Permitted'
            """));
        Assert.Equal(1, await ScalarAsync<int>(db.Db,
            "SELECT COUNT(*) FROM AuditLogs WHERE Action = 'source.bulk-update' AND AfterJson->>'$.updated' = @updated", new { updated = count.ToString() }));

        // Again: all are in the target state already.
        var again = await (await op.PostJson(Path, body)).JsonAsync(HttpStatusCode.OK);
        Assert.Equal($$"""{"matched":{{count + 1}},"updated":0}""", again.GetRawText());
    }

    /// <summary>The same change through PATCH and in bulk leaves the same row, listings, job and audit views.</summary>
    [MySqlTheory]
    [InlineData("Listed", true)]
    [InlineData("Unlisted", true)]
    [InlineData("Listed", false)]
    [InlineData("Unlisted", false)]
    public async Task A_bulk_update_has_the_side_effects_of_a_single_edit(string from, bool published)
    {
        using var factory = new HostFactory(db);
        using var op = factory.ClientAs("op", "Operator");
        var results = new List<string>();
        foreach (var bulk in new[] { false, true })
        {
            await ResetAsync();
            await ClearDirtyAsync(db.Db);
            var id = await Unknown();
            var variant = await VariantAsync(db.Db, await AppAsync(db.Db, Unique("com.bulk.")), "default");
            var (pending, _) = await ObservationAsync(db.Db, variant, id, "1.0", Eligibility.PendingReview);
            var (excluded, _) = await ObservationAsync(db.Db, variant, id, "2.0", Eligibility.Excluded);
            await ScalarAsync<object?>(db.Db, """
                UPDATE Sources SET Visibility = @from, SettingsJson = '{"name":"X"}', CanonicalUrl = 'https://same.example.com/a.json?token=secret' WHERE Id = @id
                """, new { from, id });
            if (from == "Unlisted")
                await ScalarAsync<object?>(db.Db, """
                    UPDATE Sources SET FeedTokenHash = @hash, FeedTokenPrefix = 'ihf_abcd', FeedTokenCreatedAt = UTC_TIMESTAMP(6) WHERE Id = @id
                    """, new { hash = new string('b', 64), id });

            if (bulk)
                Assert.Equal(1, (await (await op.PostJson(Path, new
                {
                    filter = new { rights = "Unknown" },
                    set = new { status = "Active", rights = "Permitted", verificationStatus = "Verified", published },
                    reason = "compare", dryRun = false, expectedCount = 1,
                })).JsonAsync(HttpStatusCode.OK)).GetProperty("updated").GetInt32());
            else
                await (await op.PatchJson($"/sources/{id}", new
                {
                    status = "Active", rights = "Permitted", trust = "PublisherVerified", visibility = published ? "Listed" : "Unlisted", reason = "compare",
                })).JsonAsync(HttpStatusCode.OK);

            await using var c = await db.Db.OpenAsync(CancellationToken.None);
            var row = await c.QuerySingleAsync("""
                SELECT Status, TrustState, RightsState, Visibility, RowVersion, NextRunAt IS NOT NULL AS Scheduled, ListedSince IS NOT NULL AS Since, FeedTokenHash
                FROM Sources WHERE Id = @id
                """, new { id });
            var jobs = await c.QueryAsync("""
                SELECT JobType, EntityId = @id AS Mine, REPLACE(IdempotencyKey, @id, '#') AS JobKey, State, Priority, MaxAttempts FROM ScheduledJobs ORDER BY JobType
                """, new { id });
            var audits = await c.QueryAsync("""
                SELECT ActorName, TargetType, Reason, CAST(BeforeJson AS CHAR) AS B, CAST(AfterJson AS CHAR) AS A
                FROM AuditLogs WHERE Action = 'source.update' AND TargetId = @id
                """, new { id = id.ToString(System.Globalization.CultureInfo.InvariantCulture) });
            Assert.Single(audits);
            results.Add(JsonSerializer.Serialize(new
            {
                row, jobs, audits,
                pending = await EligibilityAsync(db.Db, pending), excluded = await EligibilityAsync(db.Db, excluded),
                dirty = await DirtySinceAsync(db.Db) is not null,
            }));
        }

        Assert.Equal(results[0], results[1]);
        Assert.Contains("PublisherVerified", results[1], StringComparison.Ordinal);
    }

    [MySqlFact]
    public async Task Bad_requests_are_refused_and_only_an_operator_may_call_it()
    {
        await ResetAsync();
        using var factory = new HostFactory(db);
        using var op = factory.ClientAs("op", "Operator");
        await Unknown();
        var before = await SnapshotAsync();
        foreach (var json in new[]
                 {
                     """{"set":{"rights":"Permitted"},"reason":"no filter"}""",
                     """{"filter":{},"set":{"rights":"Permitted"},"reason":"empty filter"}""",
                     """{"filter":{"rights":""},"set":{"rights":"Permitted"},"reason":"blank filter"}""",
                     """{"filter":{"rights":"Unknown"},"set":{},"reason":"empty set"}""",
                     """{"filter":{"rights":"Unknown"},"set":{"rights":"Maybe"},"reason":"bad rights"}""",
                     """{"filter":{"rights":"Unknown"},"set":{"status":"1"},"reason":"bad status"}""",
                     """{"filter":{"rights":"Unknown"},"set":{"verificationStatus":"Trusted"},"reason":"bad trust"}""",
                     """{"filter":{"rights":"Unknown","name":"x"},"set":{"rights":"Permitted"},"reason":"unknown filter field"}""",
                     """{"filter":{"rights":"Unknown"},"set":{"rights":"Permitted","canonicalUrl":"x"},"reason":"unknown set field"}""",
                     """{"filter":{"rights":"Unknown"},"set":{"rights":"Permitted"},"reason":"typo","dryrn":false}""",
                     """{"filter":{"rights":"Unknown"},"set":{"rights":"Permitted"}}""",
                 })
        {
            using var content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");
            await (await op.PostAsync(Base + Path, content)).AssertProblemAsync(HttpStatusCode.BadRequest);
        }

        var valid = new { filter = new { rights = "Unknown" }, set = Approve, reason = "not allowed", dryRun = false, expectedCount = 1 };
        using var anonymous = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostJson(Path, valid)).StatusCode);
        foreach (var role in new[] { "Auditor", "Moderator" })
        {
            using var client = factory.ClientAs("someone", role);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PostJson(Path, valid)).StatusCode);
        }

        Assert.Equal(before, await SnapshotAsync());
    }
}
