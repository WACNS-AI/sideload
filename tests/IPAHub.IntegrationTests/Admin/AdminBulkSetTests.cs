using System.Net;
using IPAHub.Domain;
using IPAHub.IntegrationTests.Infrastructure;
using static IPAHub.IntegrationTests.Admin.AdminTestData;

namespace IPAHub.IntegrationTests.Admin;

/// <summary>The set-rights, set-trust and set-visibility bulk actions through the real host and MySQL.</summary>
public sealed class AdminBulkSetTests(MySqlFixture db) : IClassFixture<MySqlFixture>
{
    [MySqlFact]
    public async Task Set_rights_previews_requires_evidence_for_Permitted_and_applies_through_the_single_edit()
    {
        using var factory = new HostFactory(db);
        using var op = factory.ClientAs("op", "Operator");
        var a = await SourceAsync(db.Db, rights: RightsState.Unknown);
        var b = await SourceAsync(db.Db, rights: RightsState.Restricted);
        var already = await SourceAsync(db.Db, rights: RightsState.Permitted);
        long[] ids = [a, b, already, 999_999_999];
        var reason = $"bulk grant {Guid.NewGuid():N}";

        await (await op.PostJson("/sources/bulk", new { ids, action = "set-rights", value = "Permitted", reason, preview = true }))
            .AssertProblemAsync(HttpStatusCode.BadRequest); // no evidence
        await (await op.PostJson("/sources/bulk", new { ids, action = "set-rights", value = "Permitted", rightsEvidence = "   ", reason, preview = true }))
            .AssertProblemAsync(HttpStatusCode.BadRequest); // blank evidence

        var preview = await (await op.PostJson("/sources/bulk",
            new { ids, action = "set-rights", value = "Permitted", rightsEvidence = "Owner's written permission, 2026-12-21", reason, preview = true }))
            .JsonAsync(HttpStatusCode.OK);
        Assert.Equal(3, preview.GetProperty("affected").GetInt32()); // a and b change rights; already gets the new evidence; missing is skipped
        Assert.False(preview.GetProperty("applied").GetBoolean());
        Assert.Equal("Unknown", await ScalarAsync<string>(db.Db, "SELECT RightsState FROM Sources WHERE Id = @a", new { a }));

        var applied = await (await op.PostJson("/sources/bulk",
            new { ids, action = "set-rights", value = "Permitted", rightsEvidence = "Owner's written permission, 2026-12-21", reason, preview = false }))
            .JsonAsync(HttpStatusCode.OK);
        Assert.Equal(3, applied.GetProperty("affected").GetInt32());
        Assert.Equal(0, applied.GetProperty("failed").GetInt32());
        Assert.True(applied.GetProperty("applied").GetBoolean());
        Assert.Equal(3, await ScalarAsync<int>(db.Db,
            "SELECT COUNT(*) FROM Sources WHERE Id IN @ids AND RightsState = 'Permitted' AND RightsEvidence = 'Owner''s written permission, 2026-12-21'", new { ids }));
        // One source.update row per changed source (the single-edit path) and one row for the bulk request.
        Assert.Equal(3, await ScalarAsync<int>(db.Db, "SELECT COUNT(*) FROM AuditLogs WHERE Action = 'source.update' AND Reason = @reason", new { reason }));
        Assert.Equal(1, await ScalarAsync<int>(db.Db, "SELECT COUNT(*) FROM AuditLogs WHERE Action = 'source.bulk.set-rights' AND Reason = @reason", new { reason }));

        // Again: nothing left to change.
        var again = await (await op.PostJson("/sources/bulk",
            new { ids, action = "set-rights", value = "Permitted", rightsEvidence = "Owner's written permission, 2026-12-21", reason, preview = true }))
            .JsonAsync(HttpStatusCode.OK);
        Assert.Equal(0, again.GetProperty("affected").GetInt32());

        // Taking rights away needs no evidence and keeps each source's own.
        var revoke = await (await op.PostJson("/sources/bulk", new { ids = new[] { a }, action = "set-rights", value = "Revoked", reason, preview = false }))
            .JsonAsync(HttpStatusCode.OK);
        Assert.Equal(1, revoke.GetProperty("affected").GetInt32());
        Assert.Equal("Revoked", await ScalarAsync<string>(db.Db, "SELECT RightsState FROM Sources WHERE Id = @a", new { a }));
        Assert.Equal("Owner's written permission, 2026-12-21", await ScalarAsync<string>(db.Db, "SELECT RightsEvidence FROM Sources WHERE Id = @a", new { a }));
    }

