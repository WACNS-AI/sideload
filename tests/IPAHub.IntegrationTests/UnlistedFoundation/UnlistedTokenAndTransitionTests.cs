using Dapper;
using IPAHub.Application.Publication.PrivateFeed;
using IPAHub.Domain;
using IPAHub.Infrastructure.Persistence;
using IPAHub.IntegrationTests.Infrastructure;
using static IPAHub.IntegrationTests.UnlistedFoundation.UnlistedFoundationSeed;

namespace IPAHub.IntegrationTests.UnlistedFoundation;

/// <summary>The feed token store (only the hash is stored and looked up) and the visibility transitions of
/// <see cref="SourceVisibilityTransitions"/>.</summary>
public sealed class UnlistedTokenAndTransitionTests(MySqlFixture db) : IClassFixture<MySqlFixture>
{
    private readonly UnlistedFoundationSeed _seed = new(db);

    private DateTime Now => _seed.Clock.GetUtcNow().UtcDateTime;

    private async Task SetTokenAsync(long sourceId, PrivateFeedToken.Generated token)
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        await using var tx = await c.BeginTransactionAsync();
        await SourceRepository.SetFeedTokenAsync(c, tx, sourceId, token.Hash, token.Prefix, Now, CancellationToken.None);
        await tx.CommitAsync();
    }

    private async Task<bool> ClearTokenAsync(long sourceId)
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        await using var tx = await c.BeginTransactionAsync();
        var cleared = await SourceRepository.ClearFeedTokenAsync(c, tx, sourceId, Now, CancellationToken.None);
        await tx.CommitAsync();
        return cleared;
    }

    private async Task<VisibilityTransitionResult> TransitionAsync(long sourceId, SourceVisibility from, SourceVisibility to)
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        await using var tx = await c.BeginTransactionAsync();
        await c.ExecuteAsync("SELECT Id FROM Sources WHERE Id = @sourceId FOR UPDATE", new { sourceId }, tx);
        var result = await SourceVisibilityTransitions.ApplyAsync(c, tx, sourceId, from, to, Now, CancellationToken.None);
        await tx.CommitAsync();
        return result;
    }

    private Task<int> RowVersionAsync(long id) => _seed.ScalarAsync<int>("SELECT RowVersion FROM Sources WHERE Id = @id", new { id });

    private Task ParseStateAsync(long sourceId) => _seed.ExecAsync("""
        INSERT INTO SourceParseState (SourceId, ParseFingerprint, AdapterVersion, UpdatedAt) VALUES (@sourceId, 'fp', 1, UTC_TIMESTAMP(6))
        ON DUPLICATE KEY UPDATE ParseFingerprint = 'fp'
        """, new { sourceId });

    private Task<int> ParseStateCountAsync(long sourceId) =>
        _seed.ScalarAsync<int>("SELECT COUNT(*) FROM SourceParseState WHERE SourceId = @sourceId", new { sourceId });

    // ------------------------------------------------------------------ token store

    [MySqlFact]
    public async Task A_token_is_stored_as_its_hash_found_by_it_replaced_by_a_rotation_and_cleared_once()
    {
        var source = await _seed.SourceAsync(SourceVisibility.Unlisted);
        var other = await _seed.SourceAsync(SourceVisibility.Unlisted);
        var store = _seed.Sources;
        var first = PrivateFeedToken.Generate();
        var version0 = await RowVersionAsync(source.Id);

        await SetTokenAsync(source.Id, first);
        var setAt = Now;
        var found = await store.FindByFeedTokenHashAsync(first.Hash, CancellationToken.None);
        Assert.Equal(source.Id, found!.Id);
        Assert.Equal(first.Prefix, found.FeedTokenPrefix);
        Assert.Equal(setAt, found.FeedTokenCreatedAt!.Value.UtcDateTime);
        Assert.Equal(SourceVisibility.Unlisted, found.Visibility);
        Assert.Equal(version0 + 1, await RowVersionAsync(source.Id));
        // Only the hash is in the database, never the token.
        Assert.Equal(first.Hash, await _seed.ScalarAsync<string>("SELECT FeedTokenHash FROM Sources WHERE Id = @id", new { id = source.Id }));
        Assert.Equal(0, await _seed.ScalarAsync<int>("""
            SELECT COUNT(*) FROM Sources WHERE CONCAT_WS('|', Name, CanonicalUrl, FeedTokenHash, FeedTokenPrefix) LIKE @like
            """, new { like = "%" + first.Token[PrivateFeedToken.PrefixLength..] + "%" }));
        // The record carries the prefix and the creation time and nothing else of the token.
        var record = (await store.GetAsync(source.Id, CancellationToken.None))!;
        Assert.Equal((first.Prefix, (DateTimeOffset?)found.FeedTokenCreatedAt), (record.FeedTokenPrefix, record.FeedTokenCreatedAt));
        foreach (var property in typeof(IPAHub.Application.Ports.SourceRecord).GetProperties())
            if (property.GetValue(record) is string text)
            {
                Assert.DoesNotContain(first.Hash, text, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(first.Token[PrivateFeedToken.PrefixLength..], text, StringComparison.OrdinalIgnoreCase);
            }

        // Lookups by anything but the exact hash find nothing; the hash is matched whatever its letter case.
        Assert.Null(await store.FindByFeedTokenHashAsync(PrivateFeedToken.Hash(first.Token.ToUpperInvariant()), CancellationToken.None));
        Assert.Null(await store.FindByFeedTokenHashAsync(first.Token, CancellationToken.None));
        Assert.Null(await store.FindByFeedTokenHashAsync(first.Hash[..63], CancellationToken.None));
        Assert.Null(await store.FindByFeedTokenHashAsync(first.Hash[..63] + "g", CancellationToken.None));
        Assert.Null(await store.FindByFeedTokenHashAsync("", CancellationToken.None));
        Assert.Equal(source.Id, (await store.FindByFeedTokenHashAsync(first.Hash.ToUpperInvariant(), CancellationToken.None))!.Id);

        // Rotation replaces in one statement: the old hash finds nothing at once.
        _seed.Clock.Advance(TimeSpan.FromMinutes(1));
        var second = PrivateFeedToken.Generate();
        await SetTokenAsync(source.Id, second);
        Assert.Null(await store.FindByFeedTokenHashAsync(first.Hash, CancellationToken.None));
        var rotated = (await store.FindByFeedTokenHashAsync(second.Hash, CancellationToken.None))!;
        Assert.Equal((source.Id, second.Prefix, Now), (rotated.Id, rotated.FeedTokenPrefix, rotated.FeedTokenCreatedAt!.Value.UtcDateTime));
        Assert.Null((await store.GetAsync(other.Id, CancellationToken.None))!.FeedTokenPrefix);

        // Revoke clears once.
        Assert.True(await ClearTokenAsync(source.Id));
        Assert.False(await ClearTokenAsync(source.Id));
        Assert.Null(await store.FindByFeedTokenHashAsync(second.Hash, CancellationToken.None));
        var cleared = (await store.GetAsync(source.Id, CancellationToken.None))!;
        Assert.Equal((null, null), (cleared.FeedTokenPrefix, cleared.FeedTokenCreatedAt));
        Assert.Null(await _seed.ScalarAsync<string?>("SELECT FeedTokenHash FROM Sources WHERE Id = @id", new { id = source.Id }));
    }

    [MySqlFact]
    public async Task Inserting_a_source_writes_its_visibility()
    {
        var unlisted = await _seed.SourceAsync(SourceVisibility.Unlisted);
        var listed = await _seed.SourceAsync(SourceVisibility.Listed);
        Assert.Equal("Unlisted", await _seed.ScalarAsync<string>("SELECT Visibility FROM Sources WHERE Id = @id", new { id = unlisted.Id }));
        Assert.Equal("Listed", await _seed.ScalarAsync<string>("SELECT Visibility FROM Sources WHERE Id = @id", new { id = listed.Id }));
        Assert.Equal(SourceVisibility.Unlisted, unlisted.Visibility);
        Assert.Equal(SourceVisibility.Listed, listed.Visibility);
    }

    // ------------------------------------------------------------------ transitions

    [MySqlFact]
    public async Task Listed_to_unlisted_changes_the_visibility_forgets_the_parse_state_and_bumps_the_revision()
    {
        var source = await _seed.SourceAsync(SourceVisibility.Listed);
        var bundle = Bundle("l2u");
        await _seed.ApplyAsync(source, Listing(bundle, "L2U", "default", Version($"https://dl.example.com/{bundle}/1.0.ipa")));
        await ParseStateAsync(source.Id);
        var listings = await _seed.DumpAsync("SELECT * FROM VersionSources WHERE SourceId = @id", new { id = source.Id });
        await _seed.ExecAsync("UPDATE CatalogState SET DirtySince = NULL WHERE Id = 1");
        var (revision, _) = await _seed.CatalogStateAsync();
        var rowVersion = await RowVersionAsync(source.Id);
        _seed.Clock.Advance(TimeSpan.FromMinutes(1));

        var result = await TransitionAsync(source.Id, SourceVisibility.Listed, SourceVisibility.Unlisted);
        Assert.Equal(new VisibilityTransitionResult(true, 0, false), result);
        var after = (await _seed.ReloadAsync(source));
        Assert.Equal(SourceVisibility.Unlisted, after.Visibility);
        Assert.Equal(Now, after.UpdatedAt.UtcDateTime);
        Assert.Equal(rowVersion + 1, await RowVersionAsync(source.Id));
        Assert.Equal(0, await ParseStateCountAsync(source.Id));
        Assert.Equal((revision + 1, (DateTime?)Now), await _seed.CatalogStateAsync());
        Assert.Equal(listings, await _seed.DumpAsync("SELECT * FROM VersionSources WHERE SourceId = @id", new { id = source.Id }));
        Assert.DoesNotContain((await _seed.Reader.LoadSnapshotAsync(_seed.Clock.GetUtcNow(), CancellationToken.None)).Apps, a => a.BundleId == bundle);
    }

    [MySqlFact]
    public async Task After_listed_to_unlisted_its_own_observation_drops_its_tags_and_keeps_the_shared_rows()
    {
        var source = await _seed.SourceAsync(SourceVisibility.Listed);
        var bundle = Bundle("l2uo");
        var tag = "Wastag" + Guid.NewGuid().ToString("N")[..8];
        var doc = Listing(bundle, "Was Listed", "default", Version($"https://dl.example.com/{bundle}/1.0.ipa", minOs: "15.0", changelog: "Notes")) with
        {
            Developer = "Was Dev", DeveloperKey = "wasdev" + tag, Description = "Was public", Screenshots = ["https://img.example.com/w.png"],
            Tags = [tag],
        };
        await _seed.ApplyAsync(source, doc);
        var appId = await _seed.ScalarAsync<long>("SELECT Id FROM Applications WHERE CanonicalBundleId = @bundle", new { bundle });
        Assert.Equal(1, await _seed.ScalarAsync<int>("SELECT COUNT(*) FROM ApplicationTags WHERE ApplicationId = @appId", new { appId }));
        Assert.Equal(1, await _seed.ScalarAsync<int>("SELECT COUNT(*) FROM ApplicationTagSources WHERE ApplicationId = @appId", new { appId }));

        async Task<string> RowsAsync() =>
            await _seed.DumpAsync("SELECT * FROM Applications WHERE Id = @appId", new { appId })
            + await _seed.DumpAsync("SELECT v.* FROM Variants v WHERE v.ApplicationId = @appId", new { appId })
            + await _seed.DumpAsync("SELECT ver.* FROM Versions ver JOIN Variants v ON v.Id = ver.VariantId WHERE v.ApplicationId = @appId",
                new { appId }, "LastSeenAt")
            + await _seed.DumpAsync("SELECT * FROM Screenshots WHERE ApplicationId = @appId", new { appId });
        var shared = await RowsAsync();

        await TransitionAsync(source.Id, SourceVisibility.Listed, SourceVisibility.Unlisted);
        var result = await _seed.ApplyAsync(await _seed.ReloadAsync(source), doc);

        // What it supplied while Listed stays in the shared rows (it was public already); nothing is added or changed.
        Assert.Equal(shared, await RowsAsync());
        // Its tags leave: it states none in the shared tables and no listed source lists the application.
        Assert.Equal(0, await _seed.ScalarAsync<int>("SELECT COUNT(*) FROM ApplicationTagSources WHERE ApplicationId = @appId", new { appId }));
        Assert.Equal(0, await _seed.ScalarAsync<int>("SELECT COUNT(*) FROM ApplicationTags WHERE ApplicationId = @appId", new { appId }));
        Assert.True(result.CatalogChanged);
        // Its own rows: still Eligible, now with what it states.
        Assert.Equal(("Eligible", "15.0", "Notes"), await _seed.SingleAsync<(string, string, string)>(
            "SELECT Eligibility, StatedMinOS, StatedChangelog FROM VersionSources WHERE SourceId = @id", new { id = source.Id }));
        Assert.Equal(("Was Listed", "Was Dev", "Was public"), await _seed.SingleAsync<(string, string, string)>(
            "SELECT Name, Developer, Description FROM SourceListingMetadata WHERE SourceId = @id", new { id = source.Id }));
        Assert.DoesNotContain((await _seed.Reader.LoadSnapshotAsync(_seed.Clock.GetUtcNow(), CancellationToken.None)).Apps, a => a.BundleId == bundle);
    }

    [MySqlFact]
    public async Task The_same_visibility_is_a_no_op()
    {
        var source = await _seed.SourceAsync(SourceVisibility.Unlisted);
        await SetTokenAsync(source.Id, PrivateFeedToken.Generate());
        await ParseStateAsync(source.Id);
        var before = await _seed.DumpAsync("SELECT * FROM Sources WHERE Id = @id", new { id = source.Id });
        var state = await _seed.CatalogStateAsync();
        _seed.Clock.Advance(TimeSpan.FromMinutes(1));

        Assert.Equal(new VisibilityTransitionResult(false, 0, false),
            await TransitionAsync(source.Id, SourceVisibility.Unlisted, SourceVisibility.Unlisted));
        var listed = await _seed.SourceAsync(SourceVisibility.Listed);
        Assert.Equal(new VisibilityTransitionResult(false, 0, false), await TransitionAsync(listed.Id, SourceVisibility.Listed, SourceVisibility.Listed));
        Assert.Equal(before, await _seed.DumpAsync("SELECT * FROM Sources WHERE Id = @id", new { id = source.Id }));
        Assert.Equal(1, await ParseStateCountAsync(source.Id));
        Assert.Equal(state, await _seed.CatalogStateAsync());
    }

    [MySqlFact]
    public async Task Unlisted_to_listed_holds_the_rows_until_a_listed_observation_adopts_the_placeholders()
    {
        var marker = Marker();
        var source = await _seed.SourceAsync(SourceVisibility.Unlisted);
        var other = await _seed.SourceAsync(SourceVisibility.Listed);
        var shared = Bundle("u2ls");
        var only = Bundle("u2lo");
        await _seed.ApplyAsync(other, Listing(shared, "U2L", "default", Version($"https://dl.example.com/{shared}/1.0.ipa")));
        await _seed.ApplyAsync(source,
            Marked(shared, marker, "U2L", "default", MarkedVersion(shared, marker)),
            Marked(only, marker, "U2L only", "default", MarkedVersion(only, marker)));
        await SetTokenAsync(source.Id, PrivateFeedToken.Generate());
        await ParseStateAsync(source.Id);
        Assert.Equal(2, await _seed.ScalarAsync<int>("SELECT COUNT(*) FROM VersionSources WHERE SourceId = @id AND Eligibility = 'Eligible'",
            new { id = source.Id }));
        // A taken-down row stays taken down.
        await _seed.ExecAsync("""
            UPDATE VersionSources vs JOIN Versions ver ON ver.Id = vs.VersionId JOIN Variants v ON v.Id = ver.VariantId
            JOIN Applications a ON a.Id = v.ApplicationId
            SET vs.Eligibility = 'Excluded' WHERE vs.SourceId = @id AND a.CanonicalBundleId = @shared
            """, new { id = source.Id, shared });
        await _seed.ExecAsync("UPDATE CatalogState SET DirtySince = NULL WHERE Id = 1");
        var (revision, _) = await _seed.CatalogStateAsync();
        _seed.Clock.Advance(TimeSpan.FromMinutes(1));

        var result = await TransitionAsync(source.Id, SourceVisibility.Unlisted, SourceVisibility.Listed);
        Assert.Equal(new VisibilityTransitionResult(true, 1, true), result);
        var after = await _seed.ReloadAsync(source);
        Assert.Equal((SourceVisibility.Listed, null, null), (after.Visibility, after.FeedTokenPrefix, (DateTimeOffset?)after.FeedTokenCreatedAt));
        Assert.Null(await _seed.ScalarAsync<string?>("SELECT FeedTokenHash FROM Sources WHERE Id = @id", new { id = source.Id }));
        Assert.Equal(0, await _seed.ScalarAsync<int>("SELECT COUNT(*) FROM SourceListingMetadata WHERE SourceId = @id", new { id = source.Id }));
        Assert.Equal(0, await _seed.ScalarAsync<int>("""
            SELECT COUNT(*) FROM VersionSources WHERE SourceId = @id
              AND (StatedReleaseDate IS NOT NULL OR StatedMinOS IS NOT NULL OR StatedChangelog IS NOT NULL)
            """, new { id = source.Id }));
        Assert.Equal(["Excluded", "PendingReview"], await _seed.ListAsync<string>(
            "SELECT Eligibility FROM VersionSources WHERE SourceId = @id ORDER BY Eligibility", new { id = source.Id }));
        Assert.Equal(0, await ParseStateCountAsync(source.Id));
        Assert.Equal((revision + 1, (DateTime?)Now), await _seed.CatalogStateAsync());
        // When it first listed them while unlisted is gone (GET /api/v1/apps/{id}/sources shows MIN(FirstSeenAt)): its
        // first-seen times are now the time it became Listed.
        Assert.Equal([Now, Now], await _seed.ListAsync<DateTime>("SELECT FirstSeenAt FROM VersionSources WHERE SourceId = @id", new { id = source.Id }));
        Assert.Equal([Now, Now], await _seed.ListAsync<DateTime>("SELECT FirstSeenAt FROM DownloadLinks WHERE SourceId = @id", new { id = source.Id }));

        // Listed now, but nothing of it is public before its next observation: the placeholders are still placeholders.
        var snapshot = await _seed.Reader.LoadSnapshotAsync(_seed.Clock.GetUtcNow(), CancellationToken.None);
        Assert.Contains(snapshot.Sources, s => s.Id == source.Id);
        Assert.DoesNotContain(snapshot.Apps, a => a.BundleId == only);
        Assert.DoesNotContain(snapshot.Apps.Where(a => a.BundleId == shared).SelectMany(a => a.SourceIds), id => id == source.Id);
        Assert.True(await _seed.ScalarAsync<bool>("SELECT UnlistedOnly FROM Applications WHERE CanonicalBundleId = @only", new { only }));

        // Its next observation, as a Listed source, adopts the placeholders and promotes the rows in the same batch.
        var adoption = await _seed.ApplyAsync(after,
            Listing(shared, "U2L", "default", Version($"https://{marker}.example.net/{shared}/1.0.ipa")),
            Listing(only, "U2L only", "default", Version($"https://{marker}.example.net/{only}/1.0.ipa", minOs: "12.0")) with { Description = "Now public" });
        Assert.True(adoption.CatalogChanged);
        var app = await _seed.SingleAsync<(string Name, string? Description, long? DisplaySourceId, bool UnlistedOnly)>(
            "SELECT Name, Description, DisplaySourceId, UnlistedOnly FROM Applications WHERE CanonicalBundleId = @only", new { only });
        Assert.Equal(("U2L only", "Now public", (long?)source.Id, false), app);
        Assert.Equal(0, await _seed.ScalarAsync<int>("""
            SELECT COUNT(*) FROM Versions ver JOIN Variants v ON v.Id = ver.VariantId JOIN Applications a ON a.Id = v.ApplicationId
            WHERE a.CanonicalBundleId IN @bundles AND (a.UnlistedOnly = 1 OR v.UnlistedOnly = 1 OR ver.UnlistedOnly = 1)
            """, new { bundles = new[] { shared, only } }));
        Assert.Equal(["Eligible", "Excluded"], await _seed.ListAsync<string>(
            "SELECT Eligibility FROM VersionSources WHERE SourceId = @id ORDER BY Eligibility", new { id = source.Id }));
        Assert.Equal("12.0", await _seed.ScalarAsync<string>("""
            SELECT ver.MinOS FROM Versions ver JOIN Variants v ON v.Id = ver.VariantId JOIN Applications a ON a.Id = v.ApplicationId
            WHERE a.CanonicalBundleId = @only
            """, new { only }));

        snapshot = await _seed.Reader.LoadSnapshotAsync(_seed.Clock.GetUtcNow(), CancellationToken.None);
        var exported = Assert.Single(snapshot.Apps, a => a.BundleId == only);
        Assert.Equal(("U2L only", "Now public"), (exported.Name, exported.Description));
        Assert.Equal([source.Id], exported.SourceIds);
        // Nothing it stated while unlisted reached a shared row.
        Assert.Equal(new Dictionary<string, int>(), await _seed.MarkerHitsAsync(marker));
    }
}
