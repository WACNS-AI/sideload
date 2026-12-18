using Dapper;
using IPAHub.Infrastructure.Storage;
using IPAHub.IntegrationTests.Infrastructure;

namespace IPAHub.IntegrationTests.Storage;

/// <summary>
/// The storage queries against MySQL: source revocation for /g/{previous}/ decided by the sources a generation was
/// built with (not by Sources.UpdatedAt, which every fetch moves). Pruning reads no pin from the database: the pinned
/// generation is always the current one when it runs (see PublicationPruneTests).
/// One database for the class; each test uses its own rows.
/// </summary>
public sealed class StorageRevocationTests(MySqlFixture db) : IClassFixture<MySqlFixture>
{
    private static readonly DateTime T = new(2026, 12, 10, 8, 0, 0, DateTimeKind.Utc);

    private async Task<long> InsertSourceAsync(string status, string trust, string rights, DateTime updatedAt)
    {
        var key = Guid.NewGuid().ToString("N");
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        return await c.ExecuteScalarAsync<long>("""
            INSERT INTO Sources (Name, CanonicalUrl, UrlHash, Status, TrustState, RightsState, CreatedAt, UpdatedAt)
            VALUES (@name, @url, @hash, @status, @trust, @rights, @t, @updatedAt);
            SELECT LAST_INSERT_ID();
            """, new { name = "s-" + key[..8], url = $"https://{key}.example.com/repo.json", hash = key + key, status, trust, rights, t = T, updatedAt });
    }

    private async Task InsertPublicationAsync(string generation, DateTime createdAt)
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        await c.ExecuteAsync("INSERT INTO Publications (CatalogRevision, State, Generation, CreatedAt) VALUES (1, 'Superseded', @generation, @createdAt)",
            new { generation, createdAt });
    }

    [MySqlFact]
    public async Task Source_revocation_comes_from_the_sources_a_generation_was_built_with_not_from_their_last_update()
    {
        var lookup = new MySqlGenerationRevocationLookup(db.Db);
        var generation = "rv-" + Guid.NewGuid().ToString("N")[..12];
        await InsertPublicationAsync(generation, T);

        var active = await InsertSourceAsync("Active", "Unreviewed", "Permitted", T.AddHours(9)); // fetched long after
        // Quarantined before the generation was built (so not in it), still fetched: UpdatedAt moves with every poll.
        var quarantinedEarlier = await InsertSourceAsync("Active", "Quarantined", "Permitted", T.AddHours(8));

        var info = await lookup.GetAsync(generation, [active], CancellationToken.None);
        Assert.Equal(new DateTimeOffset(T), info.CreatedAt);
        Assert.False(info.SourceRevoked);
        DateTime? latestModeration;
        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
            latestModeration = await c.ExecuteScalarAsync<DateTime?>(
                "SELECT MAX(At) FROM ModerationActions WHERE Action IN ('takedown','exclude') AND ReversedAt IS NULL");
        // Only listing moderation has a revocation time: the quarantined source's last poll is not one.
        Assert.Equal(latestModeration is { } m ? new DateTimeOffset(DateTime.SpecifyKind(m, DateTimeKind.Utc)) : null, info.LatestRevocationAt);

        // The conservative rule for a generation whose sources are unknown still counts that poll.
        Assert.True((await lookup.GetAsync(generation, CancellationToken.None)).LatestRevocationAt >= new DateTimeOffset(T.AddHours(8)));

        // A source it was built with that is no longer publishable, or no longer exists, revokes it.
        Assert.True((await lookup.GetAsync(generation, [active, quarantinedEarlier], CancellationToken.None)).SourceRevoked);
        Assert.True((await lookup.GetAsync(generation, [active, long.MaxValue], CancellationToken.None)).SourceRevoked);
        var restricted = await InsertSourceAsync("Active", "Unreviewed", "Restricted", T);
        var retired = await InsertSourceAsync("Retired", "Unreviewed", "Permitted", T);
        Assert.True((await lookup.GetAsync(generation, [restricted], CancellationToken.None)).SourceRevoked);
        Assert.True((await lookup.GetAsync(generation, [retired], CancellationToken.None)).SourceRevoked);
        var offline = await InsertSourceAsync("Offline", "PublisherVerified", "Permitted", T);
        Assert.False((await lookup.GetAsync(generation, [active, offline], CancellationToken.None)).SourceRevoked);

        // An empty source list (empty catalog) has nothing to revoke; an unknown generation has no creation time.
        Assert.False((await lookup.GetAsync(generation, [], CancellationToken.None)).SourceRevoked);
        Assert.Null((await lookup.GetAsync("missing-" + generation, [active], CancellationToken.None)).CreatedAt);
    }

    [MySqlFact]
    public async Task Listing_takedowns_count_by_their_own_time_with_the_source_list()
    {
        var lookup = new MySqlGenerationRevocationLookup(db.Db);
        var generation = "md-" + Guid.NewGuid().ToString("N")[..12];
        await InsertPublicationAsync(generation, T);
        var source = await InsertSourceAsync("Active", "Unreviewed", "Permitted", T);
        var takedownAt = new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc); // later than anything else in this database
        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
            await c.ExecuteAsync("INSERT INTO ModerationActions (At, Action, TargetType, TargetId, Reason, ReversedAt) VALUES (@at, 'takedown', 'variant', 1, 'r', NULL)",
                new { at = takedownAt });

        var info = await lookup.GetAsync(generation, [source], CancellationToken.None);
        Assert.Equal(new DateTimeOffset(takedownAt), info.LatestRevocationAt);
        Assert.False(info.SourceRevoked);
    }
}