    [MySqlFact]
    public async Task Set_trust_applies_and_bad_requests_are_refused()
    {
        using var factory = new HostFactory(db);
        using var op = factory.ClientAs("op", "Operator");
        var a = await SourceAsync(db.Db);
        var b = await SourceAsync(db.Db, trust: TrustState.CommunityReviewed);
        long[] ids = [a, b];

        var applied = await (await op.PostJson("/sources/bulk", new { ids, action = "set-trust", value = "CommunityReviewed", reason = "reviewed together", preview = false }))
            .JsonAsync(HttpStatusCode.OK);
        Assert.Equal(1, applied.GetProperty("affected").GetInt32());
        Assert.Equal(2, await ScalarAsync<int>(db.Db, "SELECT COUNT(*) FROM Sources WHERE Id IN @ids AND TrustState = 'CommunityReviewed'", new { ids }));

        await ClearDirtyAsync(db.Db);
        await (await op.PostJson("/sources/bulk", new { ids, action = "set-trust", value = "Quarantined", reason = "suspicious feeds", preview = false }))
            .JsonAsync(HttpStatusCode.OK);
        Assert.Equal(2, await ScalarAsync<int>(db.Db, "SELECT COUNT(*) FROM Sources WHERE Id IN @ids AND TrustState = 'Quarantined'", new { ids }));
        Assert.NotNull(await DirtySinceAsync(db.Db)); // both were publishable

        await (await op.PostJson("/sources/bulk", new { ids, action = "set-trust", reason = "no value", preview = true })).AssertProblemAsync(HttpStatusCode.BadRequest);
        await (await op.PostJson("/sources/bulk", new { ids, action = "set-trust", value = "Trusted", reason = "bad value", preview = true }))
            .AssertProblemAsync(HttpStatusCode.BadRequest);
        await (await op.PostJson("/sources/bulk", new { ids, action = "set-trust", value = "Unreviewed", rightsEvidence = "x", reason = "evidence", preview = true }))
            .AssertProblemAsync(HttpStatusCode.BadRequest);
        await (await op.PostJson("/sources/bulk", new { ids, action = "disable", value = "Active", reason = "value on status", preview = true }))
            .AssertProblemAsync(HttpStatusCode.BadRequest);
        await (await op.PostJson("/sources/bulk", new { ids, action = "set-visibility", value = "Hidden", reason = "bad visibility", preview = true }))
            .AssertProblemAsync(HttpStatusCode.BadRequest);

        using var auditor = factory.ClientAs("audrey", "Auditor");
        Assert.Equal(HttpStatusCode.Forbidden,
            (await auditor.PostJson("/sources/bulk", new { ids, action = "set-trust", value = "Unreviewed", reason = "not allowed", preview = true })).StatusCode);
    }

    [MySqlFact]
    public async Task Set_visibility_runs_the_visibility_transition_for_each_source()
    {
        using var factory = new HostFactory(db);
        using var op = factory.ClientAs("op", "Operator");
        var a = await SourceAsync(db.Db);
        var b = await SourceAsync(db.Db);
        long[] ids = [a, b];

        var unlisted = await (await op.PostJson("/sources/bulk", new { ids, action = "set-visibility", value = "Unlisted", reason = "make them private", preview = false }))
            .JsonAsync(HttpStatusCode.OK);
        Assert.Equal(2, unlisted.GetProperty("affected").GetInt32());
        Assert.Equal(2, await ScalarAsync<int>(db.Db, "SELECT COUNT(*) FROM Sources WHERE Id IN @ids AND Visibility = 'Unlisted'", new { ids }));

        // A private feed token on one of them: relisting revokes it, as a single edit does.
        await ScalarAsync<object?>(db.Db, """
            UPDATE Sources SET FeedTokenHash = @hash, FeedTokenPrefix = 'ihf_abcd', FeedTokenCreatedAt = UTC_TIMESTAMP(6) WHERE Id = @a
            """, new { hash = new string('a', 48) + Guid.NewGuid().ToString("N")[..16], a });
        var preview = await (await op.PostJson("/sources/bulk", new { ids = new[] { a, b }, action = "set-visibility", value = "Listed", reason = "public again", preview = true }))
            .JsonAsync(HttpStatusCode.OK);
        Assert.Equal(2, preview.GetProperty("affected").GetInt32());
        await (await op.PostJson("/sources/bulk", new { ids = new[] { a, b }, action = "set-visibility", value = "Listed", reason = "public again", preview = false }))
            .JsonAsync(HttpStatusCode.OK);
        Assert.Equal(2, await ScalarAsync<int>(db.Db, "SELECT COUNT(*) FROM Sources WHERE Id IN @ids AND Visibility = 'Listed'", new { ids }));
        Assert.Null(await ScalarAsync<string?>(db.Db, "SELECT FeedTokenHash FROM Sources WHERE Id = @a", new { a }));
        Assert.NotNull(await ScalarAsync<DateTime?>(db.Db, "SELECT ListedSince FROM Sources WHERE Id = @a", new { a }));
    }
}
